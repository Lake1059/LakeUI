using System.Diagnostics;
using LakeUI;
using Vortice.DXGI;
using Vortice.Direct3D12;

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
            VerifyAtlasPacking();
            VerifySharedTextureBudget(first, second);
            VerifyImmutableCubicReuse(first);
            VerifyGlyphBudgetReuse(first);
            VerifyExactImageStorage(first);
            VerifyRendererRetry(first, second);
            VerifyHandleRecreationDuringDraw(first);
            VerifyChromeImages();
        }

        if (backend == RenderBackend.Direct3D11) VerifyDx11ImageStorage(first);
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

    private static void VerifyAtlasPacking()
    {
        Size[] slots = [new(8, 8), new(6, 2), new(5, 2), new(3, 2), new(2, 2)];
        Rectangle[] bounds = null!;
        var atlas = D3D12_WindowAtlas.PackSlots(slots, ref bounds);
        var area = new Rectangle(Point.Empty, atlas);
        Require(atlas.Width * atlas.Height <= 112, $"Atlas packing wasted space: {atlas}.");
        for (var i = 0; i < slots.Length; i++)
        {
            Require(bounds[i].Size == slots[i] && area.Contains(bounds[i]), "Atlas slot bounds must fit the original texture.");
            for (var j = 0; j < i; j++)
                Require(!bounds[i].IntersectsWith(bounds[j]), "Atlas slots must not overlap.");
        }
    }

    private static void VerifySharedTextureBudget(Surface first, Surface second)
    {
        var key = new object();
        var uploads = 0;
        void Draw(D3D12_PaintContext context) => context.DrawLinearTile(1, 1, () =>
        {
            uploads++;
            // Premultiplied linear FP16 (R=1, G=B=0, A=1).
            return [0, 60, 0, 0, 0, 0, 0, 60];
        }, new RectangleF(0, 0, 24, 24), new RectangleF(0, 0, 1, 1), false, key);

        var budget = GlobalOptions.GpuCacheBudgetBytes;
        try
        {
            first.NextDraw12 = Draw;
            second.NextDraw12 = Draw;
            D3D_V5Presentation.RequestRenderBatched(first);
            D3D_V5Presentation.RequestRenderBatched(second);
            D3D_V5Presentation.FlushPendingFrame();
            Require(uploads == 1, "Two presenters on the same device must share one texture upload.");
            TabBackdropRegressionTests.ExpectPixel(first, 4, 4, Color.Red);
            TabBackdropRegressionTests.ExpectPixel(second, 4, 4, Color.Red);

            GlobalOptions.GpuCacheBudgetBytes = 0;
            second.NextDraw12 = Draw;
            D3D_V5Presentation.RequestRender(second);
            PumpUntil(() => uploads == 2 && HasFrame(second, RenderBackend.Direct3D12), "Re-upload after global GPU cache trim");
            TabBackdropRegressionTests.ExpectPixel(first, 4, 4, Color.Red);
            TabBackdropRegressionTests.ExpectPixel(second, 4, 4, Color.Red);
        }
        finally { GlobalOptions.GpuCacheBudgetBytes = budget; }
    }

    private static void VerifyImmutableCubicReuse(Surface surface)
    {
        const int edge = 16;
        using var source = new Bitmap(edge, edge, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        source.SetPixel(2, 2, Color.Orange);
        var backend = RenderBackend.Direct3D12;
        var key = (D3D12_TextureCache.TextureKind.Image, (object)D3D12_PaintContext.ImageCacheKey(source), edge, edge, Format.B8G8R8A8_UNorm);
        void Draw(RectangleF bounds)
        {
            surface.NextDraw12 = context => context.DrawCubicImage(source, bounds, immutable: true);
            D3D_V5Presentation.RequestRender(surface);
            PumpUntil(() => surface.NextDraw12 is null && HasFrame(surface, backend), "Immutable icon publication");
        }
        var cache = D3D12StartupDispatch.CurrentGroup.Textures;
        Draw(new RectangleF(0, 0, 16, 16));
        using var first = cache.Acquire(key);
        Require(first is not null, "An immutable icon must publish a shared texture.");
        Draw(new RectangleF(0, 0, 24, 24));
        using var resized = cache.Acquire(key);
        Require(resized?.NativePointer == first!.NativePointer, "Icon scaling must reuse the same source texture.");
    }

    private static void VerifyGlyphBudgetReuse(Surface surface)
    {
        var keys = Enumerable.Range(0, 769).Select(_ => new object()).ToArray();
        var generated = 0;
        void Draw()
        {
            surface.NextDraw12 = context =>
            {
                foreach (var key in keys)
                    context.FillCoverageMask(new Rectangle(1, 1, 2, 2), Color.Blue, key, scale =>
                    {
                        generated++;
                        return Enumerable.Repeat((byte)255, 4 * scale * scale).ToArray();
                    });
            };
            D3D_V5Presentation.RequestRender(surface);
            PumpUntil(() => surface.NextDraw12 is null && HasFrame(surface, RenderBackend.Direct3D12), "Glyph cache publication");
        }
        Draw();
        Draw();
        Require(generated == keys.Length, "Glyph batches within the global budget must survive the former per-presenter count limit.");
    }

    private static void VerifyExactImageStorage(Surface surface)
    {
        const int edge = 512;
        var manager = D3D12StartupDispatch.CurrentGroup;
        var destination = new RectangleF(2.25f, 2.75f, 57.5f, 36.5f);
        var sample = new Rectangle(0, 0, 64, 45);
        var uv = new RectangleF(0, 0, 1, 1);
        var backend = RenderBackend.Direct3D12;
        surface.Fill = Color.FromArgb(23, 47, 113);

        byte[] Draw(Action<D3D12_PaintContext> draw)
        {
            surface.NextDraw12 = draw;
            D3D_V5Presentation.RequestRender(surface);
            PumpUntil(() => surface.NextDraw12 is null && HasFrame(surface, backend), "Image storage readback");
            return TabBackdropRegressionTests.ReadDx12Pixels(surface, sample);
        }

        foreach (var (scale, fp16) in new[] { (1, false), (2, true) })
        {
            surface.SuperSamplingScale = (GlobalOptions.SuperSamplingScaleEnum)scale;
            surface.UseFloatRendering = fp16;
            foreach (var (opaque, filter) in new[] { (true, "linear"), (false, "linear"), (false, "point"), (false, "cubic") })
            {
                var bytes = new byte[edge * edge * 4];
                for (var i = 0; i < edge * edge; i++)
                {
                    var alpha = opaque ? (byte)255 : (byte)(i % 256);
                    var gray = (byte)((i / 23 % 256) * alpha / 255);
                    bytes[i * 4] = gray;
                    bytes[i * 4 + 1] = gray;
                    bytes[i * 4 + 2] = gray;
                    bytes[i * 4 + 3] = alpha;
                }

                var imageKey = new object();
                void DrawImage(object? key) => D3D12StartupDispatch.FindPresenter(surface)!.DrawLinearTile(edge, edge, () => bytes,
                    destination, uv, filter == "point", key, Format.B8G8R8A8_UNorm, filter == "cubic", imageStorage: key is not null);
                var original = Draw(_ => DrawImage(null));
                var packed = Draw(_ => DrawImage(imageKey));
                Require(original.AsSpan().SequenceEqual(packed), $"Grayscale SRV packing changed {filter} pixels at {scale}x, FP16={fp16}.");
                using var texture = manager.Textures.Acquire((D3D12_TextureCache.TextureKind.Image, imageKey, edge, edge, Format.B8G8R8A8_UNorm));
                var format = opaque ? Format.R8_UNorm : Format.R8G8_UNorm;
                var compact = ResourceDescription.Texture2D(format, edge, edge, 1, 1);
                var full = ResourceDescription.Texture2D(Format.B8G8R8A8_UNorm, edge, edge, 1, 1);
                if (manager.Device.GetResourceAllocationInfo(0, compact).SizeInBytes < manager.Device.GetResourceAllocationInfo(0, full).SizeInBytes)
                    Require(texture?.Description.Format == format, $"Expected {format} to be stored in the device cache.");
            }

            var solid = new byte[4 * 4 * 4];
            for (var i = 0; i < solid.Length; i += 4)
            {
                solid[i] = 12;
                solid[i + 1] = 37;
                solid[i + 2] = 128;
                solid[i + 3] = 192;
            }
            foreach (var (alpha, format) in new[] { (255, Format.R10G10B10A2_UNorm), (153, Format.R16G16B16A16_UNorm) })
            {
                var colorPixels = new byte[] { 17, 39, 90, (byte)alpha, 29, 70, 38, (byte)alpha, 57, 33, 89, 255, 15, 36, 93, 255 };
                var key = new object();
                byte[] Sample(object? storageKey) => Draw(_ => D3D12StartupDispatch.FindPresenter(surface)!.DrawLinearTile(2, 2,
                    () => colorPixels, destination, uv, false, storageKey, Format.B8G8R8A8_UNorm, imageStorage: storageKey is not null));
                Require(Sample(null).Zip(Sample(key), (a, b) => Math.Abs(a - b)).Max() <= 1, $"DX12 {format} changed image colors or alpha.");
                using var texture = manager.Textures.Acquire((D3D12_TextureCache.TextureKind.Image, key, 2, 2, Format.B8G8R8A8_UNorm));
                Require(texture?.Description.Format == format, $"DX12 expected {format}.");
            }
            var constant = Draw(ctx => ctx.DrawPremultipliedImage(4, 4, solid, destination, 0.75f));
            // Force a texture by changing a corner whose samples are outside the comparison crop.
            solid[0] = 13;
            var uploaded = Draw(ctx => ctx.DrawPremultipliedImage(4, 4, solid, destination, 0.75f));
            const int stride = 64 * 4;
            for (var y = 22; y < 38; y++)
                Require(constant.AsSpan(y * stride, stride).SequenceEqual(uploaded.AsSpan(y * stride, stride)),
                    $"The constant-color path changed premultiplied blending at {scale}x, FP16={fp16}.");
        }
        surface.SuperSamplingScale = GlobalOptions.SuperSamplingScaleEnum.OFF;
        surface.UseFloatRendering = false;
    }

    private static void VerifyDx11ImageStorage(Surface surface)
    {
        using var bitmap = new Bitmap(128, 96, System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
        var host = surface.FindForm()!;
        var cache = D3D_RenderCore.GetWindowCompositor(host).TextureCache;
        var destination = new RectangleF(2, 3, 58, 37);
        var presenter = D3D_V5Presentation.GetPresenterForDiagnostics(surface);
        byte[] Draw(Action<D3D_PaintContext> draw)
        {
            byte[] pixels = [];
            presenter.SurfaceProbe = (context, target, area) => pixels = RenderingRegression.Read(context, target, area);
            try
            {
                surface.Draw11 = draw;
                D3D_V5Presentation.RequestRender(surface);
                Require(pixels.Length != 0, "DX11 image must present for readback.");
                return pixels;
            }
            finally
            {
                surface.Draw11 = null;
                presenter.SurfaceProbe = null;
            }
        }
        void DrawReference(D3D_PaintContext ctx)
        {
            var data = bitmap.LockBits(new Rectangle(Point.Empty, bitmap.Size), System.Drawing.Imaging.ImageLockMode.ReadOnly,
                System.Drawing.Imaging.PixelFormat.Format32bppPArgb);
            try
            {
                using var tex = ctx.DeviceContext.CreateBitmap(new Vortice.Mathematics.SizeI(bitmap.Width, bitmap.Height), data.Scan0,
                    (uint)data.Stride, new Vortice.Direct2D1.BitmapProperties1(new Vortice.DCommon.PixelFormat(Format.B8G8R8A8_UNorm,
                        Vortice.DCommon.AlphaMode.Premultiplied), 96, 96, Vortice.Direct2D1.BitmapOptions.None));
                ctx.DeviceContext.DrawBitmap(tex, D3D_PaintContext.ToRawRect(destination), 1, Vortice.Direct2D1.InterpolationMode.Linear, null, null);
            }
            finally { bitmap.UnlockBits(data); }
        }

        surface.Fill = Color.FromArgb(23, 47, 113);
        foreach (var (solid, alpha) in new[] { (true, false), (true, true), (false, false), (false, true) })
        {
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                graphics.Clear(solid ? Color.FromArgb(alpha ? 154 : 255, 191, 73, 31) : Color.FromArgb(alpha ? 140 : 255, 42, 42, 42));
                if (!solid)
                    using (var brush = new SolidBrush(Color.FromArgb(alpha ? 213 : 255, 194, 194, 194)))
                        graphics.FillRectangle(brush, 16, 3, 71, 85);
            }
            var compositor = D3D_RenderCore.GetWindowCompositor(host);
            compositor.ImageCache.ReleaseImage(bitmap);
            var reference = Draw(DrawReference);
            var before = cache.TotalGpuBytes;
            var actual = Draw(ctx => ctx.DrawImage(bitmap, destination));
            var allocation = cache.TotalGpuBytes - before;
            var expected = solid ? 64 : bitmap.Width * bitmap.Height * (alpha ? 2 : 1);
            Require(allocation == expected, $"Unexpected DX11 image storage {solid}/{alpha}: {allocation} != {expected}.");
            var different = reference.Zip(actual, (a, b) => Math.Abs(a - b)).ToArray();
            var firstMismatch = Array.FindIndex(different, x => x > 1);
            Require(different.Max() <= 1, $"DX11 image storage changed pixels {solid}/{alpha} by up to {different.Max()} ({different.Count(x => x > 1)} bytes); first={firstMismatch} {reference.ElementAtOrDefault(firstMismatch)}->{actual.ElementAtOrDefault(firstMismatch)}.");
        }
        foreach (var (alpha, expectedFormat) in new[] { (255, Format.R10G10B10A2_UNorm), (157, Format.R16G16B16A16_UNorm) })
        {
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.CompositingMode = System.Drawing.Drawing2D.CompositingMode.SourceCopy;
                graphics.Clear(Color.FromArgb(alpha, 123, 78, 203));
                graphics.FillRectangle(Brushes.Orange, 13, 7, 71, 82);
            }
            var compositor = D3D_RenderCore.GetWindowCompositor(host);
            compositor.ImageCache.ReleaseImage(bitmap);
            var original = Draw(DrawReference);
            var actual = Draw(ctx => ctx.DrawImage(bitmap, destination));
            var differences = original.Zip(actual, (a, b) => Math.Abs(a - b)).ToArray();
            var bad = Array.FindIndex(differences, x => x > 1);
            Require(bad < 0, $"DX11 {expectedFormat} changed image colors or alpha. Max {differences.Max()}, first {bad} {original.ElementAtOrDefault(bad)}->{actual.ElementAtOrDefault(bad)}; center {string.Join(",", original.Skip(3240).Take(4))}->{string.Join(",", actual.Skip(3240).Take(4))}.");
            var cached = cache.TotalGpuBytes;
            Draw(ctx =>
            {
                var uploaded = compositor.ImageCache.GetBitmap(ctx, bitmap);
                if (ctx.DeviceContext.IsDxgiFormatSupported(expectedFormat))
                    Require(uploaded.PixelFormat.Format == expectedFormat, $"DX11 expected {expectedFormat}.");
            });
            Require(cache.TotalGpuBytes == cached, "DX11 DrawImage and GetBitmap must share a compatible texture.");
        }
        surface.Fill = Color.CornflowerBlue;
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
        internal Action<D3D12_PaintContext>? NextDraw12;
        internal Action<D3D_PaintContext>? Draw11;
        internal Color Fill = Color.CornflowerBlue;
        internal void RecreateWindow() => RecreateHandle();
        protected override void OnPaintBackground(PaintEventArgs args) { }
        protected override void OnPaint(PaintEventArgs args) => D3D_PaintBridge.PaintRenderable(args, this, this);
        public void RenderGpu(D3D_PaintContext context)
        {
            Draws++;
            context.FillRectangle(ClientRectangle, Fill);
            if (!Patch.IsEmpty) context.FillRectangle(Patch, Color.Red);
            Draw11?.Invoke(context);
        }
        public void RenderGpu12(D3D12_PaintContext context)
        {
            Draws++;
            LastDx12Dirty = context.DirtyRectangle;
            context.FillRectangle(ClientRectangle, Fill);
            if (!Patch.IsEmpty) context.FillRectangle(Patch, Color.Red);
            var nextDraw = NextDraw12;
            NextDraw12 = null;
            nextDraw?.Invoke(context);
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
