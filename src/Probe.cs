using System.Security.Principal;
using LibreHardwareMonitor.Hardware;
using LibreHardwareMonitor.Hardware.Storage;
using DiskInfoToolkit.Interop.Enums;
using Microsoft.Win32;

record Reading(string Id, string Device, string Category, string Name, string Type, string Unit,
    double? Value, string Source, string? Reason = null, string? HardwareId = null, DateTimeOffset? ObservedAt = null)
{
    public string Status => Value.HasValue ? "available" : "unavailable";
}
record Capture(DateTimeOffset Time, Reading[] Sensors, string[] Issues);
sealed class Probe : IDisposable
{
    Computer? computer;
    readonly NvidiaThermalStatus nvidiaThermal = new();
    readonly LenovoSensors lenovoSensors = new();
    readonly Dictionary<string, Reading> known = new();
    public static bool Elevated => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    public static object Machine()
    {
        using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        using var cpu = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
        return new { model = bios?.GetValue("SystemProductName"), manufacturer = bios?.GetValue("SystemManufacturer"),
            board = bios?.GetValue("BaseBoardProduct"), bios = bios?.GetValue("BIOSVersion"),
            cpu = cpu?.GetValue("ProcessorNameString"), threads = Environment.ProcessorCount, elevated = Elevated };
    }
    public Capture Read()
    {
        var readings = new Dictionary<string, Reading>();
        var issues = new List<string>();
        var disksWithTemperature = new HashSet<uint>();
        try
        {
            if (computer is null)
            {
                var next = new Computer { IsCpuEnabled = true, IsGpuEnabled = true, IsStorageEnabled = true,
                    IsBatteryEnabled = true, IsMotherboardEnabled = true, IsMemoryEnabled = true };
                try { next.Open(); computer = next; }
                catch { next.Close(); throw; }
            }
            foreach (var device in computer.Hardware)
            {
                Visit(device, device, readings, issues);
                if (device is StorageDevice disk && device.Sensors.Any(s => s.SensorType == SensorType.Temperature &&
                    !IsReferenceTemperature(s.Name) && s.Value is float value && float.IsFinite(value) && value != 0))
                    disksWithTemperature.Add((uint)disk.Storage.DriveNumber);
            }
        }
        catch (Exception ex) { issues.Add("LibreHardwareMonitor：" + ex.Message); }
        var power = System.Windows.Forms.SystemInformation.PowerStatus;
        if (!readings.Values.Any(s => s.Category == "battery" && s.Type == "level" && s.Value.HasValue))
            readings["windows/battery/percent"] = new("windows/battery/percent", "系统电池", "battery", "剩余电量", "level", "%",
                power.BatteryChargeStatus == BatteryChargeStatus.Unknown || power.BatteryChargeStatus.HasFlag(BatteryChargeStatus.NoSystemBattery)
                    ? null : power.BatteryLifePercent * 100, "Windows", "系统未提供电量");
        readings["windows/ac"] = new("windows/ac", "Windows", "system", "接通交流电", "status", "",
            power.PowerLineStatus == PowerLineStatus.Unknown ? null : power.PowerLineStatus == PowerLineStatus.Online ? 1 : 0, "Windows");
        readings["windows/uptime"] = new("windows/uptime", "Windows", "system", "系统运行时间", "time", "h",
            Environment.TickCount64 / 3600000d, "Windows");
        WindowsTelemetry.Add(readings, issues, disksWithTemperature);
        nvidiaThermal.Add(readings);
        lenovoSensors.Add(readings);
        foreach (var reading in readings.Values.Where(x => !x.Id.StartsWith("coverage/"))) known[reading.Id] = reading;
        foreach (var reading in known.Values)
            readings.TryAdd(reading.Id, reading with { Value = null, ObservedAt = null, Reason = "设备休眠、断开或本轮读取失败" });
        foreach (var category in new[] { "cpu", "gpu", "storage", "battery", "board", "memory", "fan" })
        {
            var type = category == "fan" ? "fan" : "temperature";
            if (readings.Values.Any(s => s.Category == category && s.Type == type)) continue;
            readings[$"coverage/{category}"] = new($"coverage/{category}", category, category,
                category == "fan" ? "风扇转速" : "温度", type, category == "fan" ? "RPM" : "°C", null,
                "LibreHardwareMonitor", Elevated ? "设备、固件或驱动未公开此指标" : "未发现读数，可用管理员身份重试");
        }
        return new(DateTimeOffset.UtcNow, readings.Values.ToArray(), issues.ToArray());
    }
    public void Redetect()
    {
        WindowsTelemetry.RefreshDiskInventory();
        WindowsTelemetry.RefreshBatteryInventory();
        lenovoSensors.Redetect();
        if (computer is null) return;
        DiskInfoToolkit.StorageManager.ReloadStorages();
        computer.IsGpuEnabled = false;
        computer.IsGpuEnabled = true;
    }
    static void Visit(IHardware hardware, IHardware root, Dictionary<string, Reading> target, List<string> issues)
    {
        try { hardware.Update(); }
        catch (Exception ex) { issues.Add(hardware.Name + "：" + ex.Message); return; }
        var hardwareId = hardware.Identifier.ToString();
        if (hardware is StorageDevice disk)
        {
            var identity = string.IsNullOrWhiteSpace(disk.Storage.SerialNumber) ? disk.Storage.DeviceID : disk.Storage.SerialNumber;
            if (!string.IsNullOrWhiteSpace(identity))
            {
                var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(disk.Name + "|" + identity.Trim()));
                hardwareId = "/disk/" + Convert.ToHexString(hash.AsSpan(0, 12)).ToLowerInvariant();
            }
            AddSmart(disk, hardwareId, target);
        }
        foreach (var sensor in hardware.Sensors)
        {
            var type = sensor.SensorType.ToString().ToLowerInvariant();
            var category = sensor.SensorType == SensorType.Fan ? "fan" : root.HardwareType.ToString() switch
            {
                "Cpu" => "cpu", "Storage" => "storage", "Battery" => "battery", "Memory" => "memory",
                "GpuNvidia" or "GpuAmd" or "GpuIntel" => "gpu", "Motherboard" or "SuperIO" or "EmbeddedController" => "board",
                _ => "other"
            };
            if (type == "temperature" && IsReferenceTemperature(sensor.Name))
                type = "temperatureReference";
            var unit = type switch
            {
                "temperature" or "temperatureReference" => "°C", "fan" => "RPM", "power" => "W", "voltage" => "V", "current" => "A",
                "load" or "level" or "control" => "%", "clock" => "MHz", "data" => "GiB", "smalldata" => "MiB",
                "energy" => "mWh", "throughput" => "B/s", "time" => "s", "frequency" => "Hz", "flow" => "L/h", _ => ""
            };
            var id = sensor.Identifier.ToString();
            if (hardware is StorageDevice) id = hardwareId + "/" + sensor.SensorType.ToString().ToLowerInvariant() + "/" + sensor.Index;
            var value = sensor.Value is float number && float.IsFinite(number) ? (double?)number : null;
            if (hardware is StorageDevice && type is "temperature" or "temperatureReference" && value == 0) value = null;
            target[id] = new(id, root.Name, category, sensor.Name, type, unit, value, "LibreHardwareMonitor",
                value.HasValue ? null : "本轮传感器未返回有效读数",
                hardware is StorageDevice ? hardwareId : root.Identifier.ToString());
        }
        foreach (var child in hardware.SubHardware) Visit(child, root, target, issues);
    }
    static bool IsReferenceTemperature(string name) =>
        name.Contains("Distance to", StringComparison.OrdinalIgnoreCase) ||
        name is "Warning Temperature" or "Critical Temperature" or "Temperature Limit";
    static void AddSmart(StorageDevice disk, string id, Dictionary<string, Reading> target)
    {
        if (!disk.Storage.IsNVMe) return;
        void Add(SmartAttributeType attribute, string name, string unit)
        {
            var key = id + "/smart/" + attribute;
            var entry = disk.Attributes.FirstOrDefault(x => x.Attribute.Info.Type == attribute);
            target[key] = new(key, disk.Name, "storage", name, "smart", unit, entry?.Value, "LibreHardwareMonitor / NVMe SMART",
                entry is null ? "未读取该 SMART 属性" : null, id);
        }
        Add(SmartAttributeType.CriticalWarning, "SMART 严重警告位掩码", "");
        Add(SmartAttributeType.UnsafeShutdownCount, "异常关机次数", "次");
        Add(SmartAttributeType.MediaAndDataIntegrityErrors, "介质与数据完整性错误", "次");
        Add(SmartAttributeType.NumberOfErrorInformationLogEntries, "错误日志条数", "条");
        Add(SmartAttributeType.WarningCompositeTemperatureTime, "历史高温累计", "min");
        Add(SmartAttributeType.CriticalCompositeTemperatureTime, "历史严重高温累计", "min");
    }
    public void Dispose()
    {
        var previous = computer;
        computer = null;
        try { nvidiaThermal.Dispose(); }
        finally { previous?.Close(); }
    }
}

