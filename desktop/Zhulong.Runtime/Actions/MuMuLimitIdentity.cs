using System.Globalization;
using System.Text;
using System.Text.Json;
using Zhulong.Core;

namespace Zhulong.Runtime.Actions;

internal static class MuMuLimitIdentity
{
    const int MaximumPrefixLength = 8192;
    const int RelativeLogTimestampLength = 15;
    const string LogOpenedMarker = " Log opened ";
    const string ProcessIdMarker = " Process ID: ";

    internal static bool ValidPath(string executablePath, MuMuInstanceLimit instance) =>
        TryInstanceDirectory(executablePath, instance, out _);

    internal static bool Matches(string executablePath, MuMuInstanceLimit instance, int pid, long createdTicks)
    {
        if (pid <= 0 || createdTicks <= 0 || createdTicks > DateTime.MaxValue.Ticks ||
            !TryInstanceDirectory(executablePath, instance, out var directory)) return false;

        try
        {
            var config = ReadPrefix(Path.Combine(directory, "configs", "extra_config.json"));
            if (config.Length > MaximumPrefixLength) return false;
            var json = config.Span.StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? config[3..] : config;
            using var identity = JsonDocument.Parse(json);
            if (identity.RootElement.ValueKind != JsonValueKind.Object ||
                !identity.RootElement.TryGetProperty("createTime", out var timestamp) ||
                timestamp.ValueKind != JsonValueKind.Number ||
                !timestamp.TryGetInt64(out var created) || created != instance.CreatedTimestamp) return false;

            var header = ReadPrefix(Path.Combine(directory, "logs", "VBox.log"));
            return MatchesLog(Encoding.UTF8.GetString(header.Span).TrimStart('\uFEFF'), pid, createdTicks);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or System.Security.SecurityException)
        { return false; }
    }

    static bool TryInstanceDirectory(string executablePath, MuMuInstanceLimit instance, out string instanceDirectory)
    {
        instanceDirectory = "";
        if (string.IsNullOrWhiteSpace(executablePath) || instance is null || instance.Index < 0 ||
            instance.CreatedTimestamp <= 0 || !ValidVersion(instance.AndroidVersion)) return false;

        try
        {
            if (!Path.IsPathFullyQualified(executablePath)) return false;
            var image = Path.GetFullPath(executablePath);
            if (Path.GetPathRoot(image) is not { Length: 3 } drive || drive[1] != ':' ||
                !NameEquals(Path.GetFileName(image), "MuMuNxDevice.exe")) return false;

            var shell = Directory.GetParent(image);
            var version = shell?.Parent;
            var devices = version?.Parent;
            var installation = devices?.Parent;
            if (shell is null || version is null || devices is null || installation is null ||
                !NameEquals(shell.Name, "shell") || !NameEquals(version.Name, instance.AndroidVersion) ||
                !NameEquals(devices.Name, "nx_device")) return false;

            var instanceName = FormattableString.Invariant($"MuMuPlayer-{instance.AndroidVersion}-{instance.Index}");
            instanceDirectory = Path.Combine(installation.FullName, "vms", instanceName);
            return true;
        }
        catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        { return false; }
    }

    static bool ValidVersion(string version)
    {
        if (string.IsNullOrWhiteSpace(version)) return false;
        var parts = version.Split('.');
        return parts.Length == 2 && parts.All(part => part.Length is > 0 and <= 3 && part.All(char.IsAsciiDigit));
    }

    static bool NameEquals(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    static ReadOnlyMemory<byte> ReadPrefix(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var buffer = new byte[MaximumPrefixLength + 1];
        return buffer.AsMemory(0, stream.ReadAtLeast(buffer.AsSpan(), buffer.Length, false));
    }

    static bool MatchesLog(string header, int pid, long createdTicks)
    {
        using var lines = new StringReader(header);
        DateTimeOffset? opened = null;
        for (var i = 0; i < 32 && lines.ReadLine() is { } line; i++)
        {
            if (line.Length <= RelativeLogTimestampLength) continue;
            var message = line.AsSpan(RelativeLogTimestampLength);
            if (message.StartsWith(LogOpenedMarker, StringComparison.Ordinal))
            {
                if (opened.HasValue || !TryReadLogUtc(message[LogOpenedMarker.Length..].Trim(), out var value)) return false;
                opened = value;
            }
            else if (message.StartsWith(ProcessIdMarker, StringComparison.Ordinal))
            {
                return opened.HasValue &&
                    int.TryParse(message[ProcessIdMarker.Length..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var actual) &&
                    actual == pid && opened.Value.UtcTicks >= createdTicks &&
                    opened.Value.UtcTicks - createdTicks <= 30 * TimeSpan.TicksPerSecond;
            }
        }
        return false;
    }

    static bool TryReadLogUtc(ReadOnlySpan<char> text, out DateTimeOffset value)
    {
        value = default;
        // VBox 日志写入纳秒，而 .NET 日期时间最多支持 7 位小数。
        if (text.Length is < 20 or > 30 || text[^1] != 'Z') return false;
        if (text.Length > 20)
        {
            if (text.Length < 22 || text[19] != '.') return false;
            foreach (var digit in text[20..^1])
                if (!char.IsAsciiDigit(digit)) return false;
        }

        var normalized = text.Length > 28 ? string.Concat(text[..27], "Z") : text.ToString();
        var format = text.Length == 20 ? "yyyy-MM-dd'T'HH:mm:ss'Z'" : "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'";
        return DateTimeOffset.TryParseExact(normalized, format, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out value);
    }
}
