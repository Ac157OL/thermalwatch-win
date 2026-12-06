using System.Text.Json;
using Microsoft.Win32;
using Microsoft.Data.Sqlite;

sealed class MonitorService : IDisposable
{
    readonly Store store;
    readonly RulesEngine rules = new();
    readonly Probe probe = new();
    readonly CancellationTokenSource stopping = new();
    readonly SemaphoreSlim wake = new(0, 1);
    readonly object sync = new();
    readonly object observationLock = new();
    readonly Task worker;
    readonly bool demo;
    readonly Dictionary<string, long> last = new();
    volatile Options options;
    sealed record Observation(Capture Capture, Risk? Risk, Alert[] Active, long Generation, long Tick);
    Observation? observation;
    bool paused;
    bool systemSuspended;
    long generation;
    volatile string? failure;
    volatile string? historyFailure;
    readonly Dictionary<string, Alert> pendingEvents = new();
    long retryHistoryAfter;
    public string? HistoryIssue => historyFailure;
    public event Action<Alert>? Notification;
    public Options Options => options;
    public bool Paused { get { lock (observationLock) return paused; } }
    public bool Demo => demo;
    public readonly DateTimeOffset Started = DateTimeOffset.UtcNow;
    public readonly object Machine;
    public Store Store => store;
    public MonitorService(string folder, bool demo, bool startPaused = false)
    {
        this.demo = demo;
        Machine = demo ? new
        {
            model = "演示设备", manufacturer = "ThermalWatch", board = (string?)null,
            bios = (string?)null, cpu = "模拟处理器", threads = 8, elevated = false
        } : Probe.Machine();
        paused = startPaused;
        store = new(folder);
        try { options = store.Load(); }
        catch (Exception ex) { options = new(); failure = "配置读取失败：" + ex.Message; }
        worker = Task.Run(Run);
    }
    public object Snapshot()
    {
        lock (observationLock)
        {
            var frame = observation;
            var snapshot = frame?.Capture;
            var state = Status();
            var fresh = state == "running";
            var sensors = snapshot?.Sensors ?? [];
            return new { state, time = snapshot?.Time, demo, machine = Machine,
                sensors = sensors.Select(s => new
                {
                    s.Id, s.Device, s.Category, s.Name, s.Type, s.Unit, s.Source, s.HardwareId,
                    value = fresh ? s.Value : null, status = fresh ? s.Status : "stale",
                    reason = fresh ? s.Reason : "数据已停止更新",
                    observedAt = fresh ? (s.ObservedAt ?? snapshot?.Time) : null,
                    lastSuccess = last.TryGetValue(s.Id, out var when) ? (long?)when : null
                }).ToArray(),
                active = fresh ? frame!.Active : [], risk = fresh ? frame!.Risk : null,
                issues = (snapshot?.Issues ?? []).Concat(new[] { failure, historyFailure }.OfType<string>()).ToArray(),
                historyIssue = historyFailure
            };
        }
    }
    string Status() => paused ? "paused" :
        systemSuspended ? "stale" :
        observation is null ? failure is null ? "starting" : "error" :
        observation.Generation != generation || IsExpired(observation) ? "stale" : "running";
    bool IsExpired(Observation frame) => Environment.TickCount64 - frame.Tick > Math.Max(12000, options.Interval * 3000);
    public (string State, Capture? Capture, Risk? Risk, Alert[] Active) Current()
    {
        lock (observationLock)
        {
            var state = Status();
            return (state, observation?.Capture, state == "running" ? observation!.Risk : null,
                state == "running" ? observation!.Active : []);
        }
    }
    public void Pause(bool value)
    {
        lock (observationLock)
        {
            if (paused == value) return;
            paused = value;
            generation++;
        }
        Signal();
    }
    public void Redetect()
    {
        lock (observationLock) generation++;
        Signal();
    }
    public void SetSystemSuspended(bool value)
    {
        lock (observationLock)
        {
            if (systemSuspended && value) return;
            systemSuspended = value;
            generation++;
        }
        Signal();
    }
    void Signal()
    {
        try { wake.Release(); } catch (SemaphoreFullException) { }
    }
    public string? Configure(Options incoming)
    {
        if (incoming.Validate() is string error) return error;
        lock (sync)
        {
            if (demo && incoming.AutoStart) return "演示模式不支持自启动";
            var old = options;
            if (incoming.AutoStart != old.AutoStart) SetStartup(incoming.AutoStart);
            try { store.Save(incoming); }
            catch { if (incoming.AutoStart != old.AutoStart) SetStartup(old.AutoStart); throw; }
            options = incoming;
        }
        Signal();
        return null;
    }
    static void SetStartup(bool active)
    {
        using var run = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run");
        if (active) run.SetValue("ThermalWatch", $"\"{Application.ExecutablePath}\" --background");
        else run.DeleteValue("ThermalWatch", false);
    }
    void QueueEvent(Alert alert)
    {
        if (!pendingEvents.ContainsKey(alert.Key) && pendingEvents.Count >= 256)
            pendingEvents.Remove(pendingEvents.First().Key);
        pendingEvents[alert.Key] = alert;
    }
    bool TryPersist(Action write)
    {
        if (Environment.TickCount64 < retryHistoryAfter) return false;
        try
        {
            write();
            historyFailure = null;
            return true;
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            historyFailure = "历史写入暂时失败，实时监控仍在运行：" + ex.Message;
            retryHistoryAfter = Environment.TickCount64 + 15000;
            return false;
        }
    }
    void FlushEvents()
    {
        foreach (var (key, alert) in pendingEvents.ToArray())
        {
            if (!TryPersist(() => store.Alert(alert))) break;
            pendingEvents.Remove(key);
        }
    }
    void LoadHistoryState()
    {
        var saved = store.LastSuccess();
        lock (observationLock)
            foreach (var (id, time) in saved) last.TryAdd(id, time);
        foreach (var previous in store.Alerts(unfinished: true))
            store.Alert(previous with { Ended = Started.ToUnixTimeSeconds(), EndReason = "采集会话已结束" });
    }
    async Task Run()
    {
        var nextMaintenance = DateTimeOffset.MinValue;
        var processedGeneration = 0L;
        var historyInitialized = false;
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                try
                {
                    var now = DateTimeOffset.UtcNow;
                    bool suspended;
                    long requestedGeneration;
                    lock (observationLock)
                    {
                        suspended = paused || systemSuspended;
                        if (!suspended && observation is { } previous && previous.Generation == generation && IsExpired(previous))
                            generation++;
                        requestedGeneration = generation;
                    }
                    if (requestedGeneration != processedGeneration)
                    {
                        rules.Interrupt(now.ToUnixTimeSeconds(), Paused ? "采集已暂停" : "采集中断或重新探测", QueueEvent);
                        if (!suspended && !demo) probe.Redetect();
                        processedGeneration = requestedGeneration;
                    }
                    if (!suspended)
                    {
                        var next = demo ? DemoCapture(now) : probe.Read();
                        var sampledTick = Environment.TickCount64;
                        lock (observationLock)
                            if (requestedGeneration != generation) continue;
                        var pendingNotifications = new List<Alert>();
                        var risk = rules.Evaluate(next, options, QueueEvent, pendingNotifications.Add);
                        lock (observationLock)
                        {
                            if (requestedGeneration != generation) continue;
                            foreach (var sensor in next.Sensors.Where(x => x.Value.HasValue))
                                last[sensor.Id] = (sensor.ObservedAt ?? next.Time).ToUnixTimeMilliseconds();
                            observation = new(next, risk, rules.Active, requestedGeneration, sampledTick);
                            failure = null;
                        }
                        foreach (var alert in pendingNotifications) Notification?.Invoke(alert);
                        if (!historyInitialized) historyInitialized = TryPersist(LoadHistoryState);
                        if (historyInitialized) TryPersist(() => store.Write(next));
                    }
                    if (historyInitialized) FlushEvents();
                    if (historyInitialized && now >= nextMaintenance)
                    {
                        var caughtUp = false;
                        if (TryPersist(() => caughtUp = store.Maintain(options)))
                            nextMaintenance = now.Add(caughtUp ? TimeSpan.FromHours(1) : TimeSpan.FromSeconds(25));
                    }
                }
                catch (Exception ex) { failure = ex.Message; }
                await wake.WaitAsync(TimeSpan.FromSeconds(options.Interval), stopping.Token);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            try
            {
                rules.Interrupt(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "程序已退出", QueueEvent);
                if (historyInitialized) FlushEvents();
            }
            finally { probe.Dispose(); }
        }
    }
    Capture DemoCapture(DateTimeOffset now)
    {
        var phase = (now - Started).TotalSeconds % 95;
        double cpu = phase < 10 ? 50 : phase < 42 ? 86 : phase < 69 ? 97 : 56;
        return new(now, [
            new("demo/cpu","演示处理器","cpu","CPU Package","temperature","°C",cpu,"模拟", HardwareId:"demo/cpu"),
            new("demo/gpu","演示显卡","gpu","GPU Core","temperature","°C",55 + Math.Sin(phase/8)*8,"模拟", HardwareId:"demo/gpu"),
            new("demo/ssd","演示固态硬盘","storage","综合温度","temperature","°C",43,"模拟"),
            new("demo/battery","演示电池","battery","内部温度","temperature","°C",phase >= 35 && phase < 75 ? null : 34,"模拟"),
            new("demo/load","演示处理器","cpu","CPU 负载","load","%",cpu-20,"模拟",HardwareId:"demo/cpu"),
            new("demo/power","演示处理器","cpu","CPU 封装功耗","power","W",Math.Max(3,(cpu-48)*.8),"模拟",HardwareId:"demo/cpu"),
            new("demo/fan","演示散热","fan","风扇 1 转速","fan","RPM",Math.Max(0,(cpu-50)*90),"模拟",HardwareId:"demo/cooling")
        ], ["演示数据，独立历史数据库"]);
    }
    public void Dispose()
    {
        stopping.Cancel();
        try { worker.GetAwaiter().GetResult(); }
        finally { stopping.Dispose(); wake.Dispose(); }
    }
}
