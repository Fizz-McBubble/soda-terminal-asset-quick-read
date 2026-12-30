using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Net.Sockets;
using System.Text.Json;
namespace Soda.AssetQuickRead;

internal static class Program
{
    internal const int Port = 50609;
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal static string JobRoot => Path.Combine(new Soda.Installation.ManagedInstallLocation(Soda.Installation.ManagedInstallLocation.QuickRead).Root, "jobs");
    internal static async Task<int> Main(string[] args)
    {
        var protocolLaunch = false;
        try
        {
            // Build-time readback of the compiled verifier. No runtime files,
            // host, game process or driver are opened by this command.
            if (args.SequenceEqual(new[] { "--runtime-identity" }))
            {
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    schemaVersion = 1,
                    bridgeVersion = LaunchIdentity.Version,
                    runtime = Security.Pinned,
                    captureStarted = false,
                    serviceStarted = false
                }, Json));
                return 0;
            }
            if (args.SequenceEqual(new[] { "--self-test" })) return await SelfTests.Run();
            if (args.SequenceEqual(new[] { "--failure-self-test" })) return await CaptureFailureSelfTests.Run();
            if (args.Length == 2 && args[0] == "--capture-worker" && Guid.TryParseExact(args[1], "D", out var id))
                return await CaptureWorker.Run(id);
            protocolLaunch = args.Length == 2 && args[0] == "--protocol" && LaunchIdentity.ValidUri(args[1]);
            if (args.Length != 0 && !args.SequenceEqual(new[] { "--serve" }) && !protocolLaunch) return 64;
            return await RunHost(Port, LaunchIdentity.PipeName, "Local\\SodaTerminal.AssetQuickRead.50609", protocolLaunch);
        }
        catch (Exception error) when (args.SequenceEqual(new[] { "--failure-self-test" }))
        {
            Console.Error.WriteLine("failure_self_test_failed:" + error.GetType().Name + ":" + error.Message);
            return 1;
        }
        catch (Exception error) when (args.SequenceEqual(new[] { "--self-test" }))
        {
            Console.Error.WriteLine("self_test_failed:" + error.GetType().Name + ":" + error.Message);
            return 1;
        }
        catch { Console.Error.WriteLine("bridge_start_failed"); if (protocolLaunch) LaunchIdentity.ShowLaunchFailure(); return 1; }
    }
    // Isolated options are reachable only from the synthetic --self-test path.
    internal static async Task<int> RunHost(int port, string pipeName, string mutexName, bool protocolLaunch = false, bool healthOnly = false, CancellationToken cancellation = default, int[]? isolatedCandidates = null)
    {
        using var instance = new Mutex(true, mutexName, out var created);
        if (isolatedCandidates is not null && (!healthOnly || port == Port ||
            !pipeName.StartsWith("SodaTerminal.AssetQuickRead.HostSelfTest.", StringComparison.Ordinal) ||
            !mutexName.StartsWith("Local\\SodaTerminal.AssetQuickRead.HostSelfTest.", StringComparison.Ordinal) ||
            isolatedCandidates.Length is < 1 or > 3 || isolatedCandidates[0] != port ||
            isolatedCandidates.Any(candidate => candidate is < 1024 or > 65535 || ServiceReadiness.ServicePorts.Contains(candidate))))
            throw new InvalidOperationException("isolated_host_candidates_required");
        var candidates = isolatedCandidates ?? ServiceReadiness.CandidatePorts(port);
        if (!created)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            wait.CancelAfter(TimeSpan.FromSeconds(8));
            while (!wait.IsCancellationRequested)
            {
                foreach (var candidate in candidates)
                    if (await LaunchIdentity.TrustedExisting(candidate, pipeName)) return 0;
                try { await Task.Delay(150, wait.Token); } catch (OperationCanceledException) { break; }
            }
            Console.Error.WriteLine("asset_quick_read_identity_unavailable");
            if (protocolLaunch) LaunchIdentity.ShowLaunchFailure();
            return ServiceReadiness.IdentityUnavailableExitCode;
        }
        var bindFailures = new List<SocketError>();
        foreach (var candidate in candidates)
        {
            try { return await Serve(candidate, pipeName, healthOnly, cancellation); }
            catch (BindUnavailableException error)
            {
                Console.Error.WriteLine($"asset_quick_read_bind_failed:{candidate}:{error.Code}");
                bindFailures.Add(error.Code);
            }
        }
        Console.Error.WriteLine("asset_quick_read_bind_unavailable");
        if (protocolLaunch) LaunchIdentity.ShowLaunchFailure();
        return BindFailureExitCode(bindFailures);
    }
    internal static int BindFailureExitCode(IReadOnlyList<SocketError> failures) => failures.Count == 0 ? ServiceReadiness.LegacyUnavailableExitCode
        : failures.All(code => code == SocketError.AddressAlreadyInUse) ? ServiceReadiness.PortConflictExitCode
        : failures.All(code => code == SocketError.AccessDenied) ? ServiceReadiness.AddressUnavailableExitCode
        : ServiceReadiness.LegacyUnavailableExitCode;
    private static bool IsBindFailure(Exception error) => BindCode(error) is SocketError.AddressAlreadyInUse or SocketError.AccessDenied;
    private sealed class BindUnavailableException(SocketError code, Exception inner) : IOException("local_service_bind_unavailable", inner)
    { internal SocketError Code { get; } = code; }
    private static SocketError? BindCode(Exception error)
    {
        for (Exception? current = error; current is not null; current = current.InnerException)
            if (current is SocketException socket) return socket.SocketErrorCode;
        return null;
    }
    private static async Task<int> Serve(int port, string pipeName, bool healthOnly, CancellationToken cancellation)
    {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [], ContentRootPath = AppContext.BaseDirectory });
            builder.Configuration.Sources.Clear();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options =>
            {
                options.Listen(System.Net.IPAddress.Loopback, port);
                options.Limits.MaxRequestBodySize = Security.BodyLimit;
                options.Limits.MaxConcurrentConnections = 64;
                options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            });
            await using var app = builder.Build();
            var bridge = new BridgeService(new ElevatedLauncher());
            app.Run(context => healthOnly && context.Request.Path != "/health" ? RejectTestCapture(context) : Handle(context, bridge));
            using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; shutdown.Cancel(); };
            try { await app.StartAsync(shutdown.Token); }
            catch (Exception error) when (IsBindFailure(error)) { throw new BindUnavailableException(BindCode(error)!.Value, error); }
            Console.WriteLine($"Soda Asset Quick Read {LaunchIdentity.Version} listening on 127.0.0.1:{port}; capture requires an explicit browser start and UAC.");
            var identityServer = LaunchIdentity.IdentityServer(shutdown.Token, pipeName);
            var idle = bridge.Lifetime.WatchAsync(bridge.HasLiveWork, shutdown);
            try { await app.WaitForShutdownAsync(shutdown.Token); }
            finally
            {
                shutdown.Cancel(); bridge.StopOwnedJobs();
                await idle;
                await app.StopAsync();
                try { await identityServer; } catch (OperationCanceledException) { }
            }
            return 0;
    }
    private static Task RejectTestCapture(HttpContext context)
    {
        context.Response.StatusCode = 403;
        return context.Response.WriteAsJsonAsync(new { error = new { code = "self_test_health_only" } });
    }
    internal static async Task Handle(HttpContext context, BridgeService bridge)
    {
        // Health probes never renew a session. Kestrel drains them on shutdown.
        bool tracked = context.Request.Path != "/health" && context.Request.Method != "OPTIONS";
        if (tracked && !bridge.Lifetime.TryEnter()) { context.Response.StatusCode = 503; return; }
        try { await ServeRequest(context, bridge); }
        finally { if (tracked) bridge.Lifetime.Leave(); }
    }
    private static async Task ServeRequest(HttpContext context, BridgeService bridge)
    {
        var req = context.Request; var res = context.Response;
        Reply? delivered = null;
        try
        {
            var origin = req.Headers.ContainsKey("Origin") ? req.Headers["Origin"].ToString() : null;
            if (!Security.ValidHost(req.Headers.Host.ToString())) throw new ApiFault(403, "host_rejected");
            if (origin is not null && !Security.ValidOrigin(origin)) throw new ApiFault(403, "origin_rejected");
            if (Security.ValidOrigin(origin))
            {
                res.Headers["Access-Control-Allow-Origin"] = origin;
                res.Headers["Vary"] = "Origin";
                res.Headers["Access-Control-Allow-Private-Network"] = "true";
            }
            res.Headers["Cache-Control"] = "no-store";
            res.Headers["X-Content-Type-Options"] = "nosniff";
            if (req.Method == "OPTIONS")
            {
                if (!Security.ValidOrigin(origin) || req.Headers["Access-Control-Request-Method"].ToString() is not ("GET" or "POST")) throw new ApiFault(403, "preflight_rejected");
                var headers = req.Headers["Access-Control-Request-Headers"].ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                if (headers.Any(x => !x.Equals("authorization", StringComparison.OrdinalIgnoreCase) && !x.Equals("content-type", StringComparison.OrdinalIgnoreCase))) throw new ApiFault(403, "preflight_headers_rejected");
                res.Headers["Access-Control-Allow-Headers"] = "Authorization, Content-Type";
                res.Headers["Access-Control-Allow-Methods"] = "GET, POST, OPTIONS";
                res.StatusCode = 204; return;
            }
            if (req.Method is not ("GET" or "POST")) throw new ApiFault(405, "method_rejected");
            if (req.QueryString.HasValue || context.Features.Get<IHttpRequestFeature>()?.RawTarget?.Contains('%') == true) throw new ApiFault(400, "query_or_encoding_rejected");
            byte[] body = [];
            if (req.Method == "POST")
            {
                if (req.ContentType?.Split(';')[0].Trim() != "application/json") throw new ApiFault(415, "json_required");
                if (req.ContentLength is null or < 0 or > Security.BodyLimit) throw new ApiFault(413, "body_limit");
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                using var stream = new MemoryStream();
                var buffer = new byte[1024]; int count;
                while ((count = await req.Body.ReadAsync(buffer, timeout.Token)) != 0)
                {
                    if (stream.Length + count > Security.BodyLimit) throw new ApiFault(413, "body_limit");
                    stream.Write(buffer, 0, count);
                }
                body = stream.ToArray();
            }
            else if (req.ContentLength > 0 || req.Headers.ContainsKey("Transfer-Encoding")) throw new ApiFault(400, "get_body_rejected");
            var reply = await bridge.Dispatch(req.Method, req.Path.Value!, origin, req.Headers["Authorization"], body);
            res.StatusCode = reply.Status;
            await Write(res, reply.Body);
            delivered = reply;
        }
        catch (ApiFault error) { res.StatusCode = error.Status; await Write(res, new { error = new { code = error.Code } }); }
        catch (OperationCanceledException) { res.StatusCode = 408; await Write(res, new { error = new { code = "body_timeout" } }); }
        catch { res.StatusCode = 500; try { await Write(res, new { error = new { code = "bridge_request_failed" } }); } catch { } }
        finally
        {
            await res.CompleteAsync();
            if (!context.RequestAborted.IsCancellationRequested)
            {
                if (delivered?.Result is { } result) bridge.ResultDelivered(result);
                else if (delivered?.OfferedJob is { } id) bridge.Lifetime.Offer(id);
            }
        }
    }
    private static async Task Write(HttpResponse response, object value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        response.ContentType = "application/json; charset=utf-8";
        response.ContentLength = bytes.Length;
        await response.Body.WriteAsync(bytes);
    }
}
internal sealed class ApiFault(int status, string code, string? candidateStatus = null, int? candidateIssueCount = null, string? candidateIssueGroup = null) : Exception(code)
{
    internal int Status { get; } = status;
    internal string Code { get; } = code;
    internal string? CandidateStatus { get; } = candidateStatus;
    internal int? CandidateIssueCount { get; } = candidateIssueCount;
    internal string? CandidateIssueGroup { get; } = candidateIssueGroup;
}
internal sealed record Reply(int Status, object Body, Job? Result = null, Guid? OfferedJob = null);
