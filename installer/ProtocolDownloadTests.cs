using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Soda.AssetQuickRead.Setup;

internal static class ProtocolDownloadTests
{
    internal static int RunStandalone(string archivePath, string testRoot, string evidencePath)
    {
        var tempDir = Path.Combine(Path.GetFullPath(testRoot), "soda-protocol-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(tempDir);
            if (new FileInfo(archivePath).Length != ProtocolDownload.ArchiveSize)
                throw new IOException("protocol_download_size_mismatch");
            var archiveBytes = File.ReadAllBytes(archivePath);
            var manifestPin = ProtocolDownload.PinnedFile("manifest.json");
            using var manifest = ProtocolFallbackScope.ExtractAndVerifyEntry(archiveBytes, manifestPin, CancellationToken.None);
            var passed = Run(tempDir, manifest.ToArray(), archiveBytes);
            var report = new
            {
                suite = "asset-quick-read-protocol-download",
                passed,
                syntheticRoot = tempDir,
                archiveVerified = true,
                exitCode = 0
            };
            var fullEvidencePath = Path.GetFullPath(evidencePath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullEvidencePath)!);
            File.WriteAllText(fullEvidencePath, JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true }));
            return 0;
        }
        catch (Exception ex)
        {
            var fullEvidencePath = Path.GetFullPath(evidencePath);
            Directory.CreateDirectory(Path.GetDirectoryName(fullEvidencePath)!);
            File.WriteAllText(fullEvidencePath, JsonSerializer.Serialize(new { suite = "asset-quick-read-protocol-download", error = ex.ToString(), exitCode = 1 }, new JsonSerializerOptions { WriteIndented = true }));
            return 1;
        }
        // Retain this explicitly located synthetic input/evidence for owner review.
        // Retirement uses the existing approved cleanup entry, never a test-run deletion.
    }

    internal static int Run(string root, byte[] bytes, byte[]? archiveBytes = null)
    {
        Directory.CreateDirectory(root);
        var pin = new CatalogFile("runtime/assets/manifest.json", bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)), true);
        ProtocolDownload.Url(pin); // Tests require the actual pinned bytes, never a relaxed allowlist.
        int passed = 0, requests = 0;
        void Check(bool value, string name) { if (!value) throw new Exception(name); Interlocked.Increment(ref passed); }
        var unpacking = new PayloadWait();
        Check(!unpacking.Expired(TimeSpan.FromSeconds(95), 0, 1024) &&
              !unpacking.Expired(TimeSpan.FromSeconds(175), 0, 2048) &&
              !unpacking.Expired(TimeSpan.FromSeconds(280), 128, 2048), "uninstaller_before_archive_counts_as_progress");
        Check(unpacking.Expired(TimeSpan.FromSeconds(400), 128, 2048), "unchanged_stub_cannot_reset_timeout");
        var slowSetup = new PayloadWait();
        Check(!slowSetup.Expired(TimeSpan.FromSeconds(100), 1024) &&
              !slowSetup.Expired(TimeSpan.FromSeconds(185), 2048), "payload_progress_past_old_cutoff");
        Check(slowSetup.Expired(TimeSpan.FromSeconds(305), 2048), "payload_stall_is_bounded");
        Check(new PayloadWait().Expired(TimeSpan.FromMinutes(10), 8192), "payload_total_bound");
        Check(new PayloadWait().Expired(TimeSpan.FromSeconds(120), 0), "payload_never_started");
        var signalDir = Path.Combine(root, "signals");
        Directory.CreateDirectory(signalDir);
        File.WriteAllText(Path.Combine(signalDir, "ready"), "ready");
        PayloadWait.UntilReady(signalDir, default).GetAwaiter().GetResult();
        File.WriteAllText(Path.Combine(signalDir, "failed"), "failed");
        try { PayloadWait.UntilReady(signalDir, default).GetAwaiter().GetResult(); throw new Exception("payload_failed_accepted"); }
        catch (PayloadExtractionFailed error) when (InstallerDiagnostics.Code(error) == "offline_payload_unavailable") { passed++; }
        try { PayloadWait.UntilReady(signalDir, new CancellationToken(true)).GetAwaiter().GetResult(); throw new Exception("payload_cancel_ignored"); }
        catch (OperationCanceledException) { passed++; }
        using var lockedSource = typeof(ProtocolDownloadTests).Assembly.GetManifestResourceStream("protocol-source.json")!;
        var descriptor = JsonNode.Parse(lockedSource)!.AsObject();
        var expectedCommit = descriptor["commit"]!.GetValue<string>();
        descriptor["repository"] = "https://github.com/example/soda-schema";
        using (var alternate = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(descriptor)))
        {
            var origin = ProtocolDownload.ReadOrigin(alternate);
            Check(origin.Repository == "example/soda-schema" && origin.Commit == expectedCommit &&
                origin.Files[pin.Path] == (pin.Size, pin.Sha256), "alternate_build_time_source_preserves_asset_pins");
        }
        descriptor["repository"] = "https://github.com/example/../other";
        using (var unsafeOrigin = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(descriptor)))
        {
            try { ProtocolDownload.ReadOrigin(unsafeOrigin); throw new Exception("unsafe_protocol_origin_accepted"); }
            catch (IOException e) when (e.Message == "protocol_source_rejected") { passed++; }
        }
        var budget = new DownloadBudget(TimeSpan.FromMilliseconds(60), TimeSpan.FromMilliseconds(60), TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(1));
        HttpClient Client(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) => new(new Fake(respond));
        HttpResponseMessage Good() => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        Stream Open(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond, CancellationToken token = default, Action<string, string>? status = null, ProtocolFallbackScope? fallbackScope = null)
            => ProtocolDownload.Open(pin, token, status, () => Client(respond), budget, fallbackScope: fallbackScope);

        void Refuses(Func<Stream> operation, string code, string name, int count = 6)
        {
            requests = 0;
            try { using var ignored = operation(); throw new Exception(name + "_did_not_throw"); }
            catch (IOException e) { if (!(e.Message == code && requests == count)) throw new Exception($"{name}: msg expected '{code}', got '{e.Message}'; reqs expected {count}, got {requests}"); passed++; }
        }

        var seen = new List<string>();
        using (var stream = Open((request, _) =>
        {
            requests++;
            if (requests == 1) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            Check(request.Headers.Accept.ToString() == "application/vnd.github.raw+json", "official_contents_accept");
            Check(request.RequestUri!.Query == "?ref=" + expectedCommit, "fixed_commit");
            return Task.FromResult(Good());
        }, status: (source, code) => seen.Add(source + ":" + code)))
            Check(stream.Length == bytes.Length && requests == 2, "bounded_fallback_success");
        Check(seen.Contains("github_raw:protocol_download_failed_http_403") && seen.Contains("github_contents:verified"), "source_stage_codes");

        requests = 0;
        using (var stream = Open(async (_, token) => { requests++; if (requests == 1) await Task.Delay(Timeout.Infinite, token); return Good(); }))
            Check(requests == 2 && stream.Length == bytes.Length, "header_timeout_then_fallback");

        requests = 0;
        using (var stream = Open((_, _) => { requests++; if (requests < 3) throw new HttpRequestException("private secret"); return Task.FromResult(Good()); }))
            Check(requests == 3, "transient_connection_retry_round");

        // When all sources fail, raw (2) + contents (2) + archive (2) = 6 requests
        Refuses(() => Open((req, _) =>
        {
            requests++;
            var payload = new byte[req.RequestUri?.AbsoluteUri == ProtocolDownload.ArchiveUrl ? ProtocolDownload.ArchiveSize : bytes.Length];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        }), "protocol_download_hash_mismatch", "corrupt_both_sources_rejected");

        Refuses(() => Open((req, _) =>
        {
            requests++;
            var payload = new byte[req.RequestUri?.AbsoluteUri == ProtocolDownload.ArchiveUrl ? ProtocolDownload.ArchiveSize + 1 : bytes.Length + 1];
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(payload) });
        }), "protocol_download_size_mismatch", "declared_size_rejected");

        Refuses(() => Open((req, _) =>
        {
            requests++;
            var s = req.RequestUri?.AbsoluteUri == ProtocolDownload.ArchiveUrl ? new Slow(new byte[ProtocolDownload.ArchiveSize], 0, truncate: true) : new Slow(bytes, 0, truncate: true);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(s) });
        }), "protocol_download_incomplete", "undeclared_incomplete_rejected");

        Refuses(() => Open((req, _) =>
        {
            requests++;
            var s = req.RequestUri?.AbsoluteUri == ProtocolDownload.ArchiveUrl ? new Slow(new byte[ProtocolDownload.ArchiveSize + 1], 0) : new Slow(new byte[bytes.Length + 1], 0);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(s) });
        }), "protocol_download_size_mismatch", "undeclared_oversize_rejected");

        Refuses(() => Open((_, _) => { requests++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Redirect) { Headers = { Location = new Uri("https://example.org/untrusted") } }); }), "protocol_download_failed_http_302", "redirect_rejected");
        Refuses(() => Open((_, _) => { requests++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Slow(bytes, Timeout.Infinite)) }); }), "protocol_download_timeout", "body_stall_bounded");
        Refuses(() => Open((_, _) => { requests++; throw new IOException("private-user-path secret=abc"); }), "protocol_download_connection_failed", "raw_errors_redacted");

        requests = 0;
        using (var stream = Open((_, _) => { requests++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Slow(bytes, 20)) }); }))
            Check(stream.Length == bytes.Length && requests == 1, "healthy_body_exceeds_header_budget");

        Refuses(() => ProtocolDownload.Open(pin, CancellationToken.None, null, () => Client((_, _) =>
        {
            requests++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Slow(bytes, 20)) });
        }), budget with { Attempt = TimeSpan.FromMilliseconds(80) }), "protocol_download_timeout", "progressing_body_total_attempt_bounded");

        requests = 0; using var retryCancel = new CancellationTokenSource();
        try
        {
            using var ignored = Open((_, _) =>
            {
                requests++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }, retryCancel.Token, (_, code) => { if (requests == 2 && code == "protocol_download_failed_http_403") retryCancel.Cancel(); });
            throw new Exception("cancel_retry");
        }
        catch (OperationCanceledException) { Check(requests == 2, "cancel_before_retry_round"); }

        using var cancelled = new CancellationTokenSource(); cancelled.Cancel();
        try { using var ignored = Open((_, _) => throw new Exception("must_not_request"), cancelled.Token); throw new Exception("cancel_before_request"); }
        catch (OperationCanceledException) { passed++; }

        requests = 0; using var active = new CancellationTokenSource();
        try
        {
            using var ignored = Open((_, _) => { requests++; active.CancelAfter(10); return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Slow(bytes, Timeout.Infinite)) }); }, active.Token);
            throw new Exception("cancel_body");
        }
        catch (OperationCanceledException) { Check(requests == 1, "body_cancellation_no_fallback"); }

        requests = 0; using var headerCancel = new CancellationTokenSource();
        try { using var ignored = Open(async (_, token) => { requests++; headerCancel.CancelAfter(10); await Task.Delay(Timeout.Infinite, token); return Good(); }, headerCancel.Token); throw new Exception("cancel_headers"); }
        catch (OperationCanceledException) { Check(requests == 1, "header_cancellation_no_fallback"); }

        try { ProtocolDownload.Url(pin with { Path = "runtime/assets/unknown.json" }); throw new Exception("allowlist"); }
        catch (IOException e) { Check(e.Message == "protocol_source_rejected", "allowlist_before_io"); }

        // The dedicated protocol suite requires a verified fixture explicitly.
        // Legacy package tests keep their original direct-download coverage.
        if (archiveBytes is not null)
        {
            Check(archiveBytes.Length == (int)ProtocolDownload.ArchiveSize, "archive_file_exact_size");
            var beside = Path.Combine(root, ProtocolDownload.ArchiveFileName);
            Check(ProtocolDownload.ReadLocalArchive(root, default) is null, "absent_zip_falls_through");
            File.WriteAllBytes(beside, new byte[archiveBytes.Length]);
            Check(ProtocolDownload.ReadLocalArchive(root, default) is null, "modified_zip_falls_through");
            File.WriteAllBytes(beside, archiveBytes);
            var verifiedZip = ProtocolDownload.ReadLocalArchive(root, default);
            Check(verifiedZip is not null, "verified_adjacent_zip");
            using (var local = ProtocolFallbackScope.ExtractAndVerifyEntry(verifiedZip!, pin, default))
                Check(local.ToArray().SequenceEqual(bytes), "local_manifest_verified");

            // 1. Raw + contents bounded failures, then verified archive fallback success
            var archiveSeen = new List<string>();
            requests = 0;
            using (var stream = Open((req, _) =>
            {
                requests++;
                if (req.RequestUri!.AbsoluteUri == ProtocolDownload.ArchiveUrl)
                {
                    Check(req.Headers.UserAgent.ToString().StartsWith("SodaTerminal-AssetQuickRead-Installer/"), "archive_user_agent");
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archiveBytes) });
                }
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }, status: (source, code) => archiveSeen.Add(source + ":" + code)))
            {
                Check(stream.Length == bytes.Length && requests == 5, "archive_fallback_success_five_requests");
            }
            Check(archiveSeen.Contains("github_raw:protocol_download_failed_http_403") &&
                  archiveSeen.Contains("github_contents:protocol_download_failed_http_403") &&
                  archiveSeen.Contains("github_archive:request_started") &&
                  archiveSeen.Contains("github_archive:verified"), "archive_source_stage_codes");

            // 2. Cache reuse across 3 protocol files in shared scope: archive downloaded at most once
            var protocolPins = new[] { "manifest.json", "datamine.json", "nap.json" }
                .Select(ProtocolDownload.PinnedFile).ToArray();

            using (var sharedScope = new ProtocolFallbackScope())
            {
                int archiveDownloadCount = 0;
                Parallel.ForEach(protocolPins, new ParallelOptions { MaxDegreeOfParallelism = 3 }, targetPin =>
                {
                    using var s = ProtocolDownload.Open(targetPin, CancellationToken.None, null, () => Client((req, _) =>
                    {
                        if (req.RequestUri!.AbsoluteUri == ProtocolDownload.ArchiveUrl)
                        {
                            Interlocked.Increment(ref archiveDownloadCount);
                            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(archiveBytes) });
                        }
                        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.GatewayTimeout));
                    }), budget, fallbackScope: sharedScope);
                    Check(s.Length == targetPin.Size, "parallel_archive_entry_size_" + targetPin.Path);
                });
                Check(archiveDownloadCount == 1, "shared_scope_single_archive_fetch_across_3_files");
                using var cached = ProtocolDownload.Open(pin, default, null, () => throw new Exception("unexpected_second_network_attempt"), budget, sharedScope);
                Check(cached.Length == pin.Size, "verified_scope_skips_blocked_origins");
            }

            // 3. Rejection of corrupt / truncated / oversize archive
            // Corrupt archive hash
            var corruptArchive = new byte[archiveBytes.Length];
            Refuses(() => Open((req, _) =>
            {
                requests++;
                if (req.RequestUri!.AbsoluteUri == ProtocolDownload.ArchiveUrl)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(corruptArchive) });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }), "protocol_download_hash_mismatch", "archive_hash_mismatch_rejected");

            // Oversize declared archive
            Refuses(() => Open((req, _) =>
            {
                requests++;
                if (req.RequestUri!.AbsoluteUri == ProtocolDownload.ArchiveUrl)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[archiveBytes.Length + 1]) });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }), "protocol_download_size_mismatch", "archive_oversize_declared_rejected");

            // Incomplete undeclared archive stream
            Refuses(() => Open((req, _) =>
            {
                requests++;
                if (req.RequestUri!.AbsoluteUri == ProtocolDownload.ArchiveUrl)
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new Slow(archiveBytes, 0, truncate: true)) });
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
            }), "protocol_download_incomplete", "archive_incomplete_rejected");

            // 4. In-memory Zip entry checks: duplicate entries and symlink entries
            // Duplicate exact entry rejection
            using (var dupMs = new MemoryStream())
            {
                using (var zipCreate = new ZipArchive(dupMs, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var e1 = zipCreate.CreateEntry(ProtocolDownload.ArchiveZipPrefix + "manifest.json");
                    using (var s = e1.Open()) s.Write(bytes);
                    var e2 = zipCreate.CreateEntry(ProtocolDownload.ArchiveZipPrefix + "manifest.json");
                    using (var s = e2.Open()) s.Write(bytes);
                }
                dupMs.Position = 0;
                using var dupRead = new ZipArchive(dupMs, ZipArchiveMode.Read);
                try
                {
                    ProtocolFallbackScope.VerifyAndExtractZipEntry(dupRead, pin, CancellationToken.None);
                    throw new Exception("duplicate_should_fail");
                }
                catch (IOException ex) { Check(ex.Message == "protocol_source_rejected", "duplicate_entry_rejected"); }
            }

            // Symlink entry rejection
            using (var symMs = new MemoryStream())
            {
                using (var zipCreate = new ZipArchive(symMs, ZipArchiveMode.Create, leaveOpen: true))
                {
                    var e = zipCreate.CreateEntry(ProtocolDownload.ArchiveZipPrefix + "manifest.json");
                    e.ExternalAttributes = (int)(0xA1FF << 16); // S_IFLNK
                    using (var s = e.Open()) s.Write(bytes);
                }
                symMs.Position = 0;
                using var symRead = new ZipArchive(symMs, ZipArchiveMode.Read);
                try
                {
                    ProtocolFallbackScope.VerifyAndExtractZipEntry(symRead, pin, CancellationToken.None);
                    throw new Exception("symlink_should_fail");
                }
                catch (IOException ex) { Check(ex.Message == "protocol_source_rejected", "symlink_entry_rejected"); }
            }
        }

        foreach (var version in new[] { "1.2.7", "1.2.8", "1.2.9" })
        {
            var published = AssetUninstall.PublishedCatalog(version);
            Check(InstallRegistration.PublishedVersions.Contains(version) && InstallRegistration.OldPin(version)?.Length == 64 &&
                published.Version == version && published.Files.SequenceEqual(AssetUninstall.PublishedCatalog("1.2.6").Files),
                "published_" + version + "_upgrade_identity");
        }
        var prior = AssetUninstall.PublishedCatalog("1.3.0");
        Check(InstallRegistration.PublishedVersions.Contains(prior.Version) &&
            prior.Version == "1.3.0" && prior.Files.Length == 346 &&
            prior.ArchiveSha256 == "EC977910BB9521AB68C6F80EF54620DFDDA24B35B4B4B1C61B5412382EF9DAFA" &&
            InstallRegistration.OldPin(prior.Version) == "AC0EB52A4017F1A042ABF5F838F7E921531173C0DFF8DD60EAA94DE60C3929C0",
            "published_1.3.0_upgrade_identity");
        var latest = AssetUninstall.PublishedCatalog("1.3.1");
        Check(InstallRegistration.PublishedVersions.Contains(latest.Version) &&
            latest.Version == "1.3.1" && latest.Files.Length == 346 &&
            latest.ArchiveSha256 == "83C39FB2205029A0C40230E28AC06E12AF67EAD1C9426C97D316174E0141961B" &&
            InstallRegistration.OldPin(latest.Version) == "C157C09B692E15658D98BC5437D29741B34700DD0922D4E588A26E1A18E2BD9E",
            "published_1.3.1_upgrade_identity");
        var current = AssetUninstall.PublishedCatalog("1.3.2");
        Check(InstallRegistration.PublishedVersions.Contains(current.Version) &&
            current.Version == "1.3.2" && current.Files.Length == 346 &&
            current.ArchiveSha256 == "AE924B6D90A96D4C97C331F8EF8A943BFA87A188FE8156659700E7DF7FFE78E8" &&
            InstallRegistration.OldPin(current.Version) == "70C4BC91C0A084FCF97BDBB5FE70DDEE557DD33B718EA110BB443498DDE30F43",
            "published_1.3.2_upgrade_identity");
        foreach (var version in InstallRegistration.PublishedVersions.Prepend(InstallEngine.Version))
        {
            var oldRoot = Path.Combine(root, "reuse-" + version); var path = InstallEngine.Safe(Path.Combine(oldRoot, "versions", version), pin.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllBytes(path, bytes);
            using (var reused = InstallEngine.ReuseProtocol(oldRoot, pin)) Check(reused?.Length == bytes.Length, "published_" + version + "_reused");
            Check(InstallEngine.Digest(path) == pin.Sha256, "published_source_read_only");
            File.WriteAllBytes(path, new byte[bytes.Length]); Check(InstallEngine.ReuseProtocol(oldRoot, pin) == null, "corrupt_local_rejected");
            File.WriteAllBytes(path, new byte[bytes.Length + 1]); Check(InstallEngine.ReuseProtocol(oldRoot, pin) == null, "local_size_rejected");
        }
        var unknown = InstallEngine.Safe(Path.Combine(root, "unknown", "versions", "9.9.9"), pin.Path);
        Directory.CreateDirectory(Path.GetDirectoryName(unknown)!); File.WriteAllBytes(unknown, bytes);
        Check(InstallEngine.ReuseProtocol(Path.Combine(root, "unknown"), pin) == null, "arbitrary_directory_not_reused");
        var diagnostic = new InstallerDiagnostics(Path.Combine(root, "diagnostic")); diagnostic.Record("protocol", "verified", 0, "github_contents"); diagnostic.Record("failed", InstallerDiagnostics.Code(new IOException("private-user-path secret=abc")));
        var record = File.ReadAllText(Path.Combine(root, "diagnostic/latest.json"));
        Check(!record.Contains("secret") && !record.Contains("private-user") && record.Contains("installer_local_operation_failed"), "redacted_diagnostic");
        Check(InstallerDiagnostics.Message("protocol_registration_conflict").Contains("入口") && !InstallerDiagnostics.Message("protocol_registration_conflict").Contains("网络"), "local_failure_not_network");
        Check(typeof(InstallEngine).Assembly.GetName().Version?.ToString(3) == InstallEngine.Version && Version.TryParse(InstallEngine.BridgeVersion, out _), "current_version");
        Check(InstallRegistration.PublishedVersions.Contains("1.1.5") && InstallRegistration.OldPin("1.1.5") == "D55D5ACCEA2AD6A324DFBBEBAB7BBF627ABD7C867BA2B4CB37FD65A5C13A842D", "published_115_uninstaller_identity");
        Check(AssetUninstall.PublishedCatalog("1.1.5").Files.Length == 345 && AssetUninstall.PublishedCatalog("1.1.5").Version == "1.1.5" &&
            AssetUninstall.PublishedCatalog("1.1.5").ArchiveSha256 == "2624FA21AA1166C85681BF04890FBA8A10D03E9CB821D6A03BB12C0E3EB99BF7", "published_115_complete_catalog");
        Check(InstallRegistration.PublishedVersions.Contains("1.1.3") && InstallRegistration.OldPin("1.1.3") == "7A2E02F304B3E08A9A6EBD28213F43C1848A1B9A96B6A4789A5F5FAD9F7E5AA4", "published_113_uninstaller_identity");
        Check(AssetUninstall.PublishedCatalog("1.1.3").Files.Length == 345 && AssetUninstall.PublishedCatalog("1.1.3").Version == "1.1.3", "published_113_complete_catalog");
        Check(InstallRegistration.PublishedVersions.Contains("1.1.1") && InstallRegistration.OldPin("1.1.1") == "7FF00C0CBA547EB65E48448B67F7DC360B783850CBE5D86FC3726BD3D50D8F81", "published_111_uninstaller_identity");
        Check(AssetUninstall.PublishedCatalog("1.1.1").ArchiveSha256 == "4551F0443876C3C85050B9E2373A1BB3F9A18C9C5788D1BD2C29A698D71B5695", "published_111_complete_archive_identity");
        Check(Soda.AssetQuickRead.ServiceReadiness.MatchesPublishedInstallation("1.1.1", "1.0.7", "F253FED3EB9A93E0177ADA1B2F342FFF7E0FA75AC1D4CC486CD73934D364E8F8", "3FCDB206302D318780FD22289FD9563EC9AA5BD70CB8A582319613CA1F2C14E9"), "published_111_bridge_identity");
        Check(Soda.AssetQuickRead.ServiceReadiness.MatchesPublishedBridgePin("1.0.6", "DBF5294530FB807199480A91821F70E693E63416182682E4BCF87A1E7D015C4B", "9F86BF559DC891CDAFB67FB10C4A083699FCA88A8DD73CFBAC529A5B3D61A37F"), "published_110_bridge_identity");
        Check(Soda.AssetQuickRead.ServiceReadiness.MatchesPublishedBridgePin("1.0.5", "E876BA58EF0AD1FCDD8D0EA086456AA0257A26AA65CBD5438A4794371DB85361", "E1BA0B98936B3563D911026459FCE2C60B23328B3E3E23BDBF32CA5B73CFA4AB"), "published_1010_bridge_identity");
        Check(!Soda.AssetQuickRead.ServiceReadiness.MatchesPublishedBridgePin("1.0.5", "7C4D4D02FCE0A3D1A9C219F712EADD43DBFBCF5DB297964C26C5641574C70621", "76E549E8E5542C20E519E3FCB2CB2725B8A3AD918E4D6BC101FD93AB53D9BDC6"), "older_bridge_cannot_claim_1010");
        return passed;
    }
    private sealed class Fake(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> response) : HttpMessageHandler
    { protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) { token.ThrowIfCancellationRequested(); return response(request, token); } }
    private sealed class Slow(byte[] bytes, int delay, bool truncate = false) : Stream
    {
        private int position;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(delay, cancellationToken);
            var length = truncate ? bytes.Length - 1 : bytes.Length;
            // Six chunks prove progress survives a header-size budget; the idle budget resets per read.
            var count = Math.Min(buffer.Length, Math.Min(Math.Max(1, bytes.Length / 6), length - position));
            if (count == 0) return 0;
            bytes.AsMemory(position, count).CopyTo(buffer); position += count; return count;
        }
        public override bool CanRead => true; public override bool CanSeek => false; public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException(); public override long Position { get => position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { } public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException(); public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
