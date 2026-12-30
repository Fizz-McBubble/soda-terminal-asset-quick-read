using System.Drawing;
using System.Text.Json;
using System.Windows.Forms;

namespace Soda.AssetQuickRead.Setup;

internal static class InstallerFeedbackTests
{
    internal static int Run(string evidencePath, bool returnAssertionCount = false)
    {
        var passed = 0;
        void Check(bool condition, string message)
        {
            if (!condition) throw new Exception("feedback_test_failed: " + message);
            passed++;
        }

        // Test the same selector for both tools, without changing HKCU or installing.
        foreach (var product in new[] { "Scanner", "AssetQuickRead" })
        {
            var location = new Soda.Installation.ManagedInstallLocation(product);
            var legacy = location.Resolve(null);
            var alternate = location.OnDrive(legacy.StartsWith("D:", StringComparison.OrdinalIgnoreCase) ? @"E:\" : @"D:\");
            Check(location.Resolve(legacy) == legacy && location.Resolve(alternate) == alternate, "upgrade_keeps_drive_" + product);
            Check(location.Resolve(alternate + @"\unexpected") == legacy, "foreign_path_rejected_" + product);
            using var first = new Soda.Installation.InstallLocationRow(location, [legacy, alternate], english: product == "AssetQuickRead");
            var drives = first.Controls.OfType<ComboBox>().Single();
            drives.SelectedIndex = 1;
            Check(first.Choosing && first.SelectedPath == alternate, "first_install_drive_" + product);
            using var upgrade = new Soda.Installation.InstallLocationRow(location, alternate, existing: true, english: true);
            Check(!upgrade.Choosing && upgrade.SelectedPath == alternate, "upgrade_locks_drive_" + product);
        }

        var failureDiag = new InstallerDiagnostics(evidencePath + ".failure-fixture");
        failureDiag.Record("uninstall");
        try { InstallerDiagnostics.AtOperation("delete_preflight", () => throw InstallerDiagnostics.ReadOnlyFailure()); }
        catch (Exception error) { failureDiag.CaptureFailure(error); }
        var boundedFailure = failureDiag.BuildSafeReport("installer_access_denied");
        Check(boundedFailure.Failure is { Operation: "delete_preflight", Kind: "read_only", NativeErrorCode: 5 }, "read_only_failure_keeps_safe_operation_and_code");
        var failureJson = InstallerFeedback.SerializeReport(boundedFailure);
        File.WriteAllText(evidencePath + ".failure-report.json", failureJson);
        Check(!failureJson.Contains(evidencePath) && failureJson.Contains("read_only"), "failure_projection_excludes_path");
        failureDiag.Record("prepare"); failureDiag.SetOperation("payload_extract");
        failureDiag.CaptureFailure(new System.ComponentModel.Win32Exception(32, @"C:\private\blocked.dll"));
        Check(failureDiag.BuildSafeReport("installer_local_operation_failed").Failure is { Operation: "payload_extract", Kind: "sharing_violation", NativeErrorCode: 32 }, "win32_sharing_violation_is_not_generic");
        failureDiag.Record("prepare");
        Check(failureDiag.BuildSafeReport("installer_local_operation_failed").Failure is null, "retry_drops_stale_failure");
        // Test 1: Whitelist classification and raw error mapping
        Check(InstallerFeedback.ClassifyCode("protocol_download_timeout") == "protocol_download_timeout", "valid_code_preserved");
        Check(InstallerFeedback.ClassifyCode("installer_access_denied") == "installer_access_denied", "access_denied_preserved");
        Check(InstallerFeedback.ClassifyCode("local_service_readiness_timeout") == "local_service_readiness_timeout", "service_timeout_preserved");
        Check(InstallerFeedback.CreateSafeReport("service_start", "local_service_bind_or_identity_unavailable", 100, []).Stage == "service_start", "service_stage_preserved");
        Check(InstallerFeedback.ClassifyCode("random_untrusted_error_message") == "installer_local_operation_failed", "untrusted_error_mapped");
        Check(InstallerFeedback.ClassifyCode("C:\\Secret\\Path\\Error") == "installer_local_operation_failed", "path_mapped_to_local_failed");
        Check(InstallerFeedback.ClassifyCode(null) == "installer_local_operation_failed", "null_code_mapped");

        // Test 2: Safe report creation from in-memory attempts
        var sampleAttempts = new[]
        {
            new InstallerAttemptReport(0, "github_raw", "request_started", 100),
            new InstallerAttemptReport(0, "github_raw", "protocol_download_timeout", 20000),
            new InstallerAttemptReport(0, "github_contents", "request_started", 21000),
            new InstallerAttemptReport(0, "github_contents", "verified", 23000),
            // Foreign attempts that should be rejected
            new InstallerAttemptReport(5, "github_raw", "verified", 24000), // invalid item index
            new InstallerAttemptReport(0, "evil_source", "verified", 25000), // invalid source
            new InstallerAttemptReport(0, "github_raw", "untrusted_code", 26000), // invalid code
        };

        var report = InstallerFeedback.CreateSafeReport("protocol", "protocol_download_timeout", 25000, sampleAttempts);
        Check(report.Schema == 1, "schema_is_1");
        Check(report.Tool == "asset_quick_read_installer", "tool_matches");
        Check(Guid.TryParse(report.ReportId, out _), "reportId_is_guid");
        Check(report.InstallerVersion == InstallEngine.Version, "installer_version_matches");
        Check(report.Stage == "protocol", "stage_matches");
        Check(report.Code == "protocol_download_timeout", "code_matches");
        Check(report.DurationMs == 25000, "duration_matches");
        Check(report.Attempts.Length == 4, "filtered_attempts_count");

        // Test 3: Serialization privacy and strict keys
        var json = InstallerFeedback.SerializeReport(report);
        using (var doc = JsonDocument.Parse(json))
        {
            var root = doc.RootElement;
            Check(root.TryGetProperty("schema", out _), "has_schema");
            Check(root.TryGetProperty("tool", out _), "has_tool");
            Check(root.TryGetProperty("reportId", out _), "has_reportId");
            Check(root.TryGetProperty("installerVersion", out _), "has_installerVersion");
            Check(root.TryGetProperty("stage", out _), "has_stage");
            Check(root.TryGetProperty("code", out _), "has_code");
            Check(root.TryGetProperty("durationMs", out _), "has_durationMs");
            Check(root.TryGetProperty("attempts", out _), "has_attempts");

            // Verify absence of sensitive properties
            Check(!root.TryGetProperty("processId", out _), "no_processId");
            Check(!root.TryGetProperty("executableSha256", out _), "no_executableSha256");
            Check(!root.TryGetProperty("registration_identity", out _), "no_registration_identity");
            Check(!root.TryGetProperty("localpath", out _), "no_localpath");
            Check(!root.TryGetProperty("URLs", out _), "no_URLs");
            Check(!root.TryGetProperty("rawerror", out _), "no_rawerror");
            Check(!root.TryGetProperty("account", out _), "no_account");
            Check(!root.TryGetProperty("traffic", out _), "no_traffic");
            Check(!root.TryGetProperty("environment", out _), "no_environment");
            Check(!root.TryGetProperty("release", out _), "no_release");
        }

        // Test 4: URL structure (hash fragment only, no query string)
        var url = InstallerFeedback.BuildLaunchUrl(report);
        Check(url.StartsWith("https://sodaterminal.com/installer-feedback#"), "url_prefix_correct");
        Check(!url.Contains('?'), "url_has_no_query");
        var fragment = url["https://sodaterminal.com/installer-feedback#".Length..];
        var unescaped = Uri.UnescapeDataString(fragment);
        Check(unescaped == json, "unescaped_json_matches");

        var previousLocale = Environment.GetEnvironmentVariable("SODA_NATIVE_UI_LANGUAGE");
        try
        {
            var forwarded = NativeUi.Configure(["--lang", "en", "--feedback-self-test", evidencePath]);
            var englishUrl = new Uri(InstallerFeedback.BuildLaunchUrl(report));
            Check(forwarded.SequenceEqual(new[] { "--feedback-self-test", evidencePath }) && englishUrl.Query == "?lang=en", "english_feedback_uses_web_locale");
            Check(Uri.UnescapeDataString(englishUrl.Fragment[1..]) == json, "english_feedback_keeps_exact_json");
            Check(AssetUninstall.ConfirmationTitle == "Uninstall Asset Quick Read" &&
                InstallerDiagnostics.UninstallMessage("uninstaller_files_in_use").StartsWith("Program files are still in use.", StringComparison.Ordinal),
                "english_uninstall_and_diagnostic");
            string? copiedEnglish = null;
            var englishRoot = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(evidencePath))!, "asset-english-fixture");
            var englishOperations = new FormOperations(
                Root: englishRoot,
                Install: (_, _) => Task.FromException<string>(new IOException("protocol_download_timeout")),
                Dispatch: _ => Task.CompletedTask,
                Uninstall: () => Task.CompletedTask,
                LaunchBrowser: _ => throw new IOException("synthetic_browser_failure"),
                SetClipboard: url => { copiedEnglish = url; });
            using var englishForm = new InstallForm(preview: true, testOperations: englishOperations);
            englishForm.ShowInTaskbar = false; englishForm.StartPosition = FormStartPosition.Manual;
            englishForm.Location = new Point(-32000, -32000); englishForm.Opacity = 0; englishForm.Show();
            Check(englishForm.Text == "Soda Terminal · Asset Quick Read" &&
                englishForm.Controls.OfType<Button>().Any(button => button.Text == "Install"), "native_english_asset_setup_controls");
        var details = englishForm.Controls.OfType<Panel>().Single().Controls.OfType<Soda.Installation.InstallDetails>().Single();
        Check(details.VerticalScroll.Visible == false, "short_english_quick_details_fit");
        var fullHeight = details.Height;
        details.Height = details.Font.Height; details.PerformLayout();
        Check(details.VerticalScroll.Visible, "small_window_can_scroll");
        Check(details.TabStop && details.CanSelect, "overflow_details_keyboard_reachable");
        details.Height = fullHeight; details.PerformLayout();
        Check(details.VerticalScroll.Visible == false, "resized_details_reclaim_width");
        Check(!details.TabStop && !details.CanSelect, "short_details_skip_tab");
            void CaptureEnglish(string state)
            {
                using var bitmap = new Bitmap(englishForm.Width, englishForm.Height);
                englishForm.DrawToBitmap(bitmap, new Rectangle(Point.Empty, englishForm.Size));
                bitmap.Save(evidencePath + ".asset-en-" + state + ".png");
            }
            CaptureEnglish("setup");
            Directory.CreateDirectory(englishRoot);
            using (var upgradeView = new InstallForm(preview: true, testOperations: englishOperations))
            {
                upgradeView.SetInstalledVersion("1.2.6");
                upgradeView.ShowInTaskbar = false; upgradeView.StartPosition = FormStartPosition.Manual;
                upgradeView.Location = new Point(-32000, -32000); upgradeView.Opacity = 0; upgradeView.Show();
                var pane = upgradeView.Controls.OfType<Panel>().Single();
                var location = pane.Controls.OfType<Soda.Installation.InstallLocationRow>().Single();
                Check(!location.Choosing && location.Controls.OfType<Button>().Count(b => b.Visible) == 2 &&
                    !location.Controls.OfType<TextBoxBase>().Any(), "upgrade_has_readonly_location_actions");
                Check(!pane.Controls.OfType<Soda.Installation.InstallDetails>().Single().VerticalScroll.Visible, "upgrade_no_scroll");
                using var image = new Bitmap(upgradeView.Width, upgradeView.Height);
                upgradeView.DrawToBitmap(image, new Rectangle(Point.Empty, upgradeView.Size));
                image.Save(evidencePath + ".asset-en-upgrade.png");
            }
            englishForm.ShowInstallError("protocol_download_timeout");
            CaptureEnglish("error");
            var englishFeedback = englishForm.Controls.OfType<Button>().Single(button => button.Text == "Report issue");
            Check(TextRenderer.MeasureText(englishFeedback.Text, englishFeedback.Font).Width < englishFeedback.Width,
                "english_feedback_caption_fits");
            englishFeedback.PerformClick();
            Check(copiedEnglish is not null && new Uri(copiedEnglish).Query == "?lang=en", "english_native_feedback_button_copies_locale_link");
            englishForm.SetInstalledVersion(InstallEngine.Version, installationTraces: true);
            englishForm.Controls.OfType<Button>().Single(button => button.Text == "Uninstall").PerformClick();
            Application.DoEvents();
            Check(englishForm.Controls.OfType<Button>().Any(button => button.Text == "Done"), "english_native_uninstall_completion_controls");
            CaptureEnglish("uninstall");
        }
        finally
        {
            NativeUi.Configure(["--lang", "zh-CN"]);
            Environment.SetEnvironmentVariable("SODA_NATIVE_UI_LANGUAGE", previousLocale);
        }

        // Test 5: In-memory diagnostics report generation
        var tempDiagnosticsDir = Path.Combine(Path.GetTempPath(), "SodaTestDiagnostics-" + Guid.NewGuid().ToString("N"));
        try
        {
            var diag = new InstallerDiagnostics(tempDiagnosticsDir);
            diag.Record("prepare");
            diag.Record("payload_verify");
            diag.Record("copy");
            diag.Record("protocol", "request_started", 0, "github_raw");
            diag.Record("protocol", "protocol_download_timeout", 0, "github_raw");
            diag.Record("failed", "protocol_download_timeout");

            var diagReport = diag.BuildSafeReport("protocol_download_timeout");
            Check(diagReport.Stage == "protocol", "diag_keeps_failed_operation_stage");
            Check(diagReport.Code == "protocol_download_timeout", "diag_code_matches");
            Check(diagReport.Attempts.Length == 2, "diag_attempts_length");
            Check(diagReport.Attempts[0].Code == "request_started", "attempt0_code");
            Check(diagReport.Attempts[1].Code == "protocol_download_timeout", "attempt1_code");
        }
        finally
        {
            if (Directory.Exists(tempDiagnosticsDir)) Directory.Delete(tempDiagnosticsDir, true);
        }

        // Test 6: Form UI footer layout and feedback button lifecycle
        using (var form = new InstallForm(preview: true))
        {
            form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual;
            form.Location = new Point(-32000, -32000); form.Opacity = 0; form.Show();

            // Initial state: feedback button must be hidden
            var feedbackBtn = form.Controls.OfType<Button>().Single(b => b.Text == "反馈安装问题");
            Check(!feedbackBtn.Visible, "initial_feedback_button_hidden");

            // Error state: feedback button must be visible
            form.ApplyRenderFixture("error");
            Check(feedbackBtn.Visible, "error_feedback_button_visible");

            // Restart/progress state: feedback button must be hidden again
            form.ApplyRenderFixture("preparing");
            Check(!feedbackBtn.Visible, "preparing_feedback_button_hidden");

            // Completion state: feedback button must be hidden
            form.ApplyRenderFixture("completion");
            Check(!feedbackBtn.Visible, "completion_feedback_button_hidden");
            form.Close();
        }

        // Test 7: Form button clicks, browser launch and clipboard fallback
        string? launchedUrl = null;
        string? copiedClipboard = null;
        var operations = new FormOperations(
            Root: Path.Combine(Path.GetTempPath(), "SodaFormTest-" + Guid.NewGuid().ToString("N")),
            Install: (_, _) => Task.FromException<string>(new IOException("protocol_download_timeout")),
            Dispatch: _ => Task.CompletedTask,
            Uninstall: () => Task.CompletedTask,
            LaunchBrowser: u => { launchedUrl = u; },
            SetClipboard: c => { copiedClipboard = c; }
        );

        using (var interactiveForm = new InstallForm(preview: true, testOperations: operations))
        {
            interactiveForm.ShowInTaskbar = false; interactiveForm.StartPosition = FormStartPosition.Manual;
            interactiveForm.Location = new Point(-32000, -32000); interactiveForm.Opacity = 0; interactiveForm.Show();

            interactiveForm.ShowInstallError("protocol_download_timeout");
            var feedbackBtn = interactiveForm.Controls.OfType<Button>().Single(b => b.Text == "反馈安装问题");
            Check(feedbackBtn.Visible, "feedback_visible_after_error");

            // Simulate user click on Feedback button
            feedbackBtn.PerformClick();
            Check(launchedUrl != null, "browser_launched_on_click");
            Check(launchedUrl!.StartsWith("https://sodaterminal.com/installer-feedback#"), "browser_url_valid");

            // Test fallback when browser launch fails
            var fallbackOps = new FormOperations(
                Root: operations.Root,
                Install: operations.Install,
                Dispatch: operations.Dispatch,
                Uninstall: operations.Uninstall,
                LaunchBrowser: _ => throw new Exception("synthetic_browser_failure"),
                SetClipboard: c => { copiedClipboard = c; }
            );

            using var fallbackForm = new InstallForm(preview: true, testOperations: fallbackOps);
            fallbackForm.ShowInTaskbar = false; fallbackForm.StartPosition = FormStartPosition.Manual;
            fallbackForm.Location = new Point(-32000, -32000); fallbackForm.Opacity = 0; fallbackForm.Show();

            fallbackForm.ShowInstallError("protocol_download_timeout");
            var fallbackBtn = fallbackForm.Controls.OfType<Button>().Single(b => b.Text == "反馈安装问题");
            fallbackBtn.PerformClick();

            Check(copiedClipboard != null, "clipboard_copied_on_browser_failure");
            var copiedUrl = new Uri(copiedClipboard!);
            Check(copiedUrl.Scheme == "https" && copiedUrl.Host == "sodaterminal.com" && copiedUrl.AbsolutePath == "/installer-feedback", "clipboard_is_usable_feedback_url");
            using var copiedReport = JsonDocument.Parse(Uri.UnescapeDataString(copiedUrl.Fragment[1..]));
            Check(copiedReport.RootElement.GetProperty("tool").GetString() == "asset_quick_read_installer", "clipboard_content_is_safe_report");
            fallbackForm.Close();
            interactiveForm.Close();
        }

        // Test 8: DPI scaling (100%, 150%, 200%)
        foreach (var scale in new[] { 1.0f, 1.5f, 2.0f })
        {
            using var dpiForm = new InstallForm(preview: true);
            dpiForm.ApplyRenderFixture("error");
            dpiForm.ShowInTaskbar = false;
            dpiForm.StartPosition = FormStartPosition.Manual;
            dpiForm.Location = new Point(-32000, -32000);
            dpiForm.Opacity = 0;
            dpiForm.Show();

            var ratio = scale / (dpiForm.DeviceDpi / 96f);
            dpiForm.Scale(new SizeF(ratio, ratio));
            Application.DoEvents();

            var panel = dpiForm.Controls.OfType<Panel>().Single();
            var buttons = dpiForm.Controls.OfType<Button>().Where(b => b.Visible).ToArray();

            Check(buttons.Length >= 3, "buttons_visible_under_error");
            Check(panel.Bottom <= buttons.Min(b => b.Top), "panel_bottom_above_buttons_top_scaled_" + (int)(scale * 100));

            // Verify all visible buttons share the exact same Top row (no extra UI row)
            var firstTop = buttons[0].Top;
            Check(buttons.All(b => Math.Abs(b.Top - firstTop) <= 2), "all_buttons_share_same_footer_row_" + (int)(scale * 100));

            dpiForm.Close();
        }

        // Persist evidence
        var evidenceDir = Path.GetDirectoryName(Path.GetFullPath(evidencePath));
        if (evidenceDir is not null && !Directory.Exists(evidenceDir)) Directory.CreateDirectory(evidenceDir);
        File.WriteAllText(evidencePath, JsonSerializer.Serialize(new
        {
            schema = "soda-installer-feedback-tests/v1",
            passedCount = passed,
            timestampUtc = DateTime.UtcNow,
            status = "completed"
        }, new JsonSerializerOptions { WriteIndented = true }));

        return returnAssertionCount ? passed : 0;
    }
}
