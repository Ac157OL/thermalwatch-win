using System.Diagnostics;
using System.IO.Pipes;
using System.ComponentModel;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        var demo = args.Contains("--demo");
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ThermalWatch",
            demo ? "Demo" : "Data");
        try
        {
            var dataIndex = Array.IndexOf(args, "--data-dir");
            if (dataIndex >= 0)
            {
                if (dataIndex + 1 >= args.Length || args[dataIndex + 1].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException("--data-dir requires a directory path.");
                folder = Path.GetFullPath(args[dataIndex + 1]);
            }
            var sid = WindowsIdentity.GetCurrent().User!.Value;
            var name = "ThermalWatch-" + sid + (demo ? "-Demo" : "");
            var elevatedRestart = args.Contains("--elevated-restart");
            if (elevatedRestart && (demo || args.Contains("--scan") || !Probe.Elevated))
                throw new InvalidOperationException("重新启动采集需要通过 Windows 管理员确认。");
            if (elevatedRestart)
            {
                var previousIndex = Array.IndexOf(args, "--previous-pid");
                if (previousIndex < 0 || previousIndex + 1 >= args.Length ||
                    !int.TryParse(args[previousIndex + 1], out var previousPid) || previousPid <= 0 ||
                    !ElevationRestart.WaitForPreviousProcess(previousPid))
                    throw new InvalidOperationException("旧实例尚未退出。请从托盘退出后重新启动。");
            }
            using var mutex = new Mutex(true, @"Local\" + name, out var first);
            if (!first && elevatedRestart)
            {
                if (!ElevationRestart.WaitForPriorInstance(mutex, TimeSpan.FromSeconds(25)))
                    throw new InvalidOperationException("旧实例尚未退出。请从托盘退出后重新启动。");
                first = true;
            }
            if (args.Contains("--scan"))
            {
                if (!first || demo) throw new InvalidOperationException("请先从托盘退出真实采集实例，再执行扫描。");
                using var probe = new Probe();
                var result = probe.Read();
                var scanIndex = Array.IndexOf(args, "--scan");
                var output = scanIndex + 1 < args.Length ? args[scanIndex + 1] : Path.Combine(folder, "scan.json");
                var path = Path.GetFullPath(output);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, JsonSerializer.Serialize(new { machine = Probe.Machine(), capture = result },
                    new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
                return;
            }
            if (!first)
            {
                if (args.Contains("--background")) return;
                using var client = new NamedPipeClientStream(".", name, PipeDirection.Out);
                client.Connect(3000);
                client.WriteByte(1);
                return;
            }
            try
            {
                using var monitor = new MonitorService(folder, demo, elevatedRestart && args.Contains("--start-paused"));
                using var web = new LocalWeb(monitor);
                using var desktop = new Desktop(monitor, web.Url, name, folder, args.Contains("--background"));
                web.ExitRequested += desktop.RequestExit;
                Application.Run(desktop);
            }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception ex)
        {
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "last-error.log"), $"{DateTimeOffset.Now:O} {ex}");
            if (!args.Contains("--scan"))
                MessageBox.Show(ex.Message, "硬件温度监控 · 启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Environment.ExitCode = 1;
        }
    }
}

static class ElevationRestart
{
    public static bool WaitForPriorInstance(Mutex mutex, TimeSpan timeout)
    {
        try { return mutex.WaitOne(timeout); }
        catch (AbandonedMutexException) { return true; }
    }

    public static bool WaitForPreviousProcess(int pid)
    {
        if (pid == Environment.ProcessId) return false;
        try
        {
            using var previous = Process.GetProcessById(pid);
            return !string.Equals(previous.ProcessName, Path.GetFileNameWithoutExtension(Application.ExecutablePath), StringComparison.OrdinalIgnoreCase) ||
                previous.WaitForExit(25000);
        }
        catch (ArgumentException) { return true; }
    }

    public static ProcessStartInfo StartInfo(string executable, string folder, bool paused)
    {
        var start = new ProcessStartInfo(executable) { UseShellExecute = true, Verb = "runas" };
        start.ArgumentList.Add("--elevated-restart");
        start.ArgumentList.Add("--previous-pid");
        start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        start.ArgumentList.Add("--data-dir");
        start.ArgumentList.Add(folder);
        if (paused) start.ArgumentList.Add("--start-paused");
        return start;
    }
}

sealed class MonitorWindow : Form
{
    protected override void WndProc(ref Message message)
    {
        const int DeviceChange = 0x0219;
        const int DeviceNodesChanged = 0x0007;
        if (message.Msg == DeviceChange && message.WParam == DeviceNodesChanged)
            WindowsTelemetry.RefreshDiskInventory();
        base.WndProc(ref message);
    }
}

sealed class Desktop : ApplicationContext
{
    readonly MonitorService monitor;
    readonly string url;
    readonly string layoutPath;
    readonly bool elevated;
    readonly NotifyIcon tray;
    readonly Form floating = new MonitorWindow();
    readonly Label status = new();
    readonly Label primary = new();
    readonly Label secondary = new();
    readonly Label modules = new();
    readonly System.Windows.Forms.Timer timer = new() { Interval = 750 };
    readonly CancellationTokenSource stopping = new();
    readonly ToolStripMenuItem pause;
    readonly ToolStripMenuItem visibility;
    bool exiting;
    bool disposed;
    Point? drag;
    bool moved;
    static readonly Color Background = Color.FromArgb(17, 24, 37);
    static readonly Color Soft = Color.FromArgb(166, 187, 207);
    static readonly Color Cyan = Color.FromArgb(91, 225, 215);
    public Desktop(MonitorService monitor, string url, string pipe, string folder, bool background)
    {
        this.monitor = monitor;
        this.url = url;
        elevated = Probe.Elevated;
        layoutPath = Path.Combine(folder, "floating-window.json");
        floating.SuspendLayout();
        floating.AutoScaleDimensions = new SizeF(96, 96);
        floating.AutoScaleMode = AutoScaleMode.Dpi;
        floating.Text = "硬件温度监控";
        floating.FormBorderStyle = FormBorderStyle.None;
        floating.ShowInTaskbar = false;
        floating.TopMost = true;
        floating.BackColor = Background;
        floating.ForeColor = Color.White;
        floating.ClientSize = new Size(352, 177);
        floating.StartPosition = FormStartPosition.Manual;
        Place(status, 16, 13, 230, 23, 10, Cyan);
        Place(primary, 16, 52, 320, 34, 18, Color.White);
        Place(secondary, 16, 91, 320, 37, 9, Soft);
        Place(modules, 16, 136, 324, 27, 9, Cyan);
        var open = Button("详情", 246, Open);
        var hide = Button("×", 304, () => Toggle(false));
        floating.Controls.AddRange([open, hide]);
        floating.FormClosing += (_, e) => { if (!exiting) { e.Cancel = true; Toggle(false); } };
        foreach (var control in new Control[] { floating, status, primary, secondary, modules })
        {
            control.MouseDown += (_, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                drag = Cursor.Position - (Size)floating.Location;
                moved = false;
                control.Capture = true;
            };
            control.MouseMove += (_, e) =>
            {
                if (drag is not Point offset || e.Button != MouseButtons.Left) return;
                var location = Cursor.Position - (Size)offset;
                if (location == floating.Location) return;
                moved = true;
                floating.Location = location;
            };
            control.MouseUp += (_, e) =>
            {
                if (e.Button != MouseButtons.Left) return;
                FinishDrag();
                control.Capture = false;
            };
            control.MouseCaptureChanged += (_, _) => { if (!control.Capture) FinishDrag(); };
            control.DoubleClick += (_, _) => Open();
        }
        var menu = new ContextMenuStrip();
        menu.Items.Add("打开详细面板", null, (_, _) => Open());
        visibility = new ToolStripMenuItem("隐藏悬浮窗", null, (_, _) => Toggle(!floating.Visible));
        menu.Items.Add(visibility);
        pause = new ToolStripMenuItem("暂停采集", null, (_, _) =>
        {
            monitor.Pause(!monitor.Paused);
            pause!.Text = monitor.Paused ? "继续采集" : "暂停采集";
        });
        menu.Items.Add(pause);
        menu.Items.Add("重新探测传感器", null, (_, _) => monitor.Redetect());
        if (!monitor.Demo && !elevated)
            menu.Items.Add("以管理员身份重新启动", null, (_, _) => RestartElevated(folder));
        menu.Items.Add("退出", null, (_, _) => Exit());
        tray = new NotifyIcon { Icon = SystemIcons.Information, Text = "硬件温度监控", Visible = true, ContextMenuStrip = menu };
        tray.DoubleClick += (_, _) => Open();
        tray.BalloonTipClicked += (_, _) => Open();
        monitor.Notification += Notify;
        SystemEvents.PowerModeChanged += PowerChanged;
        SystemEvents.DisplaySettingsChanged += DisplayChanged;
        floating.DpiChanged += (_, _) => ScheduleLayoutCheck();
        floating.ResumeLayout(true);
        floating.Location = FloatingWindowLayout.Load(layoutPath) ?? FloatingWindowLayout.Corner(PrimaryArea(), floating.Size);
        KeepOnScreen();
        floating.Show();
        KeepOnScreen();
        timer.Tick += (_, _) => Refresh();
        timer.Start();
        Refresh();
        _ = Listen(pipe, stopping.Token);
        if (!background) Open();
    }
    async Task Listen(string name, CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                await using var server = new NamedPipeServerStream(name, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                await server.WaitForConnectionAsync(token).ConfigureAwait(false);
                if (await server.ReadAsync(new byte[1], token).ConfigureAwait(false) == 1 && !token.IsCancellationRequested)
                    floating.BeginInvoke(() => { Toggle(true); Open(); });
            }
        }
        catch (OperationCanceledException) { }
        catch (InvalidOperationException) when (token.IsCancellationRequested) { }
    }
    void PowerChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Suspend) monitor.SetSystemSuspended(true);
        else if (e.Mode == PowerModes.Resume) monitor.SetSystemSuspended(false);
    }
    void DisplayChanged(object? sender, EventArgs e) => ScheduleLayoutCheck();
    void ScheduleLayoutCheck()
    {
        if (exiting || !floating.IsHandleCreated) return;
        try { floating.BeginInvoke(KeepOnScreen); }
        catch (InvalidOperationException) when (exiting || floating.IsDisposed) { }
    }
    static Rectangle PrimaryArea() => Screen.PrimaryScreen?.WorkingArea ?? SystemInformation.WorkingArea;
    void FinishDrag()
    {
        if (drag is null) return;
        drag = null;
        KeepOnScreen();
        if (moved && !exiting) FloatingWindowLayout.Save(layoutPath, floating.Location);
    }
    void KeepOnScreen()
    {
        if (exiting || drag.HasValue) return;
        floating.Location = FloatingWindowLayout.Fit(floating.Bounds, Screen.AllScreens.Select(screen => screen.WorkingArea), PrimaryArea());
    }
    void Place(Label label, int x, int y, int width, int height, int size, Color color)
    {
        label.SetBounds(x, y, width, height);
        label.Font = new Font("Microsoft YaHei UI", size, FontStyle.Regular);
        label.ForeColor = color;
        label.AutoEllipsis = true;
        floating.Controls.Add(label);
    }
    static Button Button(string text, int x, Action onClick)
    {
        var button = new Button { Text = text, FlatStyle = FlatStyle.Flat, ForeColor = Soft, BackColor = Background,
            Font = new Font("Microsoft YaHei UI", 9) };
        button.FlatAppearance.BorderColor = Color.FromArgb(61, 75, 95);
        button.SetBounds(x, 10, text == "×" ? 31 : 52, 27);
        button.Click += (_, _) => onClick();
        return button;
    }
    void Toggle(bool show)
    {
        if (show) { KeepOnScreen(); floating.Show(); } else floating.Hide();
        visibility.Text = show ? "隐藏悬浮窗" : "显示悬浮窗";
    }
    void Open()
    {
        try
        {
            if (elevated) OpenFromExplorer(url);
            else Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        }
        catch (Exception)
        {
            using var dialog = new Form { Text = "打开详细面板", Size = new Size(425, 146),
                FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false, MinimizeBox = false,
                StartPosition = FormStartPosition.CenterScreen };
            dialog.Controls.Add(new Label { Text = "请复制地址到浏览器打开", AutoSize = true, Location = new Point(12, 14) });
            var address = new TextBox { ReadOnly = true, Text = url, Location = new Point(12, 42), Width = 385 };
            dialog.Controls.Add(address);
            dialog.Shown += (_, _) => { address.Focus(); address.SelectAll(); };
            dialog.ShowDialog();
        }
    }
    internal static void OpenFromExplorer(string address)
    {
        var shellType = Type.GetTypeFromProgID("Shell.Application", throwOnError: true)!;
        dynamic shell = Activator.CreateInstance(shellType)!;
        dynamic windows = shell.Windows();
        object location = 0;
        object? root = null;
        int handle = 0;
        dynamic desktop = windows.FindWindowSW(ref location, ref root, 8, out handle, 1);
        desktop.Document.Application.ShellExecute(address, "", "", "open", 1);
    }
    void RestartElevated(string folder)
    {
        try
        {
            using var replacement = Process.Start(ElevationRestart.StartInfo(Application.ExecutablePath, folder, monitor.Paused));
            if (replacement is null)
                throw new InvalidOperationException("Windows 未返回新的采集进程。");
            Exit();
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { }
        catch (Exception ex)
        {
            MessageBox.Show("管理员采集未启动。当前监控继续运行。\n" + ex.Message, "硬件温度监控",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }
    void Refresh()
    {
        var (state, capture, risk, active) = monitor.Current();
        var missing = active.Count(a => a.Kind == "missing");
        var prefix = monitor.Demo ? "演示 · " : "";
        status.Text = prefix + (state switch
        {
            "running" when active.Length > 0 => $"监控中 · {active.Length} 项告警",
            "running" => "监控中",
            "paused" => "采集已暂停",
            "starting" => "正在扫描传感器",
            _ => "数据已停止更新"
        });
        if (state == "running" && monitor.HistoryIssue is not null) status.Text += " · 历史写入异常";
        if (elevated) status.Text += " · 管理员";
        tray.Text = "硬件温度监控 · " + status.Text;
        tray.Icon = active.Any(a => a.Severity == 2) ? SystemIcons.Error :
            active.Length > 0 ? SystemIcons.Warning : SystemIcons.Information;
        pause.Text = monitor.Paused ? "继续采集" : "暂停采集";
        if (state != "running" || capture is null)
        {
            primary.Text = "—";
            secondary.Text = "等待可用温度读数";
            modules.Text = "";
            return;
        }
        primary.ForeColor = risk?.Severity switch
        {
            4 => Color.FromArgb(255, 109, 120), 3 or 2 => Color.FromArgb(255, 193, 106), _ => Color.White
        };
        var label = risk?.Category switch
        {
            "cpu" => "CPU", "gpu" => "GPU", "storage" => "SSD", "battery" => "电池",
            "board" => "主板", "memory" => "内存", _ => "模块"
        };
        primary.Text = risk is null ? missing > 0 ? "温度传感器失联" : "温度概览" : $"{label}   {risk.Value:F1} °C";
        var missingLabel = missing > 0 ? $" · {missing} 项失联" : "";
        secondary.Text = risk is null ? missing > 0 ? "打开详情查看失联传感器" : "等待温升趋势，或在详情设置观察阈值"
            : risk.Category == "storage" ? $"{risk.Label}{missingLabel}\n{risk.Device} · {risk.Name}"
            : $"{risk.Label} · {risk.Name}" + missingLabel;
        modules.Text = string.Join("  ", new[] { ("cpu", "CPU"), ("gpu", "GPU"), ("storage", "SSD"), ("battery", "电池") }
            .Select(g => $"{g.Item2} {Module(capture, g.Item1)}"));
    }
    static string Module(Capture capture, string category)
    {
        var value = capture.Sensors.Where(x => x.Category == category && x.Type == "temperature").Select(x => x.Value).Max();
        return value.HasValue ? $"{value:F0}°" : "—";
    }
    void Notify(Alert alert)
    {
        if (exiting || floating.IsDisposed) return;
        try
        {
            floating.BeginInvoke(() =>
            {
                if (exiting) return;
                tray.ShowBalloonTip(5000, alert.Kind switch
                {
                    "missing" => "温度读数中断", "rise" => "异常温升", "smart" => "磁盘 SMART 严重警告",
                    "throttle" => alert.Severity == 2 ? "硬件热降频" : "软件热降频",
                    _ => alert.Severity == 2 ? "严重温度告警" : "持续高温预警"
                }, $"{(monitor.Demo ? "[演示] " : "")}{alert.Name}  {(alert.Value.HasValue ?
                    alert.Kind == "smart" ? $"0x{(int)alert.Value:X}" :
                    alert.Kind == "throttle" ? "驱动已报告温度限速" : $"{alert.Value:F1} °C" : "不可用")}",
                    alert.Severity == 2 ? ToolTipIcon.Error : ToolTipIcon.Warning);
                if (monitor.Options.Sound) System.Media.SystemSounds.Exclamation.Play();
            });
        }
        catch (InvalidOperationException) when (exiting || floating.IsDisposed) { }
    }
    void Exit()
    {
        if (exiting) return;
        exiting = true;
        stopping.Cancel();
        timer.Stop();
        tray.Visible = false;
        floating.Close();
        ExitThread();
    }
    public void RequestExit()
    {
        if (!exiting) floating.BeginInvoke(Exit);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing && !disposed)
        {
            disposed = true;
            exiting = true;
            stopping.Cancel();
            monitor.Notification -= Notify;
            SystemEvents.PowerModeChanged -= PowerChanged;
            SystemEvents.DisplaySettingsChanged -= DisplayChanged;
            timer.Dispose();
            tray.ContextMenuStrip?.Dispose();
            tray.Dispose();
            floating.Dispose();
            stopping.Dispose();
        }
        base.Dispose(disposing);
    }
}
