using Soda.Installation;

namespace Soda.AssetQuickRead.Setup;

// Keep the scanner installer's brand, spacing and status hierarchy.
// Installation still requires a click because protocol files are downloaded.
internal sealed partial class InstallForm
{
    private readonly Label text = new();
    private readonly SodaProgressBar progress = new();
    private readonly Button action = new SetupButton { Primary = true };
    private readonly Button cancel = new SetupButton();
    private readonly Button uninstall = new SetupButton();
    private readonly Button feedback = new SetupButton();
    private readonly Panel card = new();
    private readonly Soda.Installation.InstallDetails details = new();
    private Soda.Installation.InstallLocationRow locationRow = null!;
    private InstallerFeedbackReport? lastFeedbackReport;
    private string? lastFeedbackUrl;

    private void InitializeInterface()
    {
        SuspendLayout();
        Text = NativeUi.Text("Soda Terminal · 资产快读", "Soda Terminal · Asset Quick Read");
        using var brandStream = typeof(InstallForm).Assembly.GetManifestResourceStream("soda-brand-icon.png");
        if (brandStream is not null)
        {
            var image = new Bitmap(brandStream);
            card.Controls.Add(new PictureBox {
                Image = image, SizeMode = PictureBoxSizeMode.Zoom, AccessibleName = "Soda Terminal" });
        }
        using var iconStream = typeof(InstallForm).Assembly.GetManifestResourceStream("soda-brand-icon.ico");
        if (iconStream is not null) Icon = new Icon(iconStream);
        var title = new Label { Text = NativeUi.Text("资产快读", "Asset Quick Read") };
        var version = new Label { Text = NativeUi.Text("安装版本 ", "Setup version ") + InstallEngine.Version, Name = "version" };
        text.Text = NativeUi.Text("准备安装资产快读", "Ready to install Asset Quick Read");
        text.AccessibleRole = AccessibleRole.StaticText;
        progress.Visible = false; progress.AccessibleName = NativeUi.Text("安装进度", "Installation progress");
        details.AccessibleName = NativeUi.Text("安装详情", "Installation details");
        UpdateDetails(NativeUi.Text("仅为当前用户安装，并在开始菜单添加入口。\r\n开始读取时，请在网页确认并允许管理员权限。",
            "Setup adds a Start menu shortcut for your account.\r\nTo read assets, confirm on the website and allow admin access."));
        var root = testOperations?.Root ?? InstallEngine.DefaultRoot;
        locationRow = new(InstallEngine.Location, root,
            previewOnly || HasInstallationTraces(root, new RegistryUninstallStore().Read()), NativeUi.IsEnglish);
        action.Text = NativeUi.Text("开始安装", "Install"); action.TabIndex = 0;
        cancel.Text = NativeUi.Text("关闭", "Close"); cancel.TabIndex = 1;
        uninstall.Text = NativeUi.Text("卸载", "Uninstall"); uninstall.TabIndex = 4; uninstall.Visible = false;
        uninstall.Click += async (_, _) => await UninstallAsync();
        feedback.Text = NativeUi.Text("反馈安装问题", "Report issue"); feedback.TabIndex = 2; feedback.Visible = false;
        feedback.Click += (_, _) => OnFeedbackClicked();
        SetupView.Bind(this, card, title, version, text, progress, details, locationRow, action, cancel, uninstall, feedback);
    }
    private void UpdateDetails(string message) => details.Text = message;

    internal void SetInstalledVersion(string? current, bool installationTraces = false)
    {
        if (current is null && !installationTraces) return;
        var upgrade = current is not null && current != InstallEngine.Version;
        if (upgrade) card.Controls["version"]!.Text = NativeUi.Text("当前 ", "Current ") + current + NativeUi.Text("   ·   新版本 ", "   ·   New ") + InstallEngine.Version;
        UpdateDetails(NativeUi.Text("沿用原安装位置，保留上一版本以便回退。\r\n开始读取时，请在网页确认并允许管理员权限。",
            "Setup keeps your install location and the previous version for rollback.\r\nTo read assets, confirm on the website and allow admin access."));
        action.Text = upgrade ? NativeUi.Text("升级安装", "Upgrade") : NativeUi.Text("修复安装", "Repair setup");
        uninstall.Visible = true;
        text.Text = upgrade ? NativeUi.Text("升级资产快读", "Upgrade Asset Quick Read") : NativeUi.Text("修复资产快读", "Repair Asset Quick Read");
    }
    private async Task UninstallAsync()
    {
        if ((previewOnly && testOperations is null) || running is not null || serviceStarting) return;
        if (testOperations is null && MessageBox.Show(AssetUninstall.Confirmation, AssetUninstall.ConfirmationTitle,
            MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        running = new CancellationTokenSource(); action.Enabled = cancel.Enabled = uninstall.Enabled = false;
        text.Text = NativeUi.Text("正在卸载资产快读…", "Uninstalling Asset Quick Read…"); progress.Visible = true; progress.Indeterminate = true;
        var diagnostics = activeDiagnostics ??= new InstallerDiagnostics(Path.Combine(testOperations?.Root ?? InstallEngine.DefaultRoot, "installer-diagnostics"));
        diagnostics.Record("uninstall");
        try
        {
            if (testOperations is not null) await testOperations.Uninstall();
            else
            {
            using var stub = InstallRegistration.OpenUninstaller();
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stub));
            await Task.Run(() => AssetUninstall.Remove(InstallEngine.DefaultRoot, InstallEngine.ReadCatalog(), new UserRegistration(), new RegistryUninstallStore(), hash, running.Token));
            }
            text.Text = NativeUi.Text("已卸载，读取结果和账户数据已保留。", "Uninstalled. Read results and account data were kept.");
            UpdateDetails(NativeUi.Text("已核实的程序与入口已移除。共享驱动、读取结果、账户数据和未知文件保留，可重新安装。", "Setup removed verified program files and shortcuts. The shared driver, read results, account data and unrecognized files were kept. You can reinstall."));
            installed = null; serviceStarted = true; serviceStarting = false; pendingOldBridge = null;
            uninstall.Visible = false; action.Text = NativeUi.Text("完成", "Done");
            feedback.Visible = false; lastFeedbackReport = null; lastFeedbackUrl = null;
            cancel.Visible = false;
            card.Controls["version"]!.Text = NativeUi.Text("资产快读已卸载", "Asset Quick Read was uninstalled");
            progress.Value = 100;
        }
        catch (Exception error)
        {
            var code = AssetUninstall.FailureCode(error); diagnostics.Record("uninstall", code); diagnostics.CaptureFailure(error);
            ShowUninstallError(code, diagnostics);
        }
        finally { progress.Indeterminate = false; running.Dispose(); running = null; action.Enabled = cancel.Enabled = uninstall.Enabled = true; }
    }
    internal void ShowUninstallError(string code, InstallerDiagnostics? diagnostics = null)
    {
        text.Text = InstallerDiagnostics.UninstallMessage(code);
        UpdateDetails(InstallerDiagnostics.UninstallRecovery(code) + NativeUi.Text("\r\n诊断代码：", "\r\nDiagnostic code: ") + code + NativeUi.Text("\r\n可点击“反馈安装问题”提交有限诊断。", "\r\nSelect Report issue to review and send the limited diagnostic report."));
        progress.Visible = false;
        lastFeedbackReport = diagnostics?.BuildSafeReport(code) ?? InstallerFeedback.CreateSafeReport("uninstall", code, 0, []);
        lastFeedbackUrl = InstallerFeedback.BuildLaunchUrl(lastFeedbackReport); feedback.Visible = true;
    }
    internal void ShowInstallError(string message, InstallerDiagnostics? diagnostics = null)
    {
        var code = InstallerDiagnostics.Code(new IOException(message));
        lastFeedbackReport = diagnostics?.BuildSafeReport(code) ?? InstallerFeedback.CreateSafeReport("failed", code, 0, []);
        text.Text = InstallerDiagnostics.Message(code, lastFeedbackReport.Failure);
        var recovery = InstallerDiagnostics.RecoveryAction(code);
        UpdateDetails(recovery.Length == 0
            ? NativeUi.Text("诊断代码：", "Diagnostic code: ") + code + NativeUi.Text("\r\n可点击“反馈安装问题”发送诊断。", "\r\nSelect Report issue to review and send the diagnostic report.")
            : recovery + NativeUi.Text("\r\n诊断代码：", "\r\nDiagnostic code: ") + code);
        progress.Visible = false; action.Text = NativeUi.Text("重试", "Retry");
        lastFeedbackUrl = InstallerFeedback.BuildLaunchUrl(lastFeedbackReport);
        feedback.Visible = true;
    }

    private void OnFeedbackClicked()
    {
        if (lastFeedbackReport is null || lastFeedbackUrl is null) return;
        var launched = false;
        try
        {
            if (testOperations?.LaunchBrowser is not null)
            {
                testOperations.LaunchBrowser(lastFeedbackUrl);
                launched = true;
            }
            else
            {
                launched = InstallerFeedback.TryLaunchBrowser(lastFeedbackUrl);
            }
        }
        catch
        {
            launched = false;
        }

        if (launched)
        {
            UpdateDetails(NativeUi.Text("已请求打开反馈页面。", "The feedback page was sent to your browser."));
            return;
        }

        var copied = false;
        try
        {
            if (testOperations?.SetClipboard is not null)
            {
                testOperations.SetClipboard(lastFeedbackUrl);
                copied = true;
            }
            else if (testOperations is null)
            {
                copied = InstallerFeedback.TrySetClipboard(lastFeedbackUrl);
            }
        }
        catch
        {
            copied = false;
        }

        UpdateDetails(copied
            ? NativeUi.Text("反馈页未能打开。已复制反馈链接，可粘贴到浏览器打开。诊断尚未发送。", "The feedback page could not open. Paste the copied link into your browser. The report has not been sent.")
            : NativeUi.Text("反馈页未能打开，反馈链接也未能复制。请启动浏览器后重试。", "The feedback page and clipboard are unavailable. Open your browser and try again."));
    }

    // Internal fixture does not run install, protocol, browser or service actions.
    internal void ApplyRenderFixture(string state)
    {
        switch (state)
        {
            case "initial": feedback.Visible = false; lastFeedbackReport = null; lastFeedbackUrl = null; break;
            case "preparing": text.Text = NativeUi.Text("正在准备组件…", "Preparing components…"); progress.Visible = true; progress.Indeterminate = true; action.Visible = false; cancel.Text = NativeUi.Text("取消", "Cancel"); feedback.Visible = false; lastFeedbackReport = null; lastFeedbackUrl = null; break;
            case "progress": text.Text = NativeUi.Text("正在安装资产快读…", "Installing Asset Quick Read…"); progress.Visible = true; progress.Value = 47; action.Visible = false; cancel.Text = NativeUi.Text("取消", "Cancel"); feedback.Visible = false; lastFeedbackReport = null; lastFeedbackUrl = null; break;
            case "starting": text.Text = NativeUi.Text("安装完成，正在启动连接服务…", "Setup complete. Starting the connection service…"); progress.Visible = true; progress.Value = 100; action.Visible = false; cancel.Text = NativeUi.Text("关闭", "Close"); cancel.Enabled = false; feedback.Visible = false; lastFeedbackReport = null; lastFeedbackUrl = null; break;
            case "completion":
            case "started": text.Text = NativeUi.Text("安装完成，请返回网页连接。", "Setup complete. Return to the website to connect."); progress.Visible = true; progress.Value = 100; action.Text = NativeUi.Text("完成", "Done"); feedback.Visible = false; lastFeedbackReport = null; lastFeedbackUrl = null;
                UpdateDetails(NativeUi.Text("资产快读连接服务已启动。开始读取仍需在网页确认并允许管理员权限。\r\n读取结果和账户数据已保留。", "The connection service is running. Confirm on the website and allow administrator access to start a read.\r\nRead results and account data were kept.")); break;
            case "start-error": text.Text = NativeUi.Text("安装完成，连接服务未启动，请重试启动。", "Setup complete. The connection service did not start. Try starting it again."); progress.Visible = true; progress.Value = 100; action.Text = NativeUi.Text("重试启动", "Retry start"); feedback.Visible = false; lastFeedbackReport = null; lastFeedbackUrl = null;
                UpdateDetails(NativeUi.Text("连接服务启动失败。请关闭已有资产快读后重试启动。\r\n读取结果和账户数据已保留，无需重新安装。", "The connection service did not start. Close the existing Asset Quick Read and try starting it again.\r\nRead results and account data were kept. Reinstalling is unnecessary.")); break;
            case "cancelled": text.Text = NativeUi.Text("安装已取消，可以重新安装。", "Setup was cancelled. You can install again."); action.Text = NativeUi.Text("重新安装", "Install again"); feedback.Visible = false; lastFeedbackReport = null; lastFeedbackUrl = null; break;
            case "error": ShowInstallError("synthetic_download_failure"); break;
            default: throw new InvalidOperationException("test_preview_state_invalid");
        }
    }
    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        // Top-level settings and size messages also cover preference changes and minimization.
        if (m.Msg is 0x001A or 0x0005) progress?.RefreshMotionPreference();
    }

    private sealed class SodaProgressBar : ProgressBar
    {
        private readonly System.Windows.Forms.Timer _animation = new() { Interval = 40 };
        private int _offset;
        private bool _indeterminate;
        private bool _animationsEnabled;
        private bool _animationDisposed;

        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
        [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
        private static extern bool ReadSystemParameter(uint action, uint parameter, out int value, uint flags);

        public bool Indeterminate
        {
            get => _indeterminate;
            set { _indeterminate = value; UpdateAnimation(); Invalidate(); }
        }

        public SodaProgressBar()
        {
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
            _animation.Tick += (_, _) =>
            {
                _offset = (_offset + 7) % Math.Max(1, Width + Width / 3);
                Invalidate();
            };
        }

        internal void RefreshMotionPreference()
        {
            if (_animationDisposed) return;
            // SPI_GETCLIENTAREAANIMATION reads the accessibility animation preference.
            _animationsEnabled = ReadSystemParameter(0x1042, 0, out var enabled, 0)
                && enabled != 0 && SystemInformation.UIEffectsEnabled;
            if (!_animationsEnabled) _offset = 0;
            UpdateAnimation();
            Invalidate();
        }

        private void UpdateAnimation()
        {
            if (_animationDisposed) return;
            _animation.Enabled = _indeterminate && _animationsEnabled
                && Visible && IsHandleCreated && !IsDisposed && !Disposing
                && FindForm()?.WindowState != FormWindowState.Minimized;
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            RefreshMotionPreference();
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            UpdateAnimation();
        }

        protected override void OnHandleDestroyed(EventArgs e)
        {
            if (!_animationDisposed) _animation.Stop();
            base.OnHandleDestroyed(e);
        }

        protected override AccessibleObject CreateAccessibilityInstance() => new ProgressStateAccessibleObject(this);

        // The native range provider only sees Value, which can belong to the previous phase.
        // Expose the same state as the custom painted control instead of a stale percentage.
        private sealed class ProgressStateAccessibleObject : ControlAccessibleObject
        {
            private readonly SodaProgressBar _owner;
            public ProgressStateAccessibleObject(SodaProgressBar owner) : base(owner) { _owner = owner; }
            public override AccessibleRole Role => AccessibleRole.ProgressBar;
            public override string? Value
            {
                get => _owner._indeterminate ? NativeUi.Text("正在处理", "Working") : $"{_owner.Value}%";
                set => throw new InvalidOperationException("Progress is read-only.");
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            e.Graphics.Clear(Color.FromArgb(239, 235, 247));
            using var fill = new SolidBrush(Color.FromArgb(91, 75, 173));
            if (_indeterminate)
            {
                // A stationary busy segment has no percentage or completion meaning.
                var left = _animationsEnabled ? _offset - Width / 3 : Width / 3;
                e.Graphics.FillRectangle(fill, left, 0, Width / 3, Height);
            }
            else e.Graphics.FillRectangle(fill, 0, 0, Width * Value / Math.Max(1, Maximum), Height);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !_animationDisposed)
            {
                _animation.Stop();
                _animation.Dispose();
                _animationDisposed = true;
            }
            base.Dispose(disposing);
        }

        protected override void WndProc(ref Message m)
        {
            base.WndProc(ref m);
            if (m.Msg == 0x402) Invalidate();
        }
    }
}
