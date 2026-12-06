using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Data.Sqlite;

sealed class LocalWeb : IDisposable
{
    readonly WebApplication app;
    readonly string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    public string Url { get; }
    public event Action? ExitRequested;
    public LocalWeb(MonitorService monitor)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ApplicationName = typeof(LocalWeb).Assembly.FullName });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Listen(IPAddress.Loopback, 0);
            server.Limits.MaxRequestBodySize = 256 * 1024;
            server.AddServerHeader = false;
        });
        app = builder.Build();
        app.Use(async (context, next) =>
        {
            var host = context.Request.Host;
            var origin = context.Request.Headers.Origin.ToString();
            if (host.Host != "127.0.0.1" || host.Port != context.Connection.LocalPort ||
                origin.Length > 0 && origin != $"http://127.0.0.1:{context.Connection.LocalPort}" ||
                context.Request.Headers["Sec-Fetch-Site"] is { Count: > 0 } fetch && fetch.ToString() == "cross-site")
            {
                context.Response.StatusCode = 403;
                return;
            }
            var headers = context.Response.Headers;
            headers.CacheControl = "no-store";
            headers.XContentTypeOptions = "nosniff";
            headers["Referrer-Policy"] = "no-referrer";
            headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
            try { await next(); }
            catch (Exception ex) when (!context.Response.HasStarted &&
                ex is SqliteException or UnauthorizedAccessException or IOException)
            {
                context.Response.Headers.Remove("Content-Disposition");
                context.Response.ContentLength = null;
                await Results.Problem("本地历史或设置文件暂时不可访问，实时数据可继续刷新。",
                    statusCode: StatusCodes.Status503ServiceUnavailable).ExecuteAsync(context);
            }
        });
        app.MapGet("/", () => Results.Content(Resource("index.html").Replace("__SESSION__", token), "text/html; charset=utf-8"));
        app.MapGet("/app.js", () => Results.Content(Resource("app.js"), "text/javascript; charset=utf-8"));
        app.MapGet("/style.css", () => Results.Content(Resource("style.css"), "text/css; charset=utf-8"));
        app.MapGet("/health", () => Results.Text("ThermalWatch/1"));
        app.MapGet("/api/health", () => new { version = "1.0.0", startedAt = monitor.Started, state = monitor.Current().State, demo = monitor.Demo });
        app.MapGet("/api/snapshot", monitor.Snapshot);
        app.MapGet("/api/sensors", monitor.Snapshot);
        app.MapGet("/api/devices", () =>
        {
            var current = monitor.Current();
            var fresh = current.State == "running";
            return new { machine = monitor.Machine, state = current.State,
                diskInventoryCheckedAt = monitor.Demo ? null : (long?)WindowsTelemetry.DiskInventoryCheckedAt,
                coverage = current.Capture?.Sensors.GroupBy(s => s.Category).Select(g => new { category = g.Key,
                    available = fresh ? g.Count(s => s.Value.HasValue) : 0, total = g.Count(),
                    temperatures = fresh ? g.Count(s => s.Type == "temperature" && s.Value.HasValue) : 0 }) };
        });
        app.MapGet("/api/config", () => monitor.Options);
        app.MapGet("/api/alerts", () => monitor.Store.Alerts());
        app.MapGet("/api/events", () => monitor.Demo ? DemoDiagnostics() : Diagnose(WindowsTelemetry.Events));
        var inventory = new SemaphoreSlim(1, 1);
        app.MapGet("/api/inventory", async () =>
        {
            if (monitor.Demo) return DemoDiagnostics();
            if (!await inventory.WaitAsync(0)) return Results.Conflict(new { error = "正在读取设备清单" });
            try
            {
                try { return Results.Ok(await Task.Run(WindowsTelemetry.Inventory)); }
                catch (Exception ex) { return Results.Problem(ex.Message); }
            }
            finally { inventory.Release(); }
        });
        app.MapPut("/api/config", (HttpContext context, Options options) =>
        {
            if (!Authorized(context)) return Results.StatusCode(403);
            var error = monitor.Configure(options);
            return error is null ? Results.Ok(options) : Results.BadRequest(new { error });
        });
        app.MapPost("/api/pause", (HttpContext context, bool value) =>
        {
            if (!Authorized(context)) return Results.StatusCode(403);
            monitor.Pause(value);
            return Results.NoContent();
        });
        app.MapPost("/api/stop", (HttpContext context) =>
        {
            if (!Authorized(context)) return Results.StatusCode(403);
            context.Response.OnCompleted(() =>
            {
                ExitRequested?.Invoke();
                return Task.CompletedTask;
            });
            return Results.NoContent();
        });
        app.MapGet("/api/history/sensors", () => monitor.Store.RecordedSensors());
        app.MapGet("/api/history/daily", (string sensorId, long from, long to) =>
        {
            if (!ValidRange(sensorId, from, to) || to - from > 31L * 86400000 ||
                to >= new DateTimeOffset(9999, 12, 30, 0, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds())
                return Results.BadRequest(new { error = "请选择至多 31 天的有效统计范围" });
            try { return Results.Ok(monitor.Store.ByDay(sensorId, from, to, TimeZoneInfo.Local)); }
            catch (ArgumentOutOfRangeException) { return Results.BadRequest(new { error = "每日统计最多查询 31 个日历日" }); }
        });
        app.MapGet("/api/history", (string sensorId, long from, long to) => ValidRange(sensorId, from, to)
            ? Results.Ok(new { points = monitor.Store.History(sensorId, from, to, false).ToArray(), summary = monitor.Store.Summary(sensorId, from, to) })
            : Results.BadRequest(new { error = "请选择有效的传感器和时间区间" }));
        app.MapGet("/api/export", (string sensorId, long from, long to) =>
        {
            if (!ValidRange(sensorId, from, to)) return Results.BadRequest();
            return Results.Stream(async stream =>
            {
                using var points = monitor.Store.History(sensorId, from, to, true).GetEnumerator();
                var hasPoint = points.MoveNext();
                await using var writer = new StreamWriter(stream, new UTF8Encoding(true), leaveOpen: true);
                await writer.WriteLineAsync("timestamp_utc,min,max,average,valid_samples,quality");
                while (hasPoint)
                {
                    var point = points.Current;
                    await writer.WriteLineAsync(FormattableString.Invariant(
                        $"{DateTimeOffset.FromUnixTimeMilliseconds(point.Time):O},{point.Min},{point.Max},{point.Avg},{point.Count},{point.Quality}"));
                    hasPoint = points.MoveNext();
                }
            }, "text/csv; charset=utf-8", "thermal-history.csv");
        });
        app.StartAsync().GetAwaiter().GetResult();
        Url = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single() + "/";
    }
    static IResult DemoDiagnostics() => Results.BadRequest(new { error = "演示模式使用模拟数据，实际设备诊断仅在正常监控模式可用。" });
    static IResult Diagnose(Func<object> query)
    {
        try { return Results.Ok(query()); }
        catch (Exception ex) { return Results.Problem(ex.Message); }
    }
    bool Authorized(HttpContext context) => CryptographicOperations.FixedTimeEquals(
        Encoding.UTF8.GetBytes(context.Request.Headers["X-Monitor-Token"].ToString()), Encoding.UTF8.GetBytes(token));
    static bool ValidRange(string id, long from, long to) => id.Length is > 0 and <= 300 &&
        from >= 0 && to >= from && to <= 253402300799999 && to - from <= 731L * 86400000;
    static string Resource(string name)
    {
        using var stream = typeof(LocalWeb).Assembly.GetManifestResourceStream($"ThermalWatch.web.{name}")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
    public void Dispose()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try { app.StopAsync(timeout.Token).GetAwaiter().GetResult(); }
        finally { app.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }
}


