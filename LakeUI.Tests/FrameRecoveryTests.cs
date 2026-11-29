using System.Diagnostics;
using LakeUI;
using Vortice.DXGI;

internal static class FrameRecoveryTests
{
    internal static void Run(string name)
    {
        var backend = name == "DX12" ? RenderBackend.Direct3D12 : RenderBackend.Direct3D11;
        GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
        using var firstHost = RenderingRegression.Host();
        using var secondHost = RenderingRegression.Host();
        using var first = new Surface();
        using var second = new Surface();
        firstHost.Controls.Add(first);
        secondHost.Controls.Add(second);
        firstHost.Show();
        secondHost.Show();
        PumpUntil(() => HasFrame(first, backend) && HasFrame(second, backend), "Initial frames");

        var normalDraws = first.Draws;
        first.Fill = Color.Orange;
        D3D_V5Presentation.RequestRenderBatched(first);
        D3D_V5Presentation.RequestRenderBatched(first);
        D3D_V5Presentation.FlushPendingFrame();
        Require(first.Draws == normalDraws + 1, "Repeated requests in one batch must coalesce.");
        TabBackdropRegressionTests.ExpectPixel(first, 4, 4, Color.Orange, backend);

        if (backend == RenderBackend.Direct3D12)
        {
            VerifyRendererRetry(first, second);
            VerifyHandleRecreationDuringDraw(first);
            VerifyChromeImages();
        }

        VerifyRegionalUpdates(first, backend);
        if (backend == RenderBackend.Direct3D12) VerifyMixedFormat(firstHost, first);

        var previousHandle = first.Handle;
        first.RecreateWindow();
        first.Size = new Size(108, 65);
        first.Fill = Color.DarkOrange;
        D3D_V5Presentation.RequestRenderBatched(first);
        PumpUntil(() => first.Handle != previousHandle && HasFrame(first, backend), "HWND recreation and resize");
        TabBackdropRegressionTests.ExpectPixel(first, 102, 60, Color.DarkOrange, backend);
        Console.WriteLine($"Frame recovery ({name}) passed.");
    }

    private static void VerifyRegionalUpdates(Surface surface, RenderBackend backend)
    {
        foreach (var (scale, fp16) in new[] { (1, false), (2, false), (4, false), (1, true), (2, true), (4, true) })
        {
            var dirty = new Rectangle(11, 10, 19, 15);
            surface.SuperSamplingScale = (GlobalOptions.SuperSamplingScaleEnum)scale;
            surface.UseFloatRendering = fp16;
            surface.Fill = Color.Blue;
            surface.Patch = Rectangle.Empty;
            D3D_V5Presentation.RequestRender(surface);
            PumpUntil(() => HasFrame(surface, backend), $"Preparing {scale}x, FP16={fp16}");
            surface.Patch = dirty;
            D3D_V5Presentation.RequestRender(surface, dirty);
            PumpUntil(() => HasFrame(surface, backend), $"Regional update at {scale}x, FP16={fp16}");
            if (backend == RenderBackend.Direct3D12)
                Require(surface.LastDx12Dirty == dirty, $"DX12 must restrict the resolve to the dirty area at {scale}x, FP16={fp16}.");
            // Sample away from the edge covered by DX11's cubic reconstruction.
            TabBackdropRegressionTests.ExpectPixel(surface, 8, 16, Color.Blue, backend);
            TabBackdropRegressionTests.ExpectPixel(surface, 17, 16, Color.Red, backend);
            TabBackdropRegressionTests.ExpectPixel(surface, 33, 16, Color.Blue, backend);
        }
        surface.SuperSamplingScale = GlobalOptions.SuperSamplingScaleEnum.OFF;
        surface.UseFloatRendering = false;
        surface.Patch = Rectangle.Empty;
    }

    private static void VerifyMixedFormat(Form host, Surface surface)
    {
        using var sdr = new Surface { Location = new Point(94, 6), Fill = Color.Lime };
        host.Controls.Add(sdr);
        var backend = RenderBackend.Direct3D12;
        PumpUntil(() => HasFrame(sdr, backend), "SDR sibling in the shared atlas");
        var sdrDraws = sdr.Draws;
        foreach (var floatOutput in new[] { true, false })
        {
            surface.FloatOutput = floatOutput;
            D3D_V5Presentation.RequestRender(surface);
            var expected = floatOutput ? ColorSpaceType.RgbFullG10NoneP709 : ColorSpaceType.RgbFullG22NoneP709;
            PumpUntil(() => HasFrame(surface, backend) && D3D12StartupDispatch.FindPresenter(surface).Atlas.ColorSpace == expected,
                $"Shared atlas color-space switch with FP16 output={floatOutput}");
            Require(sdr.Draws == sdrDraws, "Repacking the atlas for a format change must reuse SDR sibling content.");
            TabBackdropRegressionTests.ExpectPixel(sdr, 4, 4, Color.Lime);
        }
    }

    private static void VerifyRendererRetry(Surface first, Surface second)
    {
        var before = first.Draws;
        first.Fill = Color.Turquoise;
        first.FailNextDraw = true;
        D3D_V5Presentation.RequestRenderBatched(first);
        D3D_V5Presentation.RequestRenderBatched(second);
        D3D_V5Presentation.FlushPendingFrame();
        Require(first.Draws == before + 1 && !D3D12StartupDispatch.FindPresenter(second).Atlas.HasPendingPublication,
            "An aborted control recording must leave other controls able to publish.");
        PumpUntil(() => first.Draws == before + 2 && !D3D12StartupDispatch.FindPresenter(first).Atlas.HasPendingPublication,
            "Retry of an aborted renderer");
        TabBackdropRegressionTests.ExpectPixel(first, 4, 4, Color.Turquoise);
    }

    private static void VerifyHandleRecreationDuringDraw(Surface first)
    {
        var previousHandle = first.Handle;
        var before = first.Draws;
        first.DuringNextDx12Draw = first.RecreateWindow;
        first.Fill = Color.SteelBlue;
        D3D_V5Presentation.RequestRender(first);
        PumpUntil(() => first.Handle != previousHandle && first.Draws >= before + 2 && HasFrame(first, RenderBackend.Direct3D12),
            "HWND recreation during recording");
        TabBackdropRegressionTests.ExpectPixel(first, 4, 4, Color.SteelBlue);
    }

    private static void VerifyChromeImages()
    {
        using var form = RenderingRegression.Host();
        using var backdrop = new Bitmap(320, 240);
        using (var graphics = Graphics.FromImage(backdrop))
        {
            graphics.Clear(Color.Blue);
            graphics.FillRectangle(Brushes.Red, 0, 0, 320, 65);
        }
        using var captionImage = new Bitmap(16, 16);
        using (var graphics = Graphics.FromImage(captionImage)) graphics.Clear(Color.Lime);
        using var chrome = new ThisIsYourWindow
        {
            ShowAnimation = ThisIsYourWindow.WindowShowAnimationMode.None,
            BackdropMode = ThisIsYourWindow.BackdropModeEnum.Image,
            BackdropImage = backdrop,
            BackdropBlurRadius = 0,
            BackdropTintColor = Color.Transparent,
            BackdropNoiseOpacity = 0,
            IconSource = ThisIsYourWindow.IconSourceEnum.None,
        };
        form.ClientSize = new Size(320, 80);
        chrome.Attach(form);
        form.Show();
        var overlay = form.Controls.OfType<ThisIsYourWindow.ChromeOverlayControl>().First();
        var backend = RenderBackend.Direct3D12;
        PumpUntil(() => HasFrame(overlay, backend), "Image-backed title bar");
        var states = (Dictionary<IntPtr, ThisIsYourWindow.PerFormState>)typeof(ThisIsYourWindow)
            .GetField("_forms", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(chrome)!;
        var windowState = states[form.Handle];
        Require(windowState.Renderer is null, "DX12 image chrome must avoid a duplicate CPU backdrop renderer.");
        chrome.LayerShadowAutoColor = true;
        Require(windowState.Renderer is not null, "Automatic shadow color needs its sampling worker.");
        chrome.LayerShadowAutoColor = false;
        Require(windowState.Renderer is null, "Disabling the automatic shadow color must release the sampling worker.");
        TabBackdropRegressionTests.ExpectPixel(overlay, 5, 5, Color.Blue);

        // Keep the caption HWND at the same size while changing the image's full-window cover crop.
        var overlaySize = overlay.ClientSize;
        form.Height += 165;
        D3D_V5Presentation.FlushPendingFrame();
        PumpUntil(() => HasFrame(overlay, backend), "Title-bar backdrop crop after height-only resize");
        Require(overlay.ClientSize == overlaySize, "The caption HWND size should remain unchanged.");
        TabBackdropRegressionTests.ExpectPixel(overlay, 5, 5, Color.Red);
        Require(overlay.UpdateViewport(overlay.Location, overlaySize, new Size(form.ClientSize.Width, form.ClientSize.Height + 1), false),
            "Changing only the full-window image viewport must schedule a chrome update.");

        chrome.CaptionBackgroundImage = captionImage;
        D3D_V5Presentation.FlushPendingFrame();
        PumpUntil(() => HasFrame(overlay, backend), "Specific caption image replacement");
        TabBackdropRegressionTests.ExpectPixel(overlay, 5, 5, Color.Lime);
        var presenter = D3D12StartupDispatch.FindPresenter(overlay);
        var overlays = form.Controls.OfType<ThisIsYourWindow.ChromeOverlayControl>().Where(c => c.Visible).ToArray();
        Require(overlays.Length > 1, "The test requires shared caption and border slots.");
        ThisIsYourWindow.请求GPU渲染(form, form.ClientRectangle, true);
        PumpUntil(() => HasFrame(overlay, backend), "Immediate full chrome refresh");

        form.WindowState = FormWindowState.Minimized;
        var draws = presenter.RenderCount;
        D3D_V5Presentation.RequestRender(overlay);
        Require(presenter.RenderCount == draws, "Minimized caption must not submit a cleared texture.");
        chrome.CaptionBackgroundImage = null;
        D3D_V5Presentation.FlushPendingFrame();
        form.WindowState = FormWindowState.Normal;
        PumpUntil(() => HasFrame(overlay, backend) && D3D12StartupDispatch.FindPresenter(overlay).RenderCount > draws,
            "Caption redraw after restoring HWND");
        TabBackdropRegressionTests.ExpectPixel(overlay, 5, 5, Color.Red);
    }

    private static bool HasFrame(Control control, RenderBackend backend) =>
        D3D_V5Presentation.HasPublishedFrame(control, backend) &&
        D3D12StartupDispatch.FindPresenter(control)?.Atlas?.HasPendingPublication != true;

    private static void PumpUntil(Func<bool> done, string phase)
    {
        var start = Stopwatch.GetTimestamp();
        while (!done() && Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(5))
        {
            Application.DoEvents();
            Thread.Sleep(1);
        }
        Require(done(), $"{phase} timed out. {GlobalOptions.BackendStartupError}");
        Require(GlobalOptions.BackendStartupError is null, $"{phase} poisoned startup state.");
    }

    private static void Require(bool condition, string message) => RenderingRegression.Require(condition, message);

    private sealed class Surface : Control, V5_IGpuPresentationSource, D3D_IGpuRenderable, ID3D12Renderable,
        D3D_IBackgroundOpacitySource, D3D_IGpuDirtyRegionCoverage, D3D_ISuperSamplingSource, D3D_IFloatRenderingSource, D3D_IFloatPresentationSource
    {
        public Surface() => Bounds = new Rectangle(6, 6, 80, 50);
        public bool IsBackgroundOpaque => true;
        public bool CoversDirtyRegion(Rectangle dirtyRegion) => true;
        internal GlobalOptions.SuperSamplingScaleEnum SuperSamplingScale = GlobalOptions.SuperSamplingScaleEnum.OFF;
        internal bool UseFloatRendering;
        internal bool FloatOutput;
        bool D3D_IFloatPresentationSource.UseFloatPresentation => FloatOutput;
        GlobalOptions.SuperSamplingScaleEnum D3D_ISuperSamplingSource.SuperSamplingScale => SuperSamplingScale;
        bool D3D_IFloatRenderingSource.UseFloatRendering => UseFloatRendering;
        internal Rectangle Patch;
        internal Rectangle LastDx12Dirty;
        internal int Draws;
        internal bool FailNextDraw;
        internal Action? DuringNextDx12Draw;
        internal Color Fill = Color.CornflowerBlue;
        internal void RecreateWindow() => RecreateHandle();
        protected override void OnPaintBackground(PaintEventArgs args) { }
        protected override void OnPaint(PaintEventArgs args) => D3D_PaintBridge.PaintRenderable(args, this, this);
        public void RenderGpu(D3D_PaintContext context)
        {
            Draws++;
            context.FillRectangle(ClientRectangle, Fill);
            if (!Patch.IsEmpty) context.FillRectangle(Patch, Color.Red);
        }
        public void RenderGpu12(D3D12_PaintContext context)
        {
            Draws++;
            LastDx12Dirty = context.DirtyRectangle;
            context.FillRectangle(ClientRectangle, Fill);
            if (!Patch.IsEmpty) context.FillRectangle(Patch, Color.Red);
            var duringDraw = DuringNextDx12Draw;
            DuringNextDx12Draw = null;
            duringDraw?.Invoke();
            if (FailNextDraw)
            {
                FailNextDraw = false;
                throw new InvalidOperationException("Injected exception after recording a draw.");
            }
        }
    }
}
