using System.Runtime.InteropServices;
using System.Text.Json;
using Zhulong.Core;
using Zhulong.Runtime.Collectors;

// 对照分为原生计数器和真实快采两组。只调用 Collect，不启动慢采、宿主、规则或动作。
using var monitor = args is ["--fast"] ? new SystemMonitor() : null;
NativeCounters.CoreTimes[] previous = [];
var drives = monitor == null ? Enumerable.Range(0, 32).Where(n => NativeCounters.Disk(n) != null).ToArray() : [];
Console.WriteLine("ready");
while (Console.ReadLine() == "sample")
{
    var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    if (monitor != null)
    {
        var snapshot = monitor.Collect();
        var selected = snapshot.ProcessMetrics!;
        double? Metric(string name) => snapshot.Metrics![name].Value;
        Console.WriteLine(JsonSerializer.Serialize(new
        {
            timestamp, cpu = snapshot.CpuPercent, peak = Metric("cpu_max_core"),
            commit = snapshot.CommitUsedGb * NativeCounters.Gb, limit = snapshot.CommitLimitGb * NativeCounters.Gb,
            physical = snapshot.MemoryUsedGb * NativeCounters.Gb, total = snapshot.MemoryTotalGb * NativeCounters.Gb,
            page_used = Metric("pagefile_used_gb") * NativeCounters.Gb,
            page_total = Metric("pagefile_total_gb") * NativeCounters.Gb,
            down = Metric("net_down_mb_s"), up = Metric("net_up_mb_s"),
            working_top = Top(snapshot.Processes, p => p.MemoryGb * 1024),
            private_top = Top(selected, p => p.CommitGb * 1024),
            cpu_top = Top(selected, p => p.CpuPercent),
            io_top = Top(selected, p => p.ReadMbS + p.WriteMbS)
        }));
        continue;
    }
    var current = NativeCounters.CpuTimes();
    var (cpu, peak, _) = NativeCounters.CpuLoad(previous, current);
    previous = current;
    var memory = NativeCounters.PhysicalMemory();
    ulong? commit = null, limit = null;
    if (NativeCounters.GetPerformanceInfo(out var info, (uint)Marshal.SizeOf<NativeCounters.PerformanceInfo>()))
    {
        commit = info.CommitTotal.ToUInt64() * info.PageSize.ToUInt64();
        limit = info.CommitLimit.ToUInt64() * info.PageSize.ToUInt64();
    }
    var disks = drives.ToDictionary(n => n, n => NativeCounters.Disk(n) is { } d
        ? new[] { d.BytesRead, d.BytesWritten } : null);
    Console.WriteLine(JsonSerializer.Serialize(new
    {
        timestamp, cpu, peak, commit, limit, disks,
        physical = (ulong?)(memory.UsedGb * NativeCounters.Gb),
        total = (ulong?)(memory.TotalGb * NativeCounters.Gb)
    }));
}

// 不输出进程名或路径。身份由 PID 和进程创建时间共同确定。
static object[][] Top(IEnumerable<ProcessRow> rows, Func<ProcessRow, double?> value) =>
    rows.Where(p => p.CreatedTicks != null && value(p) > 0).OrderByDescending(value).Take(5)
        .Select(p => new object[] { p.Pid, new DateTime(p.CreatedTicks!.Value, DateTimeKind.Utc).ToFileTimeUtc(), value(p)!.Value }).ToArray();
