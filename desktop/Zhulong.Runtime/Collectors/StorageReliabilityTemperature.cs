using System.Runtime.InteropServices;
using Microsoft.CSharp.RuntimeBinder;
using Zhulong.Core;

namespace Zhulong.Runtime.Collectors;

internal static class StorageReliabilityTemperature
{
    internal static Dictionary<int, short> Read(IReadOnlyList<int> missingDisks)
    {
        var readings = new Dictionary<int, short>();
        try
        {
            dynamic storage = Marshal.BindToMoniker(@"winmgmts:\\.\root\Microsoft\Windows\Storage");
            try
            {
                foreach (var number in missingDisks)
                {
                    try
                    {
                        // 以操作系统盘号定位磁盘，再沿关联查计数器；存储池设备 ID 可能不同。
                        foreach (dynamic disk in storage.ExecQuery($"SELECT * FROM MSFT_Disk WHERE Number={number}"))
                            foreach (dynamic counter in disk.Associators_("MSFT_DiskToStorageReliabilityCounter",
                                "MSFT_StorageReliabilityCounter"))
                            {
                                object? value = counter.Properties_.Item("Temperature").Value;
                                var celsius = value is byte or short or ushort or int ? Convert.ToInt32(value) : 0;
                                if (celsius is > 0 and < 255) readings[number] = (short)celsius;
                            }
                    }
                    catch (Exception error) when (error is COMException or UnauthorizedAccessException or RuntimeBinderException) { }
                }
            }
            finally { Marshal.ReleaseComObject((object)storage); }
        }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException) { }
        return readings;
    }

    internal static Dictionary<string, MetricValue> Supplement(Dictionary<string, MetricValue> native,
        Dictionary<int, short> readings, DateTimeOffset sampledAt)
    {
        var update = new Dictionary<string, MetricValue>();
        var hottest = native["disk_temp_c"].Value;
        foreach (var (number, temperature) in readings)
        {
            var name = $"disk_{number}_temp_c";
            if (!native.TryGetValue(name, out var disk) || disk.Value.HasValue) continue;
            var sample = disk with { Value = temperature, State = "ok", SampledAt = sampledAt };
            update[name] = sample;
            if (hottest.HasValue && temperature <= hottest) continue;
            hottest = temperature;
            update["disk_temp_c"] = sample with { Name = "disk_temp_c" };
        }
        return update;
    }
}
