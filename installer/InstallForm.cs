namespace Soda.AssetQuickRead.Setup;

// Keep the scanner installer's brand, spacing and status hierarchy.
// Installation still requires a click because protocol files are downloaded.
internal sealed partial class InstallForm
{
    private readonly Label text = new();
    private readonly SodaProgressBar progress = new();
    private readonly Button action = new();
    private readonly Button cancel = new();
    private readonly Button uninstall = new();
    private readonly Button feedback = new();
    private readonly Panel card = new();
    private readonly TextBox details = new();
    private static readonly Color Purple = Color.FromArgb(107, 89, 148);
    private InstallerFeedbackReport? lastFeedbackReport;
    private string? lastFeedbackUrl;

    private void InitializeInterface()
    {
        SuspendLayout();
        Text = NativeUi.Text("Soda Terminal · 资产快读", "Soda Terminal · Asset Quick Read"); ClientSize = new Size(520, 348);
        FormBorderStyle = FormBorderStyle.FixedDialog; MaximizeBox = false; MinimizeBox = false;
        StartPosition = FormStartPosition.CenterScreen; BackColor = Color.White;
        Font = new Font("Microsoft YaHei UI", 9f); Padding = new Padding(32);
        card.Location = new Point(32, 24); card.Size = new Size(456, 244); card.BackColor = Color.White;
        using var brandStream = typeof(InstallForm).Assembly.GetManifestResourceStream("soda-brand-icon.png");
        if (brandStream is not null)
        {
            var image = new Bitmap(brandStream);
            card.Controls.Add(new PictureBox { Location = new Point(0, 0), Size = new Size(44, 44),
                Image = image, SizeMode = PictureBoxSizeMode.Zoom, AccessibleName = "Soda Terminal" });
        }
        using var iconStream = typeof(InstallForm).Assembly.GetManifestResourceStream("soda-brand-icon.ico");
        if (iconStream is not null) Icon = new Icon(iconStream);
        card.Controls.Add(new Label { Location = new Point(58, 0), Size = new Size(398, 30),
            Text = NativeUi.Text("资产快读", "Asset Quick Read"), Font = new Font("Microsoft YaHei UI", 17f, FontStyle.Bold), ForeColor = Color.FromArgb(34, 30, 43) });
        card.Controls.Add(new Label { Location = new Point(59, 32), Size = new Size(395, 22),
            Text = NativeUi.Text("安装版本 ", "Setup version ") + InstallEngine.Version, ForeColor = Color.FromArgb(108, 101, 120), Name = "version" });
        text.Location = new Point(0, 82); text.Size = new Size(454, NativeUi.IsEnglish ? 46 : 36);
        text.Font = new Font("Microsoft YaHei UI", 10.5f); text.ForeColor = Color.FromArgb(55, 48, 67);
        text.Text = NativeUi.Text("安装后，返回网页连接即可读取。", "After setup, return to the website to connect Asset Quick Read."); text.AccessibleRole = AccessibleRole.StaticText;
        progress.Location = new Point(0, 130); progress.Size = new Size(456, 6);
        progress.Visible = false; progress.AccessibleName = NativeUi.Text("安装进度", "Installation progress");
        details.Location = new Point(0, 150); details.Size = new Size(456, 88);
        details.ForeColor = Color.FromArgb(108, 101, 120); details.BackColor = Color.White;
        details.BorderStyle = BorderStyle.None; details.ReadOnly = true;
        details.Multiline = true; details.ScrollBars = NativeUi.IsEnglish ? ScrollBars.Vertical : ScrollBars.None; details.TabIndex = 3;
        details.TabStop = false;
        details.AccessibleName = NativeUi.Text("安装详情", "Installation details");
        UpdateDetails(NativeUi.Text("安装到当前用户目录，并添加开始菜单入口。安装后保留当前与上一版本以供回退，自动清理更早的已验证程序文件。\r\n开始读取需在网页确认并允许管理员权限。", "Setup installs for your Windows user and adds a Start menu shortcut. It keeps the current and previous versions for rollback and removes verified files from older versions.\r\nTo start a read, confirm on the website and allow administrator access."));
        card.Controls.AddRange([text, progress, details]); Controls.Add(card);
        StyleButton(action, NativeUi.Text("开始安装", "Install"), true); action.TabIndex = 0;
        StyleButton(cancel, NativeUi.Text("关闭", "Close"), false); cancel.TabIndex = 1;
        StyleButton(uninstall, NativeUi.Text("卸载", "Uninstall"), false); uninstall.TabIndex = 4; uninstall.Visible = false;
        uninstall.Click += async (_, _) => await UninstallAsync();
        StyleButton(feedback, NativeUi.Text("反馈安装问题", "Report issue"), false); feedback.TabIndex = 2; feedback.Visible = false;
        feedback.Click += (_, _) => OnFeedbackClicked();
        Controls.AddRange([action, cancel, uninstall, feedback]); AcceptButton = action; CancelButton = cancel;
        AutoScaleDimensions = new SizeF(96, 96); AutoScaleMode = AutoScaleMode.Dpi;
        ResumeLayout(false); PerformLayout(); LayoutFooter();
        Shown += (_, _) => { LayoutFooter(); details.Select(0, 0); ActiveControl = action.Visible && action.Enabled ? action : cancel; };
        DpiChanged += (_, _) => BeginInvoke(LayoutFooter);
    }

    private static void StyleButton(Button button, string label, bool primary)
    {
        button.Text = label; button.Size = new Size(primary ? 124 : (label.Length > 4 ? 110 : 84), 36);
        button.BackColor = primary ? Purple : Color.White;
        button.ForeColor = primary ? Color.White : Color.FromArgb(108, 101, 120);
        button.FlatStyle = FlatStyle.Flat; button.Cursor = Cursors.Hand; button.UseVisualStyleBackColor = false;
        button.FlatAppearance.BorderSize = primary ? 0 : 1;
        button.FlatAppearance.BorderColor = primary ? Purple : Color.FromArgb(236, 233, 242);
        button.FlatAppearance.MouseOverBackColor = primary ? Color.FromArgb(91, 73, 132) : Color.FromArgb(248, 246, 252);
    }

    private int Unit(int logical) => (int)Math.Round(logical * card.Width / 456f);
    private void LayoutFooter()
    {
        action.Location = new Point(ClientSize.Width - Unit(32) - action.Width, ClientSize.Height - Unit(58));
        cancel.Location = new Point(Unit(32), ClientSize.Height - Unit(58));
        uninstall.Location = new Point(Unit(126), ClientSize.Height - Unit(58));
        feedback.Location = new Point(action.Left - Unit(10) - feedback.Width, ClientSize.Height - Unit(58));
    }
    private void UpdateDetails(string message) { details.Text = message; details.Select(0, 0); }
    internal void SetInstalledVersion(string? current, bool installationTraces = false)
    {
        if (current is null && !installationTraces) return;
        if (current is not null) card.Controls["version"]!.Text = NativeUi.Text("当前 ", "Current ") + current + NativeUi.Text("  →  安装 ", "  →  Setup ") + InstallEngine.Version;
        var upgrade = current is not null && current != InstallEngine.Version;
        action.Text = upgrade ? NativeUi.Text("升级安装", "Upgrade") : NativeUi.Text("修复安装", "Repair setup");
        uninstall.Visible = true;
        text.Text = upgrade ? NativeUi.Text("已有资产快读，可以升级到新版本。", "A newer version of Asset Quick Read can be installed.") : NativeUi.Text("已检测到资产快读，可以修复安装。", "Asset Quick Read is installed and can be repaired.");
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
            using var fill = new SolidBrush(Purple);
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
