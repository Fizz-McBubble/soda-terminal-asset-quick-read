using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Soda.Installation;
namespace Soda.AssetQuickRead;

internal enum WorkerObservation { Unknown, Exited }
internal enum CancellationState { None, Pending, Confirmed }
internal interface IWorkerLauncher { Task<WorkerObservation> Start(Guid id, string directory, CancellationToken observation); }
internal sealed class ElevatedLauncher : IWorkerLauncher
{
    public Task<WorkerObservation> Start(Guid id, string directory, CancellationToken observation) => Task.Run(async () =>
    {
        var self = Path.Combine(AppContext.BaseDirectory, "Soda.AssetQuickRead.Bridge.exe");
        if (!File.Exists(self)) throw new ApiFault(409, "bridge_apphost_missing");
        var info = new ProcessStartInfo(self) { UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory, WindowStyle = ProcessWindowStyle.Hidden };
        info.Arguments = "--capture-worker " + id.ToString("D");
        if (observation.IsCancellationRequested) return WorkerObservation.Unknown;
        using var process = Process.Start(info);
        // Shell elevation may succeed without returning a waitable handle.
        // Observe only our own launch. Never infer exit from lack of access.
        if (process is null) return WorkerObservation.Unknown;
        try
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(observation);
            wait.CancelAfter(TimeSpan.FromMinutes(5));
            await process.WaitForExitAsync(wait.Token);
            return WorkerObservation.Exited;
        }
        catch (Exception e) when (e is OperationCanceledException or InvalidOperationException
            or System.ComponentModel.Win32Exception or UnauthorizedAccessException or NotSupportedException)
        {
            return WorkerObservation.Unknown;
        }
    });
}
internal sealed record Pairing(string Origin, DateTimeOffset ExpiresAt);
internal sealed record WorkerRequest(string ClientDirectory, int ParentProcessId, long ParentStartTicks);
internal sealed record SafeCounts(int Discs = 0, int Engines = 0, int Agents = 0);
internal sealed record Progress(string State, string Phase, string? Code, DateTimeOffset? ReadyAt = null, SafeCounts? Counts = null, uint? NativeErrorCode = null, uint? ChildExitCode = null, string? CandidateStatus = null, int? CandidateIssueCount = null, string? CandidateIssueGroup = null);
internal sealed class Job(Guid id, string owner, string target, string directory, DateTimeOffset startedAt)
{
    internal readonly Guid Id = id;
    internal readonly string Owner = owner;
    internal readonly string Target = target;
    internal readonly string Directory = directory;
    internal readonly DateTimeOffset StartedAt = startedAt;
    internal CancellationTokenSource? Observation = new();
    internal bool WorkerExited;
    internal readonly GameLaunchHint LaunchHint = new();
    internal bool TerminalObserved;
    internal DateTimeOffset? FirstStartupProgress;
    internal Progress Progress = new("starting", "uac", null);
    internal CancellationState Cancellation;
    internal bool CancellationRequested => Cancellation != CancellationState.None;
    // A timeout ends the UI wait. The capture slot is held until the worker acknowledges exit.
    internal bool Active => Cancellation == CancellationState.Pending || Progress.State is "starting" or "capturing";
}
internal sealed class BridgeService(IWorkerLauncher launcher, string? testRoot = null, bool synthetic = false, TimeProvider? clock = null)
{
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    internal LoopbackLifetime Lifetime { get; } = new(clock);
    private object gate => Lifetime.Gate;
    private readonly Dictionary<string, Pairing> tokens = new(StringComparer.Ordinal);
    private readonly Dictionary<Guid, Job> jobs = new();
    internal async Task<Reply> Dispatch(string method, string path, string? origin, string? authorization, byte[] body)
    {
        if (method is not ("GET" or "POST")) throw new ApiFault(405, "method_rejected");
        if (path.Contains('?') || path.Contains('%')) throw new ApiFault(400, "query_or_encoding_rejected");
        if (origin is not null && !Security.ValidOrigin(origin)) throw new ApiFault(403, "origin_rejected");
        if (method == "GET" && path == "/health") return new(200, new { service = "soda-asset-quick-read", version = LaunchIdentity.Version, protocolVersion = 1, capabilities = new[] { "asset_snapshot", "explicit_uac_start", "cancel", "confirmed_cancel", "client_edition", "global_regions", "idle_exit" }, state = "idle" });
        if (!Security.ValidOrigin(origin)) throw new ApiFault(403, "origin_required");
        if (method == "POST" && path == "/connect")
        {
            Security.ParseObject(body);
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var expiry = DateTimeOffset.UtcNow.AddHours(2);
            lock (gate)
            {
                foreach (var expired in tokens.Where(t => t.Value.ExpiresAt <= DateTimeOffset.UtcNow).Select(t => t.Key).ToArray()) tokens.Remove(expired);
                if (tokens.Count >= 32) throw new ApiFault(429, "pairing_limit");
                tokens.Add(token, new(origin!, expiry));
                Lifetime.Paired(token);
            }
            return new(200, new { token, version = LaunchIdentity.Version, expiresAt = expiry });
        }
        var owner = Authenticate(origin!, authorization);
        if (method == "POST" && path == "/client-edition")
        {
            // Return one coarse label only. No filesystem probes, game access, job or elevation.
            var request = Security.ParseObject(body, "clientDirectory");
            if (!request.TryGetProperty("clientDirectory", out var input) || input.ValueKind != JsonValueKind.String)
                throw new ApiFault(400, "client_directory_required");
            var edition = ClientEdition.Identify(input.GetString());
            // A delayed edition probe from the preparation form must not
            // turn a completed read back into a 90-second idle connection.
            lock (gate)
                if (!jobs.Values.Any(job => job.Owner == owner)) Lifetime.Paired(owner);
            return new(200, new { edition, liveSupported = edition switch { "cn" => true, "global" => true, _ => (bool?)null } });
        }
        if (method == "POST" && path == "/jobs")
        {
            var payload = Security.ParseObject(body, "clientDirectory", "targetAccountId", "riskAcknowledged");
            if (!payload.TryGetProperty("riskAcknowledged", out var risk) || risk.ValueKind != JsonValueKind.True) throw new ApiFault(400, "risk_acknowledgement_required");
            if (!payload.TryGetProperty("targetAccountId", out var target) || target.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(target.GetString()) || target.GetString()!.Length > 160 || target.GetString()!.Any(char.IsControl)) throw new ApiFault(400, "target_account_required");
            if (!payload.TryGetProperty("clientDirectory", out var client) || client.ValueKind != JsonValueKind.String) throw new ApiFault(400, "client_directory_required");
            var clientDirectory = Security.ValidateClient(client.GetString());
            if (!synthetic) { Security.VerifyRuntime(Security.RuntimeDirectory); Security.RequireGameClosed(); }
            Job job;
            lock (gate)
            {
                // Starting another read must never reopen a previous account's snapshot.
                // Explicit status and result requests still revalidate their own files.
                foreach (var existing in jobs.Values)
                {
                    if (!existing.Active) continue;
                    Refresh(existing);
                    if (existing.Active) throw new ApiFault(409, "capture_already_active");
                }
                if (jobs.Count >= 64) throw new ApiFault(429, "job_limit_restart_bridge");
                var id = Guid.NewGuid(); var directory = Security.JobDirectory(id, testRoot);
                Directory.CreateDirectory(Path.GetDirectoryName(directory)!);
                Security.RejectLinks(Path.GetDirectoryName(directory)!);
                if (Directory.Exists(directory)) throw new ApiFault(409, "job_directory_exists");
                Directory.CreateDirectory(directory);
                Security.RejectLinks(directory);
                using var parent = Process.GetCurrentProcess();
                Security.WriteNew(Path.Combine(directory, "request.json"), new WorkerRequest(clientDirectory, Environment.ProcessId, parent.StartTime.ToUniversalTime().Ticks));
                job = new(id, owner, target.GetString()!, directory, time.GetUtcNow()); jobs.Add(id, job);
                Lifetime.Finish(owner);
            }
            _ = Launch(job);
            lock (gate) return new(202, Status(job));
        }
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length is < 2 or > 3 || parts[0] != "jobs" || !Guid.TryParseExact(parts[1], "D", out var jobId) || path != "/" + string.Join('/', parts)) throw new ApiFault(404, "route_not_found");
        Job owned;
        lock (gate)
        {
            if (!jobs.TryGetValue(jobId, out owned!)) throw new ApiFault(404, "job_not_found");
            if (owned.Owner != owner) throw new ApiFault(403, "job_not_owned");
            Refresh(owned);
            if (method == "GET" && parts.Length == 2)
                return new(200, Status(owned), OfferedJob: !owned.CancellationRequested &&
                    owned.Progress.State == "received" ? owned.Id : null);
            if (method == "POST" && parts.Length == 3 && parts[2] == "cancel")
            {
                Security.ParseObject(body);
                RequestCancellation(owned);
                if (!owned.Active) return new(200, Status(owned));
            }
            else if (method == "GET" && parts.Length == 3 && parts[2] == "result")
            {
                if (owned.CancellationRequested || owned.Progress.State != "received") throw new ApiFault(409, "candidate_not_available");
                var candidate = Snapshot.Read(Path.Combine(owned.Directory, "asset-snapshot.json"));
                return new(200, new { jobId = owned.Id, targetAccountId = owned.Target, snapshot = candidate.Document, sha256 = candidate.Sha256, capturedAt = candidate.CapturedAt }, owned);
            }
            else throw new ApiFault(405, "method_or_route_rejected");
        }
        // Older clients interpret every successful cancel response as a completed stop.
        // Wait outside the lock. A slow UAC prompt or missing handle is not proof of exit.
        for (var i = 0; i < 12; i++)
        {
            await Task.Delay(100);
            lock (gate)
            {
                Authenticate(origin!, authorization);
                Refresh(owned);
                if (!owned.Active) return new(200, Status(owned));
            }
        }
        throw new ApiFault(409, "cancel_pending");
    }
    private string Authenticate(string origin, string? authorization)
    {
        if (authorization is null || !authorization.StartsWith("Bearer ", StringComparison.Ordinal)) throw new ApiFault(401, "token_required");
        var token = authorization[7..];
        lock (gate)
            if (!tokens.TryGetValue(token, out var pair) || pair.Origin != origin || pair.ExpiresAt <= DateTimeOffset.UtcNow) throw new ApiFault(401, "token_invalid");
        return token;
    }
    private async Task Launch(Job job)
    {
        var observation = job.Observation!;
        try
        {
            var outcome = await launcher.Start(job.Id, job.Directory, observation.Token);
            lock (gate) job.WorkerExited = outcome == WorkerObservation.Exited;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            Failed(new("error", "uac", e.NativeErrorCode == 1223 ? "uac_declined" : "worker_launch_failed",
                NativeErrorCode: unchecked((uint)e.NativeErrorCode)));
        }
        catch (ApiFault e) { Failed(new("error", "launch", e.Code)); }
        catch { Failed(new("error", "launch", "worker_launch_failed")); }
        finally
        {
            lock (gate) job.Observation = null;
            observation.Dispose();
        }

        void Failed(Progress failure)
        {
            lock (gate)
                if (job.CancellationRequested) job.WorkerExited = true; // UAC failed before launch.
                else if (job.Progress is { State: "starting", Phase: "uac" })
                    job.Progress = failure;
        }
    }
    private void Refresh(Job job)
    {
        if (job.CancellationRequested)
        {
            if (job.Cancellation == CancellationState.Confirmed) return;
            var pending = job.Progress;
            var exited = job.WorkerExited || (ReadProgress(job) && ConfirmsCaptureExit(job.Progress));
            job.Progress = pending;
            if (!exited) return;
            job.Cancellation = CancellationState.Confirmed;
            // Keep the timeout diagnosis stable even after a late worker exit.
            if (pending.State != "error")
                job.Progress = new("stopped", "cancel", "cancelled", pending.ReadyAt, pending.Counts, CandidateStatus: "cancelled");
            return;
        }
        // Refresh runs under gate, as does the exit notification. Always read
        // the final atomic progress file before classifying an orphaned worker.
        var readable = ReadProgress(job);
        var progress = job.Progress;
        if (progress.State is not ("starting" or "capturing")) return;
        if (job.WorkerExited && readable)
        {
            job.Progress = new("error", progress.Phase == "uac" ? "launch" : progress.Phase,
                "worker_failed", progress.ReadyAt);
            return;
        }

        // The fallback must also cover a stale starting file or persistent
        // read contention when the elevated process could not be observed.
        var now = time.GetUtcNow();
        var capturing = progress.State == "capturing" && progress.ReadyAt.HasValue;
        if (capturing)
        {
            if (now - progress.ReadyAt!.Value <= TimeSpan.FromSeconds(195)) return;
        }
        else
        {
            // A late UAC acceptance still gets the worker's startup window.
            // Repeated copies of the same state must never reset this clock.
            if (progress.Phase != "uac") job.FirstStartupProgress ??= now;
            if (now - job.StartedAt <= TimeSpan.FromMinutes(5) ||
                job.FirstStartupProgress is { } first && now - first <= TimeSpan.FromSeconds(90)) return;
        }
        RequestCancellation(job);
        job.Progress = capturing ? new("error", "capture", "worker_completion_timeout")
            : new("error", "launch", "worker_start_timeout");
    }

    private static bool ConfirmsCaptureExit(Progress progress) => progress.State switch
    {
        // An expired request is rejected before spawning, including after delayed UAC.
        "error" when progress.Phase == "preflight" && progress.Code == "worker_request_expired" => true,
        "stopped" => true,
        "received" or "timed_out" or "error" => progress.ChildExitCode.HasValue,
        _ => false,
    };

    private static bool ReadProgress(Job job)
    {
        var path = Path.Combine(job.Directory, "progress.json");
        Progress? parsedProgress = null;
        try
        {
            Security.RejectLinks(path);
            if (new FileInfo(path).Length > 8192) throw new ApiFault(409, "progress_invalid");
            var progress = JsonSerializer.Deserialize<Progress>(File.ReadAllBytes(path), Program.Json) ?? throw new ApiFault(409, "progress_invalid");
            if (progress.State is not ("starting" or "capturing" or "received" or "timed_out" or "stopped" or "error") || !CaptureWorker.SafePhase(progress.Phase) || !CaptureWorker.SafeCode(progress.Code) || !CaptureFailureDetails.Valid(progress)) throw new ApiFault(409, "progress_invalid");
            parsedProgress = progress;
            // After cancellation, a late result can prove child exit but is never offered or read.
            if (progress.State == "received" && !job.CancellationRequested)
            {
                var candidate = Snapshot.Read(Path.Combine(job.Directory, "asset-snapshot.json"));
                progress = progress with { CandidateStatus = candidate.CandidateStatus, CandidateIssueCount = candidate.CandidateIssueCount };
            }
            job.Progress = progress;
        }
        catch (FileNotFoundException) when (parsedProgress is null) { return true; }
        catch (IOException) { return false; } // Retry contention or a pending candidate; do not invent a terminal.
        catch (ApiFault e)
        {
            job.Progress = parsedProgress is { } received
                ? new("error", "validation", e.Code, received.ReadyAt, NativeErrorCode: received.NativeErrorCode, ChildExitCode: received.ChildExitCode, CandidateStatus: e.CandidateStatus, CandidateIssueCount: e.CandidateIssueCount, CandidateIssueGroup: e.CandidateIssueGroup)
                : new("error", "validation", e.Code);
        }
        catch
        {
            job.Progress = parsedProgress is { } received
                ? new("error", "validation", "progress_invalid", received.ReadyAt, NativeErrorCode: received.NativeErrorCode, ChildExitCode: received.ChildExitCode)
                : new("error", "validation", "progress_invalid");
        }
        return true;
    }
    private object Status(Job job)
    {
        var ready = job.Progress.ReadyAt;
        var gameRunning = synthetic ? null : job.LaunchHint.Read(job.Progress, job.CancellationRequested, time.GetUtcNow());
        var diagnostics = job.Progress.NativeErrorCode is null && job.Progress.ChildExitCode is null && job.Progress.CandidateStatus is null && job.Progress.CandidateIssueCount is null
            ? null
            : new CaptureDiagnostics(job.Progress.NativeErrorCode, job.Progress.ChildExitCode, job.Progress.CandidateStatus, job.Progress.CandidateIssueCount, job.Progress.CandidateIssueGroup);
        return new { jobId = job.Id, targetAccountId = job.Target, state = job.Progress.State, phase = job.Progress.Phase, code = job.Progress.Code, startedAt = job.StartedAt, readyAt = ready, gameRunning, deadline = ready?.AddSeconds(180), remainingSeconds = ready is null ? (int?)null : Math.Max(0, (int)Math.Ceiling((ready.Value.AddSeconds(180) - DateTimeOffset.UtcNow).TotalSeconds)), counts = job.Progress.Counts ?? new SafeCounts(), diagnostics, candidateAvailable = !job.CancellationRequested && job.Progress.State == "received" };
    }
    private static void RequestCancellation(Job job)
    {
        if (!job.Active || job.CancellationRequested) return;
        var path = Path.Combine(job.Directory, "cancel");
        try { Security.WriteNew(path, new { stop = true }); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // The worker checks existence, so a duplicate request is safe.
            if (!File.Exists(path)) throw new ApiFault(409, "cancel_handler_unavailable");
        }
        job.Cancellation = CancellationState.Pending;
        job.Progress = new(job.Progress.State, "cancel", "cancel_pending", job.Progress.ReadyAt, job.Progress.Counts);
    }
    // Called under the task gate even if the original browser has gone away.
    // A timeout or a pending cancellation is not proof of worker termination.
    internal bool HasLiveWork()
    {
        foreach (var job in jobs.Values)
        {
            if (job.Active)
            {
                try { Refresh(job); }
                catch (ApiFault error) when (error.Code == "cancel_handler_unavailable") { return true; }
            }
            if (job.Active || job.Observation is not null) return true;
            if (job.TerminalObserved) continue;
            job.TerminalObserved = true;
            if (!job.CancellationRequested && job.Progress.State == "received")
                Lifetime.Hold(job.Id, LoopbackLifetime.AwaitingResult);
            else Lifetime.Finish(job.Id);
        }
        return false;
    }

    internal void ResultDelivered(Job job)
    {
        lock (gate)
        {
            job.TerminalObserved = true;
            Lifetime.Finish(job.Id);
        }
    }

    internal void StopOwnedJobs()
    {
        lock (gate)
        {
            foreach (var job in jobs.Values)
            {
                try { RequestCancellation(job); }
                catch (ApiFault e) when (e.Code == "cancel_handler_unavailable") { /* Worker also observes parent exit. */ }
                job.Observation?.Cancel();
            }
            tokens.Clear();
        }
    }
}
