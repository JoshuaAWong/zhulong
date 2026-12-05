using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Zhulong.Runtime.Collectors;

internal static class NativeDiskTemperature
{
    const uint IoctlStorageQueryProperty = 0x002D1400;
    const uint StorageDeviceProperty = 0;
    const uint StorageDeviceTemperatureProperty = 52;
    const uint StorageAdapterTemperatureProperty = 51;
    const int DescriptorHeaderSize = 24;
    const int TemperatureInfoSize = 16;
    const int DeviceDescriptorHeaderSize = 36;

    // 查询结构末尾的占位字节按 Windows SDK 的 4 字节对齐。
    [StructLayout(LayoutKind.Sequential)]
    struct StoragePropertyQuery
    {
        public uint Property;
        public uint QueryType;
        public uint AdditionalParameters;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
        uint mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DeviceIoControl(SafeFileHandle handle, uint code, in StoragePropertyQuery input,
        int inputSize, [Out] byte[] output, int outputSize, out uint returned, IntPtr overlapped);

    internal static (bool Present, short? Celsius, string? Model) Read(int number)
    {
        using var handle = CreateFile(@"\\.\PhysicalDrive" + number, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid) return (false, null, null);
        var output = new byte[4096];
        var temperature = ReadComposite(Query(handle, StorageDeviceTemperatureProperty, output)) ??
            ReadComposite(Query(handle, StorageAdapterTemperatureProperty, output));
        var model = ReadModel(Query(handle, StorageDeviceProperty, output));
        return (true, temperature, model);
    }

    static ReadOnlySpan<byte> Query(SafeFileHandle handle, uint property, byte[] output)
    {
        var input = new StoragePropertyQuery { Property = property };
        if (!DeviceIoControl(handle, IoctlStorageQueryProperty, in input, Marshal.SizeOf<StoragePropertyQuery>(),
            output, output.Length, out var returned, IntPtr.Zero) || returned > output.Length) return default;
        return output.AsSpan(0, (int)returned);
    }

    internal static string? ReadModel(ReadOnlySpan<byte> descriptor)
    {
        if (descriptor.Length < DeviceDescriptorHeaderSize) return null;
        var size = BinaryPrimitives.ReadUInt32LittleEndian(descriptor[4..]);
        if (size < DeviceDescriptorHeaderSize || size > descriptor.Length) return null;
        descriptor = descriptor[..(int)size];

        // 描述符只读取厂商与产品，设备序列号不进入监控数据。
        var product = ReadDescriptorText(descriptor, 16);
        if (product is null) return null;
        var vendor = ReadDescriptorText(descriptor, 12);
        return vendor is null || product.StartsWith(vendor + " ", StringComparison.OrdinalIgnoreCase)
            ? product : $"{vendor} {product}";
    }

    static string? ReadDescriptorText(ReadOnlySpan<byte> descriptor, int field)
    {
        var offset = BinaryPrimitives.ReadUInt32LittleEndian(descriptor[field..]);
        if (offset < DeviceDescriptorHeaderSize || offset >= descriptor.Length) return null;
        var bytes = descriptor[(int)offset..];
        var terminator = bytes.IndexOf((byte)0);
        if (terminator <= 0) return null;
        var text = Encoding.ASCII.GetString(bytes[..terminator]).Trim();
        return text.Length > 0 ? text : null;
    }

    internal static short? ReadComposite(ReadOnlySpan<byte> descriptor)
    {
        if (descriptor.Length < DescriptorHeaderSize) return null;
        var size = BinaryPrimitives.ReadUInt32LittleEndian(descriptor[4..]);
        var count = BinaryPrimitives.ReadUInt16LittleEndian(descriptor[12..]);
        if (size < DescriptorHeaderSize || size > descriptor.Length ||
            count > (size - DescriptorHeaderSize) / TemperatureInfoSize) return null;

        // 设备索引 0 是本指标的口径，其他索引的局部传感器读数独立。
        for (var index = 0; index < count; index++)
        {
            var info = descriptor[(DescriptorHeaderSize + index * TemperatureInfoSize)..];
            if (BinaryPrimitives.ReadUInt16LittleEndian(info) != 0) continue;
            var temperature = BinaryPrimitives.ReadInt16LittleEndian(info[2..]);
            return temperature == short.MinValue ? null : temperature;
        }
        return null;
    }
}
