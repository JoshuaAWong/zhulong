using System.Text;
using System.Text.Json;

namespace Zhulong.Runtime.Providers.AI;

internal static class KimiMonthlyQuotaCache
{
    static string PathFor(string directory, string id) => Path.Combine(directory, "cache", "kimi-monthly-quotas", id + ".json");

    internal static ProviderQuotaWindow? Read(string directory, string id, Guid revision)
    {
        try
        {
            var path = PathFor(directory, id);
            if (!File.Exists(path)) return null;
            var saved = JsonSerializer.Deserialize<SavedMonth>(File.ReadAllText(path, Encoding.UTF8));
            if (saved is null || saved.Revision != revision || saved.UsedPercent is not (>= 0 and <= 100) ||
                saved.FetchedAt == default || saved.ResetsAt <= saved.FetchedAt) return null;
            return new("monthTotal", saved.UsedPercent, saved.ResetsAt, Source: saved.Source, FetchedAt: saved.FetchedAt, Retained: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException) { return null; }
    }

    internal static void Write(string directory, string id, Guid revision, ProviderQuotaWindow month)
    {
        if (month.UsedPercent is not { } percent || month.ResetsAt is not { } reset || month.FetchedAt is not { } fetched) return;
        try
        {
            var path = PathFor(directory, id);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temporary = path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(new SavedMonth(revision, percent, reset, fetched, month.Source)), Encoding.UTF8);
            File.Move(temporary, path, true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    internal static void Forget(string directory, string id)
    {
        try { File.Delete(PathFor(directory, id)); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    sealed record SavedMonth(Guid Revision, double UsedPercent, DateTimeOffset ResetsAt, DateTimeOffset FetchedAt, string? Source);
}
