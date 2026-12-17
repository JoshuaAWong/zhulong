using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using Zhulong.Runtime.Collectors;

namespace Zhulong.Runtime.Application;

// 专项诊断与托盘分开运行。只写新文件，不打开正式库，不启动界面、规则或其它采集。
public static class UssmWatch
{
    public static int Run(string directory, int seconds)
    {
        if (seconds is < 10 or > 86400) return 2;
        try
        {
            Directory.CreateDirectory(directory);
            var stop = Path.Combine(directory, "stop");
            if (File.Exists(stop)) return 2;
            using var file = new FileStream(Path.Combine(directory, "ussm.jsonl"), FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            using var writer = new StreamWriter(file) { AutoFlush = true };
            try
            {
                new Watch(writer).Capture(seconds, stop);
                return 0;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                writer.WriteLine(JsonSerializer.Serialize(new { kind = "incomplete", time = DateTimeOffset.Now, error = e.Message }));
                return 1;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return 2; }
    }

    sealed class Watch(StreamWriter writer)
    {
        readonly UssmPool pool = new();
        readonly UssmLedger ledger = new();
        readonly Dictionary<(int, int), UssmActor> actors = [];
        Dictionary<UssmActor, int>? hidden;
        Dictionary<int, string> images = [];
        long lastNames, lastHidden;
        double deliveryMs;
        int bursts;
        static DateTimeOffset At(long tick) => DateTimeOffset.Now - Stopwatch.GetElapsedTime(tick);
        void Write(object row)
        {
            if (writer.BaseStream.Position >= 16 * 1024 * 1024) throw new IOException("专项记录达到 16 MiB 上限");
            writer.WriteLine(JsonSerializer.Serialize(row));
        }

        internal void Capture(int seconds, string stop)
        {
            using var me = Process.GetCurrentProcess();
            using var trace = new UssmTrace();
            var start = Stopwatch.GetTimestamp();
            var checkAt = start;
            var cpu = me.TotalProcessorTime;
            RefreshContext();
            var baseline = pool.Read() ?? throw new InvalidDataException("无法读取 Ussm 分页池");
            trace.Start();
            Write(new { kind = "start", time = DateTimeOffset.Now, pid = me.Id, seconds, baseline, hidden = Windows(),
                threshold = UssmLedger.Threshold, windowSeconds = 10, tailSeconds = 5 });
            var next = start + 30 * Stopwatch.Frequency;
            while (true)
            {
                Thread.Sleep(1000);
                var now = Stopwatch.GetTimestamp();
                var stopNow = Stopwatch.GetElapsedTime(start, now).TotalSeconds >= seconds || File.Exists(stop);
                var bufferKiB = trace.Inspect(stopNow);
                var batch = trace.Drain();
                // 处理交付的事件前再检查丢失，退出时用 StopTrace 的最终统计。
                if (batch.Count > 0 && !stopNow) trace.Inspect();
                Consume(batch);
                if (ledger.Finish(stopNow ? long.MaxValue : now - 10 * Stopwatch.Frequency) is { } burst)
                    ReportBurst(burst);
                if (!stopNow && now < next) continue;
                next = now + 30 * Stopwatch.Frequency;
                me.Refresh();
                var used = me.TotalProcessorTime;
                var corePct = (used - cpu).TotalSeconds * 100 / Stopwatch.GetElapsedTime(checkAt).TotalSeconds;
                cpu = used;
                checkAt = now;
                var sample = pool.Read();
                var retained = ledger.Retained(now);
                if (ledger.Active == null)
                {
                    if (Stopwatch.GetElapsedTime(lastHidden).TotalMinutes >= 5)
                    {
                        RefreshContext();
                        Write(new { kind = "windows", time = DateTimeOffset.Now, hidden = Windows() });
                    }
                    else RefreshImages();
                }
                Write(new { kind = stopNow ? "end" : "sample", time = DateTimeOffset.Now, sample, bufferKiB,
                    allocated = ledger.Allocated, freed = ledger.Freed, paired = ledger.Paired,
                    unknown = ledger.Freed - ledger.Paired, tracked = ledger.Outstanding,
                    retained60s = retained.Values.Sum(), sources60s = Top(retained), processes60s = ByProcess(retained), bursts,
                    peakUntilTrigger = ledger.MaxInWindow, hidden = hidden?.Values.Sum(), hiddenAt = At(lastHidden),
                    maxDeliveryMs = deliveryMs, poolAllocated = sample?.Allocated - (long)baseline.Allocated,
                    poolFreed = sample?.Freed - (long)baseline.Freed,
                    corePct, privateBytes = me.PrivateMemorySize64, handles = me.HandleCount });
                if (stopNow) break;
                if (corePct > 5 || me.PrivateMemorySize64 > 192L * 1024 * 1024)
                    throw new InvalidOperationException("超过专项采集资源预算");
            }
        }

        void Consume(List<UssmEvent> batch)
        {
            if (batch.Count == 0) return;
            actors.Clear();
            // 同一 QPC 刻度保留 ETW 原始先后次序，避免地址复用时颠倒释放与再分配。
            var ordered = batch.OrderBy(e => e.Tick);
            var delivered = Stopwatch.GetTimestamp();
            foreach (var item in ordered)
            {
                deliveryMs = Math.Max(deliveryMs, Stopwatch.GetElapsedTime(item.Tick, delivered).TotalMilliseconds);
                if (ledger.Finish(item.Tick) is { } burst) ReportBurst(burst);
                var key = (item.Pid, item.Tid);
                if (!actors.TryGetValue(key, out var actor))
                    actors[key] = actor = UssmIdentity.Read(item.Pid, item.Tid, At(item.Tick).ToFileTime());
                ledger.Observe(item, actor);
            }
        }

        void RefreshContext()
        {
            lastHidden = Stopwatch.GetTimestamp();
            hidden = UssmIdentity.Hidden();
            RefreshImages();
        }

        void RefreshImages()
        {
            lastNames = Stopwatch.GetTimestamp();
            images = ProcessNames();
        }

        object? Windows() => hidden == null ? null : new { time = At(lastHidden), count = hidden.Values.Sum(),
            threads = hidden.Count, owners = Top(hidden, 128) };

        static object[] ByProcess(Dictionary<UssmActor, int> counts) =>
            counts.GroupBy(x => new { x.Key.Pid, x.Key.ProcessCreated, x.Key.Image })
                .Select(g => new { process = g.Key, count = g.Sum(x => x.Value) })
                .OrderByDescending(x => x.count).Take(16).ToArray();

        object[] Top(Dictionary<UssmActor, int> counts, int limit = 24) =>
            counts.OrderByDescending(x => x.Value).Take(limit).Select(x => (object)new { actor = x.Key, count = x.Value,
                hiddenWindows = x.Key.ThreadCreated.HasValue ? hidden?.GetValueOrDefault(x.Key) : null,
                // 退出后的同号进程名只列作线索，不写回已核实的事件身份。
                snapshotHint = x.Key.ProcessCreated == null ? images.GetValueOrDefault(x.Key.Pid) : null }).ToArray();

        void ReportBurst(UssmLedger.Burst burst)
        {
            bursts++;
            var before = Windows();
            var previous = hidden;
            var releasers = Top(burst.Releasers, 64);
            var allocators = Top(burst.Allocators, 64);
            var namesAt = At(lastNames);
            RefreshContext();
            var departed = previous == null || hidden == null ? null :
                previous.Keys.Where(k => k.ThreadCreated.HasValue && !hidden.ContainsKey(k)).Take(128).ToArray();
            Write(new { kind = "burst", time = At(burst.First), trigger = At(burst.Trigger), last = At(burst.Last),
                released = burst.Count, unknown = burst.Unknown, paired = burst.Count - burst.Unknown,
                olderThanMinute = burst.OlderThanMinute, releasers, allocators, namesAt,
                releasingProcesses = ByProcess(burst.Releasers), allocatingProcesses = ByProcess(burst.Allocators),
                before, after = Windows(),
                noLongerHiddenHung = departed, sample = pool.Read() });
        }

        // 26100.4770 起可读 SystemBasicProcessInformation。低频保留上一帧文件名，失败时省略。
        readonly byte[] names = GC.AllocateUninitializedArray<byte>(256 * 1024, pinned: true);
        Dictionary<int, string> ProcessNames()
        {
            var result = new Dictionary<int, string>();
            if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 26100)) return result;
            var address = Marshal.UnsafeAddrOfPinnedArrayElement(names, 0);
            if (NativeCounters.NtQuerySystemInformation(252, address, names.Length, out var length) < 0 ||
                length < 0 || length > names.Length) return result;
            var data = names.AsSpan(0, length);
            while (data.Length >= 48)
            {
                var size = BitConverter.ToInt32(data);
                var pid = BitConverter.ToInt64(data[8..]);
                var bytes = BitConverter.ToUInt16(data[32..]);
                var offset = BitConverter.ToInt64(data[40..]) - address;
                if (pid is > 0 and <= int.MaxValue && bytes > 0 && offset >= 0 && offset <= length - bytes)
                    result[(int)pid] = System.Text.Encoding.Unicode.GetString(names, (int)offset, bytes);
                if (size < 48 || size > data.Length) break;
                data = data[size..];
            }
            return result;
        }
    }
}
