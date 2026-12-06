record Rule(double Warn, double Critical, int WarnSeconds = 30, int CriticalSeconds = 10,
    double Hysteresis = 3, int CooldownSeconds = 300, double? RisePerMinute = null);
record Options(int Interval = 3, int RawDays = 7, int AggregateDays = 90, int AlertDays = 180,
    bool Sound = false, bool AutoStart = false, Dictionary<string, Rule>? Rules = null)
{
    public string? Validate()
    {
        if (Interval is < 2 or > 10 || RawDays is < 1 or > 90 || AggregateDays < RawDays ||
            AggregateDays > 730 || AlertDays is < 1 or > 730 || Rules?.Count > 1000)
            return "采样间隔或保留期限超出范围";
        foreach (var (key, rule) in Rules ?? new())
            if (key.Length is 0 or > 300 || rule is null || !double.IsFinite(rule.Warn) ||
                !double.IsFinite(rule.Critical) || !double.IsFinite(rule.Hysteresis) || rule.Warn < -50 ||
                rule.Critical > 200 || rule.Warn >= rule.Critical || rule.Hysteresis is < 0 or > 30 ||
                rule.WarnSeconds is < 0 or > 3600 || rule.CriticalSeconds is < 0 or > 3600 ||
                rule.CooldownSeconds is < 0 or > 86400 ||
                (rule.RisePerMinute is double rise && (!double.IsFinite(rise) || rise is <= 0 or > 200)))
                return "请检查传感器阈值、持续时间、回滞及冷却时间";
        return null;
    }
}
record Alert(string Key, string SensorId, string Name, string Category, string Kind, int Severity,
    long Started, long? Ended, double? Value, double? Threshold, double? Peak, int Duration,
    string? Context, string? EndReason = null, string[]? RelatedSensors = null);
record Risk(string SensorId, string Device, string Name, string Category, double Value, string Label, int Severity, double Score);
sealed class RulesEngine
{
    sealed class State
    {
        public long? Warn, Critical, Missing, Rising;
        public readonly Queue<(long Time, double Value)> Trend = new();
        public bool Seen;
        public Rule? Rule;
        public readonly Dictionary<string, Alert> Active = new();
    }
    readonly Dictionary<string, State> states = new();
    readonly Dictionary<(string, string, int), long> notified = new();
    public Alert[] Active => states.Values.SelectMany(s => s.Active.Values).OrderByDescending(a => a.Severity).ToArray();
    public void Interrupt(long now, string reason, Action<Alert> save)
    {
        foreach (var alert in Active) save(alert with { Ended = now, EndReason = reason });
        states.Clear();
    }
    public Risk? Evaluate(Capture capture, Options options, Action<Alert> save, Action<Alert> notify)
    {
        var now = capture.Time.ToUnixTimeSeconds();
        var candidates = new List<Risk>();
        foreach (var s in capture.Sensors.Where(s => !s.Id.StartsWith("coverage/") &&
            (s.Type is "temperature" or "thermalThrottle" || s.Id.EndsWith("/smart/CriticalWarning", StringComparison.Ordinal))))
        {
            if (!states.TryGetValue(s.Id, out var state)) states[s.Id] = state = new();
            var rule = options.Rules?.GetValueOrDefault(s.Id);
            if (s.Type == "smart")
            {
                Set("smart", s.Value is > 0 ? 2 : 0, null, 0, s.Value.HasValue ? "已恢复" : "SMART 读数中断");
                continue;
            }
            if (s.Type == "thermalThrottle")
            {
                var level = s.Value is 1 or 2 ? (int)s.Value : 0;
                Set("throttle", level, null, 0, s.Value.HasValue ? "已恢复" : "热降频读数中断");
                if (level > 0 && s.HardwareId is not null)
                {
                    var hottest = capture.Sensors.Where(t => t.HardwareId == s.HardwareId &&
                        t.Type == "temperature" && t.Value.HasValue).MaxBy(t => t.Value);
                    if (hottest?.Value is double temperature)
                        candidates.Add(new(hottest.Id, s.Device, hottest.Name, s.Category, temperature,
                            level == 2 ? "硬件热降频" : "软件热降频", level + 2, 1000000));
                }
                continue;
            }
            if (state.Rule != rule)
            {
                Set("temperature", 0, null, 0, "规则已更改");
                Set("rise", 0, null, 0, "规则已更改");
                state.Warn = state.Critical = state.Rising = null;
                state.Rule = rule;
            }
            if (s.Value is not double value)
            {
                state.Warn = state.Critical = state.Rising = null;
                state.Trend.Clear();
                Set("temperature", 0, null, 0, "读数中断");
                Set("rise", 0, null, 0, "读数中断");
                if ((state.Seen || rule is not null) && Elapsed(ref state.Missing, true) >= 30)
                    Set("missing", 1, null, 30);
                continue;
            }
            state.Seen = true;
            state.Missing = null;
            Set("missing", 0, null, 0);
            state.Trend.Enqueue((now, value));
            while (state.Trend.Count > 1 && now - state.Trend.Peek().Time > 60) state.Trend.Dequeue();
            var earliest = state.Trend.Peek();
            double? slope = now - earliest.Time >= 20 ? (value - earliest.Value) * 60 / (now - earliest.Time) : null;
            if (rule is null)
            {
                candidates.Add(new(s.Id, s.Device, s.Name, s.Category, value, "温升观察 · 阈值未配置", 0,
                    slope is > 0 ? slope.Value : double.NegativeInfinity));
                continue;
            }
            var warning = Elapsed(ref state.Warn, value >= rule.Warn);
            var critical = Elapsed(ref state.Critical, value >= rule.Critical);
            var current = state.Active.GetValueOrDefault("temperature")?.Severity ?? 0;
            var severity = critical >= rule.CriticalSeconds ? 2 :
                current == 2 && value > rule.Critical - rule.Hysteresis ? 2 :
                warning >= rule.WarnSeconds || current > 0 && value > rule.Warn - rule.Hysteresis ? 1 : 0;
            Set("temperature", severity, severity == 2 ? rule.Critical : rule.Warn,
                (int)Math.Max(0, severity == 2 ? critical : warning));
            var rising = Elapsed(ref state.Rising, rule.RisePerMinute.HasValue && slope >= rule.RisePerMinute);
            Set("rise", rising >= 10 ? 1 : 0, rule.RisePerMinute, (int)Math.Max(0, rising));
            var pendingCritical = critical >= 0;
            var pending = warning >= 0;
            var trend = state.Active.ContainsKey("rise");
            var label = severity == 2 ? "严重高温" : severity == 1 ? "持续高温" :
                trend ? "异常温升" : pendingCritical ? "已达严重阈值 · 计时中" :
                pending ? "已达预警阈值 · 计时中" : "离观察阈值最近";
            // Keep the relative threshold score within its priority band. Users can
            // configure small gaps between thresholds, so an unbounded ratio can dominate it.
            var relative = Math.Clamp((value - rule.Warn) / (rule.Critical - rule.Warn), -100, 100);
            candidates.Add(new(s.Id, s.Device, s.Name, s.Category, value, label,
                severity > 0 ? severity + 2 : trend ? 3 : pending ? 2 : 1,
                relative + (severity > 0 ? 600 : trend ? 300 : pendingCritical ? 300 : 0)));

            long Elapsed(ref long? start, bool condition)
            {
                start = condition ? start ?? now : null;
                return start.HasValue ? now - start.Value : -1;
            }
            void Set(string kind, int level, double? threshold, int duration, string reason = "已恢复")
            {
                var before = state.Active.GetValueOrDefault(kind);
                if (before?.Severity == level)
                {
                    var peak = s.Value is double sample ? Math.Max(sample, before.Peak ?? sample) : before.Peak;
                    if (peak != before.Peak) { var updated = before with { Peak = peak }; save(updated); state.Active[kind] = updated; }
                    return;
                }
                if (before is not null)
                {
                    save(before with { Ended = now, EndReason = level == 0 ? reason : "级别变化" });
                    state.Active.Remove(kind);
                }
                if (level == 0) return;
                var local = capture.Sensors.Where(x => x.HardwareId is not null &&
                    x.HardwareId == s.HardwareId && x.Value.HasValue && x.Type is "load" or "power").Take(8);
                if (s.Id.StartsWith("lenovo/gamezone/cpu/", StringComparison.Ordinal))
                    local = capture.Sensors.Where(x => x.Category == "cpu" && x.Value.HasValue &&
                        x.Type is "load" or "power").Take(8);
                var fans = capture.Sensors.Where(x => x.Type == "fan" && x.Value.HasValue).Take(4);
                var related = local.Concat(fans).ToArray();
                var context = related.Select(x => FormattableString.Invariant(
                    $"{(x.Type == "fan" ? "同时可见：" : "")}{x.Name} {x.Value:0.0} {x.Unit}")).ToList();
                if (s.Category == "battery" && capture.Sensors.FirstOrDefault(x => x.Id == "windows/ac")?.Value is double ac)
                    context.Add(ac == 1 ? "连接交流电" : "未连接交流电");
                var alert = new Alert(Guid.NewGuid().ToString("N"), s.Id, s.Name, s.Category, kind, level, now,
                    null, s.Value, threshold, s.Value, duration, string.Join(" · ", context),
                    RelatedSensors: related.Select(x => x.Id).ToArray());
                save(alert);
                state.Active[kind] = alert;
                var key = (s.Id, kind, level);
                if (!notified.TryGetValue(key, out var last) || now - last >= (rule?.CooldownSeconds ?? 300) || before?.Severity == 1 && level == 2)
                {
                    notified[key] = now;
                    notify(alert);
                }
            }
        }
        return candidates.Where(x => double.IsFinite(x.Score)).OrderByDescending(x => x.Severity)
            .ThenByDescending(x => x.Score).FirstOrDefault();
    }
}
