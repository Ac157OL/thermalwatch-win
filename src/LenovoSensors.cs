using System.Management;
using System.Runtime.InteropServices;
using Microsoft.Win32;

sealed class LenovoSensors
{
    const string Source = "Lenovo GameZone WMI";
    static readonly (string Method, string Id, string Name, string Category, string Type, string Unit)[] Metrics =
    [
        ("GetCPUTemp", "cpu/temperature", "固件 CPU 温度", "cpu", "temperature", "°C"),
        ("GetFan1Speed", "fan/1", "风扇 1 转速", "fan", "fan", "RPM"),
        ("GetFan2Speed", "fan/2", "风扇 2 转速", "fan", "fan", "RPM")
    ];
    readonly bool lenovo = IsLenovo();
    DateTimeOffset retryAt;
    string? lastError;

    public void Redetect() => retryAt = DateTimeOffset.MinValue;

    public void Add(Dictionary<string, Reading> readings)
    {
        if (!lenovo) return;
        var needed = Metrics.Where(m => !readings.Values.Any(s => s.Category == m.Category &&
            s.Type == m.Type && s.Value.HasValue)).ToArray();
        if (needed.Length == 0) return;
        if (DateTimeOffset.UtcNow < retryAt)
        {
            foreach (var metric in needed) Put(metric, null, lastError);
            return;
        }
        try
        {
            using var search = new ManagementObjectSearcher(new ManagementScope(@"root\wmi"),
                new ObjectQuery("SELECT * FROM LENOVO_GAMEZONE_DATA"),
                new System.Management.EnumerationOptions { ReturnImmediately = true, Rewindable = false, Timeout = TimeSpan.FromSeconds(4) });
            using var results = search.Get();
            using var enumerator = results.GetEnumerator();
            if (!enumerator.MoveNext())
            {
                Fail("设备未公开联想固件传感器实例", TimeSpan.FromMinutes(5));
                return;
            }
            using var device = (ManagementObject)enumerator.Current;
            foreach (var metric in needed)
            {
                try
                {
                    using var result = device.InvokeMethod(metric.Method, (ManagementBaseObject?)null, null);
                    var code = result?["ReturnValue"];
                    var value = code is not (null or 0 or 0u) ? null : Decode(metric.Type, result?["Data"]);
                    Put(metric, value, value.HasValue ? null : "固件未返回有效读数");
                }
                catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException)
                {
                    Put(metric, null, Error(ex));
                }
            }
        }
        catch (Exception ex) when (ex is ManagementException or COMException or UnauthorizedAccessException)
        {
            Fail(Error(ex), TimeSpan.FromMinutes(5));
        }

        void Fail(string reason, TimeSpan retry)
        {
            retryAt = DateTimeOffset.UtcNow.Add(retry);
            lastError = reason;
            foreach (var metric in needed) Put(metric, null, reason);
        }
        void Put((string Method, string Id, string Name, string Category, string Type, string Unit) metric, double? value, string? reason)
        {
            var id = "lenovo/gamezone/" + metric.Id;
            readings[id] = new(id, "联想固件", metric.Category, metric.Name, metric.Type, metric.Unit, value, Source, reason,
                "lenovo/gamezone/" + metric.Category);
        }
    }

    static bool IsLenovo()
    {
        using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
        return string.Equals(bios?.GetValue("SystemManufacturer") as string, "LENOVO", StringComparison.OrdinalIgnoreCase);
    }
    static string Error(Exception ex) => ex is UnauthorizedAccessException ||
        ex is ManagementException { ErrorCode: ManagementStatus.AccessDenied } ||
        ex.HResult == unchecked((int)0x80041003)
        ? "固件接口拒绝访问，可用管理员身份重新扫描" : ex.Message;

    public static double? Decode(string type, object? data)
    {
        if (data is not uint value) return null;
        return type == "temperature" ? value is > 0 and <= 130 ? value : null : value <= 15000 ? value : null;
    }
}
