using System.Runtime.InteropServices;
using System.Text;

sealed class NvidiaThermalStatus : IDisposable
{
    const ulong SoftwareThermal = 0x20;
    const ulong HardwareThermal = 0x40;
    bool initialized;
    bool unavailable;

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int nvmlInit_v2();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int nvmlShutdown();
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int nvmlDeviceGetCount_v2(out uint count);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int nvmlDeviceGetName(IntPtr device, StringBuilder name, uint length);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int nvmlDeviceGetSupportedClocksEventReasons(IntPtr device, out ulong reasons);
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    static extern int nvmlDeviceGetCurrentClocksEventReasons(IntPtr device, out ulong reasons);

    public void Add(Dictionary<string, Reading> readings)
    {
        var active = readings.Values.Where(s => s.Type == "temperature" && s.Value.HasValue &&
                s.HardwareId?.StartsWith("/gpu-nvidia/", StringComparison.Ordinal) == true)
            .GroupBy(s => s.HardwareId).Select(g => g.First()).ToArray();
        if (active.Length == 0 || unavailable) return;
        try
        {
            if (!initialized) initialized = nvmlInit_v2() == 0;
            if (!initialized || nvmlDeviceGetCount_v2(out var count) != 0) return;
            var devices = new List<(IntPtr Handle, string Name)>();
            for (uint i = 0; i < count; i++)
            {
                if (nvmlDeviceGetHandleByIndex_v2(i, out var handle) != 0) continue;
                var name = new StringBuilder(96);
                if (nvmlDeviceGetName(handle, name, (uint)name.Capacity) != 0) continue;
                devices.Add((handle, name.ToString().Trim()));
            }
            foreach (var device in devices)
            {
                var matching = active.Where(s => string.Equals(s.Device.Trim(), device.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matching.Length != 1 || devices.Count(d => string.Equals(d.Name, device.Name, StringComparison.OrdinalIgnoreCase)) != 1)
                    continue;
                var key = matching[0].HardwareId + "/thermalThrottle";
                var status = nvmlDeviceGetSupportedClocksEventReasons(device.Handle, out var supported) == 0 &&
                    nvmlDeviceGetCurrentClocksEventReasons(device.Handle, out var current) == 0 ? Classify(supported, current) : null;
                readings[key] = new(key, device.Name, "gpu", "热降频", "thermalThrottle", "", status,
                    "NVIDIA NVML", status.HasValue ? null : "驱动未返回热降频状态或仅支持部分状态", matching[0].HardwareId);
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            unavailable = true;
        }
    }

    public static double? Classify(ulong supported, ulong current)
    {
        var active = supported & current;
        if ((active & HardwareThermal) != 0) return 2;
        if ((active & SoftwareThermal) != 0) return 1;
        return (supported & (SoftwareThermal | HardwareThermal)) == (SoftwareThermal | HardwareThermal) ? 0 : null;
    }

    public void Dispose()
    {
        if (!initialized) return;
        nvmlShutdown();
        initialized = false;
    }
}
