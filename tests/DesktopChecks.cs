using System.Reflection;
using System.Runtime.InteropServices;

static class DesktopChecks
{
    [StructLayout(LayoutKind.Sequential)]
    struct IconIdentifier
    {
        public uint Size;
        public IntPtr Window;
        public uint Id;
        public Guid Guid;
    }
    [StructLayout(LayoutKind.Sequential)]
    struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("shell32.dll")]
    static extern int Shell_NotifyIconGetRect(in IconIdentifier identifier, out NativeRect location);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    static T Field<T>(object instance, string name) => (T)(instance.GetType()
        .GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(instance)
        ?? throw new InvalidOperationException($"Missing test field {name}."));

    public static async Task Run()
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var folder = Directory.CreateTempSubdirectory("ThermalWatch-tray-check-").FullName;
                using var monitor = new MonitorService(folder, true);
                using var web = new LocalWeb(monitor);
                using var desktop = new Desktop(monitor, web.Url, "ThermalWatch.TrayCheck." + Guid.NewGuid().ToString("N"),
                    folder, background: true);
                var floating = Field<Form>(desktop, "floating");
                var tray = Field<NotifyIcon>(desktop, "tray");
                var menu = tray.ContextMenuStrip!;
                Exception? menuError = null;
                var stoppedThroughMenu = false;
                floating.BeginInvoke(async () =>
                {
                    try
                    {
                        var native = Field<NativeWindow>(tray, "_window");
                        var icon = new IconIdentifier { Size = (uint)Marshal.SizeOf<IconIdentifier>(),
                            Window = native.Handle, Id = Field<uint>(tray, "_id") };
                        var rectStatus = Shell_NotifyIconGetRect(icon, out var rectangle);
                        Require(rectStatus >= 0 && rectangle.Right > rectangle.Left && rectangle.Bottom > rectangle.Top,
                            $"Windows did not report a registered notification icon (HRESULT 0x{rectStatus:X8}).");
                        Console.WriteLine($"Shell recognised notification icon {icon.Id}.");
                        // NotifyIcon registers WM_USER+1024 as its callback message. Deliver the same
                        // right-button release event Windows uses, without moving the user's pointer.
                        Require(PostMessage(icon.Window, 0x800, (IntPtr)icon.Id, (IntPtr)0x205), "Could not post shell-style right click.");
                        await WaitFor(() => menu.Visible, "The tray callback did not open the context menu.");
                        await WaitFor(() => monitor.Current().State == "running", "No live demo capture.");

                        Pick("隐藏悬浮窗");
                        Require(!floating.Visible && monitor.Current().State == "running", "Hiding must leave collection active.");
                        Pick("显示悬浮窗");
                        Require(floating.Visible && floating.TopMost, "Show must restore the topmost overlay.");
                        Pick("暂停采集");
                        Require(monitor.Current() is { State: "paused", Risk: null }, "Pause must withhold live risk.");
                        Pick("继续采集");
                        await WaitFor(() => monitor.Current().State == "running", "Tray resume did not restore live collection.");
                        var lastCapture = monitor.Current().Capture!.Time;
                        Pick("重新探测传感器");
                        await WaitFor(() => monitor.Current() is { State: "running", Capture.Time: var at } && at > lastCapture,
                            "Tray redetection did not publish a new capture.");
                        var balloonShown = false;
                        tray.BalloonTipShown += (_, _) => balloonShown = true;
                        Require(monitor.Configure(new Options(Interval: 2, Rules: new() { ["demo/cpu"] = new(40, 45, 0, 0) })) is null,
                            "Could not stage a demonstration alert.");
                        await WaitFor(() => monitor.Current().Active.Any(a => a.Severity == 2), "No severe demonstration alert.");
                        await WaitFor(() => tray.Icon?.Handle == System.Drawing.SystemIcons.Error.Handle,
                            "Severe alarm did not update the tray icon.");
                        for (var attempt = 0; attempt < 25 && !balloonShown; attempt++) await Task.Delay(100);
                        Console.WriteLine($"Windows reported demonstration notification shown: {balloonShown}.");
                        stoppedThroughMenu = true;
                        Pick("退出");
                    }
                    catch (Exception ex)
                    {
                        menuError = ex;
                        desktop.RequestExit();
                    }
                });
                System.Windows.Forms.Application.Run(desktop);
                if (menuError is not null) throw new InvalidOperationException("Tray integration failed.", menuError);
                Require(stoppedThroughMenu && !tray.Visible, "The tray Exit command must end the message loop and hide the icon.");
                Console.WriteLine("Passed: shell registration and callback, hide/show, pause/resume, rescan, and tray exit.");
                completed.SetResult();

                void Pick(string text)
                {
                    var action = menu.Items.OfType<ToolStripMenuItem>().Single(item => item.Text == text);
                    action.PerformClick();
                    if (menu.Visible) menu.Hide();
                }
            }
            catch (Exception ex) { completed.TrySetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(35));
        thread.Join();
    }

    static async Task WaitFor(Func<bool> ready, string error)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (ready()) return;
            await Task.Delay(60);
        }
        throw new InvalidOperationException(error);
    }
    static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
