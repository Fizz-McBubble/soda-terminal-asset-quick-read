using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows.Forms;

namespace Soda.Installation;

// These are status messages, never edit controls. Only a long diagnostic needs scrolling.
internal sealed class InstallDetails : Panel
{
    private readonly Label content = new() { UseMnemonic = false, TabStop = false, AutoSize = false };
    public InstallDetails()
    {
        TabStop = false;
        AutoScroll = true;
        ForeColor = Color.FromArgb(86, 83, 107);
        AccessibleRole = AccessibleRole.StaticText;
        Controls.Add(content);
        TextChanged += (_, _) => { content.Text = Text; AutoScrollPosition = Point.Empty; };
        Layout += (_, _) =>
        {
            var scrolls = NeedsFocus(content.Height, ClientSize.Height);
            SetStyle(ControlStyles.Selectable, scrolls);
            TabStop = scrolls;
        };
        GotFocus += (_, _) => content.Invalidate();
        LostFocus += (_, _) => content.Invalidate();
        content.Paint += (_, e) =>
        {
            if (!Focused || !ShowFocusCues) return;
            var frame = ClientRectangle;
            frame.Offset(-content.Left, -content.Top);
            ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(frame, -1, -1));
        };
    }

    internal static bool NeedsFocus(int total, int viewport) => viewport > 0 && total > viewport;

    internal static int? ScrollTarget(Keys key, int current, int line, int viewport, int total)
    {
        if (!NeedsFocus(total, viewport)) return null;
        int end = total - viewport;
        int page = Math.Max(line, viewport - line);
        int? target = key switch
        {
            Keys.Up => current - line, Keys.Down => current + line,
            Keys.PageUp => current - page, Keys.PageDown => current + page,
            Keys.Home => 0, Keys.End => end, _ => null,
        };
        return target is int value ? Math.Clamp(value, 0, end) : null;
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (Focused && ScrollTarget(keyData, -AutoScrollPosition.Y, Font.Height, ClientSize.Height, content.Height) is int y)
        {
            AutoScrollPosition = new Point(0, y);
            content.Invalidate();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    internal int Fit(int width, int min, int max)
    {
        int Measure(int w) => content.GetPreferredSize(new Size(w, 0)).Height + 2;
        int needed = Measure(width);
        int innerWidth = needed > max ? width - SystemInformation.VerticalScrollBarWidth : width;
        content.SetBounds(0, 0, innerWidth, innerWidth == width ? needed : Measure(innerWidth));
        return Math.Clamp(needed, min, max);
    }
}

internal sealed class SetupButton : Button
{
    internal bool Primary { get; init; }
    private bool hover, pressed;
    internal SetupButton()
    {
        FlatStyle = FlatStyle.Flat;
        FlatAppearance.BorderSize = 0;
        Cursor = Cursors.Hand;
        TabStop = true;
        UseVisualStyleBackColor = false;
        SetStyle(ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); hover = pressed = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { base.OnMouseDown(e); pressed = e.Button == MouseButtons.Left; Invalidate(); }
    protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); pressed = false; Invalidate(); }
    protected override void OnPaint(PaintEventArgs e)
    {
        // FlatStyle.Flat is opaque. Paint the corners on every buffer reuse.
        e.Graphics.Clear(BackColor);
        var fill = !Enabled ? 0xEFEEF4 : Primary ? pressed ? 0x403378 : hover ? 0x514399 : 0x5B4BAD
            : pressed ? 0xE5E0FC : hover ? 0xF1EEFF : 0xFFFFFF;
        var ink = !Enabled ? 0x79758B : Primary ? 0xFFFFFF : hover ? 0x49399A : 0x39354E;
        var edge = Focused && ShowFocusCues ? 0x322565 : Primary ? 0x504197 : 0xD8D5E6;
        RoundBox(e.Graphics, ClientRectangle, Height / 4f, fill, edge);
        TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, Color.FromArgb(255, Color.FromArgb(ink)),
            TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        if (Focused && ShowFocusCues)
            ControlPaint.DrawFocusRectangle(e.Graphics, Rectangle.Inflate(ClientRectangle, -5, -5), Primary ? Color.White : Color.Black, BackColor);
    }

    internal static void RoundBox(Graphics g, Rectangle rect, float radius, int fill, int border)
    {
        if (rect.Width < 2 || rect.Height < 2) return;
        var d = Math.Min(radius * 2, Math.Min(rect.Width, rect.Height) - 1);
        using var path = new GraphicsPath();
        path.AddArc(.5f, .5f, d, d, 180, 90);
        path.AddArc(rect.Width - d - .5f, .5f, d, d, 270, 90);
        path.AddArc(rect.Width - d - .5f, rect.Height - d - .5f, d, d, 0, 90);
        path.AddArc(.5f, rect.Height - d - .5f, d, d, 90, 90);
        path.CloseFigure();
        var state = g.Save();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.PixelOffsetMode = PixelOffsetMode.Half;
        using var brush = new SolidBrush(Color.FromArgb(255, Color.FromArgb(fill)));
        using var pen = new Pen(Color.FromArgb(255, Color.FromArgb(border)));
        g.FillPath(brush, path);
        g.DrawPath(pen, path);
        g.Restore(state);
    }
}

// Reserve the buttons first. Only the content above them can scroll on a
// very short desktop. The standard geometry is unchanged whenever it fits.
internal readonly record struct SetupViewport(int Top, int StatusTop, int Gap, int LocationGap, int ActionGap,
    int Bottom, int MinDetails, int MaxDetails, int CardLimit, bool ScrollCard)
{
    internal static SetupViewport Measure(int width, int available, int statusHeight, int lineHeight)
    {
        int U(int px) => (int)Math.Round(px * (width / 520f));
        SetupViewport Plan(bool compact)
        {
            int top = U(compact ? 6 : 18), status = U(compact ? 68 : 80), gap = U(compact ? 3 : 6);
            int location = U(compact ? 5 : 10), actions = U(compact ? 8 : 18), bottom = U(compact ? 8 : 20);
            var cardLimit = Math.Max(1, available - top - actions - U(42) - bottom);
            var space = cardLimit - status - statusHeight - 2 * gap - U(6) - location - U(78);
            var max = Math.Max(lineHeight, Math.Min(U(112), space));
            return new(top, status, gap, location, actions, bottom, Math.Min(U(40), max), max,
                cardLimit, space < lineHeight);
        }
        var normal = Plan(false);
        return normal.MaxDetails < U(40) || normal.ScrollCard ? Plan(true) : normal;
    }
}

// Both tools use the same geometry. Size from the actual client width after WinForms scales it.
internal static class SetupView
{
    internal static void Bind(Form form, Panel card, Label title, Label version, Label status, ProgressBar progress,
        InstallDetails details, InstallLocationRow location, Button primary, Button cancel, Button uninstall, Button feedback)
    {
        form.BackColor = Color.White;
        form.Font = new Font("Microsoft YaHei UI", 9f);
        form.ClientSize = new Size(520, 342);
        form.StartPosition = FormStartPosition.CenterScreen;
        form.FormBorderStyle = FormBorderStyle.FixedDialog;
        form.MaximizeBox = form.MinimizeBox = false;
        title.Font = new Font(form.Font.FontFamily, 16f, FontStyle.Bold);
        status.Font = new Font(form.Font.FontFamily, 10.5f, FontStyle.Bold);
        title.ForeColor = status.ForeColor = Color.FromArgb(34, 31, 55);
        version.ForeColor = Color.FromArgb(92, 76, 157);
        title.TextAlign = version.TextAlign = ContentAlignment.MiddleLeft;
        status.UseMnemonic = false;
        primary.Font = new Font(form.Font, FontStyle.Bold);
        card.TabIndex = 5;
        card.Controls.AddRange([title, version, status, progress, details, location]);
        form.Controls.AddRange([card, primary, cancel, uninstall, feedback]);
        form.AcceptButton = primary;
        form.CancelButton = cancel;
        var logo = card.Controls.OfType<PictureBox>().FirstOrDefault();
        bool placing = false;
        void Arrange()
        {
            if (placing || form.IsDisposed || form.Disposing || form.ClientSize.Width < 260 || form.WindowState == FormWindowState.Minimized) return;
            placing = true;
            try
            {
                int U(int px) => (int)Math.Round(px * (form.ClientSize.Width / 520f));
                int x = U(26), cardWidth = form.ClientSize.Width - x * 2;
                var area = form.IsHandleCreated ? Screen.FromControl(form).WorkingArea : Rectangle.Empty;
                int available = area.IsEmpty ? int.MaxValue : area.Height - (form.Height - form.ClientSize.Height);
                int StatusHeight(int width) => Math.Max(U(23), status.GetPreferredSize(new Size(width, 0)).Height + 1);
                var view = SetupViewport.Measure(form.ClientSize.Width, available, StatusHeight(cardWidth), details.Font.Height + 2);
                var scroll = -card.AutoScrollPosition.Y;
                if (scroll > 0) card.AutoScrollPosition = Point.Empty;
                card.AutoScroll = view.ScrollCard;
                int w = view.ScrollCard ? cardWidth - SystemInformation.VerticalScrollBarWidth : cardWidth;
                logo?.SetBounds(0, U(2), U(46), U(46));
                int start = logo == null ? 0 : U(58);
                int headerWidth = w - start;
                if (Math.Max(title.PreferredWidth, version.PreferredWidth) <= headerWidth - U(94)) headerWidth -= U(94);
                title.SetBounds(start, 0, headerWidth, U(30));
                version.SetBounds(start, U(30), headerWidth, U(22));
                status.SetBounds(0, view.StatusTop, w, StatusHeight(w));
                details.SetBounds(0, status.Bottom + view.Gap, w, details.Fit(w, view.MinDetails, view.MaxDetails));
                progress.SetBounds(0, details.Bottom + view.Gap, w, U(6));
                location.SetBounds(0, progress.Bottom + view.LocationGap, w, U(78));
                location.Arrange();
                card.SetBounds(x, view.Top, cardWidth, Math.Min(view.CardLimit, location.Bottom));
                if (view.ScrollCard && scroll > 0) card.AutoScrollPosition = new Point(0, scroll);
                var top = card.Bottom + view.ActionGap;
                void Put(Button b, int left, int width) => b.SetBounds(left, top, U(width), U(42));
                Put(primary, card.Right - U(126), 126);
                Put(cancel, (primary.Visible ? primary.Left - U(8) : card.Right) - U(80), 80);
                Put(uninstall, x, 80);
                Put(feedback, uninstall.Visible ? uninstall.Right + U(8) : x, 142);
                var height = primary.Bottom + view.Bottom;
                if (form.ClientSize.Height != height) form.ClientSize = new Size(form.ClientSize.Width, height);
                if (!area.IsEmpty && form.Visible && form.Opacity > 0 && form.Bounds.IntersectsWith(area))
                    form.Top = Math.Clamp(form.Top, area.Top, Math.Max(area.Top, area.Bottom - form.Height));
                card.Invalidate();
            }
            finally { placing = false; }
        }
        card.Paint += (_, e) =>
        {
            float unit = card.Width / 468f;
            var g = e.Graphics;
            if (card.AutoScroll) g.TranslateTransform(0, card.AutoScrollPosition.Y);
            using var line = new Pen(Color.FromArgb(229, 227, 239), unit);
            g.DrawLine(line, 0, 64 * unit, card.Width, 64 * unit);
            if (version.Right > card.Width - 90 * unit) return;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            int[] heights = [4, 6, 12, 8, 17, 28, 14, 22, 9, 6, 14, 8, 4];
            for (int i = 0; i < heights.Length; ++i)
            {
                using var pen = new Pen(Color.FromArgb(70 + heights[i] * 6, 104, 85, 182), 3 * unit)
                    { StartCap = LineCap.Round, EndCap = LineCap.Round };
                float cx = card.Width - (77 - 6 * i) * unit;
                g.DrawLine(pen, cx, (25 - heights[i] / 2f) * unit, cx, (25 + heights[i] / 2f) * unit);
            }
        };
        form.Layout += (_, _) => Arrange();
        form.Shown += (_, _) => { Arrange(); form.ActiveControl = primary.Visible && primary.Enabled ? primary : cancel; };
        version.TextChanged += (_, _) => Arrange();
        form.DpiChanged += (_, _) => form.BeginInvoke(Arrange);
        status.TextChanged += (_, _) => Arrange();
        details.TextChanged += (_, _) => Arrange();
        primary.VisibleChanged += (_, _) => Arrange();
        uninstall.VisibleChanged += (_, _) => Arrange();
        form.AutoScaleDimensions = new SizeF(96, 96);
        form.AutoScaleMode = AutoScaleMode.Dpi;
        form.ResumeLayout(true);
        Arrange();
    }
}

internal sealed class InstallLocationRow : Panel
{
    private readonly ComboBox drives = new() { DropDownStyle = ComboBoxStyle.DropDownList };
    // Keep both the drive and the application directory visible. Text and
    // accessibility always hold the original path for copy/open actions.
    private sealed class PathLabel : Label
    {
        private readonly ToolTip tip = new();
        public PathLabel() { UseMnemonic = false; TabStop = false; }
        protected override void OnTextChanged(EventArgs e)
        {
            base.OnTextChanged(e);
            tip.SetToolTip(this, Text);
        }
        protected override void Dispose(bool disposing)
        {
            if (disposing) tip.Dispose();
            base.Dispose(disposing);
        }
        protected override void OnPaint(PaintEventArgs e) =>
            TextRenderer.DrawText(e.Graphics, Text, Font, ClientRectangle, ForeColor,
                TextFormatFlags.SingleLine | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPrefix | TextFormatFlags.PathEllipsis);
    }
    private readonly PathLabel path = new();
    private readonly Label label = new() { TextAlign = ContentAlignment.MiddleLeft };
    private readonly SetupButton open = new();
    private readonly SetupButton copy = new();
    internal string SelectedPath => path.Text;
    private readonly ManagedInstallLocation location;
    private readonly string[] paths;
    private bool choosing;
    public bool Choosing => choosing;

    internal InstallLocationRow(ManagedInstallLocation location, string current, bool existing, bool english)
        : this(location, existing ? [current] : location.Choices(false).ToArray(), english) { }

    internal InstallLocationRow(ManagedInstallLocation location, string[] paths, bool english)
    {
        this.location = location;
        this.paths = paths;
        choosing = paths.Length > 1;
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw, true);
        BackColor = Color.White;
        var tint = Color.FromArgb(246, 245, 252);
        label.BackColor = path.BackColor = open.BackColor = copy.BackColor = tint;
        label.Text = english ? "Install location" : "安装位置";
        label.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
        label.ForeColor = Color.FromArgb(60, 53, 90);
        copy.Text = english ? "Copy path" : "复制路径";
        copy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(path.Text);
                copy.Text = english ? "Copied" : "已复制";
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                MessageBox.Show(this, english ? "Clipboard busy. Try again." : "剪贴板正忙，请重试。", label.Text);
            }
        };
        drives.AccessibleName = english ? "Installation drive" : "安装盘";
        drives.Visible = choosing;
        drives.Items.AddRange(paths.Select(p => (object)(Path.GetPathRoot(p) ?? "")).ToArray());
        drives.SelectedIndexChanged += (_, _) =>
        {
            if (drives.SelectedIndex < 0) return;
            path.Text = paths[drives.SelectedIndex];
            path.AccessibleDescription = path.Text;
            copy.Text = english ? "Copy path" : "复制路径";
        };
        path.AccessibleName = label.Text;
        path.ForeColor = Color.FromArgb(50, 45, 75);
        drives.SelectedIndex = 0;
        open.Text = english ? "Open folder" : "打开目录";
        open.Visible = !choosing && Directory.Exists(path.Text);
        open.Click += (_, _) =>
        {
            try
            {
                if (!Directory.Exists(path.Text)) throw new DirectoryNotFoundException();
                Process.Start(new ProcessStartInfo(path.Text) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
            {
                MessageBox.Show(this, english ? "Folder unavailable. Copy the installation path to File Explorer." : "暂时无法打开，请复制安装路径到资源管理器。", label.Text);
            }
        };
        Controls.AddRange([label, drives, path, copy, open]);
        open.VisibleChanged += (_, _) => Arrange();
        Arrange();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        SetupButton.RoundBox(e.Graphics, ClientRectangle, Height * .15f, 0xF6F5FC, 0xE3DFF3);
    }

    internal void Arrange()
    {
        int U(int px) => (int)Math.Round(px * Width / 468f);
        label.SetBounds(U(14), U(9), U(138), U(30));
        drives.SetBounds(U(154), U(10), U(72), U(28));
        open.SetBounds(Width - U(112), U(9), U(98), U(30));
        copy.SetBounds((open.Visible ? open.Left - U(6) : Width - U(14)) - U(86), U(9), U(86), U(30));
        path.SetBounds(U(12), U(40), Width - U(24), U(28));
    }

    internal bool ConfirmSelection()
    {
        if (!choosing) return true;
        try { location.SelectFirstInstall(paths[drives.SelectedIndex]); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        choosing = false;
        drives.Visible = false;
        return true;
    }

    internal void Installed() => open.Visible = Directory.Exists(path.Text);
}
