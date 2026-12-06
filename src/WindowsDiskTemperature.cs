using System.Buffers.Binary;
using System.ComponentModel;
using System.Numerics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

static class WindowsDiskTemperature
{
    const uint QueryStorageProperty = 0x002D1400;
    const uint DeviceProtocolSpecificProperty = 50;
    const uint DeviceTemperatureProperty = 52;
    const uint InterfaceListPresent = 0;
    const uint BufferSmall = 0x1a;
    static readonly Guid DiskInterfaceClass = new("53f56307-b6bf-11d0-94f2-00a0c91efb8b");
    const int LogSize = 512;
    const string Source = "Windows NVMe SMART";

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle Open(string path, uint access, uint sharing, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input, int inputSize,
        [Out] byte[] output, int outputSize, out int returned, IntPtr overlapped);

    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_List_SizeW", CharSet = CharSet.Unicode)]
    static extern uint InterfaceListSize(out uint size, in Guid interfaceClass, string instance, uint flags);

    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_Device_Interface_ListW", CharSet = CharSet.Unicode)]
    static extern uint InterfaceList(in Guid interfaceClass, string instance,
        [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[] buffer, uint size, uint flags);

    public static string? FindDeviceInterface(string instance)
    {
        if (string.IsNullOrWhiteSpace(instance)) return null;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (InterfaceListSize(out var size, DiskInterfaceClass, instance, InterfaceListPresent) != 0 ||
                size is < 2 or > 32768) return null;
            var buffer = new char[size];
            var status = InterfaceList(DiskInterfaceClass, instance, buffer, size, InterfaceListPresent);
            if (status == 0) return FirstDevicePath(buffer);
            if (status != BufferSmall) return null;
        }
        return null;
    }

    internal static string? FirstDevicePath(char[] paths)
    {
        var end = Array.IndexOf(paths, '\0');
        return end > 0 ? new string(paths, 0, end) : null;
    }

    public static IEnumerable<Reading> Read(string? path, string id, string device, bool nvme)
    {
        if (path is null)
            return [TemperatureUnavailable(id, device, "未找到与此设备实例对应的磁盘接口")];
        using var handle = Open(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = new Win32Exception(Marshal.GetLastWin32Error()).Message;
            return [TemperatureUnavailable(id, device, error)];
        }

        var readings = new List<Reading>();
        if (nvme)
        {
            const int queryHeader = 8, protocolHeader = 40;
            var logQuery = new byte[queryHeader + protocolHeader + LogSize];
            BinaryPrimitives.WriteUInt32LittleEndian(logQuery, DeviceProtocolSpecificProperty);
            BinaryPrimitives.WriteUInt32LittleEndian(logQuery.AsSpan(8), 3); // ProtocolTypeNvme
            BinaryPrimitives.WriteUInt32LittleEndian(logQuery.AsSpan(12), 2); // NVMeDataTypeLogPage
            BinaryPrimitives.WriteUInt32LittleEndian(logQuery.AsSpan(16), 2); // SMART / Health log page
            BinaryPrimitives.WriteUInt32LittleEndian(logQuery.AsSpan(24), protocolHeader);
            BinaryPrimitives.WriteUInt32LittleEndian(logQuery.AsSpan(28), LogSize);
            var result = new byte[logQuery.Length];
            var ok = DeviceIoControl(handle, QueryStorageProperty, logQuery, logQuery.Length, result, result.Length,
                out var bytes, IntPtr.Zero);
            var error = ok ? null : new Win32Exception(Marshal.GetLastWin32Error()).Message;
            var log = DecodeProtocolReply(result.AsSpan(0, ok ? bytes : 0), id, device);
            if (log.Length > 0) readings.AddRange(log);
            else readings.Add(new(id + "/smart/CriticalWarning", device, "storage", "SMART 严重警告位", "smart", "",
                null, Source, error ?? "返回的健康日志不完整", id));
        }
        if (readings.Any(s => s.Type == "temperature" && s.Value.HasValue)) return readings;
        var query = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(query, DeviceTemperatureProperty);
        var output = new byte[4096];
        if (!DeviceIoControl(handle, QueryStorageProperty, query, query.Length, output, output.Length, out var returned, IntPtr.Zero))
            readings.Add(TemperatureUnavailable(id, device, new Win32Exception(Marshal.GetLastWin32Error()).Message));
        else
        {
            var temperatures = DecodeTemperatureReply(output.AsSpan(0, returned), id, device);
            readings.AddRange(temperatures.Length > 0 ? temperatures :
                [TemperatureUnavailable(id, device, "存储驱动未返回有效温度")]);
        }
        return readings;
    }

    public static Reading[] DecodeProtocolReply(ReadOnlySpan<byte> reply, string id, string device)
    {
        const int protocolStart = 8, descriptorSize = 48;
        if (reply.Length < descriptorSize || U32(reply, 0) != descriptorSize || U32(reply, 4) != descriptorSize ||
            U32(reply, 8) != 3 || U32(reply, 12) != 2) return [];
        var offset = U32(reply, 24);
        var length = U32(reply, 28);
        if (offset < 40 || length < LogSize || protocolStart + (long)offset + length > reply.Length) return [];
        var log = reply.Slice(protocolStart + (int)offset, LogSize);
        var sensors = new List<Reading>();
        void Add(string key, string name, string type, string unit, double? value) =>
            sensors.Add(new(id + "/" + key, device, "storage", name, type, unit, value, Source,
                value.HasValue ? null : "设备未报告有效温度", id));
        Add("temperature/0", "综合温度", "temperature", "°C", Celsius(log, 1));
        for (var i = 1; i <= 8; i++)
            if (Celsius(log, 198 + 2 * i) is double value)
                Add($"temperature/{i}", $"内部温度 {i}", "temperature", "°C", value);
        Add("smart/CriticalWarning", "SMART 严重警告位", "smart", "", log[0]);
        Add("smart/spare", "可用备用容量", "factor", "%", log[3]);
        Add("smart/used", "寿命已使用比例", "factor", "%", log[5]);
        Add("smart/hours", "通电时间", "factor", "h", Counter(log, 128));
        Add("smart/unsafe", "异常关机次数", "count", "次", Counter(log, 144));
        Add("smart/media", "介质与数据完整性错误", "count", "次", Counter(log, 160));
        Add("smart/errors", "错误日志条目", "count", "条", Counter(log, 176));
        Add("smart/warningMinutes", "历史高温累计", "factor", "min", U32(log, 192));
        Add("smart/criticalMinutes", "历史严重高温累计", "factor", "min", U32(log, 196));
        return sensors.ToArray();
    }

    static Reading[] DecodeTemperatureReply(ReadOnlySpan<byte> reply, string id, string device)
    {
        const int header = 24, infoSize = 16;
        if (reply.Length < header) return [];
        var size = U32(reply, 4);
        var count = BinaryPrimitives.ReadUInt16LittleEndian(reply[12..]);
        if (size > reply.Length || header + count * infoSize > size) return [];
        var readings = new List<Reading>();
        for (var i = 0; i < count; i++)
        {
            var entry = reply[(header + i * infoSize)..];
            var index = BinaryPrimitives.ReadUInt16LittleEndian(entry);
            var temperature = BinaryPrimitives.ReadInt16LittleEndian(entry[2..]);
            if (temperature is < -50 or > 180) continue;
            readings.Add(new(id + "/driverTemperature/" + index, device, "storage",
                index == 0 ? "设备温度" : $"设备温度 {index}", "temperature", "°C", temperature, "Windows 存储驱动",
                HardwareId: id));
        }
        return readings.ToArray();
    }

    static uint U32(ReadOnlySpan<byte> data, int at) => BinaryPrimitives.ReadUInt32LittleEndian(data[at..]);
    static double Counter(ReadOnlySpan<byte> data, int at) => (double)new BigInteger(data.Slice(at, 16), isUnsigned: true);
    static double? Celsius(ReadOnlySpan<byte> data, int at)
    {
        var kelvin = BinaryPrimitives.ReadUInt16LittleEndian(data[at..]);
        return kelvin is >= 224 and <= 453 ? Math.Round(kelvin - 273.15, 2) : null;
    }
    static Reading TemperatureUnavailable(string id, string device, string reason) =>
        new("coverage/" + id, device, "storage", "设备温度", "temperature", "°C", null, "Windows 存储驱动", reason, id);
}
