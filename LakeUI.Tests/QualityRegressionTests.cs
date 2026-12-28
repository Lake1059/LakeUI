using System.Diagnostics;
using System.Drawing.Imaging;
using System.Reflection;
using LakeUI;
using Vortice.Direct2D1;

internal static class QualityRegressionTests
{
    private const BindingFlags Instance = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static void Run(string backendName)
    {
        var backend = ParseBackend(backendName);
        CheckRestoredDefaults();
        GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
        VerifyPanelImageScaling(backend, backendName);
        VerifyAnimatedPanel(backend);
        VerifySmoothScrollTextQuality(backend, backendName);
        UIScaleTests.CheckTextQuality(backend);
        Console.WriteLine($"{backendName}: original defaults retained, cubic panel scaling, and smooth-scroll text parity passed.");
    }

    private static void CheckRestoredDefaults()
    {
        Require(GlobalOptions.GlobalSSAA == GlobalOptions.SuperSamplingScaleEnum.OFF,
            $"Default GlobalSSAA must remain OFF, got {GlobalOptions.GlobalSSAA}.");
        Require(GlobalOptions.GlobalTextQuality == GlobalOptions.TextQualityMode.ClearType,
            $"Default text quality must remain ClearType, got {GlobalOptions.GlobalTextQuality}.");
        Require(GlobalOptions.GlobalAntialiasMode == Vortice.Direct2D1.AntialiasMode.PerPrimitive,
            "Default geometry antialiasing must remain PerPrimitive.");
        Require(GlobalOptions.GetEffectiveSsaaScale(GlobalOptions.SuperSamplingScaleEnum.OFF) == 1,
            "OFF must keep the default effective SSAA at 1x.");
        foreach (Control control in new Control[]
        {
            new ModernPanel(), new ModernButton(), new ModernTextBox(), new ModernListBox(),
            new ModernComboBox(), new UltraDetailListView(), new Ultra2DChart(), new ProgressRing()
        })
        {
            using (control)
            {
                var source = (D3D_ISuperSamplingSource)control;
                Require(source.SuperSamplingScale == GlobalOptions.SuperSamplingScaleEnum.OFF,
                    $"{control.GetType().Name} default SSAA must remain OFF, got {source.SuperSamplingScale}.");
                if (control is Ultra2DChart chart)
                    Require(chart.AutoSkipDenseData, "Ultra2DChart AutoSkipDenseData default must remain True.");
                if (control is ModernComboBox combo)
                    Require(combo.DropDownBackdropDownsampleFactor == 4, "ModernComboBox backdrop downsample default must remain 4.");
            }
        }
        using var menu = new ModernContextMenu();
        Require(menu.BackdropDownsampleFactor == 4, "ModernContextMenu backdrop downsample default must remain 4.");
        using var chrome = new ThisIsYourWindow();
        Require(chrome.BackdropDownsampleFactor == 4, "ThisIsYourWindow backdrop downsample default must remain 4.");
        Require(FloatingToolTipForm.BackdropDownsampleFactor == 4 && MessageDialogOptions.BackdropDownsampleFactor == 4,
            "Tooltip and dialog backdrop downsample defaults must remain 4.");
        Console.WriteLine("Options guard: original GlobalOptions, per-control SSAA, backdrop downsample, and chart defaults retained.");
    }

    private static void VerifyPanelImageScaling(RenderBackend backend, string backendName)
    {
        using var image = new Bitmap(32, 24, PixelFormat.Format32bppPArgb);
        using (var graphics = Graphics.FromImage(image))
        {
            graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
            graphics.Clear(Color.FromArgb(255, 21, 37, 66));
            using var red = new SolidBrush(Color.FromArgb(255, 238, 67, 54));
            using var gold = new SolidBrush(Color.FromArgb(255, 248, 205, 74));
            using var cyan = new SolidBrush(Color.FromArgb(255, 39, 192, 219));
            using var white = new SolidBrush(Color.FromArgb(255, 248, 248, 248));
            graphics.FillEllipse(red, 3.25f, 2.75f, 16.5f, 16.5f);
            graphics.FillRectangle(gold, 16.4f, 4.2f, 11.2f, 4.1f);
            graphics.FillPolygon(cyan, [new PointF(4.2f, 19.3f), new PointF(19.1f, 10.4f), new PointF(27.4f, 21.1f)]);
            using var thin = new Pen(white, 1.1f);
            graphics.DrawLine(thin, 8.3f, 21.7f, 24.6f, 2.2f);
        }

        var bounds = new Rectangle(0, 0, 160, 120);
        using var host = RenderingRegression.Host();
        host.ClientSize = new Size(352, 148);
        using var panel = new ModernPanel
        {
            Bounds = new Rectangle(8, 8, bounds.Width, bounds.Height), BorderSize = 0, BorderRadius = 0,
            BackColor = Color.Black, BackColor1 = Color.Black, OverlayColor = Color.Transparent,
            Image = image, ImageMode = ModernPanel.ImageFillMode.Fill
        };
        using var reference = new ImageProbe { Bounds = new Rectangle(184, 8, bounds.Width, bounds.Height) };
        reference.Draw11 = context =>
        {
            reference.Draws++;
            context.FillRectangle(reference.ClientRectangle, Color.Black);
            context.DrawImage(image, new RectangleF(0, 0, reference.Width, reference.Height),
                interpolation: Vortice.Direct2D1.InterpolationMode.HighQualityCubic);
        };
        reference.Draw12 = context =>
        {
            reference.Draws++;
            context.FillRectangle(reference.ClientRectangle, Color.Black);
            context.DrawMaskedImage(image, new RectangleF(0, 0, reference.Width, reference.Height),
                default, 0, 0, null, cubicSampling: true);
        };
        host.Controls.AddRange([panel, reference]);
        host.Show();
        D3D_V5Presentation.FlushPendingFrame();
        Pump(() => Published(panel, backend) && Published(reference, backend), "panel image quality first frame");

        D3D_V5Presentation.RequestRender(panel);
        D3D_V5Presentation.RequestRender(reference);
        D3D_V5Presentation.FlushPendingFrame();
        Pump(() => Published(panel, backend) && Published(reference, backend), "panel image quality publication");

        var expected = ScrollChromeTests.Read(reference, bounds, backend);
        var actual = ScrollChromeTests.Read(panel, bounds, backend);
        Require(expected.Any(value => value < 32) && expected.Any(value => value > 220),
            $"{backendName} image fixture did not produce contrast.");
        var differences = expected.Zip(actual, (left, right) => Math.Abs(left - right)).ToArray();
        Require(differences.Max() <= 1, $"{backendName} ModernPanel image scaling diverged from cubic reference: max={differences.Max()}, mismatched={differences.Count(value => value > 0)}.");
        Console.WriteLine($"{backendName} ModernPanel image: 32x24 scaled to 160x120 matched explicit cubic HighQualityCubic reference (max delta {differences.Max()}).");

        var beforeLinear = reference.Draws;
        if (backend == RenderBackend.Direct3D11)
        {
            reference.Draw11 = context =>
            {
                reference.Draws++;
                context.FillRectangle(reference.ClientRectangle, Color.Black);
                context.DrawImage(image, new RectangleF(0, 0, reference.Width, reference.Height),
                    interpolation: Vortice.Direct2D1.InterpolationMode.Linear);
            };
        }
        else
        {
            reference.Draw12 = context =>
            {
                reference.Draws++;
                context.FillRectangle(reference.ClientRectangle, Color.Black);
                context.DrawMaskedImage(image, new RectangleF(0, 0, reference.Width, reference.Height),
                    default, 0, 0, null, cubicSampling: false);
            };
        }
        D3D_V5Presentation.RequestRender(reference);
        D3D_V5Presentation.FlushPendingFrame();
        Pump(() => reference.Draws > beforeLinear && Published(reference, backend), "panel image linear comparison");
        var linear = ScrollChromeTests.Read(reference, bounds, backend);
        Require(!expected.AsSpan().SequenceEqual(linear),
            $"{backendName} panel image fixture did not distinguish cubic from linear sampling.");
    }

    private static void VerifyAnimatedPanel(RenderBackend backend)
    {
        // Two 50 ms frames (red, blue), one pass. The original must stay red.
        using var stream = new MemoryStream(Convert.FromBase64String(
            "R0lGODlhAgACAIEAAP8AAAAAAAAAAAAAACH/C05FVFNDQVBFMi4wAwEBAAAh+QQABQAAACwAAAAAAgACAAAIBgABCAQQEAAh+QQBBQABACwAAAAAAgACAIEAAP8AAAAAAAAAAAAIBgABCAQQEAA7"));
        using var image = (Bitmap)Image.FromStream(stream);
        // Hold the image lock used by DecodeImage: presentation must not wait for the worker.
        var clone = (Image)image.Clone();
        using (var decoder = new D3D_AnimationFrameDecoder(clone, FrameDimension.Time))
        {
            lock (clone)
            {
                decoder.Prefetch(1);
                Require(!decoder.TryPresent(), "An unfinished decode must not stall the UI or publish a partial frame.");
            }
            Require(SpinWait.SpinUntil(decoder.TryPresent, 3000), "Frame decode timed out.");
            var blue = decoder.Pixels;
            var key = decoder.CacheKey;
            decoder.Prefetch(0);
            Require(SpinWait.SpinUntil(decoder.TryPresent, 3000) && decoder.Pixels[2] == 255 && blue[0] == 255,
                "Prefetch must not overwrite the displayed buffer.");
            decoder.Prefetch(1);
            Require(SpinWait.SpinUntil(decoder.TryPresent, 3000) && decoder.Pixels == blue && Equals(key, decoder.CacheKey),
                "Looping must reuse the two pixel buffers and the GPU frame key.");
        }
        using var host = RenderingRegression.Host();
        using var panel = new ModernPanel
        {
            Size = new Size(64, 64), BorderSize = 0, BorderRadius = 12, BackColor1 = Color.Black,
            OverlayColor = Color.Transparent, Image = image, ImageMode = ModernPanel.ImageFillMode.Fill
        };
        host.Controls.Add(panel);
        host.Show();
        var scheduler = typeof(ModernPanel).GetField("_animationScheduler", Instance)!;
        Pump(() => scheduler.GetValue(panel) is D3D_AnimationHelper { IsFrameLoopRunning: false } && Published(panel, backend),
            "animated panel final frame");
        var pixel = ScrollChromeTests.Read(panel, new Rectangle(32, 32, 1, 1), backend);
        Require(pixel[0] > 220 && pixel[2] < 32 && image.GetPixel(0, 0).R == 255,
            $"{backend} animated panel must retain blue without selecting a frame on the caller's image.");
        panel.Image = null;
        panel.Image = image;
        panel.Image = null;
        Require(scheduler.GetValue(panel) == null, "Replacing an animation must release the frame loop.");
    }

    private static void VerifySmoothScrollTextQuality(RenderBackend backend, string backendName)
    {
        var previousQuality = GlobalOptions.GlobalTextQuality;
        var previousSsaa = GlobalOptions.GlobalSSAA;
        var conditions = new (GlobalOptions.TextQualityMode Mode, GlobalOptions.SuperSamplingScaleEnum Scale, string Label)[]
        {
            (GlobalOptions.TextQualityMode.ClearType, GlobalOptions.SuperSamplingScaleEnum.OFF, "default ClearType x1"),
            (GlobalOptions.TextQualityMode.Outline, GlobalOptions.SuperSamplingScaleEnum.x4, "Outline x4"),
            (GlobalOptions.TextQualityMode.Outline, GlobalOptions.SuperSamplingScaleEnum.OFF, "Outline x1"),
            (GlobalOptions.TextQualityMode.Grayscale, GlobalOptions.SuperSamplingScaleEnum.x2, "Grayscale x2"),
            (GlobalOptions.TextQualityMode.Aliased, GlobalOptions.SuperSamplingScaleEnum.OFF, "Aliased x1")
        };
        try
        {
            foreach (var (mode, scale, label) in conditions)
            {
                GlobalOptions.GlobalTextQuality = mode;
                GlobalOptions.GlobalSSAA = scale;
                using var host = RenderingRegression.Host();
                host.ClientSize = new Size(320, 160);
                using var font = new Font("Consolas", 10.5f);
                using var box = new ModernTextBox
                {
                    Dock = DockStyle.Fill, MultiLine = true, WordWrap = true, ShowLineNumbers = true,
                    AllowSmoothScroll = true, AnimationDuration = 300, AnimationFPS = 0,
                    Font = font, LineHeight = 22, CaretColor = Color.Transparent,
                    BackColor1 = Color.FromArgb(18, 24, 34), ForeColor = Color.FromArgb(235, 240, 247),
                    SyntaxHighlighter = new ScrollHighlighter(), EnableSyntaxHighlight = true,
                    SuperSamplingScale = scale,
                    Text = string.Join('\n', Enumerable.Range(0, 28).Select(i => $"{i:D3}  TypeScript value_{i} = alpha / beta + {i * 17};"))
                };
                host.Controls.Add(box);
                host.Show();
                D3D_V5Presentation.FlushPendingFrame();
                Pump(() => Published(box, backend), $"{label} smooth-scroll setup");
                var offset = typeof(ModernTextBox).GetField("_scrollPixelOffset", Instance)!;
                var running = typeof(ModernTextBox).GetField("_scrollAnimationRunning", Instance)!;
                offset.SetValue(box, 36.375f);

                running.SetValue(box, false);
                var staticFrame = Capture(box, backend);
                running.SetValue(box, true);
                var scrollingFrame = Capture(box, backend);
                var delta = staticFrame.Zip(scrollingFrame, (left, right) => Math.Abs(left - right)).Max();
                Require(delta == 0, $"{backendName} {label}: smooth-scroll text differed from settled DrawText (max {delta}).");

                offset.SetValue(box, 36.625f);
                var movedFrame = Capture(box, backend);
                Require(!movedFrame.AsSpan().SequenceEqual(scrollingFrame), $"{backendName} {label}: scrolling did not preserve fractional motion.");
                running.SetValue(box, false);
                Console.WriteLine($"{backendName} textbox {label}: scrolling matched settled frame byte-for-byte at 36.375px and retained 0.25px motion.");
            }
        }
        finally
        {
            GlobalOptions.GlobalTextQuality = previousQuality;
            GlobalOptions.GlobalSSAA = previousSsaa;
        }
    }

    private static byte[] Capture(ModernTextBox box, RenderBackend backend)
    {
        if (backend == RenderBackend.Direct3D11) return ScrollChromeTests.Read(box, box.ClientRectangle, backend);
        var presenter = D3D12StartupDispatch.FindPresenter(box);
        var revision = presenter.RenderCount;
        D3D_V5Presentation.RequestRender(box);
        Pump(() => presenter.RenderCount > revision && Published(box, backend), "DX12 quality frame publication");
        return TabBackdropRegressionTests.ReadDx12Pixels(box, box.ClientRectangle);
    }

    private static RenderBackend ParseBackend(string name) => name switch
    {
        "DX11" => RenderBackend.Direct3D11,
        "DX12" => RenderBackend.Direct3D12,
        _ => throw new ArgumentException("Expected DX11 or DX12.")
    };

    private static bool Published(Control control, RenderBackend backend) => D3D_V5Presentation.HasPublishedFrame(control, backend) &&
        (backend != RenderBackend.Direct3D12 || D3D12StartupDispatch.FindPresenter(control).Atlas?.HasPendingPublication == false);

    private static void Pump(Func<bool> ready, string reason)
    {
        var timer = Stopwatch.StartNew();
        while (!ready() && timer.ElapsedMilliseconds < 8000) { Application.DoEvents(); Thread.Sleep(1); }
        Require(ready(), $"Timed out waiting for {reason}: {GlobalOptions.BackendStartupError}");
    }

    private static void Require(bool condition, string message) => RenderingRegression.Require(condition, message);

    private sealed class ScrollHighlighter : ModernTextBox.ISyntaxHighlighter
    {
        public ModernTextBox.SyntaxHighlightResult HighlightLine(int lineIndex, string lineText, int previousLineState) =>
            new([new(0, 3, Color.Cyan), new(5, 10, Color.Pink), new(16, Math.Min(12, lineText.Length), Color.Gold)], 0);
    }

    private sealed class ImageProbe : Control, V5_IGpuPresentationSource, D3D_IGpuRenderable, ID3D12Renderable, D3D_IBackgroundOpacitySource
    {
        internal Action<D3D_PaintContext>? Draw11;
        internal Action<D3D12_PaintContext>? Draw12;
        internal int Draws;
        public bool IsBackgroundOpaque => true;
        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) => D3D_PaintBridge.PaintRenderable(e, this, this);
        public void RenderGpu(D3D_PaintContext context) => Draw11?.Invoke(context);
        public void RenderGpu12(D3D12_PaintContext context) => Draw12?.Invoke(context);
    }
}
