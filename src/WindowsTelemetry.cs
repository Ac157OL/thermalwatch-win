using System.Diagnostics.Eventing.Reader;
using System.Runtime.InteropServices;
using System.Management;

static class WindowsTelemetry
{
    [StructLayout(LayoutKind.Sequential)]
    struct Memory
    {
        public uint Length, Load;
        public ulong Total, Available, TotalPage, AvailablePage, TotalVirtual, AvailableVirtual, AvailableExtended;
    }
    [DllImport("kernel32.dll")] static extern bool GlobalMemoryStatusEx(ref Memory memory);
    [DllImport("kernel32.dll")] static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    static (long Idle, long Total)? previous;
    static DateTimeOffset batteryRefreshed;
    static Reading[] batteryCycles = [];
    static DateTimeOffset batteryTemperatureRetry;
    static DateTimeOffset disksRefreshed;
    static long diskRefreshUnixMs;
    static int diskInventoryDirty;
    static Reading[] disks = [];
    sealed record PhysicalDisk(uint Number, string Id, string Name, string? Serial, bool Nvme, string? AccessPath);
    static PhysicalDisk[] physicalDisks = [];
    public static void RefreshDiskInventory() => Interlocked.Exchange(ref diskInventoryDirty, 1);
    public static long DiskInventoryCheckedAt => Interlocked.Read(ref diskRefreshUnixMs);
    public static void RefreshBatteryInventory()
    {
        batteryRefreshed = DateTimeOffset.MinValue;
        batteryTemperatureRetry = DateTimeOffset.MinValue;
    }
    public static void Add(Dictionary<string, Reading> readings, List<string> issues, HashSet<uint> disksWithTemperature)
    {
        void Put(string id, string device, string group, string name, string type, string unit, double value)
            => readings[id] = new(id, device, group, name, type, unit, value, "Windows API");
        var memory = new Memory { Length = (uint)Marshal.SizeOf<Memory>() };
        if (GlobalMemoryStatusEx(ref memory))
        {
            Put("windows/memory/total", "物理内存", "memory", "容量", "data", "GiB", memory.Total / 1073741824d);
            Put("windows/memory/free", "物理内存", "memory", "可用容量", "data", "GiB", memory.Available / 1073741824d);
            if (!readings.Values.Any(s => s.Category == "memory" && s.Type == "load" && s.Value.HasValue))
                Put("windows/memory/load", "物理内存", "memory", "使用率", "load", "%", memory.Load);
        }
        if (GetSystemTimes(out var idle, out var kernel, out var user))
        {
            var total = kernel + user;
            if (previous is { } old && total > old.Total &&
                !readings.Values.Any(s => s.Category == "cpu" && s.Type == "load" && s.Value.HasValue))
                Put("windows/cpu/load", "系统处理器", "cpu", "总使用率", "load", "%", 100d * (1 - (idle - old.Idle) / (double)(total - old.Total)));
            previous = (idle, total);
        }
        if (DateTimeOffset.UtcNow - batteryRefreshed > TimeSpan.FromMinutes(1))
        {
            batteryRefreshed = DateTimeOffset.UtcNow;
            batteryCycles = ReadBattery("BatteryCycleCount", "CycleCount", issues);
        }
        foreach (var reading in batteryCycles.Concat(ReadBattery("BatteryStatus", "Charging,Discharging", issues)))
            readings[reading.Id] = reading;
        if (DateTimeOffset.UtcNow >= batteryTemperatureRetry &&
            !readings.Values.Any(s => s.Category == "battery" && s.Type == "temperature" && s.Value.HasValue))
        {
            var temperatures = ReadBattery("BatteryTemperature", "Temperature", issues);
            if (!temperatures.Any(s => s.Value.HasValue))
                batteryTemperatureRetry = DateTimeOffset.UtcNow.AddMinutes(1);
            foreach (var temperature in temperatures) readings[temperature.Id] = temperature;
        }
        if (Interlocked.Exchange(ref diskInventoryDirty, 0) != 0 || DateTimeOffset.UtcNow - disksRefreshed > TimeSpan.FromSeconds(30))
        {
            disksRefreshed = DateTimeOffset.UtcNow;
            disks = ReadDiskCoverage(issues);
            Interlocked.Exchange(ref diskRefreshUnixMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        if (!readings.Values.Any(s => s.Category == "storage"))
            foreach (var disk in disks) readings[disk.Id] = disk;
        foreach (var disk in physicalDisks)
            if (!disksWithTemperature.Contains(disk.Number))
                foreach (var sensor in WindowsDiskTemperature.Read(disk.AccessPath, disk.Id, disk.Name, disk.Nvme))
                    readings[sensor.Id] = sensor;
    }

    static Reading[] ReadDiskCoverage(List<string> issues)
    {
        var (rows, error) = QueryWmi(@"root\Microsoft\Windows\Storage", "MSFT_PhysicalDisk",
            "UniqueId,DeviceId,FriendlyName,SerialNumber,HealthStatus,BusType");
        if (error is not null) issues.Add("物理磁盘枚举：" + error);
        var (drives, drivesError) = QueryWmi(@"root\cimv2", "Win32_DiskDrive", "Index,Model,PNPDeviceID,SerialNumber");
        if (drivesError is not null) issues.Add("Windows 磁盘索引：" + drivesError);
        var diskIndex = new List<PhysicalDisk>();
        foreach (var drive in drives)
        {
            if (drive["Index"] is not uint number || drive["PNPDeviceID"] is not string instance) continue;
            var name = (drive["Model"] as string)?.Trim() ?? $"物理磁盘 {number}";
            var serial = (drive["SerialNumber"] as string)?.Trim();
            var identity = string.IsNullOrWhiteSpace(serial) ? instance : name + "|" + serial;
            var id = DiskId(identity);
            var nvme = instance.Contains("&VEN_NVME&", StringComparison.OrdinalIgnoreCase) ||
                rows.Any(row => row["BusType"] is ushort bus && bus == 17 &&
                    string.Equals((row["FriendlyName"] as string)?.Trim(), name, StringComparison.OrdinalIgnoreCase));
            diskIndex.Add(new(number, id, name, serial, nvme, WindowsDiskTemperature.FindDeviceInterface(instance)));
        }
        physicalDisks = diskIndex.ToArray();
        var sensors = new List<Reading>();
        foreach (var row in rows)
        {
            var identity = row["UniqueId"] as string ?? row["DeviceId"] as string;
            if (string.IsNullOrWhiteSpace(identity)) continue;
            var device = row["FriendlyName"] as string ?? "物理磁盘";
            var serial = (row["SerialNumber"] as string)?.Trim();
            var matching = !string.IsNullOrWhiteSpace(serial) && uint.TryParse(row["DeviceId"] as string, out var number)
                ? diskIndex.FirstOrDefault(disk => disk.Number == number &&
                    string.Equals(disk.Serial, serial, StringComparison.OrdinalIgnoreCase)) : null;
            var id = matching?.Id ?? DiskId(identity);
            var health = row["HealthStatus"] is ushort status && status < 3 ? (double?)status : null;
            sensors.Add(new(id + "/health", device, "storage", "Windows 磁盘健康状态", "diskHealth", "", health,
                "Windows 存储管理", health.HasValue ? null : "系统未提供明确健康状态", id, DateTimeOffset.UtcNow));
        }
        return sensors.ToArray();
    }

    static string DiskId(string identity)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity));
        return "windows/disk/" + Convert.ToHexString(hash.AsSpan(0, 12)).ToLowerInvariant();
    }

    static Reading[] ReadBattery(string query, string fields, List<string> issues)
    {
        var readings = new List<Reading>();
        var (rows, error) = QueryWmi(@"root\wmi", query, "InstanceName," + fields);
        if (error is not null) issues.Add(query + "：" + error);
        var observedAt = DateTimeOffset.UtcNow;
        foreach (var row in rows)
        {
            if (row["InstanceName"] is not string instance) continue;
            var id = "windows/battery/" + instance;
            void Put(string key, string name, string type, string unit, double? value)
                => readings.Add(new(id + "/" + key, "系统电池", "battery", name, type, unit, value,
                    "Windows 电池 WMI", value.HasValue ? null : "固件未返回有效读数", id, observedAt));
            if (query == "BatteryCycleCount")
                Put("cycles", "循环次数", "count", "次", row["CycleCount"] is uint cycles && cycles != uint.MaxValue ? cycles : null);
            if (query == "BatteryStatus")
            {
                Put("charging", "正在充电", "status", "", row["Charging"] is bool charging ? charging ? 1 : 0 : null);
                Put("discharging", "正在放电", "status", "", row["Discharging"] is bool discharging ? discharging ? 1 : 0 : null);
            }
            if (query == "BatteryTemperature")
                Put("temperature", "电池内部温度", "temperature", "°C",
                    row["Temperature"] is uint temperature && temperature is >= 2232 and <= 4232 ? temperature / 10d - 273.15 : null);
        }
        return readings.ToArray();
    }

    public static object Events()
    {
        var filter = "*[System[TimeCreated[timediff(@SystemTime) <= 604800000] and " +
            "(Provider[@Name='Microsoft-Windows-WHEA-Logger'] or Provider[@Name='nvlddmkm'] or " +
            "Provider[@Name='Display'] or Provider[@Name='disk'] or Provider[@Name='stornvme'] or " +
            "(Provider[@Name='Microsoft-Windows-Kernel-Power'] and EventID=41) or " +
            "(Provider[@Name='Microsoft-Windows-Kernel-Processor-Power'] and EventID=37) or " +
            "(Provider[@Name='Microsoft-Windows-Kernel-PnP'] and EventID=219))]]";
        using var reader = new EventLogReader(new EventLogQuery("System", PathType.LogName, filter) { ReverseDirection = true });
        var events = new List<object>();
        for (var i = 0; i < 500; i++)
        {
            using var entry = reader.ReadEvent();
            if (entry is null) break;
            string? message;
            try { message = entry.FormatDescription(); } catch (EventLogException) { message = null; }
            events.Add(new { source = entry.ProviderName, id = entry.Id, time = entry.TimeCreated, message });
        }
        return events;
    }

    public static object Inventory()
    {
        return new Dictionary<string, object>
        {
            ["memory"] = Wmi(@"root\cimv2", "Win32_PhysicalMemory",
                "DeviceLocator,Manufacturer,PartNumber,Capacity,Speed,ConfiguredClockSpeed"),
            ["disks"] = Wmi(@"root\Microsoft\Windows\Storage", "MSFT_PhysicalDisk",
                "FriendlyName,BusType,HealthStatus,OperationalStatus,Size"),
            ["battery"] = Wmi(@"root\cimv2", "Win32_Battery", "Name,EstimatedChargeRemaining,BatteryStatus"),
            ["power"] = ReadPowerPlan(),
            ["devices"] = Wmi(@"root\cimv2", "Win32_PnPEntity",
                "PNPClass,Name,Status,ConfigManagerErrorCode", " WHERE Present=TRUE")
        };
    }
    static object Wmi(string scope, string type, string fields, string predicate = "")
    {
        var (data, error) = QueryWmi(scope, type, fields, predicate);
        return new { data, error };
    }
    static (List<Dictionary<string, object?>> Data, string? Error) QueryWmi(string scope, string type, string fields, string predicate = "")
    {
        var data = new List<Dictionary<string, object?>>();
        string? error = null;
        try
        {
            using var search = new ManagementObjectSearcher(new ManagementScope(scope),
                new ObjectQuery("SELECT " + fields + " FROM " + type + predicate),
                new System.Management.EnumerationOptions { ReturnImmediately = true, Rewindable = false, Timeout = TimeSpan.FromSeconds(5) });
            using var results = search.Get();
            var properties = fields.Split(',');
            foreach (ManagementObject row in results)
            {
                using (row) data.Add(properties.ToDictionary(property => property, property => (object?)row[property]));
            }
        }
        catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException)
        {
            error = ex.Message;
        }
        return (data, error);
    }
    [DllImport("powrprof.dll")] static extern uint PowerGetActiveScheme(IntPtr key, out IntPtr scheme);
    [DllImport("powrprof.dll")] static extern uint PowerReadFriendlyName(IntPtr key, IntPtr scheme,
        IntPtr subgroup, IntPtr setting, byte[]? buffer, ref uint size);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr memory);
    static object ReadPowerPlan()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out var scheme) != 0) return new { data = Array.Empty<string>(), error = "无法读取活动电源计划" };
        try
        {
            uint size = 0;
            PowerReadFriendlyName(IntPtr.Zero, scheme, IntPtr.Zero, IntPtr.Zero, null, ref size);
            var buffer = new byte[size];
            var guid = Marshal.PtrToStructure<Guid>(scheme).ToString();
            var label = PowerReadFriendlyName(IntPtr.Zero, scheme, IntPtr.Zero, IntPtr.Zero, buffer, ref size) == 0
                ? System.Text.Encoding.Unicode.GetString(buffer).TrimEnd('\0') + " · " + guid : guid;
            return new { data = new[] { label }, error = (string?)null };
        }
        finally { LocalFree(scheme); }
    }
}
