using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using LakeUI;
using Vortice.DXGI;
using Vortice.Direct3D12;

internal static class FrameRecoveryTests
{
    internal static void Run(string name)
    {
        var previousSsaa = GlobalOptions.GlobalSSAA;
        GlobalOptions.GlobalSSAA = GlobalOptions.SuperSamplingScaleEnum.OFF;
        try
        {
            RunScoped(name);
        }
        finally
        {
            GlobalOptions.GlobalSSAA = previousSsaa;
        }
    }

    private static void RunScoped(string name)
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
            VerifyTexturePromotion();
            VerifyGlyphHeaps();
            VerifyUploadTrimming();
            VerifyImmutableCubicReuse(first);
            VerifyGlyphBudgetReuse(first);
            VerifyWideGlyphCoverage(first);
            VerifyExactImageStorage(first);
            VerifyRendererRetry(first, second);
            VerifyHandleRecreationDuringDraw(first);
            VerifyChromeImages();
            VerifyTitleRestore();
        }

        if (backend == RenderBackend.Direct3D11) VerifyDx11ImageStorage(first);
        VerifyTileReupload(first, backend);
        VerifyRegionalUpdates(first, backend);
        if (backend == RenderBackend.Direct3D12) VerifyMixedFormat(firstHost, first);

        var previousHandle = first.Handle;
        first.RecreateWindow();
        first.Size = new Size(108, 65);
        first.Fill = Color.DarkOrange;
        D3D_V5Presentation.RequestRenderBatched(first);
        PumpUntil(() => first.Handle != previousHandle && HasFrame(first, backend), "HWND recreation and resize");
        TabBackdropRegressionTests.ExpectPixel(first, 102, 60, Color.DarkOrange, backend);
        VerifyTextBoxInput(backend);
        VerifyRichTextRows(backend);
        Console.WriteLine($"Frame recovery ({name}) passed.");
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessage(nint hwnd, uint message, nint wParam, nint lParam);

    private static void VerifyTileReupload(Surface surface, RenderBackend backend)
    {
        const int edge = 32;
        var encoding = new PixelPictureColorEncoding();
        var pixels = new float[edge * edge * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = .8f;
            pixels[i + 1] = .3f;
            pixels[i + 2] = .1f;
            pixels[i + 3] = 1;
        }
        var tile = new PixelPictureTile(edge, edge, pixels, encoding);
        var providerCalls = 0;
        var providerThread = 0;
        using var source = new PixelPictureTiledSource(edge, edge, (_, _) =>
        {
            Interlocked.Increment(ref providerCalls);
            Volatile.Write(ref providerThread, Environment.CurrentManagedThreadId);
            return Task.FromResult(tile);
        }, encoding, edge);
        var region = new PixelPictureRegion(0, 0, edge, edge);
        var destination = new RectangleF(0, 0, edge, edge);
        var readback = new Rectangle(4, 4, 8, 8);
        const long tileBytes = edge * edge * 24L;
        PixelPicturePixel sample = default;
        Require(!source.TryGetPixel(0, 0, 0, ref sample), "A cold tile must request background preparation.");
        PumpUntil(() => source.PendingTileCount == 0 && source.CpuCacheBytes == tileBytes, "FP16 tile preparation");
        Require(providerThread != Environment.CurrentManagedThreadId, "Tile provider ran on the render owner.");

        D3D_TextureCache? dx11Cache = null;
        var tileDraws = 0;
        byte[] Draw()
        {
            var before = tileDraws;
            if (backend == RenderBackend.Direct3D12)
                surface.NextDraw12 = context => { if (source.Present12(context, destination, region, 0, true)) tileDraws++; };
            else
                surface.Draw11 = context =>
                {
                    dx11Cache = context.Compositor.TextureCache;
                    if (source.Present(context, destination, region, 0, Vortice.Direct2D1.InterpolationMode.NearestNeighbor)) tileDraws++;
                };
            try
            {
                D3D_V5Presentation.RequestRender(surface);
                PumpUntil(() => tileDraws > before && HasFrame(surface, backend), "Tile presentation");
                return ScrollChromeTests.Read(surface, readback, backend);
            }
            finally { surface.Draw11 = null; surface.NextDraw12 = null; }
        }

        var original = Draw();
        Require(original[2] > original[1] && original[1] > original[0], "FP16 test tile did not replace the background.");
        Require(source.CpuCacheBytes == tileBytes, "First upload discarded or miscounted the prepared tile bytes.");
        for (var i = 0; i < 3; i++)
        {
            if (backend == RenderBackend.Direct3D12)
                D3D12StartupDispatch.CurrentGroup.Textures.ReleaseAll();
            else
            {
                Require(dx11Cache?.TotalGpuBytes >= edge * edge * 8L, "DX11 tile texture was never cached.");
                dx11Cache!.TrimToBudget(force: true);
                Require(dx11Cache.TotalGpuBytes == 0, "DX11 GPU cache did not release the tile.");
            }
            Require(original.AsSpan().SequenceEqual(Draw()), "GPU cache eviction changed the reuploaded tile pixels.");
            Require(source.CpuCacheBytes == tileBytes && providerCalls == 1, "GPU eviction changed the retained CPU tile.");
        }
        source.InvalidateTiles();
        Require(source.CpuCacheBytes == 0, "CPU invalidation must release both the source tile and upload data.");
        Console.WriteLine($"{backend}: FP16 tile staging reused across three GPU cache evictions.");
    }

    private static void VerifyTextBoxInput(RenderBackend backend)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        using var form = RenderingRegression.Host();
        using var box = new ModernTextBox
        {
            Size = new Size(242, 114), MultiLine = true, ShowLineNumbers = true, WordWrap = true,
            AllowSmoothScroll = true, AnimationDuration = 300, CaretColor = Color.Magenta,
            Text = string.Join('\n', Enumerable.Repeat("text box input and wrap verification", 120))
        };
        form.Controls.Add(box);
        form.Show();
        form.Activate();
        box.Focus();
        PumpUntil(() => box.Focused && HasFrame(box, backend), "Text box input setup");
        var offset = typeof(ModernTextBox).GetField("_scrollPixelOffset", fields)!;
        float Y() => (float)offset.GetValue(box)!;
        var bar = (D3D_ScrollBarRenderer)typeof(ModernTextBox).GetField("_scrollBar", fields)!.GetValue(box)!;

        var caretPresenter = backend == RenderBackend.Direct3D12 ? D3D12StartupDispatch.FindPresenter(box) : null;
        var beforeCaret = caretPresenter?.RenderCount ?? 0;
        SendMessage(box.Handle, 0x100, (nint)Keys.Right, 1);
        Require(box.SelectionStart == 1, "Right must move the caret in the native window message.");
        Application.DoEvents();
        if (caretPresenter is not null)
        {
            var region = box.ClientRectangle;
            PumpUntil(() => caretPresenter.RenderCount > beforeCaret && HasFrame(box, backend), "Localized caret publication");
            var partial = TabBackdropRegressionTests.ReadDx12Pixels(box, region);
            beforeCaret = caretPresenter.RenderCount;
            D3D_V5Presentation.RequestRender(box, region);
            PumpUntil(() => caretPresenter.RenderCount > beforeCaret && HasFrame(box, backend), "Complete caret publication");
            Require(partial.AsSpan().SequenceEqual(TabBackdropRegressionTests.ReadDx12Pixels(box, region)),
                "Localized caret repaint must erase the old caret and match a complete redraw.");
        }
        for (var i = 0; i < 10; i++) SendMessage(box.Handle, 0x100, (nint)Keys.Down, 1);
        Require(box.SelectionStart > 1 && Y() > 0, "Down must move through wrapped rows and reveal the caret together.");

        Application.DoEvents();
        var beforeWheel = Y();
        var dx11Presenter = backend == RenderBackend.Direct3D11 ? D3D_V5Presentation.GetPresenterForDiagnostics(box) : null;
        var revisionField = typeof(D3D_HwndCompositionPresenter).GetField("_presentedSurfaceRevision", fields)!;
        var revision = dx11Presenter is null ? 0L : (long)revisionField.GetValue(dx11Presenter)!;
        var context = SynchronizationContext.Current;
        var unrelated = new UnrelatedContext();
        try
        {
            SynchronizationContext.SetSynchronizationContext(unrelated);
            SendMessage(box.Handle, 0x20a, (nint)((-120 & 0xffff) << 16), 0);
        }
        finally { SynchronizationContext.SetSynchronizationContext(context); }
        Require(unrelated.Posts == 0, "A live HWND's scroll request must not use an unrelated synchronization context.");
        Require(Y() > beforeWheel, "Wheel onset must update the offset without waiting for a timer frame.");
        if (dx11Presenter is not null)
        {
            // Flush the input scheduler only; do not dispatch WM_PAINT or the continuation timer.
            OuterToInnerRefreshScheduler.FlushPendingRequests();
            var currentRevision = (long)revisionField.GetValue(dx11Presenter)!;
            Require(currentRevision > revision, "DX11 interactive scroll must publish without a later paint or timer.");
            box.Update();
            Require((long)revisionField.GetValue(dx11Presenter)! == currentRevision, "A later paint must not publish the same scroll frame again.");
        }
        PumpUntil(() => Y() > beforeWheel + 5, "Wheel settling");
        Application.DoEvents();

        var thumb = bar.ThumbRect;
        var x = thumb.Left + thumb.Width / 2;
        var y = thumb.Top + thumb.Height / 2;
        nint PointAt(int top) => (top << 16) | x;
        SendMessage(box.Handle, 0x201, 1, PointAt(y));
        Require(bar.IsDragging && box.Capture, "Thumb drag must capture the mouse.");
        SendMessage(box.Handle, 0x200, 1, PointAt(y + 1));
        var firstDrag = Y();
        SendMessage(box.Handle, 0x200, 1, PointAt(y + 4));
        SendMessage(box.Handle, 0x202, 0, PointAt(y + 7));
        Require(Y() > firstDrag && !bar.IsDragging && !box.Capture,
            "Mouse up must apply the last position and release capture without waiting for a frame.");
    }

    private sealed class UnrelatedContext : SynchronizationContext
    {
        public int Posts { get; private set; }
        public override void Post(SendOrPostCallback callback, object? state) => Posts++;
    }

    private static void VerifyRichTextRows(RenderBackend backend)
    {
        using var host = RenderingRegression.Host();
        using var backdrop = new Surface { Size = new Size(265, 112), Fill = Color.Navy };
        using var font = new Font("Consolas", 14f);
        using var box = new ModernTextBox
        {
            Size = new Size(235, 84), Location = new Point(8, 8), MultiLine = true, WordWrap = false,
            Font = font, BackColor1 = Color.Transparent, BackgroundSource = backdrop,
            Text = string.Join('\n', Enumerable.Repeat("MMMM MMMM MMMM", 12)),
            SuperSamplingScale = GlobalOptions.SuperSamplingScaleEnum.x2
        };
        host.Controls.Add(backdrop);
        backdrop.Controls.Add(box);
        box.SetLineFormat(0, 0, 5, Color.Red);
        box.SetLineFormat(0, 5, 5, Color.Lime);
        box.SetLineFormat(0, 10, 4, Color.Cyan);
        host.Show();
        PumpUntil(() => HasFrame(box, backend), "Rich text setup");

        byte[] Read()
        {
            if (backend == RenderBackend.Direct3D12)
            {
                D3D_V5Presentation.RequestRender(box, box.ClientRectangle);
                PumpUntil(() => HasFrame(box, backend), "DX12 rich text publication");
                return TabBackdropRegressionTests.ReadDx12Pixels(box, box.ClientRectangle);
            }
            var presenter = D3D_V5Presentation.GetPresenterForDiagnostics(box);
            byte[]? pixels = null;
            presenter.SurfaceProbe = (context, bitmap, region) => pixels = RenderingRegression.Read(context, bitmap, region);
            try
            {
                D3D_V5Presentation.RequestRender(box, box.ClientRectangle);
                PumpUntil(() => pixels is not null, "DX11 rich text publication");
                return pixels!;
            }
            finally { presenter.SurfaceProbe = null; }
        }

        bool HasColor(byte[] pixels, Func<byte, byte, byte, bool> match)
        {
            for (var i = 0; i < pixels.Length; i += 4)
                if (match(pixels[i + 2], pixels[i + 1], pixels[i])) return true;
            return false;
        }

        var first = Read();
        Require(HasColor(first, (r, g, b) => r > 160 && g < 80 && b < 100) &&
                HasColor(first, (r, g, b) => g > 160 && r < 80 && b < 100) &&
                HasColor(first, (r, g, b) => b > 180 && g > 160 && r < 80), "All three runs must survive cached composition.");
        box.ScrollToLine(4);
        Require(!HasColor(Read(), (r, g, b) => r > 160 && g < 80 && b < 100), "Scrolled-out rich text must not remain on the backdrop.");
        box.ScrollToTop();
        Require(first.AsSpan().SequenceEqual(Read()), "Returning to a rich row must reproduce the same pixels.");
        box.SetLineFormat(0, 0, 5, Color.Yellow);
        var recolored = Read();
        Require(!HasColor(recolored, (r, g, b) => r > 160 && g < 80 && b < 100) &&
                 HasColor(recolored, (r, g, b) => r > 160 && g > 160 && b < 100), "Reformatting must replace cached color pixels.");
    }

    private static void VerifyAtlasPacking()
    {
        CheckPacking([new(8, 8), new(6, 2), new(5, 2), new(3, 2), new(2, 2)], 112);
        // Mixed full-height panels, thin chrome and short strips from a 1870 x 1080 host.
        CheckPacking([
            new(1866, 1010), new(1870, 68), new(1870, 15), new(2, 997), new(2, 997), new(281, 47),
            new(1554, 1010), new(1554, 1010), new(1524, 980), new(492, 807), new(17, 807), new(17, 807),
            new(491, 807), new(491, 807), new(1508, 17), new(1508, 140), new(454, 468), new(454, 88),
            new(454, 205), new(1, 761), new(1, 761), new(460, 712), new(460, 49), new(445, 712),
            new(445, 49), new(1462, 1), new(1055, 94), new(313, 94), new(94, 94), new(446, 78),
            new(446, 78), new(446, 49), new(313, 50), new(313, 94)
        ], 10_240_000);
    }

    private static void CheckPacking(Size[] slots, int maxArea)
    {
        Rectangle[] bounds = null!;
        var atlas = D3D12_WindowAtlas.PackSlots(slots, ref bounds);
        var area = new Rectangle(Point.Empty, atlas);
        Require(atlas.Width * atlas.Height <= maxArea, $"Atlas packing wasted space: {atlas}.");
        for (var i = 0; i < slots.Length; i++)
        {
            Require(bounds[i].Size == slots[i] && area.Contains(bounds[i]), "Atlas slot bounds must fit the original texture.");
            for (var j = 0; j < i; j++)
                Require(!bounds[i].IntersectsWith(bounds[j]), "Atlas slots must not overlap.");
        }
    }

    private static void VerifyTexturePromotion()
    {
        var cache = new D3D12_TextureCache();
        var owner = (D3D_IRenderCacheOwner)cache;
        var device = D3D12StartupDispatch.CurrentGroup.Device;
        var desc = ResourceDescription.Texture2D(Format.B8G8R8A8_UNorm, 16, 16, 1, 1);
        using var hot = device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.PixelShaderResource);
        using var cold = device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.PixelShaderResource);
        var family = new object();
        try
        {
            cache.Publish("hot", hot, device, family);
            cache.Acquire("hot")!.Dispose();
            var one = owner.CacheBytes;
            cache.Publish("cold", cold, device);
            Require(owner.TrimOldest() && cache.Acquire("cold") == null && owner.CacheBytes == one,
                "A one-shot texture should be evicted before a reused texture.");
            cache.Publish("replacement", cold, device, family);
            Require(cache.Acquire("hot") == null && owner.CacheBytes == one, "Promotion must not pin replaced variants.");
            cache.Acquire("replacement")!.Dispose();
            Require(owner.TrimOldest() && owner.CacheBytes == 0 && !owner.TrimOldest(), "Promoted textures must remain evictable.");
        }
        finally { cache.ReleaseAll(); }
    }

    private static void VerifyGlyphHeaps()
    {
        var pool = new D3D12_GlyphHeapPool();
        var device = D3D12StartupDispatch.CurrentGroup.Device;
        var desc = ResourceDescription.Texture2D(Format.R8_UNorm, 512, 64, 1, 1);
        ID3D12Heap? a = null, b = null, c = null;
        try
        {
            using var first = pool.TryCreate(device, desc, ref a);
            if (first == null) { Console.WriteLine("Small alignment unavailable; committed glyph fallback."); return; }
            using var second = pool.TryCreate(device, desc, ref b);
            using var third = pool.TryCreate(device, desc, ref c);
            Require(second != null && third != null && a!.NativePointer == b!.NativePointer && b.NativePointer != c!.NativePointer,
                "Two glyph pages must share a heap, never a third.");
            Console.WriteLine("DX12 paired glyph heaps: two 32 KiB pages per 64 KiB heap.");
        }
        finally
        {
            if (a != null) pool.Release(a);
            if (b != null) pool.Release(b);
            if (c != null) pool.Release(c);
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

    private static void VerifyUploadTrimming()
    {
        var manager = D3D12StartupDispatch.CurrentGroup;
        using var arena = new D3D12_UploadArena();
        var overflow = new List<IDisposable>();
        var first = arena.Allocate(manager.Device, 128 * 1024, 256, overflow).Resource;
        var spare = arena.Allocate(manager.Device, 64, 256, overflow).Resource;
        arena.Reset();
        Require(arena.Allocate(manager.Device, 64, 256, overflow).Resource == first, "Upload arena lost its warm page.");
        arena.Reset();
        Require(spare.NativePointer == 0 && first.NativePointer != 0 && overflow.Count == 0,
            "Idle upload pages survived a smaller completed frame.");
        arena.Reset();
        Require(!arena.HasPages, "An empty completed frame retained unused upload pages.");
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
        using var icon = (Icon)SystemIcons.Application.Clone();
        using var bitmap = icon.ToBitmap();
        var iconKey = (D3D12_TextureCache.TextureKind.Image, (object)D3D12_PaintContext.IconCacheKey(icon), bitmap.Width, bitmap.Height, Format.B8G8R8A8_UNorm);
        nint DrawIcon()
        {
            using var converted = icon.ToBitmap();
            surface.NextDraw12 = context => context.DrawCubicImage(converted, destination: new RectangleF(0, 0, 16, 16), sourceIcon: icon);
            D3D_V5Presentation.RequestRender(surface);
            PumpUntil(() => surface.NextDraw12 is null && HasFrame(surface, backend), "Shared form icon");
            using var entry = cache.Acquire(iconKey);
            return entry!.NativePointer;
        }
        Require(DrawIcon() == DrawIcon(), "Separate popup bitmaps for one Icon must share a texture.");
        D3D_PaintBridge.CleanupD2DResources(D3DCacheCleanupLevel.ReleaseAllCaches, surface);
        Require(HasFrame(surface, backend), "Optional cache cleanup must preserve the current presentation target.");
        using var released = cache.Acquire(key);
        Require(released is null, "ReleaseOptionalCaches must clear the reusable DX12 texture cache.");
        Draw(new RectangleF(0, 0, 16, 16));
        using var republished = cache.Acquire(key);
        Require(republished is not null, "A cleared DX12 texture cache must republish on the next frame.");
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

    private static void VerifyWideGlyphCoverage(Surface surface)
    {
        const RenderBackend backend = RenderBackend.Direct3D12;
        var budget = GlobalOptions.GpuCacheBudgetBytes;
        var quality = GlobalOptions.GlobalTextQuality;
        var scale = surface.SuperSamplingScale;
        var fill = surface.Fill;
        using var font = new Font("Consolas", 12f);
        var text = new string('W', 72);
        surface.Fill = Color.White;

        byte[] Draw(float y)
        {
            surface.NextDraw12 = context => context.DrawText(text, font, Color.Black,
                new RectangleF(1, y, 1300, 19), 1);
            D3D_V5Presentation.RequestRender(surface);
            PumpUntil(() => surface.NextDraw12 is null && HasFrame(surface, backend), "Wide glyph coverage");
            return TabBackdropRegressionTests.ReadDx12Pixels(surface, surface.ClientRectangle);
        }

        try
        {
            GlobalOptions.GlobalTextQuality = GlobalOptions.TextQualityMode.ClearType;
            foreach (var samples in new[] { GlobalOptions.SuperSamplingScaleEnum.OFF, (GlobalOptions.SuperSamplingScaleEnum)2 })
            {
                surface.SuperSamplingScale = samples;
                GlobalOptions.GpuCacheBudgetBytes = budget;
                Draw(3.375f);
                var cached = Draw(5.375f);
                Require(cached.Where((_, i) => i % 4 == 0).Any(value => value < 128), "The wide run must draw visible text.");
                GlobalOptions.GpuCacheBudgetBytes = 0;
                var uncached = Draw(5.375f);
                Require(cached.AsSpan().SequenceEqual(uncached), $"Wide glyph pages must preserve fractional text coverage at {samples}.");
            }
        }
        finally
        {
            surface.Fill = fill;
            surface.SuperSamplingScale = scale;
            GlobalOptions.GlobalTextQuality = quality;
            GlobalOptions.GpuCacheBudgetBytes = budget;
        }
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

        using (var solidImage = new Bitmap(16, 16))
        {
            using (var graphics = Graphics.FromImage(solidImage)) graphics.Clear(Color.FromArgb(128, 0, 0, 255));
            var actual = Draw(ctx => ctx.DrawImmutableImage(solidImage, sample));
            var cached = Draw(_ => D3D12StartupDispatch.FindPresenter(surface)!.DrawLinearTile(16, 16,
                () => throw new InvalidOperationException("Solid image was decoded twice."), sample, uv, false,
                D3D12_PaintContext.ImageCacheKey(solidImage), Format.B8G8R8A8_UNorm));
            Require(actual.AsSpan().SequenceEqual(cached), "Cached solid color changed the rendered pixels.");
            var blurred = Draw(ctx => ctx.DrawBlurredBackdrop(solidImage, sample, 8, 3, 4));
            Require(actual.AsSpan().SequenceEqual(blurred) && actual[0] is > 180 and < 190,
                "Constant backdrop must preserve premultiplied alpha without blur intermediates.");
            using var unused = manager.Textures.Acquire((D3D12_TextureCache.TextureKind.Image,
                (object)D3D12_PaintContext.ImageCacheKey(solidImage), 16, 16, Format.B8G8R8A8_UNorm));
            Require(unused is null, "Solid image must not allocate a cached texture.");
        }
        using (var translucent = new Bitmap(64, 45))
        {
            using (var g = Graphics.FromImage(translucent)) g.Clear(Color.FromArgb(128, 0, 0, 255));
            translucent.SetPixel(0, 0, Color.Red); // Force both blur passes; center stays half-transparent.
            var blurred = Draw(ctx => ctx.DrawBlurredBackdrop(translucent, sample, 2, 1, 1));
            Require(blurred[(22 * 64 + 32) * 4] is > 180 and < 190, "Reused blur target was not cleared before blending.");
        }
        using (var wallpaper = new Bitmap(160, 100))
        {
            for (var y = 0; y < wallpaper.Height; y++)
                for (var x = 0; x < wallpaper.Width; x++)
                    wallpaper.SetPixel(x, y, Color.FromArgb(x, y, (x + y) % 256));
            RectangleF bounds = new(-21, -15, 200, 125);
            void Background(D3D12_PaintContext ctx) => ctx.DrawBlurredBackdrop(wallpaper, bounds, 0, 0, 1);
            var expected = Draw(Background);
            D3D12StartupDispatch.ReleaseOptionalCaches();
            var strip = new Rectangle(7, 9, 49, 12);
            var fullUv = new RectangleF(0, 0, 1, 1);
            var crop = D3D12_CompositionPresenter.BackdropCrop(wallpaper.Size, bounds, strip, ref fullUv);
            Require(crop.Width * crop.Height is > 0 and < 4000, "Expected a small source crop including cubic filter guards.");
            var sourceKey = (D3D12_PaintContext.ImageCacheKey(wallpaper), 0, (object?)null);
            var key = (D3D12_TextureCache.TextureKind.BackdropSource, (object)sourceKey, crop);
            void DrawStrip()
            {
                surface.NextDraw12 = Background;
                D3D_V5Presentation.RequestRender(surface, strip);
                PumpUntil(() => surface.NextDraw12 is null && HasFrame(surface, backend), "Wallpaper strip redraw");
                var partial = TabBackdropRegressionTests.ReadDx12Pixels(surface, sample);
                Require(partial.Zip(expected, (a, b) => Math.Abs(a - b)).Max() <= 1, "Partial backdrop changed filter phase or crop edges.");
            }
            DrawStrip();
            using var first = manager.Textures.Acquire(key);
            Require(first?.Description.Format == Format.R10G10B10A2_UNorm, "SDR color wallpaper strip must retain RGB10.");
            DrawStrip();
            using var again = manager.Textures.Acquire(key);
            Require(again?.NativePointer == first!.NativePointer, "Repeated damage must reuse the same strip texture.");
        }

        // Exercise both fence slots repeatedly, including the >128 KiB upload path.
        var pixels = new byte[224 * 224 * 4];
        for (var frame = 0; frame < 6; frame++)
        {
            var blue = (byte)(frame * 40);
            for (var i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = blue;
                pixels[i + 3] = 255;
            }
            pixels[0] ^= 1; // Keep this test on the streaming path, not the solid shortcut.
            var result = Draw(_ => D3D12StartupDispatch.FindPresenter(surface)!.DrawLinearTile(224, 224, () => pixels,
                destination, uv, false, null, Format.B8G8R8A8_UNorm, imageStorage: false, streaming: true));
            Require(Math.Abs(result[(20 * 64 + 30) * 4] - blue) <= 1, "Reused animation texture showed a stale frame.");
        }
        using (var backdrop = new Bitmap(120, 40))
        {
            using (var g = Graphics.FromImage(backdrop))
            {
                g.Clear(Color.Red);
                g.FillRectangle(Brushes.Blue, 40, 0, 40, 40);
            }
            var crop = Draw(ctx => ctx.DrawBlurredBackdrop(backdrop, new RectangleF(4, 2, 40, 40), 24, 0, 4));
            foreach (var x in new[] { 8, 39 })
                Require(crop[(20 * 64 + x) * 4] > 245, "Unblurred backdrop must preserve the centered cover crop.");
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
            var actual = Draw(ctx => ctx.DrawImage(bitmap, destination, interpolation: Vortice.Direct2D1.InterpolationMode.Linear));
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
            var actual = Draw(ctx => ctx.DrawImage(bitmap, destination, interpolation: Vortice.Direct2D1.InterpolationMode.Linear));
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

    private static void VerifyTitleRestore()
    {
        using var form = RenderingRegression.Host();
        using var wallpaper = new Bitmap(600, 220);
        using (var g = Graphics.FromImage(wallpaper))
        {
            g.Clear(Color.DarkBlue);
            g.FillRectangle(Brushes.DarkRed, 130, 0, 80, 150);
        }
        using var chrome = new ThisIsYourWindow
        {
            ShowAnimation = ThisIsYourWindow.WindowShowAnimationMode.None,
            BackdropMode = ThisIsYourWindow.BackdropModeEnum.Image, BackdropImage = wallpaper,
            BackdropBlurPasses = 0, BackdropTintColor = Color.Transparent, BackdropNoiseOpacity = 0,
            IconSource = ThisIsYourWindow.IconSourceEnum.None
        };
        form.Text = "";
        form.ClientSize = wallpaper.Size;
        chrome.Attach(form);
        form.Show();
        var overlay = form.Controls.OfType<ThisIsYourWindow.ChromeOverlayControl>().First();
        PumpUntil(() => HasFrame(overlay, RenderBackend.Direct3D12), "Initial chrome");
        var p = D3D12StartupDispatch.FindPresenter(overlay)!;
        byte[] ReadTitle(string value)
        {
            var before = p.RenderCount;
            chrome.TitleTextPrivateProtocol = value;
            D3D_V5Presentation.FlushPendingFrame();
            PumpUntil(() => p.RenderCount > before && HasFrame(overlay, RenderBackend.Direct3D12), "Changing title");
            return TabBackdropRegressionTests.ReadDx12Pixels(overlay, overlay.ClientRectangle);
        }
        var empty = TabBackdropRegressionTests.ReadDx12Pixels(overlay, overlay.ClientRectangle);
        var longText = ReadTitle("1234 title with several words");
        var shortText = ReadTitle("X");
        Require(!longText.AsSpan().SequenceEqual(shortText), "Text update did not alter pixels.");
        Require(ReadTitle("").AsSpan().SequenceEqual(empty), "Erasing the title left stale text or background.");
        chrome.BackdropTintColor = Color.FromArgb(150, 11, 22, 33);
        D3D_V5Presentation.FlushPendingFrame();
        PumpUntil(() => HasFrame(overlay, RenderBackend.Direct3D12), "Tint change");
        var tinted = TabBackdropRegressionTests.ReadDx12Pixels(overlay, overlay.ClientRectangle);
        Require(!empty.AsSpan().SequenceEqual(tinted), "Tint update was ignored.");
        ReadTitle("Changed");
        Require(ReadTitle("").AsSpan().SequenceEqual(tinted), "Old static background survived a style change.");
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
