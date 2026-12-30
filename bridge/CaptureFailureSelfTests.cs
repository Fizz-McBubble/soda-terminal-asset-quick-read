using System.Text.Json;
namespace Soda.AssetQuickRead;

internal static class CaptureFailureSelfTests
{
    private static int checks;
    private static void Check(bool condition, string name) { if (!condition) throw new Exception("failure_diagnostic_test_failed:" + name); checks++; }
    private sealed class FakeLauncher : IWorkerLauncher { public Task<WorkerObservation> Start(Guid id, string directory, CancellationToken observation) => Task.FromResult(WorkerObservation.Unknown); }
    private sealed class FailedLauncher(int native) : IWorkerLauncher
    {
        internal int Native => native;
        public Task<WorkerObservation> Start(Guid id, string directory, CancellationToken observation) => Task.FromException<WorkerObservation>(new System.ComponentModel.Win32Exception(native));
    }
    private static async Task<int> ReplyStatus(Func<Task<Reply>> action)
    {
        try { return (await action()).Status; }
        catch (ApiFault error) { return error.Status; }
    }
    private sealed class WorkerClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Now.UtcTicks;
    }

    private sealed class ObservedLauncher : IWorkerLauncher
    {
        internal readonly TaskCompletionSource<WorkerObservation> Outcome = new();
        internal CancellationToken Observation;
        public Task<WorkerObservation> Start(Guid id, string directory, CancellationToken observation)
        {
            Observation = observation;
            return Outcome.Task;
        }
    }

    private static async Task CheckWorkerLifecycle(string root, string client)
    {
        const string origin = "http://127.0.0.1:5173";
        var body = JsonSerializer.SerializeToUtf8Bytes(new { clientDirectory = client, targetAccountId = "synthetic", riskAcknowledged = true });
        foreach (var scenario in new[] { "no_progress", "stale_start", "stale_capture", "received", "error", "contention",
            "unknown", "late_uac", "capture_timeout", "timeout_exit", "cancel", "shutdown", "cancel_failed", "cancel_pending" })
        {
            var jobs = Path.Combine(root, scenario);
            var clock = new WorkerClock();
            var launcher = new ObservedLauncher();
            var service = new BridgeService(launcher, jobs, true, clock);
            var pair = JsonSerializer.SerializeToElement((await service.Dispatch("POST", "/connect", origin, null, "{}"u8.ToArray())).Body, Program.Json);
            var auth = "Bearer " + pair.GetProperty("token").GetString();
            var started = JsonSerializer.SerializeToElement((await service.Dispatch("POST", "/jobs", origin, auth, body)).Body, Program.Json);
            var id = started.GetProperty("jobId").GetGuid();
            var directory = Security.JobDirectory(id, jobs);
            var route = "/jobs/" + id;
            async Task<JsonElement> Poll() => JsonSerializer.SerializeToElement((await service.Dispatch("GET", route, origin, auth, [])).Body, Program.Json);
            async Task<bool> Is(string state, string? code = null)
            {
                var result = await Poll();
                return result.GetProperty("state").GetString() == state && result.GetProperty("code").GetString() == code;
            }
            var capturing = scenario is "stale_capture" or "capture_timeout";
            if (scenario == "late_uac") clock.Now = clock.Now.AddSeconds(299);
            if (scenario != "no_progress")
                CaptureWorker.WriteProgress(directory, capturing ? new("capturing", "capture", null, clock.Now) : new("starting", "public_metadata", null));
            Check(await Is(capturing ? "capturing" : "starting"), "pending_" + scenario);
            switch (scenario)
            {
                case "received":
                    Security.WriteNew(Path.Combine(directory, "asset-snapshot.json"), SelfTests.Fixture());
                    CaptureWorker.WriteProgress(directory, new("received", "complete", "response_semantics_unverified", ChildExitCode: 2));
                    launcher.Outcome.SetResult(WorkerObservation.Exited);
                    Check(await Is("received", "response_semantics_unverified") && (await Poll()).GetProperty("candidateAvailable").GetBoolean(),
                        "exit_preserves_received");
                    break;
                case "error":
                case "contention":
                    CaptureWorker.WriteProgress(directory, new("error", "driver", "capture_open_failed", NativeErrorCode: 577));
                    launcher.Outcome.SetResult(WorkerObservation.Exited);
                    if (scenario == "contention")
                    {
                        using var held = File.Open(Path.Combine(directory, "progress.json"), FileMode.Open, FileAccess.Read, FileShare.None);
                        Check(await Is("starting"), "exit_retries_contended_progress");
                    }
                    Check(await Is("error", "capture_open_failed"), "exit_preserves_native_failure_" + scenario);
                    break;
                case "unknown":
                case "late_uac":
                case "capture_timeout":
                case "timeout_exit":
                    if (scenario != "timeout_exit") launcher.Outcome.SetResult(WorkerObservation.Unknown);
                    clock.Now = clock.Now.AddSeconds(capturing ? 194 : scenario == "late_uac" ? 3 : 299);
                    Check(await Is(capturing ? "capturing" : "starting"), "no_handle_not_exit_" + scenario);
                    clock.Now = clock.Now.AddSeconds(scenario == "late_uac" ? 90 : 2);
                    var timeoutCode = capturing ? "worker_completion_timeout" : "worker_start_timeout";
                    Check(await Is("error", timeoutCode), "bounded_fallback_" + scenario);
                    await ExpectFault(() => service.Dispatch("POST", "/jobs", origin, auth, body), 409, "capture_already_active");
                    if (scenario == "timeout_exit")
                    {
                        var retry = service.Dispatch("POST", route + "/cancel", origin, auth, "{}"u8.ToArray());
                        Check(!retry.IsCompleted, "timeout_not_cancel_confirmation");
                        launcher.Outcome.SetResult(WorkerObservation.Exited);
                        Check((await retry).Status == 200, "timeout_exit_releases_cancel");
                    }
                    else if (scenario == "late_uac")
                        CaptureWorker.WriteProgress(directory, new("error", "preflight", "worker_request_expired"));
                    else if (capturing)
                    {
                        CaptureWorker.WriteProgress(directory, new("error", "capture", "capture_receive_failed"));
                        await ExpectFault(() => service.Dispatch("POST", "/jobs", origin, auth, body), 409, "capture_already_active");
                        CaptureWorker.WriteProgress(directory, new("received", "complete", "response_semantics_unverified", ChildExitCode: 2));
                    }
                    else CaptureWorker.WriteProgress(directory, new("stopped", "cancel", "cancelled"));
                    Check((await service.Dispatch("POST", "/jobs", origin, auth, body)).Status == 202, "timeout_releases_after_exit_" + scenario);
                    Check(await Is("error", timeoutCode) && !(await Poll()).GetProperty("candidateAvailable").GetBoolean(),
                        "late_exit_preserves_timeout_" + scenario);
                    await ExpectFault(() => service.Dispatch("GET", route + "/result", origin, auth, []), 409, "candidate_not_available");
                    break;
                case "cancel_failed":
                    // A directory at the marker path denies CreateNew and cannot signal the worker.
                    Directory.CreateDirectory(Path.Combine(directory, "cancel"));
                    await ExpectFault(() => service.Dispatch("POST", route + "/cancel", origin, auth, "{}"u8.ToArray()),
                        409, "cancel_handler_unavailable");
                    Check(!launcher.Observation.IsCancellationRequested && await Is("starting"), "stop_write_failure_retains_observation");
                    Check(await ReplyStatus(() => service.Dispatch("POST", "/jobs", origin, auth, body)) == 409, "stop_failure_holds_slot");
                    launcher.Outcome.SetResult(WorkerObservation.Exited);
                    break;
                case "cancel_pending":
                    launcher.Outcome.SetResult(WorkerObservation.Unknown);
                    Security.WriteNew(Path.Combine(directory, "cancel"), new { stop = true });
                    await ExpectFault(() => service.Dispatch("POST", route + "/cancel", origin, auth, "{}"u8.ToArray()),
                        409, "cancel_pending");
                    Check(await Is("starting", "cancel_pending"), "missing_handle_not_cancel_confirmation");
                    clock.Now = clock.Now.AddMinutes(10);
                    Check(!service.Lifetime.TryStop(service.HasLiveWork), "unconfirmed_cancel_prevents_idle_exit");
                    Check(await ReplyStatus(() => service.Dispatch("POST", "/jobs", origin, auth, body)) == 409,
                        "pending_cancel_holds_slot");
                    var again = service.Dispatch("POST", route + "/cancel", origin, auth, "{}"u8.ToArray());
                    Security.WriteNew(Path.Combine(directory, "asset-snapshot.json"), SelfTests.Fixture());
                    CaptureWorker.WriteProgress(directory, new("received", "complete", "response_semantics_unverified", ChildExitCode: 2));
                    Check((await again).Status == 200 && await Is("stopped", "cancelled"), "late_snapshot_confirms_exit_only");
                    Check(await ReplyStatus(() => service.Dispatch("GET", route + "/result", origin, auth, [])) == 409,
                        "late_snapshot_never_available");
                    Check(!service.Lifetime.TryStop(service.HasLiveWork), "confirmed_stop_delivery_window");
                    clock.Now = clock.Now.AddSeconds(8);
                    Check(service.Lifetime.TryStop(service.HasLiveWork), "confirmed_stop_idle_exit");
                    break;
                case "cancel":
                    var stop = service.Dispatch("POST", route + "/cancel", origin, auth, "{}"u8.ToArray());
                    Check(!launcher.Observation.IsCancellationRequested && !stop.IsCompleted, "keep_observation_until_exit");
                    launcher.Outcome.SetResult(WorkerObservation.Exited);
                    Check((await stop).Status == 200 && await Is("stopped", "cancelled"), "late_exit_keeps_cancelled");
                    break;
                case "shutdown":
                    service.StopOwnedJobs();
                    Check(launcher.Observation.IsCancellationRequested, "stop_releases_observation_" + scenario);
                    launcher.Outcome.SetResult(WorkerObservation.Exited);
                    break;
                default:
                    launcher.Outcome.SetResult(WorkerObservation.Exited);
                    Check(await Is("error", "worker_failed") && await Is("error", "worker_failed"), "exit_without_terminal_" + scenario);
                    Check((await Poll()).GetProperty("diagnostics").ValueKind == JsonValueKind.Null, "exit_not_capture_child_" + scenario);
                    Check(await ReplyStatus(() => service.Dispatch("POST", "/jobs", origin, auth, body)) == 202, "orphan_releases_busy_" + scenario);
                    break;
            }
            service.StopOwnedJobs();
        }
    }

    private static async Task ExpectFault(Func<Task<Reply>> request, int status, string code)
    {
        try { await request(); }
        catch (ApiFault e) { Check(e.Status == status && e.Code == code, code); return; }
        throw new Exception("missing_fault:" + code);
    }

    private static async Task CheckJobHistory(string root, string client)
    {
        const string origin = "http://127.0.0.1:5173";
        var jobs = Path.Combine(root, "history");
        var service = new BridgeService(new FakeLauncher(), jobs, true);
        var pair = JsonSerializer.SerializeToElement((await service.Dispatch("POST", "/connect", origin, null, "{}"u8.ToArray())).Body, Program.Json);
        var auth = "Bearer " + pair.GetProperty("token").GetString();
        var body = JsonSerializer.SerializeToUtf8Bytes(new { clientDirectory = client, targetAccountId = "synthetic", riskAcknowledged = true });
        Task<Reply> Start() => service.Dispatch("POST", "/jobs", origin, auth, body);
        var first = JsonSerializer.SerializeToElement((await Start()).Body, Program.Json).GetProperty("jobId").GetGuid();
        var directory = Security.JobDirectory(first, jobs);
        var snapshot = Path.Combine(directory, "asset-snapshot.json");
        Security.WriteNew(snapshot, SelfTests.Fixture());
        CaptureWorker.WriteProgress(directory, new("received", "complete", "response_semantics_unverified", ChildExitCode: 2));
        var route = "/jobs/" + first + "/result";
        Check((await service.Dispatch("GET", route, origin, auth, [])).Status == 200, "original_candidate_readable");
        // Simulate a stale on-disk status for a completed task. It must not block unrelated launches.
        CaptureWorker.WriteProgress(directory, new("starting", "uac", null));
        for (int i = 1; i < 64; i++)
        {
            var started = JsonSerializer.SerializeToElement((await Start()).Body, Program.Json);
            var dir = Security.JobDirectory(started.GetProperty("jobId").GetGuid(), jobs);
            CaptureWorker.WriteProgress(dir, new("stopped", "cancel", "cancelled"));
        }
        await ExpectFault(Start, 429, "job_limit_restart_bridge");
        CaptureWorker.WriteProgress(directory, new("received", "complete", "response_semantics_unverified", ChildExitCode: 2));
        Check((await service.Dispatch("GET", route, origin, auth, [])).Status == 200, "limit_preserves_results");
        File.WriteAllText(snapshot, JsonSerializer.Serialize(SelfTests.Fixture(all: false)));
        await ExpectFault(() => service.Dispatch("GET", route, origin, auth, []), 409, "candidate_not_available");
        service.StopOwnedJobs();
    }

    private sealed class PartialResponse : MemoryStream
    {
        internal readonly TaskCompletionSource Began = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Continue = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken token = default)
        {
            await base.WriteAsync(bytes[..1], token);
            Began.TrySetResult();
            await Continue.Task.WaitAsync(TimeSpan.FromSeconds(5), token);
            await base.WriteAsync(bytes[1..], token);
        }
    }

    private static async Task CheckIdleExit(string root, string client)
    {
        const string origin = "http://127.0.0.1:5173";
        var clock = new WorkerClock();
        var idle = new BridgeService(new FakeLauncher(), root, true, clock);
        clock.Now = clock.Now.AddSeconds(89);
        var health = await idle.Dispatch("GET", "/health", null, null, []);
        Check(JsonSerializer.SerializeToElement(health.Body, Program.Json).GetProperty("capabilities")
            .EnumerateArray().Any(item => item.GetString() == "idle_exit"), "idle_exit_capability");
        Check(!idle.Lifetime.TryStop(idle.HasLiveWork), "startup_grace");
        clock.Now = clock.Now.AddSeconds(1);
        Check(idle.Lifetime.TryStop(idle.HasLiveWork) && !idle.Lifetime.TryEnter(), "health_probe_does_not_renew");

        foreach (var scenario in new[] { "idle", "uncollected", "success", "parallel", "aborted", "partial", "failure", "offer", "late_edition" })
        {
            var jobs = Path.Combine(root, "idle-" + scenario);
            var bridge = new BridgeService(scenario == "failure" ? new FailedLauncher(1223) : new FakeLauncher(), jobs, true, clock);
            bool Exits() => bridge.Lifetime.TryStop(bridge.HasLiveWork);
            async Task<string> Connect() =>
                "Bearer " + JsonSerializer.SerializeToElement((await bridge.Dispatch("POST", "/connect", origin, null,
                    "{}"u8.ToArray())).Body, Program.Json).GetProperty("token").GetString();
            var auth = await Connect();
            clock.Now = clock.Now.AddSeconds(89);
            Check(!Exits(), "pairing_grace_" + scenario);
            if (scenario == "idle")
            {
                clock.Now = clock.Now.AddSeconds(1);
                Check(Exits(), "connected_no_job_exits");
                continue;
            }
            var body = JsonSerializer.SerializeToUtf8Bytes(new { clientDirectory = client, targetAccountId = "synthetic", riskAcknowledged = true });
            var job = await bridge.Dispatch("POST", "/jobs", origin, auth, body);
            var id = JsonSerializer.SerializeToElement(job.Body, Program.Json).GetProperty("jobId").GetGuid();
            var directory = Security.JobDirectory(id, jobs);
            if (scenario == "failure")
            {
                Check(JsonSerializer.SerializeToElement(job.Body, Program.Json).GetProperty("state").GetString() == "error",
                    "synthetic_launch_declined");
                Check(!Exits(), "failed_job_reply_retained");
                clock.Now = clock.Now.AddSeconds(8);
                Check(Exits(), "failed_job_exits");
                continue;
            }
            clock.Now = clock.Now.AddMinutes(2);
            Check(!Exits(), "live_job_outlasts_idle_deadline_" + scenario);
            Security.WriteNew(Path.Combine(directory, "asset-snapshot.json"), SelfTests.Fixture());
            CaptureWorker.WriteProgress(directory, new("received", "complete", "response_semantics_unverified", ChildExitCode: 2));
            Check(!Exits(), "uncollected_result_held_" + scenario);
            clock.Now = clock.Now.AddSeconds(scenario == "aborted" ? 10 : 119);
            Check(!Exits(), "result_window_" + scenario);
            if (scenario == "uncollected")
            {
                clock.Now = clock.Now.AddSeconds(1);
                Check(Exits(), "uncollected_result_eventually_exits");
                continue;
            }
            if (scenario == "parallel") await Connect();
            Microsoft.AspNetCore.Http.DefaultHttpContext Request(string suffix)
            {
                var request = new Microsoft.AspNetCore.Http.DefaultHttpContext();
                request.Request.Method = "GET";
                request.Request.Path = "/jobs/" + id + suffix;
                request.Request.Headers.Host = "127.0.0.1:50609";
                request.Request.Headers.Origin = origin;
                request.Request.Headers.Authorization = auth;
                request.Response.Body = new MemoryStream();
                return request;
            }
            if (scenario == "offer")
            {
                await Program.Handle(Request(""), bridge);
                clock.Now = clock.Now.AddSeconds(2);
                Check(!Exits(), "late_status_allows_followup_GET");
                await Program.Handle(Request(""), bridge);
                clock.Now = clock.Now.AddSeconds(6);
                Check(Exits(), "status_does_not_extend_indefinitely");
                continue;
            }
            var http = Request("/result");
            if (scenario == "aborted") http.RequestAborted = new CancellationToken(true);
            if (scenario == "partial")
            {
                using var stream = new PartialResponse();
                http.Response.Body = stream;
                var send = Program.Handle(http, bridge);
                await stream.Began.Task.WaitAsync(TimeSpan.FromSeconds(5));
                clock.Now = clock.Now.AddSeconds(30);
                Check(stream.Length == 1 && !Exits(), "partial_response_prevents_shutdown");
                stream.Continue.SetResult();
                await send;
                http.Response.Body = new MemoryStream(stream.ToArray());
            }
            else await Program.Handle(http, bridge);
            if (scenario == "late_edition")
                await bridge.Dispatch("POST", "/client-edition", origin, auth,
                    JsonSerializer.SerializeToUtf8Bytes(new { clientDirectory = client }));
            Check(http.Response.StatusCode == 200 && http.Response.Body.Length > 0, "synthetic_result_sent_" + scenario);
            clock.Now = clock.Now.AddSeconds(7);
            if (scenario == "aborted")
            {
                clock.Now = clock.Now.AddSeconds(1);
                Check(!Exits(), "aborted_response_does_not_confirm_handoff");
                clock.Now = clock.Now.AddSeconds(102);
                Check(Exits(), "aborted_response_idle_bound");
                continue;
            }
            Check(!Exits(), "result_handoff_grace_" + scenario);
            clock.Now = clock.Now.AddSeconds(1);
            if (scenario == "parallel")
            {
                Check(!Exits(), "other_tab_protected");
                clock.Now = clock.Now.AddSeconds(82);
            }
            Check(Exits(), "delivered_result_exits_" + scenario);
        }
    }

    internal static async Task<int> Run()
    {
        var root = Path.Combine(AppContext.BaseDirectory, "failure-self-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var initial = new Progress("starting", "public_metadata", null);
        var missing = Path.Combine(root, "no-candidate.json");
        foreach (var code in CaptureFailureDetails.Codes)
        {
            var filename = code.StartsWith("protocol_", StringComparison.Ordinal) && code != "protocol_data_invalid" ? ":nap.json" : code.StartsWith("driver_", StringComparison.Ordinal) ? ":WinDivert.dll" : "";
            var parsed = CaptureWorker.OnStderr("error:" + code + filename, initial);
            Check(parsed.Code == code && parsed.State == "error" && CaptureWorker.SafeCode(parsed.Code), "native_code_" + code);
            Check(CaptureWorker.Finish(1, parsed, missing, false).Code == code, "native_code_survives_finish_" + code);
        }
        foreach (var pair in new[] { ("protocol_file_missing", "manifest.json"), ("protocol_hash_mismatch", "datamine.json"), ("protocol_hash_mismatch", "nap.json"), ("driver_file_missing", "WinDivert.dll"), ("driver_hash_mismatch", "WinDivert64.sys") })
            Check(CaptureWorker.OnStderr("error:" + pair.Item1 + ":" + pair.Item2, initial).Code == pair.Item1, "fixed_filename");
        foreach (var prefix in new[] { "capture_open_failed", "capture_receive_failed" })
        {
            foreach (uint value in new uint[] { 0, 5, 577, 4294967295 })
            {
                var progress = CaptureWorker.OnStderr("error:" + prefix + "_win32:" + value, initial);
                Check(progress.Code == prefix && progress.NativeErrorCode == value, "win32_uint");
                Check(CaptureWorker.OnStderr("error:" + prefix, progress) == progress, "generic_does_not_erase_win32");
                Check(CaptureWorker.OnStderr("status:waiting_for_normal_game_login", progress) == progress, "status_does_not_erase_failure");
                Check(CaptureWorker.Finish(unchecked((int)0xC0000005), progress, missing, false) is { Code: var saved, ChildExitCode: 0xC0000005, NativeErrorCode: var savedNative } && saved == prefix && savedNative == value, "windows_exit_unsigned");
            }
        }
        foreach (var input in new[] { "error:capture_open_failed_win32:4294967296", "error:capture_open_failed_win32:-1", "error:capture_open_failed_win32:+1", "error:capture_open_failed_win32: 5", "error:capture_open_failed_win32:5\nprivate", "error:capture_open_failed_win32:00000000005", "error:protocol_file_missing:C:\\private\\nap.json", "error:protocol_file_missing:../nap.json", "error:protocol_file_missing:nap.json:private", "error:driver_hash_mismatch:nap.json", "error:public_private_account", "error:unknown_failure", "error:capture_open_failed:anything", "private seed arbitrary stderr" })
            Check(CaptureWorker.OnStderr(input, initial) == initial, "untrusted_stderr_discarded");
        Check(CaptureWorker.Finish(-1, initial, missing, false) is { Code: "capture_child_failed", ChildExitCode: uint.MaxValue }, "unknown_exit_diagnostic");
        Check(CaptureWorker.Finish(1, new("error", "driver", "capture_open_failed", NativeErrorCode: 5), missing, true).Code == "cancelled", "cancel_priority");
        var candidate = Path.Combine(root, "candidate.json"); Security.WriteNew(candidate, SelfTests.Fixture());
        foreach (var exit in new[] { 0, 2 })
        {
            Check(CaptureWorker.Finish(exit, initial, candidate, false) is { State: "received", Code: "response_semantics_unverified", ChildExitCode: var receivedExit, CandidateStatus: "response_semantics_unverified", CandidateIssueCount: 0 } && receivedExit == (uint)exit, "candidate_preserved");
            Check(CaptureWorker.Finish(exit, new("error", "capture", "capture_receive_failed", NativeErrorCode: 5), candidate, false) is { Code: "capture_receive_failed", NativeErrorCode: 5 }, "candidate_does_not_hide_known_failure");
        }
        var validationIssues = Enumerable.Range(0, 150).Select(index => (object)new { code = "private_issue_" + index }).ToArray();
        var invalidCandidate = Path.Combine(root, "validation-failed.json"); Security.WriteNew(invalidCandidate, SelfTests.Fixture("validation_failed", issues: validationIssues, stopReason: "capture_failed"));
        var validationFailure = CaptureWorker.Finish(2, initial, invalidCandidate, false);
        Check(validationFailure is { State: "error", Phase: "validation", Code: "candidate_validation_issues", CandidateStatus: "validation_failed", CandidateIssueCount: 100 }, "validation_issues_classified_and_bounded");
        Check(!JsonSerializer.Serialize(validationFailure, Program.Json).Contains("private_issue_", StringComparison.Ordinal), "validation_issue_bodies_not_forwarded");
        var openFailure = new Progress("error", "driver", "capture_open_failed", NativeErrorCode: 1450);
        Check(CaptureWorker.Finish(2, openFailure, invalidCandidate, false) is { Code: "capture_open_failed", NativeErrorCode: 1450, CandidateStatus: null }, "open_failure_precedes_validation");
        var fieldInvalid = Path.Combine(root, "field-invalid.json");
        Security.WriteNew(fieldInvalid, SelfTests.Fixture("validation_failed", issues: [new { code = "wrong_wire_type", asset = "disc", field = "level" }], stopReason: "capture_failed"));
        Check(CaptureWorker.Finish(2, initial, fieldInvalid, false) is { Code: "candidate_schema_invalid", CandidateStatus: "validation_failed", CandidateIssueCount: 1 }, "field_invalid_classified");
        var identityIntegrity = Path.Combine(root, "identity-integrity.json");
        Security.WriteNew(identityIntegrity, SelfTests.Fixture("validation_failed", issues: [new { code = "missing_or_duplicate_instance_id", asset = "disc", field = "uid" }], stopReason: "capture_failed"));
        Check(CaptureWorker.Finish(2, initial, identityIntegrity, false) is { Code: "candidate_validation_issues", CandidateStatus: "validation_failed", CandidateIssueCount: 1 }, "identity_integrity_classified");
        var missingIssues = Path.Combine(root, "missing-issues.json"); Security.WriteNew(missingIssues, new { status = "validation_failed", stop_reason = "capture_failed" });
        Check(CaptureWorker.Finish(2, initial, missingIssues, false) is { Code: "candidate_schema_invalid", CandidateStatus: "validation_failed", CandidateIssueCount: null }, "incomplete_validation_shape_rejected");
        var incompleteCandidate = Path.Combine(root, "coverage-incomplete.json"); Security.WriteNew(incompleteCandidate, SelfTests.Fixture(all: false));
        Check(CaptureWorker.Finish(2, initial, incompleteCandidate, false) is { State: "error", Code: "candidate_coverage_incomplete", CandidateStatus: "response_semantics_unverified", CandidateIssueCount: 0 }, "coverage_failure_classified");
        var missingAssetBeforeField = Path.Combine(root, "coverage-and-field.json");
        Security.WriteNew(missingAssetBeforeField, SelfTests.Fixture("validation_failed", all: false, issues: [new { code = "wrong_wire_type", asset = "disc", field = "level" }], stopReason: "capture_failed"));
        Check(CaptureWorker.Finish(2, initial, missingAssetBeforeField, false) is { Code: "candidate_coverage_incomplete", CandidateStatus: "validation_failed", CandidateIssueCount: 1 }, "asset_coverage_error_priority");
        var unknownCandidate = Path.Combine(root, "unknown-status.json");
        const string privateStatus = "C:\\private\\arbitrary_status";
        Security.WriteNew(unknownCandidate, SelfTests.Fixture(privateStatus));
        var unknownFailure = CaptureWorker.Finish(2, initial, unknownCandidate, false);
        Check(unknownFailure is { State: "error", Code: "candidate_status_invalid", CandidateStatus: "unknown", CandidateIssueCount: 0 }, "unknown_status_collapsed");
        Check(!JsonSerializer.Serialize(unknownFailure, Program.Json).Contains(privateStatus, StringComparison.Ordinal), "raw_status_not_forwarded");
        var timedOutCandidate = Path.Combine(root, "timed-out.json"); Security.WriteNew(timedOutCandidate, SelfTests.Fixture("timed_out", stopReason: "timed_out"));
        Check(CaptureWorker.Finish(2, initial, timedOutCandidate, false) is { State: "timed_out", Code: "timed_out", CandidateStatus: "timed_out", CandidateIssueCount: 0 }, "timeout_classified");
        Check(CaptureFailureDetails.ChildStartFailure(new System.ComponentModel.Win32Exception(2), initial) is { Code: "capture_child_start_failed", NativeErrorCode: 2, Phase: "launch" }, "child_start_win32_failure");
        var old = JsonSerializer.Deserialize<Progress>("{\"state\":\"error\",\"phase\":\"public_metadata\",\"code\":\"public_query_http_rejected\"}", Program.Json)!;
        Check(old.NativeErrorCode is null && old.ChildExitCode is null && old.CandidateStatus is null && old.CandidateIssueCount is null && CaptureWorker.SafeCode(old.Code), "old_progress_json");
        Check(CaptureWorker.Finish(1, new("capturing", "capture", null, DateTimeOffset.UtcNow), missing, true) is { State: "stopped", Code: "cancelled", CandidateStatus: "cancelled" }, "cancel_classified");
        foreach (var code in new[] { "timed_out", "cancelled", "staged_for_field_review", "response_semantics_unverified", "candidate_size_invalid", "capture_already_active", "worker_launch_failed" })
            Check(CaptureWorker.SafeCode(code), "existing_bridge_code");
        Check(!CaptureWorker.SafeCode("arbitrary:123") && !CaptureWorker.SafeCode("private2"), "safe_code_not_widened");
        var client = Path.Combine(root, "client"); Directory.CreateDirectory(Path.Combine(client, "ZenlessZoneZero_Data"));
        File.WriteAllText(Path.Combine(client, "ZenlessZoneZero_Data", "resources.assets"), "synthetic fixture");
        const string origin = "http://127.0.0.1:5173";
        await CheckWorkerLifecycle(root, client);
        await CheckIdleExit(root, client);
        await CheckJobHistory(root, client);
        foreach (var launcher in new IWorkerLauncher[] { new FakeLauncher(), new FailedLauncher(5), new FailedLauncher(1223) })
        {
            var jobs = Path.Combine(root, Guid.NewGuid().ToString("N"));
            var service = new BridgeService(launcher, jobs, true);
            var pair = JsonSerializer.SerializeToElement((await service.Dispatch("POST", "/connect", origin, null, "{}"u8.ToArray())).Body, Program.Json);
            var auth = "Bearer " + pair.GetProperty("token").GetString();
            var body = JsonSerializer.SerializeToUtf8Bytes(new { clientDirectory = client, targetAccountId = "synthetic", riskAcknowledged = true }, Program.Json);
            var started = JsonSerializer.SerializeToElement((await service.Dispatch("POST", "/jobs", origin, auth, body)).Body, Program.Json);
            var id = started.GetProperty("jobId").GetGuid(); var route = "/jobs/" + id;
            if (launcher is FailedLauncher failedLauncher)
            {
                var failed = JsonSerializer.SerializeToElement((await service.Dispatch("GET", route, origin, auth, [])).Body, Program.Json);
                Check(failed.GetProperty("code").GetString() == (failedLauncher.Native == 1223 ? "uac_declined" : "worker_launch_failed"), "launch_error_retained");
                Check(failed.GetProperty("diagnostics").GetProperty("nativeErrorCode").GetUInt32() == (uint)failedLauncher.Native, "launch_win32_retained");
                Check(!failed.GetProperty("diagnostics").TryGetProperty("childExitCode", out _), "diagnostic_null_child_omitted");
            }
            else
            {
                var directory = Security.JobDirectory(id, jobs);
                var receivedCandidate = Path.Combine(directory, "asset-snapshot.json");
                CaptureWorker.WriteProgress(directory, new("received", "complete", "response_semantics_unverified", ChildExitCode: 2, CandidateStatus: "response_semantics_unverified", CandidateIssueCount: 0));
                var missingCandidate = JsonSerializer.SerializeToElement((await service.Dispatch("GET", route, origin, auth, [])).Body, Program.Json);
                Check(missingCandidate.GetProperty("state").GetString() == "starting" && missingCandidate.GetProperty("candidateAvailable").GetBoolean() == false, "missing_candidate_keeps_previous_safe_status");
                Security.WriteNew(receivedCandidate, SelfTests.Fixture());
                var received = JsonSerializer.SerializeToElement((await service.Dispatch("GET", route, origin, auth, [])).Body, Program.Json);
                Check(received.GetProperty("code").GetString() == "response_semantics_unverified" && received.GetProperty("candidateAvailable").GetBoolean(), "received_candidate_available");
                Check(received.GetProperty("diagnostics").GetProperty("candidateStatus").GetString() == "response_semantics_unverified" && received.GetProperty("diagnostics").GetProperty("candidateIssueCount").GetInt32() == 0, "received_candidate_evidence_roundtrip");
                Check(await ReplyStatus(() => service.Dispatch("GET", route + "/result", origin, auth, [])) == 200, "received_candidate_result");
                File.WriteAllText(receivedCandidate, JsonSerializer.Serialize(SelfTests.Fixture("validation_failed", issues: [new { code = "synthetic_issue" }], stopReason: "capture_failed"), Program.Json));
                var invalidReceived = JsonSerializer.SerializeToElement((await service.Dispatch("GET", route, origin, auth, [])).Body, Program.Json);
                Check(invalidReceived.GetProperty("state").GetString() == "error" && invalidReceived.GetProperty("code").GetString() == "candidate_validation_issues" && invalidReceived.GetProperty("candidateAvailable").GetBoolean() == false, "invalid_received_candidate_rejected");
                Check(invalidReceived.GetProperty("diagnostics").GetProperty("childExitCode").GetUInt32() == 2 && invalidReceived.GetProperty("diagnostics").GetProperty("candidateStatus").GetString() == "validation_failed" && invalidReceived.GetProperty("diagnostics").GetProperty("candidateIssueCount").GetInt32() == 1, "invalid_received_candidate_preserves_progress_evidence");
                Check(await ReplyStatus(() => service.Dispatch("GET", route + "/result", origin, auth, [])) == 409, "invalid_received_candidate_result_blocked");
                // A snapshot rejected during the second check must carry the same
                // coarse reason as one rejected by the worker. No issue bodies leave it.
                File.WriteAllText(receivedCandidate, File.ReadAllText(identityIntegrity));
                var recheck = JsonSerializer.SerializeToElement((await service.Dispatch("GET", route, origin, auth, [])).Body, Program.Json);
                Check(recheck.GetProperty("diagnostics").GetProperty("candidateIssueGroup").GetString() == "item_identity" &&
                    !recheck.GetProperty("candidateAvailable").GetBoolean(), "rechecked_identity_group");

                var cases = new (string? Group, string[] Codes)[]
                {
                    ("item_identity", ["missing_or_duplicate_instance_id"]),
                    ("agent_identity", ["missing_or_duplicate_agent_id"]),
                    ("engine_reference", ["missing_or_shared_engine_reference"]),
                    ("disc_reference", ["missing_or_shared_disc_reference"]),
                    ("equipped_slot", ["invalid_or_duplicate_equipped_slot", "equipped_slot_mismatch"]),
                    ("repeated_load", ["repeated_load_requires_scope_review"]),
                    ("session", ["handshake_not_observed"]),
                    ("session", ["ambiguous_session_seed"]),
                    ("incomplete", ["transport_or_decode_incomplete", "capture_direction_conflicts",
                        "capture_ip_packets_rejected", "capture_receive_failed", "capture_timer_failed"]),
                    ("multiple", ["missing_or_duplicate_agent_id", "equipped_slot_mismatch"]),
                    ("multiple", ["missing_or_shared_engine_reference", "invalid_slot"]),
                    (null, ["missing_or_shared_disc_reference", "unreviewed_code"]),
                    (null, Enumerable.Repeat("equipped_slot_mismatch", 101).ToArray())
                };
                var samples = new List<object>();
                foreach (var (group, codes) in cases)
                {
                    var fixture = Path.Combine(root, "issue-" + samples.Count + ".json");
                    Security.WriteNew(fixture, SelfTests.Fixture("validation_failed",
                        issues: codes.Select(code => (object)new { code, asset = "private_asset", field = "private_field" }).ToArray(),
                        stopReason: "capture_failed"));
                    var failure = CaptureWorker.Finish(2, initial, fixture, false);
                    Check(failure is { Code: "candidate_validation_issues", Phase: "validation", State: "error" } &&
                        failure.CandidateIssueGroup == group && failure.CandidateIssueCount == Math.Min(100, codes.Length), "bounded_issue_group");
                    CaptureWorker.WriteProgress(directory, failure);
                    var dto = JsonSerializer.SerializeToElement((await service.Dispatch("GET", route, origin, auth, [])).Body, Program.Json);
                    var details = dto.GetProperty("diagnostics");
                    Check((details.TryGetProperty("candidateIssueGroup", out var label) ? label.GetString() : null) == group &&
                        !dto.GetProperty("candidateAvailable").GetBoolean(), "issue_group_in_job");
                    Check(!details.GetRawText().Contains("private_") && !codes.Any(c => details.GetRawText().Contains(c)),
                        "no_raw_issue_data");
                    Check(await ReplyStatus(() => service.Dispatch("GET", route + "/result", origin, auth, [])) == 409,
                        "grouped_failure_result_blocked");
                    samples.Add(new { failure.State, failure.Phase, failure.Code, candidateAvailable = false, diagnostics = details });
                }
                Security.WriteNew(Path.Combine(root, "issue-groups.json"), samples);
                var validGroup = CaptureWorker.Finish(2, initial, identityIntegrity, false);
                foreach (var forged in new[] { validGroup with { CandidateIssueGroup = "private_group" },
                    validGroup with { CandidateIssueGroup = "multiple" }, validGroup with { CandidateIssueCount = 0 },
                    validGroup with { CandidateStatus = "unknown" }, validGroup with { State = "received" },
                    validGroup with { Phase = "complete" }, validGroup with { Code = "candidate_schema_invalid" } })
                {
                    File.WriteAllText(Path.Combine(directory, "progress.json"), JsonSerializer.Serialize(forged, Program.Json));
                    var refused = JsonSerializer.SerializeToElement((await service.Dispatch("GET", route, origin, auth, [])).Body, Program.Json);
                    Check(refused.GetProperty("code").GetString() == "progress_invalid" &&
                        refused.GetProperty("diagnostics").ValueKind == JsonValueKind.Null, "group_context_required");
                }
                var failed = CaptureWorker.Finish(unchecked((int)0xC0000005), CaptureWorker.OnStderr("error:capture_open_failed_win32:577", initial), missing, false);
                CaptureWorker.WriteProgress(directory, failed);
                var status = JsonSerializer.SerializeToElement((await service.Dispatch("GET", route, origin, auth, [])).Body, Program.Json);
                Check(status.GetProperty("code").GetString() == "capture_open_failed" && status.GetProperty("diagnostics").GetProperty("nativeErrorCode").GetUInt32() == 577 && status.GetProperty("diagnostics").GetProperty("childExitCode").GetUInt32() == 0xC0000005, "http_diagnostics_roundtrip");
                var issueFailure = CaptureWorker.Finish(2, initial, invalidCandidate, false);
                CaptureWorker.WriteProgress(directory, issueFailure);
                var issueStatus = JsonSerializer.SerializeToElement((await service.Dispatch("GET", route, origin, auth, [])).Body, Program.Json);
                Check(issueStatus.GetProperty("code").GetString() == "candidate_validation_issues" && issueStatus.GetProperty("candidateAvailable").GetBoolean() == false, "validation_issue_rejected_by_http");
                Check(issueStatus.GetProperty("diagnostics").GetProperty("candidateStatus").GetString() == "validation_failed" && issueStatus.GetProperty("diagnostics").GetProperty("candidateIssueCount").GetInt32() == 100, "validation_issue_http_evidence");
                Check(!issueStatus.GetRawText().Contains("private_issue_", StringComparison.Ordinal), "validation_issue_http_redacted");
                Check(await ReplyStatus(() => service.Dispatch("GET", route + "/result", origin, auth, [])) == 409, "validation_issue_result_blocked");
                CaptureWorker.WriteProgress(directory, CaptureWorker.Finish(2, initial, incompleteCandidate, false));
                var coverageStatus = JsonSerializer.SerializeToElement((await service.Dispatch("GET", route, origin, auth, [])).Body, Program.Json);
                Check(coverageStatus.GetProperty("code").GetString() == "candidate_coverage_incomplete" && coverageStatus.GetProperty("candidateAvailable").GetBoolean() == false, "coverage_failure_rejected_by_http");
                Check(await ReplyStatus(() => service.Dispatch("GET", route + "/result", origin, auth, [])) == 409, "coverage_failure_result_blocked");
                CaptureWorker.WriteProgress(directory, unknownFailure);
                var unknownStatus = JsonSerializer.SerializeToElement((await service.Dispatch("GET", route, origin, auth, [])).Body, Program.Json);
                Check(unknownStatus.GetProperty("code").GetString() == "candidate_status_invalid" && unknownStatus.GetProperty("diagnostics").GetProperty("candidateStatus").GetString() == "unknown", "unknown_status_http_collapsed");
                Check(!unknownStatus.GetRawText().Contains(privateStatus, StringComparison.Ordinal), "unknown_status_http_redacted");
                var path = Path.Combine(directory, "progress.json");
                foreach (var invalid in new[] { "{\"state\":\"error\",\"phase\":\"capture\",\"code\":\"capture_open_failed\",\"nativeErrorCode\":4294967296}", "{\"state\":\"error\",\"phase\":\"capture\",\"code\":\"capture_open_failed\",\"childExitCode\":-1}", "{\"state\":\"error\",\"phase\":\"capture\",\"code\":\"public_query_http_rejected\",\"nativeErrorCode\":5}", "{\"state\":\"error\",\"phase\":\"capture\",\"code\":\"capture_open_failed_win32:5\"}", "{\"state\":\"error\",\"phase\":\"validation\",\"code\":\"candidate_validation_issues\",\"candidateStatus\":\"private raw status\"}", "{\"state\":\"error\",\"phase\":\"validation\",\"code\":\"candidate_validation_issues\",\"candidateStatus\":\"validation_failed\",\"candidateIssueCount\":-1}", "{\"state\":\"error\",\"phase\":\"validation\",\"code\":\"candidate_validation_issues\",\"candidateStatus\":\"validation_failed\",\"candidateIssueCount\":101}", "{\"state\":\"error\",\"phase\":\"validation\",\"code\":\"candidate_validation_issues\",\"candidateIssueCount\":0}" })
                {
                    File.WriteAllText(path, invalid);
                    var rejected = JsonSerializer.SerializeToElement((await service.Dispatch("GET", route, origin, auth, [])).Body, Program.Json);
                    Check(rejected.GetProperty("code").GetString() == "progress_invalid" && rejected.GetProperty("diagnostics").ValueKind == JsonValueKind.Null, "malformed_progress_rejected");
                }
                File.WriteAllText(path, JsonSerializer.Serialize(old, Program.Json));
                var restored = JsonSerializer.SerializeToElement((await service.Dispatch("GET", route, origin, auth, [])).Body, Program.Json);
                Check(restored.GetProperty("code").GetString() == old.Code && restored.GetProperty("diagnostics").ValueKind == JsonValueKind.Null, "old_http_progress_restored");
            }
            service.StopOwnedJobs();
        }
        Console.WriteLine(JsonSerializer.Serialize(new { suite = "capture-failure-diagnostics", passed = checks, captureStarted = false, serviceStarted = false, uacRequested = false, externalNetworkRequests = 0 }, Program.Json));
        return 0;
    }
}
