if (args.Contains("--desktop"))
{
    await DesktopChecks.Run();
    return;
}

const string id = "test/cpu";
var now = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
var options = new Options(Rules: new() { [id] = new(85, 95, 5, 3, 3, 300) });
var engine = new RulesEngine();
var records = new Dictionary<string, Alert>();
var notifications = new List<Alert>();

Capture Sample(DateTimeOffset at, double? temperature) => new(at,
    [new(id, "测试 CPU", "cpu", "封装温度", "temperature", "°C", temperature, "测试")], []);
Risk? Evaluate(int offset, double? temperature) => engine.Evaluate(Sample(now.AddSeconds(offset), temperature),
    options, alert => records[alert.Key] = alert, notifications.Add);
static void Must(bool condition, string assertion)
{
    if (!condition) throw new InvalidOperationException(assertion);
}

Evaluate(0, 50);
Evaluate(2, 89);
Must(engine.Active.Length == 0, "Single temperature spike must not trigger prematurely.");
Evaluate(4, 65);
Evaluate(10, 86);
Must(Evaluate(15, 87)?.Severity == 3 && engine.Active.Single().Severity == 1, "Sustained warning expected.");
Evaluate(16, 97);
Must(Evaluate(19, 98)?.Severity == 4 && engine.Active.Single().Severity == 2, "Critical upgrade expected.");
Evaluate(20, 93);
Must(engine.Active.Single().Severity == 2, "Critical hysteresis should retain the alarm.");
Evaluate(21, 90);
Must(engine.Active.Single().Severity == 1, "Critical alarm should downgrade through the warning band.");
Evaluate(22, 81);
Must(engine.Active.Length == 0 && records.Values.Any(a => a.EndReason == "已恢复"), "Recovery must be recorded.");
Evaluate(25, 85);
Evaluate(30, 87);
Must(notifications.Count == 2, "Cooldown should deduplicate the renewed warning.");
Evaluate(32, null);
Must(engine.Active.Length == 0 && records.Values.Any(a => a.EndReason == "读数中断"),
    "A missing sample immediately ends the live temperature claim without marking it as recovered.");
Evaluate(61, null);
Must(engine.Active.All(a => a.Kind != "missing"), "Missing alert must honor its duration.");
Evaluate(62, null);
Must(engine.Active.Single().Kind == "missing", "Missing data needs a distinct alert.");
Evaluate(65, 60);
Must(engine.Active.Length == 0, "Reading recovery must clear the missing alarm.");
Evaluate(70, 98);
Evaluate(73, 98);
Evaluate(74, null);
Must(Evaluate(75, 94)?.Severity == 2 && engine.Active.Length == 0,
    "A reconnect below the critical threshold must start a new warning timer without carrying old hysteresis.");

var directory = Directory.CreateTempSubdirectory("ThermalWatch-checks-").FullName;
var store = new Store(directory);
store.Save(options);
Must(new Store(directory).Load().Rules![id].Critical == 95, "Configuration must survive reopening.");
var old = DateTimeOffset.FromUnixTimeSeconds(now.AddDays(-8).ToUnixTimeSeconds() / 60 * 60 + 5);
store.Write(Sample(old, 50));
store.Write(Sample(old.AddSeconds(5), 60));
store.Write(Sample(old.AddSeconds(10), null));
store.Write(Sample(now, 65));
foreach (var alert in records.Values) store.Alert(alert);
store.Maintain(options);
var reopened = new Store(directory);
var points = reopened.History(id, old.AddMinutes(-1).ToUnixTimeMilliseconds(), now.ToUnixTimeMilliseconds(), true).ToArray();
Must(points is [{ Min: 50, Max: 60, Avg: 55, Count: 2 }, { Avg: 65, Count: 1 }],
    "Minute aggregation must preserve min, max, valid count and correctly exclude missing samples.");
Must(reopened.Alerts().Any(a => a.EndReason == "已恢复"), "Alert recovery must survive reopening.");
Must(reopened.LastSuccess()[id] == now.ToUnixTimeMilliseconds(), "Last successful sample must survive reopening.");
Console.WriteLine("Passed: thresholds, durations, hysteresis, cooldown, missing data, SQLite persistence and retention.");

var reply = new byte[560];
void Write32(int offset, uint value) => System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(reply.AsSpan(offset), value);
Write32(0, 48);
Write32(4, 48);
Write32(8, 3);
Write32(12, 2);
Write32(24, 40);
Write32(28, 512);
reply[48] = 2;
reply[49] = 61;
reply[50] = 1; // 317 K
reply[48 + 128 + 8] = 1; // Counter exceeds 64 bits
reply[48 + 200] = 64;
reply[48 + 201] = 1; // 320 K
var health = WindowsDiskTemperature.DecodeProtocolReply(reply, "disk/test", "Test NVMe");
Must(health.Single(s => s.Id.EndsWith("/temperature/0")).Value == 43.85, "Composite temperature must be decoded in Celsius.");
Must(health.Single(s => s.Id.EndsWith("/temperature/1")).Value == 46.85, "Internal NVMe temperature must be decoded.");
Must(health.Count(s => s.Type == "temperature") == 2, "Unreported internal temperatures must be omitted.");
Must(health.Single(s => s.Id.EndsWith("/smart/CriticalWarning")).Value == 2, "SMART warning bits must be retained.");
Must(health.Single(s => s.Id.EndsWith("/smart/hours")).Value == Math.Pow(2, 64), "Use all 128 bits of a SMART counter.");
Must(WindowsDiskTemperature.DecodeProtocolReply(reply.AsSpan(0, 200), "disk/test", "Test NVMe").Length == 0,
    "Truncated SMART replies must not yield healthy-looking values.");
Console.WriteLine("Passed: NVMe log bounds, temperature conversion, warning flags and 128-bit counters.");
Must(WindowsDiskTemperature.FirstDevicePath("disk-A\0disk-B\0\0".ToCharArray()) == "disk-A" &&
    WindowsDiskTemperature.FirstDevicePath(['\0','\0']) is null &&
    WindowsDiskTemperature.FirstDevicePath(['A']) is null,
    "Disk interface resolution must stop at the first terminator and reject empty or truncated buffers.");

Must(NvidiaThermalStatus.Classify(0x60, 0x04) == 0, "A power limit is not thermal throttling.");
Must(NvidiaThermalStatus.Classify(0x20, 0) is null, "Partial driver support cannot prove both thermal flags are clear.");
Must(NvidiaThermalStatus.Classify(0x60, 0x20) == 1 && NvidiaThermalStatus.Classify(0x60, 0x60) == 2,
    "The two thermal flags must be differentiated.");
var gpuEngine = new RulesEngine();
var gpuAlerts = new List<Alert>();
var gpuEvents = new List<Alert>();
Capture GpuSample(int second, double? throttle) => new(now.AddSeconds(second), [
    new("gpu/temp", "GPU", "gpu", "Hot Spot", "temperature", "°C", 74, "test", HardwareId: "gpu"),
    new("gpu/throttle", "GPU", "gpu", "热降频", "thermalThrottle", "", throttle, "test", HardwareId: "gpu"),
    new("gpu/load", "GPU", "gpu", "GPU 负载", "load", "%", 68, "test", HardwareId: "gpu"),
    new("fan/1", "联想固件", "fan", "风扇 1", "fan", "RPM", 2400, "test", HardwareId: "fan")
], []);
var detected = gpuEngine.Evaluate(GpuSample(0, 2), new(), gpuEvents.Add, gpuAlerts.Add);
Must(detected is { Label: "硬件热降频", Severity: 4, Value: 74 } && gpuAlerts.Single().Kind == "throttle",
    "Confirmed hardware thermal throttling should be surfaced without a configured temperature threshold.");
Must(gpuAlerts.Single().Context is string gpuContext &&
    gpuContext.Contains("GPU 负载 68.0 %") && gpuContext.Contains("同时可见：风扇 1 2400.0 RPM"),
    "Alerts need coincident load and fan readings without attributing chassis fans to a specific chip.");
Must(gpuAlerts.Single().RelatedSensors is ["gpu/load", "fan/1"],
    "An alert must retain identifiers needed for historical cross-sensor comparison.");
gpuEngine.Evaluate(GpuSample(3, 2), new(), gpuEvents.Add, gpuAlerts.Add);
Must(gpuAlerts.Count == 1, "Repeated status samples must not send repeat notifications.");
gpuEngine.Evaluate(GpuSample(6, null), new(), gpuEvents.Add, gpuAlerts.Add);
Must(gpuEvents.Last().EndReason == "热降频读数中断", "A lost status reading must not be recorded as recovery.");
Console.WriteLine("Passed: GPU thermal event flags, floating-window priority, notification deduplication and data loss.");
Must(LenovoSensors.Decode("temperature", 49u) == 49 && LenovoSensors.Decode("temperature", 0u) is null,
    "Firmware temperature must exclude the unreported zero value.");
Must(LenovoSensors.Decode("fan", 0u) == 0 && LenovoSensors.Decode("fan", uint.MaxValue) is null,
    "Idle fan speed is a valid zero reading, while firmware sentinels are unavailable.");

using var service = new MonitorService(Directory.CreateTempSubdirectory("ThermalWatch-resume-").FullName, true);
static async Task WaitFor(Func<bool> ready)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
    while (!ready()) await Task.Delay(20, timeout.Token);
}
await WaitFor(() => service.Current().State == "running");
var beforeSleep = service.Current().Capture!.Time;
service.SetSystemSuspended(true);
var suspended = service.Current();
Must(suspended.State == "stale" && suspended.Risk is null && suspended.Active.Length == 0,
    "Sleep must suppress the previously published alarm and temperature ranking immediately.");
service.SetSystemSuspended(false);
await WaitFor(() => service.Current() is { State: "running", Capture.Time: var fresh } && fresh > beforeSleep);
service.Pause(true);
service.SetSystemSuspended(true);
service.SetSystemSuspended(false);
Must(service.Current().State == "paused", "System wake must preserve a manual pause.");
service.Pause(false);
await WaitFor(() => service.Current().State == "running");
var beforeRedetect = service.Current().Capture!.Time;
service.Redetect();
await WaitFor(() => service.Current() is { State: "running", Capture.Time: var fresh } && fresh > beforeRedetect);
Console.WriteLine("Passed: simulated power notifications, stale state, manual pause, resume and redetection.");

var zone = TimeZoneInfo.CreateCustomTimeZone("Test UTC+8", TimeSpan.FromHours(8), "UTC+8", "UTC+8");
var midnight = new DateTimeOffset(2026, 11, 30, 16, 0, 0, TimeSpan.Zero);
var archived = new Store(Directory.CreateTempSubdirectory("ThermalWatch-daily-").FullName);
archived.Write(Sample(midnight.AddMinutes(-1), 42));
archived.Write(Sample(midnight, 55));
archived.Write(Sample(midnight.AddMinutes(1), null));
var daily = archived.ByDay(id, midnight.AddMinutes(-2).ToUnixTimeMilliseconds(), midnight.AddDays(2).ToUnixTimeMilliseconds(), zone);
Must(daily[0] == new DailySummary(new DateOnly(2026, 11, 30), new(42, 42, 42, 1)) &&
    daily[1] == new DailySummary(new DateOnly(2026, 12, 1), new(55, 55, 55, 1)) &&
    daily[2].Summary.Count == 0 && daily[2].Summary.Avg is null, "Daily summaries must respect local midnight and skip unavailable values.");
Must(archived.RecordedSensors().Single() is { Id: id, Value: null }, "Historical sensor metadata must not expose an old value as live.");
Console.WriteLine("Passed: historical sensor discovery and per-day stats across local midnight.");

var cached = new Store(Directory.CreateTempSubdirectory("ThermalWatch-cached-source-").FullName);
var sourceSample = Sample(now, 58).Sensors[0] with { ObservedAt = now };
cached.Write(new(now, [sourceSample], []));
cached.Write(new(now.AddSeconds(3), [sourceSample], []));
cached.Write(new(now.AddSeconds(6), [sourceSample with { Value = 59, ObservedAt = now.AddSeconds(5) }], []));
var observed = cached.History(id, now.ToUnixTimeMilliseconds(), now.AddSeconds(10).ToUnixTimeMilliseconds(), true).ToArray();
Must(observed.Length == 2 && observed[1].Time == now.AddSeconds(5).ToUnixTimeMilliseconds() &&
    cached.LastSuccess()[id] == observed[1].Time,
    "Cached metadata must not produce duplicate history samples or advance the source's last-reading time.");

var sparse = new Store(Directory.CreateTempSubdirectory("ThermalWatch-sparse-").FullName);
sparse.Write(Sample(now, 52));
sparse.Write(Sample(now.AddSeconds(3), null));
sparse.Write(Sample(now.AddSeconds(6), null));
sparse.Write(Sample(now.AddSeconds(9), 54));
sparse.Write(Sample(now.AddSeconds(12), null));
var markers = sparse.History(id, now.ToUnixTimeMilliseconds(), now.AddSeconds(20).ToUnixTimeMilliseconds(), true).ToArray();
Must(markers is [{ Avg: 52 }, { Avg: null }, { Avg: 54 }, { Avg: null }],
    "Store one interruption marker per unavailable period without erasing independent gaps.");
var archive = new Store(Directory.CreateTempSubdirectory("ThermalWatch-archive-").FullName);
archive.Write(Sample(old, 40));
archive.Write(Sample(old.AddDays(1), 60));
Must(!archive.Maintain(options) && archive.Maintain(options), "Archiving must process a bounded time span per transaction.");
archive.Write(Sample(old.AddSeconds(5), 50));
archive.Maintain(options);
var merged = archive.History(id, old.AddMinutes(-1).ToUnixTimeMilliseconds(), now.ToUnixTimeMilliseconds(), true).ToArray();
Must(merged is [{ Min: 40, Max: 50, Avg: 45, Count: 2 }, { Avg: 60, Count: 1 }],
    "Archiving a late sample must merge with the existing minute.");

var faultFolder = Directory.CreateTempSubdirectory("ThermalWatch-write-failure-").FullName;
using var faulty = new MonitorService(faultFolder, true);
await WaitFor(() => faulty.Current().State == "running");
faulty.Store.LastSuccess();
using var failureDb = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={Path.Combine(faultFolder, "history.db")}");
failureDb.Open();
using var failWrite = failureDb.CreateCommand();
failWrite.CommandText = "CREATE TRIGGER simulate_io_failure BEFORE INSERT ON samples BEGIN SELECT RAISE(ABORT,'simulated storage failure'); END;";
failWrite.ExecuteNonQuery();
Must(faulty.Configure(new Options(Interval: 2, Rules: new() { ["demo/cpu"] = new(40, 45, 0, 0) })) is null,
    "Fault test settings should apply.");
await WaitFor(() => faulty.HistoryIssue is not null && faulty.Current().Active.Any(a => a.Kind == "temperature"));
var failedAt = faulty.Current().Capture!.Time;
await WaitFor(() => faulty.Current() is { State: "running", Capture.Time: var fresh } && fresh > failedAt);
failWrite.CommandText = "DROP TRIGGER simulate_io_failure";
failWrite.ExecuteNonQuery();
var recoveredBy = DateTimeOffset.UtcNow.AddSeconds(21);
while (faulty.HistoryIssue is not null && DateTimeOffset.UtcNow < recoveredBy) await Task.Delay(125);
Must(faulty.HistoryIssue is null && faulty.Current().State == "running", "History writing must recover when the database accepts writes.");
await WaitFor(() => faulty.Store.Alerts().Any(a => a.Kind == "temperature"));
Console.WriteLine("Passed: sparse missing markers, bounded archive, merge, live alarms during storage fault and retry.");

var corruptFolder = Directory.CreateTempSubdirectory("ThermalWatch-corrupt-start-").FullName;
var corruptPath = Path.Combine(corruptFolder, "history.db");
const string invalidDatabase = "Simulated invalid SQLite database. This existing file must be preserved.";
File.WriteAllText(corruptPath, invalidDatabase);
using var damaged = new MonitorService(corruptFolder, true);
await WaitFor(() => damaged.HistoryIssue is not null && damaged.Current().State == "running");
using var web = new LocalWeb(damaged);
using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(web.Url) };
using var snapshotReply = await http.GetAsync("api/snapshot");
var demonstration = System.Text.Json.JsonDocument.Parse(await snapshotReply.Content.ReadAsStringAsync());
Must(demonstration.RootElement.GetProperty("machine").GetProperty("model").GetString() == "演示设备",
    "Demo mode must not expose the host computer model.");
using var demoInventory = await http.GetAsync("api/inventory");
using var demoEvents = await http.GetAsync("api/events");
Must(demoInventory.StatusCode == System.Net.HttpStatusCode.BadRequest &&
    demoEvents.StatusCode == System.Net.HttpStatusCode.BadRequest, "Demo mode must not expose host diagnostics.");
using var damagedHistory = await http.GetAsync("api/history/sensors");
using var damagedExport = await http.GetAsync("api/export?sensorId=demo%2Fcpu&from=0&to=1");
Must(snapshotReply.IsSuccessStatusCode && damagedHistory.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable &&
    damagedExport.StatusCode == System.Net.HttpStatusCode.ServiceUnavailable, "Live API must survive a damaged history database at startup.");
Must(File.ReadAllText(corruptPath) == invalidDatabase, "Recovery must never overwrite the original damaged file.");
File.Move(corruptPath, corruptPath + ".retained");
var restoredBy = DateTimeOffset.UtcNow.AddSeconds(21);
while (damaged.HistoryIssue is not null && DateTimeOffset.UtcNow < restoredBy) await Task.Delay(125);
await WaitFor(() => damaged.Store.RecordedSensors().Any(s => s.Id == "demo/cpu"));
Must(damaged.HistoryIssue is null && File.ReadAllText(corruptPath + ".retained") == invalidDatabase,
    "History should restart when the path is usable, preserving the original file.");
Console.WriteLine("Passed: startup with corrupt SQLite history, honest API failure, original preservation and recovery.");

var mainArea = new System.Drawing.Rectangle(0, 0, 1920, 1040);
var leftArea = new System.Drawing.Rectangle(-1280, 0, 1280, 960);
var floatingSize = new System.Drawing.Size(352, 177);
var usable = new System.Drawing.Point(-460, 710);
Must(FloatingWindowLayout.Fit(new(usable, floatingSize), [mainArea,leftArea], mainArea) == usable,
    "A stored position on a monitor left of the primary screen should survive.");
Must(FloatingWindowLayout.Fit(new(usable, floatingSize), [mainArea], mainArea) ==
    FloatingWindowLayout.Corner(mainArea, floatingSize), "An absent monitor must restore the overlay to the primary screen.");
Must(FloatingWindowLayout.Fit(new(1800, 960, 352, 177), [mainArea], mainArea) == new System.Drawing.Point(1568, 863),
    "The title controls must stay inside the screen working area.");
var layout = Path.Combine(Directory.CreateTempSubdirectory("ThermalWatch-window-").FullName, "floating-window.json");
FloatingWindowLayout.Save(layout, usable);
Must(FloatingWindowLayout.Load(layout) == usable, "A dragged position must survive app restart.");
File.WriteAllText(layout, "{broken");
Must(FloatingWindowLayout.Load(layout) is null, "Invalid position data must fall back to the default layout.");
Console.WriteLine("Passed: floating-window placement, detached screen, and position persistence.");

var launch = ElevationRestart.StartInfo(@"C:\Probe Folder\ThermalWatch.exe", @"C:\Probe Data", paused: true);
Must(launch.UseShellExecute && launch.Verb == "runas" &&
    launch.ArgumentList.SequenceEqual(new[] { "--elevated-restart", "--previous-pid",
        Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), "--data-dir", @"C:\Probe Data", "--start-paused" }),
    "Administrator restart must ask Windows for elevation and preserve profile and pause state.");
using var handoffLock = new Mutex(false);
using var ownerEntered = new ManualResetEventSlim();
using var letOwnerExit = new ManualResetEventSlim();
var owner = new Thread(() =>
{
    handoffLock.WaitOne();
    ownerEntered.Set();
    letOwnerExit.Wait();
    handoffLock.ReleaseMutex();
});
owner.Start();
try
{
    Must(ownerEntered.Wait(TimeSpan.FromSeconds(3)), "The first instance never took ownership.");
    Must(!ElevationRestart.WaitForPriorInstance(handoffLock, TimeSpan.FromMilliseconds(120)),
        "The replacement must not take ownership while the first instance is active.");
}
finally { letOwnerExit.Set(); owner.Join(); }
Must(ElevationRestart.WaitForPriorInstance(handoffLock, TimeSpan.FromSeconds(3)), "The replacement must take ownership after exit.");
handoffLock.ReleaseMutex();
using var initiallyPaused = new MonitorService(Directory.CreateTempSubdirectory("ThermalWatch-paused-restart-").FullName, true, startPaused: true);
Must(initiallyPaused.Current() is { State: "paused", Capture: null }, "A paused restart must not publish a live capture.");
initiallyPaused.Pause(false);
await WaitFor(() => initiallyPaused.Current().State == "running");
Console.WriteLine("Passed: administrator restart parameters, exclusive handoff, and paused startup.");

var ranking = new RulesEngine();
var rankingRules = new Options(Rules: new()
{
    ["cpu"] = new(80, 100, 60, 40, RisePerMinute: 4),
    ["gpu"] = new(85, 95, 60, 40),
    ["ssd"] = new(55, 65, 60, 40),
    ["battery"] = new(40, 50)
});
Risk? Rank(int offset, int cpu, int gpu, int ssd) => ranking.Evaluate(new(now.AddSeconds(offset), [
    new("cpu","CPU","cpu","Package","temperature","°C",cpu,"test"),
    new("gpu","GPU","gpu","Core","temperature","°C",gpu,"test"),
    new("ssd","SSD","storage","Composite","temperature","°C",ssd,"test"),
    new("battery","Battery","battery","Internal","temperature","°C",null,"test")
], []), rankingRules, _ => {}, _ => {});
Must(Rank(0, 40, 83, 60)?.SensorId == "ssd", "A pending warning must outrank a sensor merely near a threshold.");
Must(Rank(20, 60, 97, 62) is { SensorId: "gpu", Label: "已达严重阈值 · 计时中" },
    "The compact view must differentiate a pending critical limit.");
Must(Rank(30, 67, 97, 63) is { SensorId: "cpu", Label: "异常温升" },
    "A sustained rate-of-rise event must outrank a pending threshold crossing.");
Must(ranking.Active.Any(a => a.SensorId == "battery" && a.Kind == "missing"),
    "A configured sensor that is absent on initial startup must eventually alert.");
Must(Rank(60, 68, 97, 63) is { SensorId: "gpu", Label: "严重高温" },
    "A confirmed severe alarm must outrank confirmed rate of rise.");
Console.WriteLine("Passed: cross-module risk ranking and initially missing configured sensors.");
