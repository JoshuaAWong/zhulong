using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.PawnIo;
using Zhulong.Core;

namespace Zhulong.Runtime.Collectors;

internal sealed class CpuTemperatureSensor : IDisposable
{
    readonly object gate = new();
    readonly Func<double?> readCoreTemp;
    readonly Func<bool> hasDriver;
    Computer? computer;
    Task<MetricValue>? pending;
    bool disposed;

    internal CpuTemperatureSensor() : this(CoreTempSensor.Read, () => PawnIo.IsInstalled) { }
    internal CpuTemperatureSensor(Func<double?> readCoreTemp, Func<bool> hasDriver) =>
        (this.readCoreTemp, this.hasDriver) = (readCoreTemp, hasDriver);

    static MetricValue Result(double? value = null, string? label = null, string state = "unavailable") =>
        new(CoreTempSensor.MetricName, value, "°C", label, value.HasValue ? "ok" : state, DateTimeOffset.UtcNow);

    internal async Task<MetricValue> ReadAsync(CancellationToken token)
    {
        try
        {
            if (readCoreTemp() is { } shared) return Result(shared, CoreTempSensor.Source);
            if (!hasDriver()) return Result();
            Task<MetricValue> sample;
            lock (gate)
            {
                if (disposed) return Result();
                if (pending is null || pending.IsCompleted) pending = Task.Run(ReadPackage);
                sample = pending;
            }
            // 驱动调用无法取消。超时只放弃等待，下一轮最多复用同一个在途任务。
            return await sample.WaitAsync(TimeSpan.FromSeconds(3), token);
        }
        catch (TimeoutException) { return Result(state: "timeout"); }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        { return Result(); }
    }

    MetricValue ReadPackage()
    {
        if (computer is null)
        {
            var opened = new Computer();
            try
            {
                opened.Open();
                opened.IsCpuEnabled = true;
                computer = opened;
            }
            catch { opened.Close(); throw; }
        }
        IEnumerable<(string Name, float? Value)> Temperatures()
        {
            foreach (var cpu in computer.Hardware)
            {
                foreach (var sensor in cpu.Sensors)
                {
                    // 历史由烛龙统一保存。驱动忙时库会保留 Value，清掉本地最小值可辨认本轮是否真的采到。
                    if (sensor.ValuesTimeWindow != TimeSpan.Zero) sensor.ValuesTimeWindow = TimeSpan.Zero;
                    if (sensor.SensorType == SensorType.Temperature) sensor.ResetMin();
                }
                cpu.Update();
                foreach (var sensor in cpu.Sensors)
                    if (sensor.SensorType == SensorType.Temperature && sensor.Min.HasValue)
                        yield return (sensor.Name, sensor.Value);
            }
        }
        return SelectPackage(Temperatures());
    }

    internal static MetricValue SelectPackage(IEnumerable<(string Name, float? Value)> sensors)
    {
        // 同一型号只暴露其中一种封装测点。多路系统取最热封装，不混用 CCD、热点或温差。
        double? hottest = null;
        string? label = null;
        foreach (var (name, value) in sensors)
        {
            if (name is not ("Core (Tctl/Tdie)" or "Core (Tdie)" or "CPU Package") ||
                value is not (> 0 and <= 150) || value <= hottest) continue;
            hottest = value;
            label = "LibreHardwareMonitor · " + name;
        }
        return Result(hottest, label);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            if (pending is { IsCompleted: false })
                _ = pending.ContinueWith(_ => computer?.Close(), TaskScheduler.Default);
            else computer?.Close();
        }
    }
}
