using ServiceReadiness = Soda.AssetQuickRead.ServiceReadiness;

namespace Soda.AssetQuickRead.Setup;

internal static class InstallerExperienceTests
{
    private sealed class ProtocolStore : IProtocolRegistrationStore
    {
        internal ProtocolRegistration? Value;
        internal bool IgnoreCreate;
        public ProtocolRegistration? Read() => Value;
        public void Create(string command) { if (!IgnoreCreate) Value = new(UserRegistration.Description, "", command, true); }
        public bool Replace(ProtocolRegistration expected, string command) { if (Value != expected) return false; Value = expected with { Command = command }; return true; }
        public void RemoveCreated(string command) { if (Value?.Command == command && Value.OwnedShape) Value = null; }
    }
    private sealed class UninstallStore : IUninstallStore
    {
        internal UninstallRecord? Value;
        internal bool Fail;
        internal bool FailOnce;
        internal bool IgnoreWrite;
        public UninstallRecord? Read() => Value;
        public void Write(UninstallRecord value) { if (!IgnoreWrite) Value = value; if (Fail || FailOnce) { FailOnce = false; throw new IOException("synthetic_registration_failure"); } }
        public bool Remove(UninstallRecord value) { if (Value != value) return false; Value = null; return true; }
    }
    internal static int RunFullPackage(string install, string archive, Catalog catalog, string privatePayload)
    {
        var protocol = new ProtocolStore(); var store = new UninstallStore();
        var shortcut = Path.Combine(install, "synthetic-start-menu", "asset-reader.url");
        var registration = new UserRegistration(protocol, shortcut);
        var legacyFixture = Environment.GetEnvironmentVariable("SODA_ASSET_QUICK_READ_LEGACY_FIXTURE");
        var legacy = Path.Combine(install, "versions", "1.0.0");
        if (legacyFixture != null)
        {
            foreach (var pin in AssetUninstall.Published100Catalog().Files)
            {
                var source = InstallEngine.Safe(legacyFixture, pin.Path);
                if (!File.Exists(source)) source = InstallEngine.Safe(Path.GetFullPath(Path.Combine(legacyFixture, "..", "public-embedded-payload")), pin.Path);
                if (new FileInfo(source).Length != pin.Size || InstallEngine.Digest(source) != pin.Sha256) throw new Exception("legacy_catalog_fixture_identity");
                var target = InstallEngine.Safe(legacy, pin.Path); Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.Copy(source, target);
            }
            File.WriteAllText(Path.Combine(legacy, "user.txt"), "PRESERVE");
            protocol.Value = new(UserRegistration.Description, "", UserRegistration.Command(Path.Combine(legacy, "Soda.AssetQuickRead.Bridge.exe")), true);
        }
        Func<Stream> stub = InstallRegistration.OpenUninstaller;
        var entries = new InstallRegistration(install, registration, store, stub);
        var version = InstallEngine.Install(archive, catalog, install, entries, CancellationToken.None, _ => { }, (pin, _) => File.OpenRead(InstallEngine.Safe(privatePayload, pin.Path)));
        InstallEngine.Verify(version, catalog);
        if (store.Value != InstallRegistration.Record(Path.GetFullPath(install))) throw new Exception("actual_package_uninstall_registration");
        using var self = stub(); var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(self));
        if (InstallEngine.Digest(Path.Combine(install, "uninstall.exe")) != hash) throw new Exception("actual_package_uninstaller_identity");
        Directory.CreateDirectory(Path.Combine(install, "jobs")); var keep = Path.Combine(install, "jobs", "preserve.json"); File.WriteAllText(keep, "SYNTHETIC_RESULT");
        var unknown = Path.Combine(version, "user-preserve.txt"); File.WriteAllText(unknown, "UNKNOWN_FILE");
        AssetUninstall.Remove(install, catalog, registration, store, hash);
        if (protocol.Value != null || store.Value != null || File.Exists(shortcut) || File.Exists(Path.Combine(install, "uninstall.exe"))) throw new Exception("actual_package_uninstall_left_managed_entries");
        AssertRemovedExceptSharedDriver(version, catalog);
        if (File.ReadAllText(keep) != "SYNTHETIC_RESULT") throw new Exception("actual_package_uninstall_result_changed");
        if (File.ReadAllText(unknown) != "UNKNOWN_FILE") throw new Exception("actual_package_uninstall_unknown_changed");
        if (legacyFixture != null)
        {
            AssertRemovedExceptSharedDriver(legacy, AssetUninstall.Published100Catalog());
            if (File.ReadAllText(Path.Combine(legacy, "user.txt")) != "PRESERVE") throw new Exception("legacy_package_uninstall_or_preservation");
        }
        return 7;

        static void AssertRemovedExceptSharedDriver(string directory, Catalog expectedCatalog)
        {
            foreach (var pin in expectedCatalog.Files)
            {
                var path = InstallEngine.Safe(directory, pin.Path);
                if (pin.Path.Equals("runtime/WinDivert64.sys", StringComparison.OrdinalIgnoreCase))
                {
                    if (!File.Exists(path) || new FileInfo(path).Length != pin.Size || InstallEngine.Digest(path) != pin.Sha256)
                        throw new Exception("actual_package_uninstall_shared_driver_changed");
                }
                else if (File.Exists(path)) throw new Exception("actual_package_uninstall_left_managed_files:" + pin.Path);
            }
        }
    }
    internal static int RunPublishedUpgrade(string baseRoot, string archive, Catalog catalog, string privatePayload, string publishedPackage)
    {
        var passed = 0;
        using var publishedCatalog = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(publishedPackage, "catalog.json")));
        var oldVersion = publishedCatalog.RootElement.GetProperty("version").GetString();
        if (oldVersion is null || !InstallRegistration.PublishedVersions.Contains(oldVersion) || InstallRegistration.OldPin(oldVersion) is null) throw new Exception("published_upgrade_fixture_version");
        void Check(bool value, string name) { if (!value) throw new Exception("published_" + oldVersion + "_upgrade_" + name); passed++; }
        var oldCatalog = AssetUninstall.PublishedCatalog(oldVersion);
        var oldStub = Path.Combine(publishedPackage, "uninstall", "Soda.AssetQuickRead.Setup.exe");
        Check(InstallEngine.Digest(oldStub) == InstallRegistration.OldPin(oldVersion), "actual_old_uninstaller_pin");
        Check(InstallEngine.Digest(Path.Combine(publishedPackage, "setup", "payload", "asset-quick-read.zip")) == oldCatalog.ArchiveSha256, "actual_old_archive_pin");
        foreach (var fail in new[] { false, true })
        {
            var install = Path.Combine(baseRoot, fail ? "rollback" : "upgrade");
            var legacy = Path.Combine(install, "versions", oldVersion);
            foreach (var pin in oldCatalog.Files)
            {
                var source = InstallEngine.Safe(Path.Combine(publishedPackage, pin.Download ? "private-complete-package" : "public-embedded-payload"), pin.Path);
                var target = InstallEngine.Safe(legacy, pin.Path);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.Copy(source, target);
            }
            InstallEngine.Verify(legacy, oldCatalog); passed++;
            File.Copy(oldStub, Path.Combine(install, "uninstall.exe"));
            var keep = Path.Combine(install, "jobs", "keep.json"); Directory.CreateDirectory(Path.GetDirectoryName(keep)!); File.WriteAllText(keep, "SYNTHETIC_RESULT_PRESERVE");
            var oldCommand = UserRegistration.Command(Path.Combine(legacy, "Soda.AssetQuickRead.Bridge.exe"));
            var protocol = new ProtocolStore { Value = new(UserRegistration.Description, "", oldCommand, true) };
            var store = new UninstallStore { Value = InstallRegistration.Record(Path.GetFullPath(install)) with { Version = oldVersion }, FailOnce = fail };
            var oldRecord = store.Value;
            var registration = new UserRegistration(protocol, Path.Combine(install, "synthetic-start-menu.url"));
            Check(registration.TrustedInstalledVersion(install, oldVersion), "actual_old_launch_identity");
            var entries = new InstallRegistration(install, registration, store, InstallRegistration.OpenUninstaller);
            try
            {
                var target = InstallEngine.Install(archive, catalog, install, entries, CancellationToken.None, _ => { }, (pin, _) => File.OpenRead(InstallEngine.Safe(privatePayload, pin.Path)));
                Check(!fail, "failure_must_rollback");
                InstallEngine.Verify(target, catalog); passed++;
                Check(store.Value == InstallRegistration.Record(Path.GetFullPath(install)) && protocol.Value?.Command == UserRegistration.Command(Path.Combine(target, "Soda.AssetQuickRead.Bridge.exe")), "new_registration_identity");
                Check(entries.PreviousRegisteredVersion == oldVersion, "previous_version_retained");
            }
            catch (IOException error) when (fail && error.Message == "synthetic_registration_failure")
            {
                Check(store.Value == oldRecord && protocol.Value?.Command == oldCommand, "registration_rollback");
                Check(InstallEngine.Digest(Path.Combine(install, "uninstall.exe")) == InstallRegistration.OldPin(oldVersion) && !Directory.Exists(Path.Combine(install, "versions", InstallEngine.Version)), "payload_rollback");
            }
            InstallEngine.Verify(legacy, oldCatalog); passed++;
            Check(File.ReadAllText(keep) == "SYNTHETIC_RESULT_PRESERVE", "old_results_preserved");
        }
        if (oldVersion == "1.1.0")
        {
            // A published 1.1.0 payload/stub may coexist with a dangling
            // 1.0.6 protocol and uninstall record after an interrupted upgrade.
            foreach (var fail in new[] { false, true })
            {
                var install = Path.Combine(baseRoot, fail ? "stale-110-rollback" : "stale-110-upgrade");
                var published = Path.Combine(install, "versions", oldVersion);
                foreach (var pin in oldCatalog.Files)
                {
                    var source = InstallEngine.Safe(Path.Combine(publishedPackage, pin.Download ? "private-complete-package" : "public-embedded-payload"), pin.Path);
                    var target = InstallEngine.Safe(published, pin.Path);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!); File.Copy(source, target);
                }
                File.Copy(oldStub, Path.Combine(install, "uninstall.exe"));
                var keep = Path.Combine(install, "jobs", "keep.json"); Directory.CreateDirectory(Path.GetDirectoryName(keep)!); File.WriteAllText(keep, "PRESERVE");
                var staleCommand = UserRegistration.Command(Path.Combine(install, "versions", "1.0.6", "Soda.AssetQuickRead.Bridge.exe"));
                var protocol = new ProtocolStore { Value = new(UserRegistration.Description, "", staleCommand, true) };
                var store = new UninstallStore { Value = InstallRegistration.Record(Path.GetFullPath(install)) with { Version = "1.0.6" }, FailOnce = fail };
                var oldRecord = store.Value;
                var registration = new UserRegistration(protocol, Path.Combine(install, "synthetic-start-menu.url"));
                var entries = new InstallRegistration(install, registration, store, InstallRegistration.OpenUninstaller);
                try
                {
                    var target = InstallEngine.Install(archive, catalog, install, entries, CancellationToken.None, _ => { }, (pin, _) => File.OpenRead(InstallEngine.Safe(privatePayload, pin.Path)));
                    Check(!fail, "stale_110_failure_must_rollback");
                    InstallEngine.Verify(target, catalog); passed++;
                    Check(protocol.Value?.Command == UserRegistration.Command(Path.Combine(target, "Soda.AssetQuickRead.Bridge.exe")) && store.Value == InstallRegistration.Record(Path.GetFullPath(install)), "stale_110_registration_repaired");
                }
                catch (IOException error) when (fail && error.Message == "synthetic_registration_failure")
                {
                    Check(protocol.Value?.Command == staleCommand && store.Value == oldRecord && !Directory.Exists(Path.Combine(install, "versions", InstallEngine.Version)), "stale_110_rollback_identity");
                    Check(InstallEngine.Digest(Path.Combine(install, "uninstall.exe")) == InstallRegistration.OldPin("1.1.0"), "stale_110_rollback_stub");
                }
                InstallEngine.Verify(published, oldCatalog); passed++;
                Check(File.ReadAllText(keep) == "PRESERVE", "stale_110_results_preserved");
            }
        }
        return passed;
    }
    internal static int Run(string root, string archive, Catalog catalog)
    {
        var passed = 0;
        void Check(bool value) { if (!value) throw new Exception("installer_experience_assertion"); passed++; }
        var sample = System.Text.Encoding.UTF8.GetBytes("MZ synthetic uninstall program");
        var stubHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(sample));
        foreach (var missing in new[] { "protocol", "uninstall" })
        {
            var install = Path.Combine(root, "silent-write-" + missing);
            var protocol = new ProtocolStore { IgnoreCreate = missing == "protocol" };
            var store = new UninstallStore { IgnoreWrite = missing == "uninstall" };
            var shortcut = Path.Combine(install, "synthetic-start-menu", "quick-read.url");
            var diagnostics = new InstallerDiagnostics(Path.Combine(install, "installer-diagnostics"));
            var entries = new InstallRegistration(install, new UserRegistration(protocol, shortcut), store, () => new MemoryStream(sample));
            Directory.CreateDirectory(Path.Combine(install, "jobs")); File.WriteAllText(Path.Combine(install, "jobs", "keep.json"), "PRESERVE");
            try { InstallEngine.Install(archive, catalog, install, entries, CancellationToken.None, _ => { }, diagnostics: diagnostics); throw new Exception("silent_registration_write_accepted"); }
            catch (IOException error) { Check(error.Message == (missing == "protocol" ? "protocol_registration_verify_failed" : "uninstall_registration_verify_failed")); }
            Check(protocol.Value is null && store.Value is null && !File.Exists(shortcut) && !File.Exists(Path.Combine(install, "uninstall.exe")));
            Check(!Directory.Exists(Path.Combine(install, "versions", catalog.Version)));
            Check(File.ReadAllText(Path.Combine(install, "jobs", "keep.json")) == "PRESERVE");
        }
        foreach (var fail in new[] { false, true })
        {
            var install = Path.Combine(root, "experience-" + fail);
            var protocol = new ProtocolStore(); var store = new UninstallStore { Fail = fail };
            var shortcut = Path.Combine(root, "shortcut-" + fail, "quick-read.url");
            var registration = new UserRegistration(protocol, shortcut);
            var entries = new InstallRegistration(install, registration, store, () => new MemoryStream(sample));
            Directory.CreateDirectory(Path.Combine(install, "jobs")); File.WriteAllText(Path.Combine(install, "jobs", "keep.json"), "PRESERVE");
            if (fail)
            {
                try { InstallEngine.Install(archive, catalog, install, entries, CancellationToken.None, _ => { }); throw new Exception("failure_missing"); }
                catch (IOException) { }
                Check(protocol.Value is null && store.Value is null && !File.Exists(shortcut));
                Check(!File.Exists(Path.Combine(install, "uninstall.exe")) && !Directory.Exists(Path.Combine(install, "versions", catalog.Version)));
            }
            else
            {
                var installed = InstallEngine.Install(archive, catalog, install, entries, CancellationToken.None, _ => { });
                Check(store.Value == InstallRegistration.Record(Path.GetFullPath(install)) && File.Exists(shortcut));
                Check(InstallEngine.Digest(Path.Combine(install, "uninstall.exe")) == stubHash);
                var unknown = Path.Combine(installed, "user-file.txt"); File.WriteAllText(unknown, "PRESERVE");
                var modified = InstallEngine.Safe(installed, catalog.Files[0].Path); File.AppendAllText(modified, "USER_EDIT");
                AssetUninstall.Remove(install, catalog, registration, store, stubHash);
                Check(protocol.Value is null && store.Value is null && !File.Exists(shortcut) && !File.Exists(Path.Combine(install, "uninstall.exe")));
                Check(File.Exists(modified) && File.ReadAllText(unknown) == "PRESERVE");
                Check(!File.Exists(InstallEngine.Safe(installed, catalog.Files[1].Path)));
                // Retry is idempotent and never consumes the user's modified file.
                AssetUninstall.Remove(install, catalog, registration, store, stubHash); Check(File.Exists(modified));
            }
            Check(File.ReadAllText(Path.Combine(install, "jobs", "keep.json")) == "PRESERVE");
        }
        ApplicationConfiguration.Initialize();
        var discoveryRoot = Path.Combine(root, "installation-discovery");
        Directory.CreateDirectory(discoveryRoot);
        Check(!InstallForm.HasInstallationTraces(discoveryRoot, null));
        Directory.CreateDirectory(Path.Combine(discoveryRoot, "jobs"));
        File.WriteAllText(Path.Combine(discoveryRoot, "jobs", "keep.json"), "PRESERVE");
        Check(!InstallForm.HasInstallationTraces(discoveryRoot, null));
        var ownedRecord = InstallRegistration.Record(Path.GetFullPath(discoveryRoot));
        Check(InstallForm.HasInstallationTraces(discoveryRoot, ownedRecord with { Version = "1.0.4" }));
        Check(!InstallForm.HasInstallationTraces(discoveryRoot, ownedRecord with { OwnedShape = false }));
        Check(!InstallForm.HasInstallationTraces(discoveryRoot, ownedRecord with { Root = root }));
        var trace = Path.Combine(discoveryRoot, "versions", "1.0.4", "Soda.AssetQuickRead.Bridge.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(trace)!); File.WriteAllText(trace, "SYNTHETIC_TRACE");
        Check(InstallForm.HasInstallationTraces(discoveryRoot, null));
        using (var partialForm = new InstallForm(preview: true))
        {
            partialForm.SetInstalledVersion(null, true); Show(partialForm);
            Check(Button(partialForm, "卸载").Visible && Has(partialForm, "修复安装"));
        }
        Check(File.ReadAllText(trace) == "SYNTHETIC_TRACE" && File.ReadAllText(Path.Combine(discoveryRoot, "jobs", "keep.json")) == "PRESERVE");
        passed += RunHandlers(root, archive, catalog, sample, stubHash);
        passed += RunServiceSwitchHandlers(root, archive, catalog, sample, stubHash);
        passed += RunPublishedServiceHandoff(root);
        var render = Path.Combine(root, "installer-ui"); Directory.CreateDirectory(render);
        foreach (var scale in new[] { 1f, 1.25f, 1.5f })
        foreach (var state in new[] { "initial", "preparing", "progress", "starting", "completion", "started", "start-error", "cancelled", "error", "upgrade", "repair",
            "local_service_identity_unavailable", "local_service_port_conflict", "local_service_address_unavailable", "local_service_bind_or_identity_unavailable", "local_service_readiness_timeout",
            "installed_repair_files_in_use", "installed_repair_switch_unavailable", "installed_repair_restore_conflict", "installed_version_path_conflict" })
        {
            using var form = new InstallForm(preview: true);
            if (state is "upgrade" or "repair") form.SetInstalledVersion(state == "upgrade" ? "1.0.0" : InstallEngine.Version);
            else if (state.StartsWith("local_service_", StringComparison.Ordinal)) form.ShowServiceStartError(state);
            else if (state.StartsWith("installed_", StringComparison.Ordinal)) form.ShowInstallError(state);
            else form.ApplyRenderFixture(state);
            form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual;
            form.Location = new Point(-32000, -32000); form.Opacity = 0; form.Show();
            var ratio = scale / (form.DeviceDpi / 96f); form.Scale(new SizeF(ratio, ratio));
            Application.DoEvents();
            Save("");
            var panel = form.Controls.OfType<Panel>().Single();
            Check(panel.Bottom <= form.Controls.OfType<Button>().Min(button => button.Top));
            Check(!panel.Controls.OfType<TextBoxBase>().Any() && !panel.Controls.OfType<Soda.Installation.InstallLocationRow>().Single().Controls.OfType<TextBoxBase>().Any());
            Check(panel.Controls.OfType<Soda.Installation.InstallDetails>().Single().Visible);
            Check(panel.Controls.OfType<Soda.Installation.InstallDetails>().Single().VerticalScroll.Visible == false);
            var visibleDetails = panel.Controls.OfType<Soda.Installation.InstallDetails>().Single();
            var detailHeight = TextRenderer.MeasureText(visibleDetails.Text, visibleDetails.Font,
                new Size(visibleDetails.ClientSize.Width, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl | TextFormatFlags.NoPadding).Height;
            if (detailHeight > visibleDetails.ClientSize.Height) throw new Exception("installer_details_overflow:" + state + ":" + scale);
            passed++;
            Check(!panel.Controls.OfType<Soda.Installation.InstallDetails>().Single().TabStop && !panel.Controls.OfType<Soda.Installation.InstallDetails>().Single().CanSelect);
            Check(!panel.Controls.OfType<LinkLabel>().Any());
            foreach (Control control in panel.Controls) Check(control.Right <= panel.Width && control.Bottom <= panel.Height);
            if (state == "error") Check(!panel.Controls.OfType<Label>().Any(label => label.Text.Contains("synthetic")));
            form.Close();
            void Save(string suffix)
            {
                using var bitmap = new Bitmap(form.Width, form.Height);
                form.DrawToBitmap(bitmap, new Rectangle(Point.Empty, form.Size));
                bitmap.Save(Path.Combine(render, state + "-" + (int)(scale * 100) + suffix + ".png"));
            }
        }
        return passed;
    }
    private static int RunHandlers(string baseRoot, string archive, Catalog catalog, byte[] sample, string stubHash)
    {
        var passed = 0;
        var root = Path.Combine(baseRoot, "button-handlers");
        var protocol = new ProtocolStore(); var store = new UninstallStore { Fail = true };
        var shortcut = Path.Combine(root, "start-menu", "quick-read.url");
        var registration = new UserRegistration(protocol, shortcut);
        var entries = new InstallRegistration(root, registration, store, () => new MemoryStream(sample));
        var dispatches = new List<System.Diagnostics.ProcessStartInfo>();
        var serviceAttempts = 0; var installAttempts = 0;
        var operations = new FormOperations(root,
            (progress, token) => { installAttempts++; return Task.Run(() => InstallEngine.Install(archive, catalog, root, entries, token, progress.Report), token); },
            start =>
            {
                dispatches.Add(start);
                if (start.Arguments == "--serve" && ++serviceAttempts == 1) throw new IOException("synthetic_launch_failure");
                if (start.FileName.StartsWith("https://")) throw new Exception("unexpected_browser_dispatch");
                return Task.CompletedTask;
            },
            () => Task.Run(() => AssetUninstall.Remove(root, catalog, registration, store, stubHash)));
        using (var form = new InstallForm(true, operations))
        {
            Show(form); Button(form, "开始安装").PerformClick(); Pump(() => Has(form, "重试"));
            Check(protocol.Value is null && store.Value is null && !File.Exists(shortcut));
            store.Fail = false; Button(form, "重试").PerformClick(); Pump(() => Has(form, "重试启动"));
            Check(protocol.Value != null && store.Value != null && File.Exists(Path.Combine(root, "uninstall.exe")));
            Check(Button(form, "卸载").Visible);
            Check(serviceAttempts == 1 && installAttempts == 2);
            using (var diagnostics = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "installer-diagnostics", "latest.json"))))
                Check(diagnostics.RootElement.GetProperty("events").EnumerateArray().Any(entry => entry.GetProperty("phase").GetString() == "complete"));
            Button(form, "重试启动").PerformClick(); Pump(() => Has(form, "完成"));
            Check(serviceAttempts == 2 && installAttempts == 2);
            Check(dispatches.Take(2).All(start => start.FileName == Path.Combine(root, "versions", catalog.Version, "Soda.AssetQuickRead.Bridge.exe") && start.Arguments == "--serve" && start.WorkingDirectory == Path.GetDirectoryName(start.FileName)));
            Button(form, "完成").PerformClick(); Check(form.IsDisposed);
            Check(dispatches.Count == 2 && dispatches.All(start => start.Arguments == "--serve" && !start.UseShellExecute && start.CreateNoWindow && start.WindowStyle == System.Diagnostics.ProcessWindowStyle.Hidden));
        }
        using (var form = new InstallForm(true, operations))
        {
            form.SetInstalledVersion(registration.InstalledVersion(root)); Show(form);
            Button(form, "修复安装").PerformClick(); Pump(() => Has(form, "完成"));
            Check(File.Exists(Path.Combine(root, "uninstall.exe")) && serviceAttempts == 3 && installAttempts == 3);
            Check(form.Controls.OfType<Panel>().Single().Controls["version"]!.Text == "当前 " + InstallEngine.Version);
            Button(form, "卸载").PerformClick(); Pump(() => form.Controls.OfType<Panel>().Single().Controls["version"]!.Text == "资产快读已卸载" && Has(form, "完成"), form);
            Check(protocol.Value is null && store.Value is null && !File.Exists(shortcut) && !File.Exists(Path.Combine(root, "uninstall.exe")));
            Check(Button(form, "完成").Visible && !Button(form, "卸载").Visible);
            var done = Button(form, "完成");
            if (!done.CanSelect) throw new Exception($"done_not_selectable: enabled={done.Enabled}, form={form.Enabled}, visible={form.Visible}");
            done.PerformClick();
            if (!form.IsDisposed || installAttempts != 3 || serviceAttempts != 3)
                throw new Exception($"uninstall_finish_failed: disposed={form.IsDisposed}, visible={form.Visible}, installs={installAttempts}, starts={serviceAttempts}");
            passed++;
        }
        using (var form = new InstallForm(true, operations))
        {
            Show(form); Button(form, "开始安装").PerformClick(); Pump(() => Has(form, "完成") && Button(form, "卸载").Enabled);
            Check(serviceAttempts == 4 && installAttempts == 4);
            if (!Button(form, "卸载").Visible || !Button(form, "卸载").Enabled) throw new Exception("reinstalled_uninstall_state:visible=" + Button(form, "卸载").Visible + ":enabled=" + Button(form, "卸载").Enabled + ":formVisible=" + form.Visible + ":disposed=" + form.IsDisposed);
            passed++;
            Button(form, "卸载").PerformClick(); Pump(() => form.Controls.OfType<Panel>().Single().Controls["version"]!.Text == "资产快读已卸载" && Has(form, "完成"), form);
            Check(protocol.Value is null && store.Value is null);
            Button(form, "完成").PerformClick(); Check(form.IsDisposed);
        }
        {
            var pendingRoot = Path.Combine(baseRoot, "start-pending-handlers");
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var installs = 0; var starts = 0;
            using var form = new InstallForm(true, new FormOperations(pendingRoot,
                (_, _) => { installs++; return Task.FromResult(Path.Combine(pendingRoot, "versions", catalog.Version)); },
                start => { Check(start.Arguments == "--serve"); starts++; return pending.Task; }, () => Task.CompletedTask));
            Show(form); Button(form, "开始安装").PerformClick(); Pump(() => starts == 1);
            Check(!Button(form, "开始安装").Enabled && !Button(form, "关闭").Enabled && !Button(form, "卸载").Enabled);
            Button(form, "开始安装").PerformClick(); form.Close(); Check(!form.IsDisposed && starts == 1 && installs == 1);
            pending.SetResult(); Pump(() => Has(form, "完成"));
            Check(starts == 1 && installs == 1);
            Button(form, "完成").PerformClick(); Check(form.IsDisposed && starts == 1);
        }
        // A terminal wrapper failure cannot recover by waiting on the same
        // marker. Keep feedback and Close available. A late archive may retry.
        foreach (var terminal in new[] { true, false })
        {
            IOException reason = terminal ? new PayloadExtractionFailed() : new IOException("offline_payload_unavailable");
            using var blocked = new InstallForm(true, operations with { Install = (_, _) => Task.FromException<string>(reason) });
            Show(blocked); Button(blocked, "开始安装").PerformClick(); Pump(() => Has(blocked, "反馈安装问题"));
            Check(Button(blocked, "重试").Visible == !terminal && Has(blocked, "重试") == !terminal && Has(blocked, "关闭"));
            Button(blocked, "关闭").PerformClick(); Check(blocked.IsDisposed);
        }
        using (var form = new InstallForm(true, operations with { Install = async (_, token) => { await Task.Delay(Timeout.Infinite, token); return "unreachable"; } }))
        {
            Show(form); Button(form, "开始安装").PerformClick(); Pump(() => Has(form, "取消"));
            Button(form, "取消").PerformClick(); Pump(() => Has(form, "重新安装"));
            Check(protocol.Value is null && store.Value is null);
            Button(form, "关闭").PerformClick(); Check(form.IsDisposed);
        }
        {
            var lockedRoot = Path.Combine(baseRoot, "exclusive-cancel");
            var lockedEntries = new InstallRegistration(lockedRoot,
                new UserRegistration(new ProtocolStore(), Path.Combine(lockedRoot, "start-menu", "quick-read.url")),
                new UninstallStore(), () => new MemoryStream(sample));
            using var locked = new ManualResetEventSlim();
            FileStream? guard = null;
            var log = new InstallerDiagnostics(Path.Combine(lockedRoot, "diagnostics"), phase =>
            {
                if (phase != "verify") return;
                var staging = Directory.GetDirectories(Path.Combine(lockedRoot, "versions"), ".install-*").Single();
                guard = new FileStream(InstallEngine.Safe(staging, catalog.Files[0].Path), FileMode.Open, FileAccess.Read, FileShare.None);
                locked.Set();
            });
            using var form = new InstallForm(true, operations with
            {
                Root = lockedRoot,
                Install = (progress, token) => Task.Run(() => InstallEngine.Install(archive, catalog, lockedRoot,
                    lockedEntries, token, progress.Report, diagnostics: log), token),
            });
            try
            {
                Show(form); Button(form, "开始安装").PerformClick(); Pump(() => locked.IsSet);
                Button(form, "取消").PerformClick(); Pump(() => Has(form, "重新安装"));
                var details = form.Controls.OfType<Panel>().Single().Controls.OfType<Soda.Installation.InstallDetails>().Single();
                Check(details.Text.Contains("临时文件仍被占用") && !details.Text.Contains("已回滚"));
                Check(!Directory.Exists(Path.Combine(lockedRoot, "versions", InstallEngine.Version)));
                Button(form, "关闭").PerformClick(); Check(form.IsDisposed);
            }
            finally { guard?.Dispose(); }
        }
        {
            var committedRoot = Path.Combine(baseRoot, "committed-install-handlers");
            var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            CancellationToken committedToken = default;
            using var form = new InstallForm(true, new FormOperations(committedRoot,
                async (reporter, token) => { committedToken = token; reporter.Report(100); await pending.Task;
                    return Path.Combine(committedRoot, "versions", catalog.Version); },
                _ => Task.CompletedTask, () => Task.CompletedTask));
            Show(form); Button(form, "开始安装").PerformClick(); Pump(() => form.Controls.OfType<Panel>()
                .SelectMany(panel => panel.Controls.OfType<Label>()).Any(label => label.Text == "正在完成安装…"));
            Check(!Button(form, "取消").Enabled);
            form.Close(); Check(!form.IsDisposed && !committedToken.IsCancellationRequested);
            pending.SetResult(); Pump(() => Has(form, "完成"));
            Check(!committedToken.IsCancellationRequested);
            Button(form, "完成").PerformClick(); Check(form.IsDisposed);
        }
        return passed;
        void Check(bool condition) { if (!condition) throw new Exception("button_handler_assertion"); passed++; }
    }
    // Health is not a busy signal. This simulates a user declining while a
    // read is in progress, then confirming only after finishing it. All service
    // operations are injected. No process, listener or real installation is used.
    internal static int RunPublishedServiceHandoff(string baseRoot)
    {
        var passed = 0;
        void Check(bool condition, string name) { if (!condition) throw new Exception("published_handoff_" + name); passed++; }
        var root = Path.Combine(baseRoot, "published-service-handoff");
        var previous = AssetUninstall.PublishedCatalog("1.3.0");
        const string exe = "Soda.AssetQuickRead.Bridge.exe";
        const string wire = "1.1.4";
        Check(ServiceReadiness.MatchesPublishedInstallation(previous.Version, wire,
            previous.Files.Single(file => file.Path == exe).Sha256,
            previous.Files.Single(file => file.Path == "Soda.AssetQuickRead.Bridge.dll").Sha256), "published_130_identity");

        var oldDirectory = Path.Combine(root, "versions", previous.Version);
        var target = Path.Combine(root, "versions", InstallEngine.Version);
        var observed = new ServiceReadiness.VerifiedOldBridge(101, 1001, Path.Combine(oldDirectory, exe),
            oldDirectory, wire, 53001, "synthetic-handoff");
        var replacement = observed with { ProcessId = 102, StartTimeTicks = 1002 };
        var confirmed = false;
        var inspections = 0;
        var installs = 0;
        var prompts = 0;
        var rechecks = new List<ServiceReadiness.VerifiedOldBridge>();
        var starts = new List<System.Diagnostics.ProcessStartInfo>();
        var operations = new FormOperations(root,
            (_, _) => { installs++; return Task.FromResult(target); },
            start => { starts.Add(start); return Task.CompletedTask; },
            () => throw new InvalidOperationException("unexpected_uninstall"),
            InspectOldService: () => Task.FromResult<ServiceReadiness.VerifiedOldBridge?>(++inspections == 1 ? observed : replacement),
            SwitchOldService: bridge => { rechecks.Add(bridge); return Task.FromResult(bridge == replacement); },
            ConfirmSwitch: () => { prompts++; return confirmed; });

        using var form = new InstallForm(true, operations);
        form.SetInstalledVersion(previous.Version, true);
        Show(form);
        Button(form, "升级安装").PerformClick();
        Pump(() => Has(form, "切换到新版"), form);
        var details = form.Controls.OfType<Panel>().SelectMany(panel => panel.Controls.OfType<Soda.Installation.InstallDetails>()).Single().Text;
        Check(details.Contains("取消或完成读取") && details.Contains("已提权读取进程可能继续运行"), "active_read_warning");
        Button(form, "切换到新版").PerformClick();
        Check(prompts == 1 && rechecks.Count == 0 && starts.Count == 0 && Has(form, "切换到新版"), "unfinished_read_declined");

        confirmed = true;
        Button(form, "切换到新版").PerformClick();
        Pump(() => Has(form, "重试启动"), form);
        Check(prompts == 2 && rechecks.SequenceEqual([observed]) && starts.Count == 0, "changed_identity_no_dispatch");
        Button(form, "重试启动").PerformClick();
        Pump(() => Has(form, "切换到新版"), form);
        Check(installs == 1 && inspections == 2 && prompts == 2 && rechecks.Count == 1 && starts.Count == 0,
            "reinspect_without_reinstall_or_reusing_confirmation");
        Button(form, "切换到新版").PerformClick();
        Pump(() => Has(form, "完成"), form);
        Check(prompts == 3 && rechecks.SequenceEqual([observed, replacement]), "fresh_identity_reconfirmed");
        Check(starts.Count == 1 && starts[0].FileName == Path.Combine(target, exe) && starts[0].WorkingDirectory == target
            && starts[0].Arguments == "--serve" && !starts[0].UseShellExecute && starts[0].CreateNoWindow, "target_only_once");
        return passed;
    }

    private static int RunServiceSwitchHandlers(string baseRoot, string archive, Catalog catalog, byte[] sample, string stubHash)
    {
        var passed = 0;
        void Check(bool condition, string name) { if (!condition) throw new Exception("service_switch_" + name); passed++; }
        var root = Path.Combine(baseRoot, "service-switch-handlers");
        var protocol = new ProtocolStore(); var store = new UninstallStore();
        var shortcut = Path.Combine(root, "start-menu", "quick-read.url");
        var registration = new UserRegistration(protocol, shortcut);
        var entries = new InstallRegistration(root, registration, store, () => new MemoryStream(sample));

        var switchAttempted = 0;
        var serviceDispatches = new List<System.Diagnostics.ProcessStartInfo>();
        var mockOldBridge = new Soda.AssetQuickRead.ServiceReadiness.VerifiedOldBridge(
            12345, DateTime.UtcNow.Ticks, Path.Combine(root, "versions", "1.0.3", "Soda.AssetQuickRead.Bridge.exe"),
            Path.Combine(root, "versions", "1.0.3"), "1.0.3", 50609, "SodaTerminal.AssetQuickRead.Identity.50609");

        var userConfirmed = false;
        var operations = new FormOperations(root,
            (progress, token) => Task.Run(() => InstallEngine.Install(archive, catalog, root, entries, token, progress.Report), token),
            start => { serviceDispatches.Add(start); return Task.CompletedTask; },
            () => Task.CompletedTask,
            InspectOldService: () => Task.FromResult<Soda.AssetQuickRead.ServiceReadiness.VerifiedOldBridge?>(mockOldBridge),
            SwitchOldService: bridge => { switchAttempted++; return Task.FromResult(true); },
            ConfirmSwitch: () => userConfirmed);

        using (var form = new InstallForm(true, operations))
        {
            Show(form);
            Button(form, "开始安装").PerformClick();
            Pump(() => Has(form, "切换到新版"));
            Check(Has(form, "切换到新版"), "offers_switch_to_new_version");
            Check(switchAttempted == 0, "zero_termination_before_switch");
            Check(serviceDispatches.Count == 0, "no_new_service_before_switch");

            userConfirmed = false;
            Button(form, "切换到新版").PerformClick();
            Application.DoEvents();
            Check(Has(form, "切换到新版"), "unconfirmed_click_keeps_button");
            Check(switchAttempted == 0, "unconfirmed_zero_termination");
            Check(serviceDispatches.Count == 0, "unconfirmed_no_dispatch");

            userConfirmed = true;
            Button(form, "切换到新版").PerformClick();
            Pump(() => Has(form, "完成"));
            Check(Has(form, "完成"), "switch_completed_to_done");
            Check(switchAttempted == 1, "switch_executed_once");
            Check(serviceDispatches.Count == 1 && serviceDispatches[0].Arguments == "--serve", "new_service_dispatched");
            Button(form, "完成").PerformClick();
            Check(form.IsDisposed, "form_disposed_on_done");
        }

        var target = Path.Combine(root, "versions", InstallEngine.Version);
        var sameVersion = mockOldBridge with { Directory = target, ExecutablePath = Path.Combine(target, "Soda.AssetQuickRead.Bridge.exe"), Version = InstallEngine.BridgeVersion };
        using (var form = new InstallForm(true, operations with
        {
            InspectOldService = () => Task.FromResult<Soda.AssetQuickRead.ServiceReadiness.VerifiedOldBridge?>(sameVersion)
        }))
        {
            var switchesBefore = switchAttempted; var dispatchesBefore = serviceDispatches.Count;
            Show(form); Button(form, "开始安装").PerformClick();
            Pump(() => Has(form, "完成") || Has(form, "切换到新版"));
            Check(Has(form, "完成") && !Has(form, "切换到新版"), "current_service_never_offered_as_old");
            Check(switchAttempted == switchesBefore && serviceDispatches.Count == dispatchesBefore + 1, "current_service_rechecks_readiness_without_termination");
        }

        var raceOperations = new FormOperations(root,
            (progress, token) => Task.Run(() => InstallEngine.Install(archive, catalog, root, entries, token, progress.Report), token),
            start => Task.CompletedTask,
            () => Task.CompletedTask,
            InspectOldService: () => Task.FromResult<Soda.AssetQuickRead.ServiceReadiness.VerifiedOldBridge?>(mockOldBridge),
            SwitchOldService: bridge => Task.FromResult(false),
            ConfirmSwitch: () => true);

        using (var form = new InstallForm(true, operations with { ConfirmSwitch = null }))
        {
            var switchesBefore = switchAttempted; var dispatchesBefore = serviceDispatches.Count;
            Show(form); Button(form, "开始安装").PerformClick(); Pump(() => Has(form, "切换到新版"));
            Button(form, "切换到新版").PerformClick(); Application.DoEvents();
            Check(switchAttempted == switchesBefore && serviceDispatches.Count == dispatchesBefore, "missing_confirmation_zero_dispatch_or_termination");
            Button(form, "关闭").PerformClick(); Check(form.IsDisposed, "missing_confirmation_can_close");
        }

        using (var form = new InstallForm(true, raceOperations))
        {
            Show(form);
            Button(form, "开始安装").PerformClick();
            Pump(() => Has(form, "切换到新版"));
            Button(form, "切换到新版").PerformClick();
            Pump(() => Has(form, "重试启动"));
            Check(Has(form, "重试启动") && !Has(form, "切换到新版"), "race_rejection_falls_back_to_retry");
            Button(form, "关闭").PerformClick();
            Check(form.IsDisposed, "race_form_disposed");
        }

        var foreignOperations = new FormOperations(root,
            (progress, token) => Task.Run(() => InstallEngine.Install(archive, catalog, root, entries, token, progress.Report), token),
            start => throw new IOException("port_conflict"),
            () => Task.CompletedTask,
            InspectOldService: () => Task.FromResult<Soda.AssetQuickRead.ServiceReadiness.VerifiedOldBridge?>(null),
            SwitchOldService: null,
            ConfirmSwitch: null);

        using (var form = new InstallForm(true, foreignOperations))
        {
            Show(form);
            Button(form, "开始安装").PerformClick();
            Pump(() => Has(form, "重试启动"));
            Check(Has(form, "重试启动") && !Has(form, "切换到新版"), "foreign_occupant_no_switch_button");
            Button(form, "关闭").PerformClick();
            Check(form.IsDisposed, "foreign_form_disposed");
        }

        return passed;
    }
    private static bool Has(Form form, string label) => form.Controls.OfType<Button>().Any(button => button.Text == label && button.Enabled);
    private static Button Button(Form form, string label) => form.Controls.OfType<Button>().Single(button => button.Text == label);
    private static void Show(Form form)
    { form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual; form.Location = new Point(-32000, -32000); form.Opacity = 0; form.Show(); }
    private static void Pump(Func<bool> condition, Form? form = null)
    { var timeout = DateTime.UtcNow.AddSeconds(20); while (!condition()) { Application.DoEvents(); if (DateTime.UtcNow > timeout) throw new Exception("button_handler_timeout:" + (form is null ? "unknown" : string.Join(";", form.Controls.OfType<Panel>().SelectMany(panel => panel.Controls.Cast<Control>()).Select(control => control.Text).Concat(form.Controls.OfType<Button>().Select(button => button.Text + ":visible=" + button.Visible + ":enabled=" + button.Enabled))))); Thread.Sleep(5); } Application.DoEvents(); }
}
