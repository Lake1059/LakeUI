using LakeUI;
using System.Reflection;
using static RenderingRegression;

internal static class UIScaleTests
{
    private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(object owner, string name) => (T)owner.GetType().GetField(name, Fields)!.GetValue(owner)!;
    private static int Px(int logical, float scale) => (int)Math.Round((double)logical * scale, MidpointRounding.AwayFromZero);

    internal static void Run(string backend)
    {
        GlobalOptions.SetRenderBackendAsync(backend == "DX11" ? RenderBackend.Direct3D11 : RenderBackend.Direct3D12).GetAwaiter().GetResult();
        try
        {
            CheckControls();
            CheckAnchors();
            CheckDpi();
            CheckHost(backend);
            CheckListLabelEdit();
            CheckNewWindow();
            CheckTabPages();
            CheckTextQuality(backend == "DX11" ? RenderBackend.Direct3D11 : RenderBackend.Direct3D12);
        }
        finally { GlobalOptions.UIScale = 1; }
    }

    private static void CheckControls()
    {
        foreach (var value in new[] { float.NaN, float.PositiveInfinity, 0, -1, 9 })
        {
            try { GlobalOptions.UIScale = value; throw new Exception("Invalid zoom accepted"); }
            catch (ArgumentOutOfRangeException) { }
        }
        using var host = Host();
        using var panel = new Panel { Bounds = new Rectangle(9, 11, 250, 156) };
        host.Controls.Add(panel);
        var types = typeof(ModernTextBox).Assembly.GetExportedTypes().Where(t => !t.IsAbstract && typeof(IUIScaleAware).IsAssignableFrom(t) && t != typeof(LakeUserControl));
        foreach (var t in types)
        {
            if (t.GetConstructor(Type.EmptyTypes) is null) continue;
            var c = (Control)Activator.CreateInstance(t)!;
            c.Bounds = new Rectangle(13, 19, 157, 57);
            panel.Controls.Add(c);
        }
        Require(panel.Controls.Count >= 26, "Missing control coverage");
        var original = panel.Controls.Cast<Control>().ToDictionary(c => c, c => c.Bounds);
        foreach (var zoom in new[] { 1.25f, 1.73f, .75f, 1.5f, 1f })
        {
            GlobalOptions.UIScale = zoom;
            foreach (var (c, b) in original)
            {
                var logical = GlobalOptions.LayoutOf(c);
                Require(logical.Bounds == b && c.Width == Px(b.Width, zoom) && c.Height == Px(b.Height, zoom),
                    $"{c.GetType().Name} {zoom}: expected {b}, logical={logical.Bounds}, actual={c.Bounds}");
                Require(!c.IsHandleCreated, "Zoom created a hidden handle");
            }
        }
        Console.WriteLine($"{original.Count} control types passed handle-free scale cycles");
    }

    private static void CheckAnchors()
    {
        using var host = Host();
        using var panel = new Panel { Dock = DockStyle.Fill };
        host.Controls.Add(panel);
        using var button = new ModernButton { Bounds = new Rectangle(171, 117, 105, 39), Anchor = AnchorStyles.Bottom | AnchorStyles.Right };
        using var editor = new ModernTextBox { Bounds = new Rectangle(13, 61, 266, 37), Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right };
        panel.Controls.AddRange([button, editor]);
        host.Show();
        Application.DoEvents();
        foreach (var factor in new[] { 1.25f, 1.5f, .75f, 1f })
        {
            GlobalOptions.UIScale = factor;
            Application.DoEvents();
            Require(button.Bounds == new Rectangle(171, 117, 105, 39) && editor.Bounds == new Rectangle(13, 61, 266, 37),
                $"Anchor drift at {factor} button={button.Bounds}, editor={editor.Bounds}, panel={panel.Bounds}");
        }
    }

    private static void CheckHost(string backend)
    {
        using var host = Host();
        host.Size = new Size(511, 381);
        using var chrome = new ThisIsYourWindow { CaptionHeight = 33, BorderSize = 0 };
        using var panel = new ModernPanel { Dock = DockStyle.Fill };
        using var box = new ModernTextBox { Bounds = new(17, 13, 217, 43), LineHeight = 25, Padding = new Padding(3, 4, 5, 6), Text = "清晰 LakeUI 0123" };
        using var button = new ModernButton { Bounds = new(19, 89, 131, 35), Text = box.Text, MinimumSize = new(31, 19), MaximumSize = new(400, 100) };
        panel.Controls.AddRange([box, button]);
        host.Controls.Add(panel);
        chrome.Attach(host);
        host.Show();
        Application.DoEvents();
        var original = host.Size;
        var design = box.Bounds;
        var start = host.Location;
        var fontSize = box.Font.SizeInPoints;
        var baseDpi = D3D_D2DInterop.GetCurrentDpi(host);
        foreach (var zoom in new[] { 1.25f, 2f, .875f, 1.333f, 1f })
        {
            GlobalOptions.UIScale = zoom;
            var s = zoom * baseDpi / 96;
            Application.DoEvents();
            Require(host.Size == new Size(Px(original.Width, zoom), Px(original.Height, zoom)) && host.Location == start,
                $"Window bounds changed incorrectly at {zoom}: {host.Bounds}, base={original}");
            Require(chrome.CaptionHeight == 33 && host.Padding.Top == Px(33, s) && panel.DeviceLayout.Top == host.Padding.Top,
                $"Chrome at {zoom}: inset={host.Padding.Top} panel={panel.DeviceLayout.Bounds}");
            Require(box.Bounds == design && box.DeviceLayout.Width == Px(design.Width, s) && box.DeviceLayout.Height == Px(design.Height, s),
                $"Editor {zoom}: base={design}, logical={box.Bounds}, actual={box.DeviceLayout.Bounds}");
            Require(box.Padding == new Padding(3,4,5,6) && button.MinimumSize == new Size(31,19) && button.MaximumSize == new Size(400,100), "Padding or min/max drifted");
            Require(Field<float>(box, "_cachedDpiScale") == s && Field<int>(box, "_scaledLineHeight") == (int)Math.Round(25 * s), "Stale editor layout");
            Require(D3D_D2DInterop.GetCurrentDpi(box) == baseDpi && Math.Abs(D3D_D2DInterop.GetDWriteFontSizePx(box.Font, s) - fontSize * 96 / 72 * s) < .01f, "Text scale mismatch");
            button.Width = 137;
            button.Location = new Point(23, 87);
            Require(button.Width == 137 && button.DeviceLayout.Width == Px(137, s) && button.DeviceLayout.Left == Px(23, s), "Runtime assignment wasn't logical");
            D3D_V5Presentation.RequestRender(box);
            Require(((D3D_IRenderCacheOwner)Field<D3D11_MovingTextCache>(box, "_movingTextCache")).CacheBytes == 0, "Static text used a scrolling mask");
        }
        Console.WriteLine($"{backend}: HWND, chrome, dock, text metrics and logical setters passed");
    }

    private static void CheckListLabelEdit()
    {
        using var host = Host();
        host.AutoScaleDimensions = new SizeF(96, 96);
        host.AutoScaleMode = AutoScaleMode.Dpi;
        using var list = new UltraDetailListView
        {
            Dock = DockStyle.Fill, BorderSize = 0, HeaderVisible = false, ContentPadding = Padding.Empty,
            ItemPadding = new Padding(7, 4, 9, 4), WordWrap = false
        };
        list.Columns.Add(new() { Width = 101 });
        list.Columns.Add(new() { Width = 117, AllowLabelEdit = true });
        list.Items.Add(new UltraDetailListView.ListItem(new UltraDetailListView.ListSubItem("first")));
        list.Items.Add(new UltraDetailListView.ListItem(
            new UltraDetailListView.ListSubItem("second"), new UltraDetailListView.ListSubItem("edit")));
        host.Controls.Add(list);
        host.Show();
        GlobalOptions.UIScale = 1.5f;
        list.开始标签编辑(1, 1);
        var editor = list.Controls.OfType<ModernTextBox>().Single();
        editor.Text = "draft";

        void CheckPlacement()
        {
            Application.DoEvents();
            var scale = D3D_D2DInterop.GetCurrentDpi(list) / 96f * GlobalOptions.UIScale;
            var cell = new Rectangle(list.Columns[0].Width, list.Items[0].CachedHeight, list.Columns[1].Width, list.Items[1].CachedHeight);
            var padding = new Padding((int)Math.Round(list.ItemPadding.Left * scale), 0, (int)Math.Round(list.ItemPadding.Right * scale), 0);
            Require(editor.Parent == list && editor.Visible && editor.Text == "draft", $"Lost active list edit at {scale}");
            Require(editor.DeviceLayout.Bounds == cell && editor.DeviceLayout.Padding == padding,
                $"List edit at {scale}: expected {cell} / {padding}, got {editor.DeviceLayout.Bounds} / {editor.DeviceLayout.Padding}");
        }

        CheckPlacement();
        list.Columns[0].Width += 5;
        CheckPlacement();
        var initialDpi = D3D_D2DInterop.GetCurrentDpi(host);
        foreach (var dpi in new[] { initialDpi == 144 ? 192 : 144, initialDpi })
        {
            var scale = dpi / 96f * GlobalOptions.UIScale;
            SendMessage(host.Handle, 0x2E0, dpi * 65537,
                [host.Left, host.Top, host.Left + Px(320, scale), host.Top + Px(220, scale)]);
            CheckPlacement();
            Require(D3D_D2DInterop.GetCurrentDpi(editor) == dpi, $"List edit did not switch to {dpi} DPI");
        }
        foreach (var zoom in new[] { 1.25f, .75f, 1f })
        {
            GlobalOptions.UIScale = zoom;
            CheckPlacement();
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SendMessage(nint hwnd, int message, nint wParam, int[] rect);

    internal static void RunDpiLayout(string backend)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Require(Application.HighDpiMode == HighDpiMode.PerMonitorV2, "Expected per-monitor DPI awareness.");
        GlobalOptions.SetRenderBackendAsync(backend == "DX11" ? RenderBackend.Direct3D11 : RenderBackend.Direct3D12).GetAwaiter().GetResult();
        using var host = Host();
        host.SuspendLayout();
        host.AutoScaleDimensions = new SizeF(96, 96);
        host.AutoScaleMode = AutoScaleMode.Dpi;
        using var panel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(5, 7, 9, 3) };
        using var box = new ModernTextBox { Bounds = new Rectangle(19, 21, 117, 39),
            Anchor = AnchorStyles.Bottom | AnchorStyles.Right, Padding = new Padding(3, 5, 7, 9), Margin = new Padding(5, 3, 7, 11),
            MinimumSize = new Size(31, 19), MaximumSize = new Size(301, 109) };
        using var top = new ModernButton { Dock = DockStyle.Top, Height = 31 };
        using var raw = new UserControl { Bounds = box.DeviceLayout.Bounds, Anchor = box.Anchor, Padding = box.DeviceLayout.Padding,
            Margin = box.DeviceLayout.Margin, MinimumSize = box.DeviceLayout.MinimumSize, MaximumSize = box.DeviceLayout.MaximumSize };
        panel.Controls.AddRange([box, top, raw]);
        host.Controls.Add(panel);
        host.ResumeLayout(false);
        host.Show();
        Application.DoEvents();
        static (Rectangle, Padding, Padding, Size, Size) Layout(Control c) => (c.Bounds, c.Padding, c.Margin, c.MinimumSize, c.MaximumSize);
        Require(Layout(box) == Layout(raw), $"Initial layout differs at {host.DeviceDpi} DPI");
        var initialDpi = host.DeviceDpi;
        foreach (var dpi in new[] { 144, 192, 120, 96, initialDpi })
        {
            if (dpi == host.DeviceDpi) continue;
            var s = dpi / 96f;
            SendMessage(host.Handle, 0x2E0, dpi * 65537, [host.Left, host.Top, host.Left + Px(320,s), host.Top + Px(220,s)]);
            // Capture native layout before the queued LakeUI invalidation can overwrite either control.
            var native = Layout(raw);
            var nativePanel = Layout(panel);
            var docked = Layout(top);
            Require(host.DeviceDpi == dpi && Layout(box) == native, $"Native layout at {dpi} DPI differed: {Layout(box)} vs {native}");
            Application.DoEvents();
            Require(Layout(box) == native && Layout(raw) == native && Layout(panel) == nativePanel && Layout(top) == docked,
                $"Queued update overwrote WinForms layout at {dpi} DPI: {Layout(box)} vs {native}");
            Require(Field<float>(box, "_cachedDpiScale") == s, "Editor skipped DPI metrics refresh");
            GlobalOptions.UIScale = 1.5f;
            Application.DoEvents();
            Require(Layout(box) == Layout(raw) && Field<float>(box, "_cachedDpiScale") == 1.5f * s,
                $"Layout mismatch with DPI × zoom at {dpi}");
            GlobalOptions.UIScale = 1;
            Application.DoEvents();
            Require(Layout(box) == native && Layout(raw) == native && Layout(panel) == nativePanel && Layout(top) == docked,
                $"Zoom round trip changed native layout at {dpi} DPI: {Layout(box)} vs {native}");
        }
        GlobalOptions.UIScale = 1.5f;
        using var second = Host();
        second.SuspendLayout();
        second.AutoScaleDimensions = new SizeF(96, 96);
        second.AutoScaleMode = AutoScaleMode.Dpi;
        using var btn = new ModernButton { Size = new(120, 40), Padding = new Padding(8) };
        using var chrome = new ThisIsYourWindow { CaptionHeight = 32, BorderSize = 0 };
        second.Controls.Add(btn);
        chrome.Attach(second);
        second.ResumeLayout(false);
        second.Show();
        Application.DoEvents();
        var monitorScale = second.DeviceDpi / 96f;
        var expected = new Size(Px(120, 1.5f * monitorScale), Px(40, 1.5f * monitorScale));
        Require(btn.DeviceLayout.Size == expected && btn.Size == new Size(120, 40) && btn.Padding == new Padding(8),
            $"Preset zoom applied startup DPI twice: {Layout(btn)}");
        using var added = new ModernButton { Size = new(120, 40), Padding = new Padding(8) };
        second.Controls.Add(added);
        Application.DoEvents();
        Require(added.DeviceLayout.Size == expected && added.DeviceLayout.Padding == btn.DeviceLayout.Padding,
            "Initial and dynamically added controls disagreed at the same DPI");
        Require(second.Padding.Top == Px(32, 1.5f * monitorScale), $"Startup chrome inset {second.Padding.Top}");
        foreach (var dpi in new[] { initialDpi == 144 ? 192 : 144, initialDpi })
        {
            var s = dpi / 96f * 1.5f;
            SendMessage(second.Handle, 0x2E0, dpi * 65537,
                [second.Left, second.Top, second.Left + Px(320, s), second.Top + Px(220, s)]);
            Application.DoEvents();
            Require(second.Padding.Top == Px(32, s) && second.Width == Px(320, s) && btn.DeviceLayout.Width == Px(120, s),
                $"Chrome + zoom at {dpi} DPI, inset {second.Padding.Top}, width {second.Width}, button {btn.DeviceLayout.Width}");
        }
        GlobalOptions.UIScale = 1;
        Application.DoEvents();
        Require(second.ClientSize.Width == Px(320, monitorScale) && btn.DeviceLayout.Width == Px(120, monitorScale),
            "Resetting user zoom changed the native DPI baseline");
        CheckLazyPageLayout();
        CheckListLabelEdit();
        Console.WriteLine($"{backend}: WinForms DPI layout preserved, startup DPI={initialDpi}.");
    }

    private static void CheckLazyPageLayout()
    {
        static Form CreatePage()
        {
            // Reproduce InitializeComponent completing native DPI scaling before the page is parented.
            var page = new Form();
            page.SuspendLayout();
            var root = new ModernPanel { Dock = DockStyle.Fill, Padding = new Padding(20) };
            var column = new ModernPanel { Dock = DockStyle.Left, Width = 100 };
            column.Controls.Add(new ModernTextBox { Dock = DockStyle.Top, Padding = new Padding(10, 0, 10, 0) });
            root.Controls.Add(column);
            page.AutoScaleDimensions = new(96, 96);
            page.AutoScaleMode = AutoScaleMode.Dpi;
            page.Controls.Add(root);
            page.ResumeLayout(false);
            return page;
        }

        using var host = Host();
        host.SuspendLayout();
        host.AutoScaleDimensions = new(96, 96);
        host.AutoScaleMode = AutoScaleMode.Dpi;
        using var tabs = new ModernTabListControl { Dock = DockStyle.Fill, TabStripWidth = 60 };
        tabs.Items.Add(new() { Text = "First", BoundControl = new Panel() });
        tabs.Items.Add(new() { Text = "Lazy", BoundControlFactory = CreatePage });
        host.Controls.Add(tabs);
        tabs.RefreshItems();
        host.ResumeLayout(false);
        host.Show();
        Application.DoEvents();
        Require(tabs.Items[1].BoundControl is null, "Page was created before selection");
        var initialDpi = host.DeviceDpi;
        var otherDpi = initialDpi == 144 ? 192 : 144;
        foreach (var (dpi, zoom) in new[] { (initialDpi, 1.5f), (otherDpi, 1.5f), (initialDpi, 1f) })
        {
            GlobalOptions.UIScale = zoom;
            var scale = dpi / 96f * zoom;
            if (dpi != host.DeviceDpi)
            {
                SendMessage(host.Handle, 0x2E0, dpi * 65537,
                    [host.Left, host.Top, host.Left + Px(320, scale), host.Top + Px(220, scale)]);
                Application.DoEvents();
            }
            tabs.SelectedIndex = 1;
            Application.DoEvents();
            var root = tabs.Items[1].BoundControl!.Controls[0];
            var column = root.Controls[0];
            var editor = column.Controls[0];
            Require(host.DeviceDpi == dpi && root.Visible && root.Bounds == root.Parent!.ClientRectangle &&
                Math.Abs(root.Padding.Left - Px(20, scale)) <= 1 && Math.Abs(column.Width - Px(100, scale)) <= 1 &&
                Math.Abs(editor.Padding.Left - Px(10, scale)) <= 1,
                $"Lazy page at {dpi} DPI × {zoom}: padding={root.Padding}, column={column.Width}, editor={editor.Padding}");
            tabs.SelectedIndex = 0;
        }
    }

    private static void CheckDpi()
    {
        using var host = Host();
        host.AutoScaleDimensions = new SizeF(96, 96);
        host.AutoScaleMode = AutoScaleMode.Dpi;
        using var box = new ModernTextBox { Bounds = new(19, 21, 117, 39), Text = "DPI" };
        using var embedded = new Form { TopLevel = false, AutoScaleMode = AutoScaleMode.Dpi, AutoScaleDimensions = new SizeF(96, 96) };
        using var child = new ModernButton { Bounds = new(7, 5, 55, 27) };
        embedded.Controls.Add(child);
        host.Controls.AddRange([box, embedded]);
        host.Show();
        Application.DoEvents();
        var font = box.Font.SizeInPoints;
        var dpi0 = host.DeviceDpi;
        foreach (var dpi in new[] { 144, 192, 120, dpi0 })
        {
            var s = dpi / 96f;
            SendMessage(host.Handle, 0x2E0, dpi * 65537, [host.Left, host.Top, host.Left + Px(320,s), host.Top + Px(220,s)]);
            child.DeviceLayout.Padding = new Padding(dpi / 8);
            child.DeviceLayout.Margin = new Padding(dpi / 12);
            child.DeviceLayout.MinimumSize = new Size(dpi / 6, dpi / 8);
            child.DeviceLayout.MaximumSize = new Size(dpi * 2, dpi);
            Application.DoEvents();
            Require(child.DeviceLayout.Padding == new Padding(dpi / 8) && child.DeviceLayout.Margin == new Padding(dpi / 12)
                && child.DeviceLayout.MinimumSize == new Size(dpi / 6, dpi / 8) && child.DeviceLayout.MaximumSize == new Size(dpi * 2, dpi),
                "DPI fallback replaced layout values explicitly assigned to a hidden child");
            Require(D3D_D2DInterop.GetCurrentDpi(host) == dpi && Field<float>(box, "_cachedDpiScale") == s, "Wrong monitor DPI after WM_DPICHANGED");
            Require(box.DeviceLayout.Width == Px(117, s) && box.Width == 117 && child.DeviceLayout.Width == Px(55, s) && child.Width == 55,
                $"DPI {dpi} logical/pixel mismatch, editor={box.Width}/{box.DeviceLayout.Width}, hidden={child.Width}/{child.DeviceLayout.Width}");
            Require(Math.Abs(D3D_D2DInterop.GetDWriteFontSizePx(box.Font, s) - font * dpi / 72) < .01, "Font DPI applied twice");
            GlobalOptions.UIScale = 1.375f;
            Require(box.DeviceLayout.Width == Px(117, s * 1.375f) && child.DeviceLayout.Width == Px(55, s * 1.375f), "DPI × zoom mismatch");
            using var added = new ModernButton { Bounds = new Rectangle(5, 9, 113, 33) };
            host.Controls.Add(added);
            Require(added.Width == 113 && added.DeviceLayout.Width == Px(113, s * 1.375f),
                $"New child at {dpi} DPI: {added.Width} / {added.DeviceLayout.Width}");
            GlobalOptions.UIScale = 1;
        }
        Console.WriteLine("WM_DPICHANGED, hidden controls, runtime creation and DPI × zoom passed");
    }

    private static void CheckTabPages()
    {
        using var host = Host();
        using var tabs = new ModernTabListControl { Dock = DockStyle.Fill };
        using var page1 = new Form { AutoScaleMode = AutoScaleMode.Dpi, AutoScaleDimensions = new(96, 96) };
        using var page2 = new Form { AutoScaleMode = AutoScaleMode.Dpi, AutoScaleDimensions = new(96, 96) };
        using var box = new ModernTextBox { Bounds = new(7, 11, 101, 29) };
        page2.Controls.Add(box);
        tabs.Items.Add(new() { Text = "One", BoundControl = page1 });
        tabs.Items.Add(new() { Text = "Two", BoundControl = page2 });
        host.Controls.Add(tabs);
        tabs.RefreshItems();
        host.Show();
        Application.DoEvents();
        GlobalOptions.UIScale = 1.5f;
        tabs.SelectedIndex = 1;
        Application.DoEvents();
        Require(box.Visible && box.Width == 101 && box.DeviceLayout.Width == 152 && Field<float>(box, "_cachedDpiScale") == 1.5f,
            $"Late tab activation {box.Width}/{box.DeviceLayout.Width}");
        tabs.SelectedIndex = 0;
        GlobalOptions.UIScale = 1;
        tabs.SelectedIndex = 1;
        Application.DoEvents();
        Require(box.Width == 101 && box.DeviceLayout.Width == 101, "Hidden page retained stale zoom");
    }

    private sealed class TextProbe : ModernTextBox
    {
        internal bool Reference;
        private RectangleF TextArea => new(DeviceLayout.Padding.Left, (DeviceLayout.Height - LineHeight) / 2f, short.MaxValue, LineHeight);
        public override void RenderGpu(D3D_PaintContext context)
        {
            if (!Reference) { base.RenderGpu(context); return; }
            context.FillRectangle(ClientRectangle, Color.White);
            context.DrawText(Text, Font, ForeColor, TextArea, Vortice.DirectWrite.TextAlignment.Leading, Vortice.DirectWrite.ParagraphAlignment.Center);
        }
        public override void RenderGpu12(D3D12_PaintContext context)
        {
            if (!Reference) { base.RenderGpu12(context); return; }
            context.FillRectangle(ClientRectangle, Color.White);
            context.DrawText(Text, Font, ForeColor, TextArea, 1, Vortice.DirectWrite.TextAlignment.Leading, Vortice.DirectWrite.ParagraphAlignment.Center);
        }
    }

    private static void CheckTextQuality(RenderBackend backend)
    {
        using var host = Host();
        using var box = new TextProbe { Size = new Size(220, 40), LineHeight = 25, Padding = new Padding(6),
            BorderSize = 0, BorderRadius = 0, BackColor1 = Color.White, ForeColor = Color.Black,
            CaretColor = Color.Transparent, Text = "Aa 123 清晰字形" };
        host.Controls.Add(box);
        host.Show();
        Application.DoEvents();
        byte[] Sample(bool reference)
        {
            box.Reference = reference;
            D3D_V5Presentation.RequestRender(box);
            Application.DoEvents();
            return ScrollChromeTests.Read(box, new Rectangle(5, 5, 173, 30), backend);
        }
        var previous = GlobalOptions.GlobalTextQuality;
        try
        {
            foreach (var mode in Enum.GetValues<GlobalOptions.TextQualityMode>())
            {
                GlobalOptions.GlobalTextQuality = mode;
                var actual = Sample(false);
                var expected = Sample(true);
                Require(actual.Any(b => b < 128) && actual.AsSpan().SequenceEqual(expected),
                    $"{backend} {mode} editor differed from DrawText by {actual.Zip(expected).Count(p => p.First != p.Second)} bytes");
            }
        }
        finally { GlobalOptions.GlobalTextQuality = previous; }
        Console.WriteLine($"{backend} static editor matched DrawText for all four quality modes");
    }

    private static void CheckNewWindow()
    {
        GlobalOptions.UIScale = 1.5f;
        using var host = Host();
        using var button = new ModernButton { Size = new(121, 41) };
        host.Controls.Add(button);
        host.Show();
        Application.DoEvents();
        Require(button.Width == 121 && button.DeviceLayout.Width == 182 && host.ClientSize.Width == 480, $"Initial zoom mismatch {button.Width}/{button.DeviceLayout.Width}, client={host.ClientSize}");
        GlobalOptions.UIScale = 1;
        Require(host.ClientSize.Width == 320 && button.DeviceLayout.Width == 121, "New host didn't restore");
    }
}
