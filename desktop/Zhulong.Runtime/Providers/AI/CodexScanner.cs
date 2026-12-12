using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Zhulong.Runtime.Providers.AI;

public sealed record ScanResult(long BytesRead, int LinesRead, int EventsAdded, bool HasMore, long AnchorBytesRead = 0)
{
    internal bool CursorChanged { get; init; }
}

public sealed class CodexScanner(UsageStore store)
{
    internal event Action<QuotaSnapshot>? QuotaCommitted;

    // 一个调用最多分配一批日志；游标只越过完整的换行。
    public ScanResult ScanFile(string path, int maxBytes = 4 * 1024 * 1024, CancellationToken cancellationToken = default)
        => ScanFile(path, maxBytes, CodexParser.Parse, default, cancellationToken);

    internal ScanResult ScanFile(string path, int maxBytes, Func<string, ParserState, ParsedLine> parse,
        ReadOnlySpan<byte> requiredEvent, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        path = Path.GetFullPath(path);
        using var transaction = store.Connection.BeginTransaction();
        var saved = store.ReadCursor(path, transaction);
        var info = new FileInfo(path);
        var length = info.Length;
        var writeTicks = info.LastWriteTimeUtc.Ticks;
        var created = info.CreationTimeUtc.Ticks;
        if (saved is not null && !saved.PendingBatch && saved.ObservedLength == length && saved.WriteTicks == writeTicks && saved.CreationTicks == created)
        {
            transaction.Commit();
            return new ScanResult(0, 0, 0, false);
        }
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        length = Math.Min(length, stream.Length);
        long anchorBytes = 0;
        var offset = saved?.Offset ?? 0;
        if (saved is not null && (length < offset || saved.CreationTicks != created ||
            (length == saved.ObservedLength && writeTicks != saved.WriteTicks) ||
            Anchor(stream, offset, ref anchorBytes) != saved.Anchor))
        {
            saved = null;
            offset = 0;
        }
        var state = saved?.State ?? new ParserState();
        var oldAnchor = Anchor(stream, offset, ref anchorBytes);
        var count = (int)Math.Min(maxBytes, length - offset);
        var buffer = new byte[count];
        stream.Position = offset;
        var read = 0;
        while (read < count)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var next = stream.Read(buffer, read, count - read);
            if (next == 0) break;
            read += next;
        }
        var lines = 0;
        Dictionary<string, QuotaSnapshot>? quotas = null;
        var added = 0;
        var start = 0;
        var malformed = saved?.MalformedLines ?? 0;
        for (var i = 0; i < read; i++)
        {
            if ((i & 65535) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (buffer[i] != (byte)'\n') continue;
            var bytes = buffer.AsSpan(start, i - start);
            var fileStart = offset + start == 0;
            start = i + 1;
            lines++;
            if (state.SkippingLongLine) { state.SkippingLongLine = false; continue; }
            if (!requiredEvent.IsEmpty && bytes.IndexOf(requiredEvent) < 0) continue;
            var line = Encoding.UTF8.GetString(bytes).TrimEnd('\r');
            if (fileStart) line = line.TrimStart('\uFEFF');
            try
            {
                var parsed = parse(line, state);
                foreach (var value in parsed.Usage) added += store.Insert(value, transaction);
                if (parsed.Quota is { } quota && store.SaveQuota(quota, state.SessionId ?? path, transaction)
                    && QuotaCommitted is not null)
                {
                    quotas ??= new(StringComparer.Ordinal);
                    if (!quotas.TryGetValue(quota.LimitId, out var last) || last.ObservedAt <= quota.ObservedAt)
                        quotas[quota.LimitId] = quota;
                }
            }
            catch (JsonException) { malformed++; }
        }
        // 修改历史内容时不能把旧状态和新字节提交到同一个游标。
        info.Refresh();
        if (stream.Length < length || info.CreationTimeUtc.Ticks != created ||
            (info.Length <= length && info.LastWriteTimeUtc.Ticks != writeTicks) ||
            Anchor(stream, offset, ref anchorBytes) != oldAnchor)
            throw new IOException("日志在读取期间被替换，请重新扫描。");
        var hasMore = read == maxBytes && offset + read < length;
        if (hasMore && start == 0)
        {
            if (requiredEvent.IsEmpty) throw new InvalidDataException("单条日志超过本批读取上限，游标未推进。");
            // Kimi 的用量事件很短，允许跨批跳过超长记录，再从下一行恢复。
            if (maxBytes >= 4 * 1024 * 1024 || state.SkippingLongLine)
            {
                if (!state.SkippingLongLine) malformed++;
                state.SkippingLongLine = true;
                start = read;
            }
        }
        var cursor = new Cursor(offset + start, length, writeTicks, created,
            Anchor(stream, offset + start, ref anchorBytes), state, malformed, hasMore);
        store.SaveCursor(path, cursor, transaction);
        cancellationToken.ThrowIfCancellationRequested();
        transaction.Commit();
        // 只转交已提交批次中每个额度池的最新记录，不为挂件回查账本。
        if (quotas is not null)
            foreach (var quota in quotas.Values) QuotaCommitted?.Invoke(quota);
        return new ScanResult(read, lines, added, hasMore, anchorBytes) { CursorChanged = true };
    }

    static string Anchor(FileStream stream, long offset, ref long bytes)
    {
        if (offset == 0) return "";
        var size = (int)Math.Min(256, offset);
        var data = new byte[size * 2];
        stream.Position = 0;
        stream.ReadExactly(data.AsSpan(0, size));
        stream.Position = offset - size;
        stream.ReadExactly(data.AsSpan(size, size));
        bytes += data.Length;
        return Convert.ToHexString(SHA256.HashData(data));
    }
}
