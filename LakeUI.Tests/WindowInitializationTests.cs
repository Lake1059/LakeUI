using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using LakeUI;

internal static class WindowInitializationTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static T Field<T>(object target, string name) => (T)target.GetType().GetField(name, Private)!.GetValue(target)!;
    private static object? Invoke(object target, string name, params object?[] args) =>
        target.GetType().GetMethod(name, Private)!.Invoke(target, args);

    internal static void RunBackdropBeforeBackendSelection()
    {
        using var form = RenderingRegression.Host();
        using var image = new Bitmap(16, 16);
        using var chrome = new ThisIsYourWindow
        {
            BackdropImage = image,
            BackdropMode = ThisIsYourWindow.BackdropModeEnum.Image
        };
        _ = form.Handle;
        RenderingRegression.Require(GlobalOptions.RequestedBackend is null, "The test must start without a selected backend.");

        chrome.Attach(form);

        var state = Field<Dictionary<IntPtr, ThisIsYourWindow.PerFormState>>(chrome, "_forms")[form.Handle];
        RenderingRegression.Require(GlobalOptions.RequestedBackend is null && state.Renderer is { IsImageSource: true, HasFrame: false },
            "Attach must prepare the image backdrop without selecting a backend or producing a frame early.");
    }

    internal static void Run()
    {
        CheckShadowStyle();
        using var form = RenderingRegression.Host();
        using var chrome = new ThisIsYourWindow();
        chrome.IconSource = ThisIsYourWindow.IconSourceEnum.None;
        _ = form.Handle;
        var enabled = D3D_PaintBridge.V5ProbeEnabled;
        D3D_PaintBridge.V5ProbeEnabled = true;
        try
        {
            D3D_PaintBridge.ResetV5Probe();
            var watch = Stopwatch.StartNew();
            chrome.Attach(form);
            watch.Stop();
            var attached = D3D_PaintBridge.GetV5ProbeSnapshot();
            RenderingRegression.Require(attached.ChromeOverlayCreated > 0 && attached.ChromeOverlayCreateFailures == 0,
                "初始化必须成功创建 chrome。");
            var original = form.Padding;
            D3D_PaintBridge.ResetV5Probe();
            const int iterations = 20;
            for (var i = 0; i < iterations; i++) chrome.CaptionHeight = 33 + i;
            var immediate = D3D_PaintBridge.GetV5ProbeSnapshot().ChromeOverlayLayoutUpdates;
            D3D_PaintBridge.ResetV5Probe();
            using (chrome.BeginUpdate())
            {
                using (chrome.BeginUpdate())
                {
                    for (var i = 0; i < iterations; i++) chrome.CaptionHeight = 60 + i;
                    chrome.BorderSize = 3;
                    chrome.BorderColor = Color.Crimson;
                    chrome.WindowCornerMode = DwmWindowStyle.CornerMode.Round;
                }
                RenderingRegression.Require(D3D_PaintBridge.GetV5ProbeSnapshot().ChromeOverlayLayoutUpdates == 0,
                    "嵌套配置作用域内部不能提前更新 overlay。");
            }
            var batched = D3D_PaintBridge.GetV5ProbeSnapshot().ChromeOverlayLayoutUpdates;
            RenderingRegression.Require(batched > 0 && batched < immediate, "批量配置必须实际减少布局次数。");
            RenderingRegression.Require(form.Padding.Top == original.Top + chrome.CaptionHeight - 32 + 2,
                "批量配置的最终 Padding 必须正确。");

            using var image = new Bitmap(16, 16);
            using (chrome.BeginUpdate())
            {
                chrome.BackdropImage = image;
                chrome.BackdropMode = ThisIsYourWindow.BackdropModeEnum.Image;
            }
            var states = Field<Dictionary<IntPtr, ThisIsYourWindow.PerFormState>>(chrome, "_forms");
            var state = states[form.Handle];
            var renderer = state.Renderer;
            RenderingRegression.Require(renderer != null && renderer.WaitForIdle(2000) && renderer.HasFrame,
                "图片背景必须完成后台准备。");
            var frame = Field<int>(renderer!, "_frameVersion");
            var effect = Field<int>(renderer!, "_effectSettingsVersion");
            Invoke(chrome, "应用毛玻璃状态", state);
            RenderingRegression.Require(renderer!.WaitForIdle(2000) && Field<int>(renderer, "_frameVersion") == frame,
                "同源状态重应用不能丢失或重新生成当前帧。");
            renderer.ApplyParameters(chrome.BackdropBlurRadius, chrome.BackdropBlurPasses,
                chrome.BackdropDownsampleFactor, chrome.BackdropNoiseScale);
            RenderingRegression.Require(Field<int>(renderer, "_effectSettingsVersion") == effect,
                "相同参数不能重复失效效果缓存。");
            using var replacement = new Bitmap(24, 24);
            chrome.BackdropImage = replacement;
            RenderingRegression.Require(renderer.WaitForIdle(2000) && Field<int>(renderer, "_frameVersion") > frame,
                "不同图片必须生成新背景帧。");
            chrome.BackdropMode = ThisIsYourWindow.BackdropModeEnum.None;
            CheckCaptionPixels(form, chrome, state);
            chrome.Detach(form);
            ThisIsYourWindow? attachedOwner = null;
            RenderingRegression.Require(!ThisIsYourWindow.TryGetAttached(form, ref attachedOwner), "分离必须解除附加状态。");
            Console.WriteLine($"window init: Attach CPU={watch.Elapsed.TotalMilliseconds:F1}ms, layout updates={immediate}->{batched}; backdrop reuse/source replacement passed");
        }
        finally { D3D_PaintBridge.V5ProbeEnabled = enabled; }
    }

    private static void CheckCaptionPixels(Form form, ThisIsYourWindow chrome, ThisIsYourWindow.PerFormState state)
    {
        form.Show();
        D3D_V5Presentation.FlushPendingFrame(false);
        var caption = state.ChromeOverlays[0];
        D3D_V5Presentation.RequestRender(caption, default);
        var presenter = D3D_V5Presentation.GetPresenterForDiagnostics(caption);
        Rectangle updated = default;
        byte[] pixels = [];
        presenter.SurfaceProbe = (context, bitmap, region) =>
        {
            updated = region;
            pixels = RenderingRegression.Read(context, bitmap, region);
        };
        try
        {
            chrome.TitleTextPrivateProtocol = "局部标题回归";
            D3D_V5Presentation.FlushPendingFrame(false);
            RenderingRegression.Require(updated.Width > 0 && (long)updated.Width * updated.Height < (long)caption.ClientSize.Width * caption.ClientSize.Height,
                "标题文字变化必须实际缩小更新范围。");
            var surface = D3D_ControlSurfaceRegistry.RenderControl(caption, caption, default, null);
            var dirty = surface.LastRenderedDirtyRegion;
            dirty.Inflate(2, 2);
            dirty.Intersect(caption.ClientRectangle);
            RenderingRegression.Require(updated.Size == dirty.Size, "标题局部目标与请求矩形不一致。");
            var partial = pixels;
            D3D_V5Presentation.RequestRender(caption, default);
            var refCrop = RenderingRegression.Crop(pixels, caption.ClientSize.Width, dirty);
            RenderingRegression.Require(partial.SequenceEqual(refCrop), "局部标题绘制必须与完整绘制一致。");

            Invoke(chrome, "InvalidateCaptionButtons", form, 20, 20);
            D3D_V5Presentation.FlushPendingFrame(false);
            RenderingRegression.Require(updated.Width < caption.ClientSize.Width &&
                (long)updated.Width * updated.Height < (long)caption.ClientSize.Width * caption.ClientSize.Height / 2,
                "按钮悬停/按压失效必须限制到按钮区域。");
            var buttonSurface = D3D_ControlSurfaceRegistry.RenderControl(caption, caption, default, null);
            var buttonRegion = buttonSurface.LastRenderedDirtyRegion;
            buttonRegion.Inflate(2, 2);
            buttonRegion.Intersect(caption.ClientRectangle);
            RenderingRegression.Require(updated.Size == buttonRegion.Size, "按钮局部目标与请求矩形不一致。");
            partial = pixels;
            D3D_V5Presentation.RequestRender(caption, default);
            RenderingRegression.Require(partial.SequenceEqual(RenderingRegression.Crop(pixels, caption.ClientSize.Width, buttonRegion)),
                "局部按钮绘制必须与完整绘制一致。");
        }
        finally { presenter.SurfaceProbe = null; }
    }

    internal static void RunShadowRaster()
    {
        var count = 0;
        foreach (var size in new[] { new Size(1, 1), new Size(2, 9), new Size(9, 2), new Size(19, 19), new Size(64, 47) })
        foreach (var depth in new[] { 1, 7, 15 })
        foreach (var radius in new[] { 0, 4, 8, Math.Min(size.Width, size.Height) / 2 })
        foreach (var opacity in new byte[] { 0, 1, 80, 255 })
        {
            Compare((size, depth, radius, Color.FromArgb(223, 131, 37), opacity));
            count++;
        }

        Compare((new Size(1920, 1080), 15, 8, Color.Navy, 80));
        Console.WriteLine($"Layer shadow: {count + 1} byte-identical profiles.");

        static void Compare((Size Host, int Depth, int Radius, Color Ink, byte Opacity) key)
        {
            var expected = Reference(key);
            var actual = ShadowWindow.RenderShadowPixels(key, CancellationToken.None);
            RenderingRegression.Require(expected.AsSpan().SequenceEqual(actual), $"Layer shadow raster changed BGRA bytes at {key}.");
        }

        static byte[] Reference((Size Host, int Depth, int Radius, Color Ink, byte Opacity) key)
        {
            var (host, depth, corner, ink, opacity) = key;
            var w = host.Width + depth * 2;
            var h = host.Height + depth * 2;
            var pixels = new byte[w * h * 4];
            var radius = Math.Max(0, Math.Min(corner, Math.Min(host.Width, host.Height) / 2.0));
            var halfW = host.Width / 2.0;
            var halfH = host.Height / 2.0;
            var innerW = halfW - radius;
            var innerH = halfH - radius;
            var interiorStart = depth + (int)Math.Ceiling(radius);
            var interiorEnd = depth + host.Width - (int)Math.Ceiling(radius);
            var inverse = 1.0 / depth;
            for (var y = 0; y < h; y++)
            {
                var qy = Math.Abs(y - depth + .5 - halfH) - innerH;
                for (var x = 0; x < w; x++)
                {
                    if (y >= depth && y < depth + host.Height && x == interiorStart && interiorEnd > interiorStart)
                        x = interiorEnd;
                    var qx = Math.Abs(x - depth + .5 - halfW) - innerW;
                    var ox = Math.Max(qx, 0);
                    var oy = Math.Max(qy, 0);
                    var distance = Math.Sqrt(ox * ox + oy * oy) + Math.Min(Math.Max(qx, qy), 0) - radius;
                    if (distance <= 0 || distance >= depth) continue;
                    var t = (depth - distance) * inverse;
                    var alpha = (int)Math.Round(opacity * t * t);
                    var offset = (y * w + x) * 4;
                    pixels[offset] = (byte)(ink.B * alpha / 255);
                    pixels[offset + 1] = (byte)(ink.G * alpha / 255);
                    pixels[offset + 2] = (byte)(ink.R * alpha / 255);
                    pixels[offset + 3] = (byte)alpha;
                }
            }
            return pixels;
        }
    }

    internal static void RunShadowUpload()
    {
        using var process = Process.GetCurrentProcess();
        using var shadow = new ShadowWindow();
        var bounds = new Rectangle(-32000, -32000, 241, 135);
        shadow.UpdateShadow(bounds, 8, Color.Black, 80, 4);
        RenderingRegression.Require(shadow.AppliedBitmapCount == 1, "Could not warm the layered bitmap upload.");
        var baseline = GetGuiResources(process.Handle, 0);
        RenderingRegression.Require(baseline > 0, "Unable to count process GDI objects.");
        const int samples = 64;
        for (var i = 0; i < samples; i++)
        {
            var depth = 8 + i % 4;
            bounds.Width = 241 + i % 3;
            shadow.UpdateShadow(bounds, depth, Color.FromArgb(42 + i, 131, 197), (byte)(80 + i), i % 9);
            RenderingRegression.Require(shadow.AppliedBitmapCount == i + 2, "Layered bitmap upload failed.");
            AssertNativeBounds(shadow, bounds, depth);
        }
        var remaining = GetGuiResources(process.Handle, 0);
        RenderingRegression.Require(remaining > 0 && remaining <= baseline,
            $"Layered bitmap uploads retained GDI objects: {baseline} before, {remaining} after.");
        Console.WriteLine($"Layer shadow: {samples} DIB uploads with changing size and color; native bounds matched and GDI count was {baseline} -> {remaining}.");
    }

    [DllImport("user32.dll")]
    private static extern int GetGuiResources(nint process, uint flags);

    internal static void RunShadowWorker()
    {
        var budget = GlobalOptions.RenderWorkerThreadBudget;
        GlobalOptions.RenderWorkerThreadBudget = 1;
        using var shadow = new ShadowWindow();
        using var release = new ManualResetEventSlim();
        var bounds = new Rectangle(-1000, -1000, 200, 120);
        shadow.UpdateShadow(bounds, 12, Color.Black, 80, 8, true);
        RenderingRegression.Require(shadow.AppliedBitmapCount == 1, "The initial layer shadow must publish synchronously.");
        shadow.SetDesktopAwareVisible(true);
        var blocker = D3D_BackgroundWork.RunAsync(() => release.Wait(TimeSpan.FromSeconds(10)), CancellationToken.None);
        try
        {
            for (var i = 1; i <= 8; i++)
            {
                bounds = new Rectangle(-1000 + i, -1000, 200 + i, 120 + i);
                shadow.UpdateShadow(bounds, 12 + i, Color.Navy, (byte)(80 + i), 8, true);
            }
            shadow.SetDesktopAwareVisible(true);
            RenderingRegression.Require(shadow.AppliedBitmapCount == 1 && !shadow.Visible,
                "A saturated worker must not regenerate the shadow inline or show an obsolete footprint.");
            release.Set();
            RenderingRegression.Require(blocker.GetAwaiter().GetResult(), "Shadow worker blocker timed out.");
            Pump(() => shadow.AppliedBitmapCount == 2, "latest shadow bitmap");
            AssertNativeBounds(shadow, bounds, 20);
            var applied = Field<(Size, int, int, Color, byte)>(shadow, "_applied");
            RenderingRegression.Require(applied == (bounds.Size, 20, 8, Color.Navy, (byte)88),
                "A superseded shadow key was published.");

            bounds.Offset(7, 5);
            shadow.UpdateShadow(bounds, 20, Color.Navy, 88, 8, true);
            AssertNativeBounds(shadow, bounds, 20);
            RenderingRegression.Require(shadow.AppliedBitmapCount == 2, "Moving reused shadow pixels should not regenerate them.");
            shadow.UpdateShadow(bounds, 20, Color.Maroon, 96, 8, true);
            var completed = Field<Task<byte[]>>(shadow, "_work");
            completed.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            RenderingRegression.Require(shadow.AppliedBitmapCount == 2 &&
                !Field<System.Windows.Forms.Timer>(shadow, "_workTimer").Enabled,
                "An admitted raster must post completion without a polling timer or worker-side publication.");
            Pump(() => shadow.AppliedBitmapCount == 3, "same-size recolored shadow");
            RenderingRegression.Require(Field<(Size, int, int, Color, byte)>(shadow, "_applied") ==
                (bounds.Size, 20, 8, Color.Maroon, (byte)96), "Same-size color and opacity did not invalidate the shadow key.");

            release.Reset();
            blocker = D3D_BackgroundWork.RunAsync(() => release.Wait(TimeSpan.FromSeconds(10)), CancellationToken.None);
            shadow.UpdateShadow(bounds, 21, Color.Black, 80, 8, true);
            shadow.SetDesktopAwareVisible(false);
            shadow.Dispose();
            release.Set();
            RenderingRegression.Require(blocker.GetAwaiter().GetResult(), "Shadow teardown blocker timed out.");
            Application.DoEvents();
            RenderingRegression.Require(!shadow.IsHandleCreated && shadow.AppliedBitmapCount == 3,
                "A queued shadow update survived teardown.");
        }
        finally { release.Set(); blocker.GetAwaiter().GetResult(); GlobalOptions.RenderWorkerThreadBudget = budget; }
        Console.WriteLine("Layer shadow: eight updates coalesced; latest native bounds, color key, move reuse and teardown verified.");
    }

    internal static void RunShadowRegion(string name)
    {
        var backend = name switch
        {
            "DX11" => RenderBackend.Direct3D11,
            "DX12" => RenderBackend.Direct3D12,
            _ => throw new ArgumentException("Expected DX11 or DX12.")
        };
        if (!DwmWindowStyle.IsCornerModeSupported)
        {
            Console.WriteLine("Layer shadow region probe skipped: rounded window preference unavailable.");
            return;
        }
        GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
        using var form = RenderingRegression.Host();
        form.Opacity = 1;
        using var chrome = new ThisIsYourWindow
        {
            ShadowMode = ThisIsYourWindow.ShadowModeEnum.Layer,
            WindowCornerMode = DwmWindowStyle.CornerMode.Round,
            ShowAnimation = ThisIsYourWindow.WindowShowAnimationMode.None,
            BorderSize = 3
        };
        chrome.Attach(form);
        form.Show();
        var hwnd = form.Handle;
        var states = Field<Dictionary<nint, ThisIsYourWindow.PerFormState>>(chrome, "_forms");
        var state = states[hwnd];
        Pump(() => state.ShadowForm?.AppliedBitmapCount > 0, "initial rounded layer shadow");
        var shadow = state.ShadowForm!;
        int Radius() => Field<(Size Host, int Depth, int Radius, Color Ink, byte Opacity)>(shadow, "_applied").Radius;
        int originalRadius = Radius(), originalPadding = form.Padding.Bottom;
        RenderingRegression.Require(originalRadius > 0, "Host did not start with a rounded shadow.");
        var originalBounds = form.Bounds;
        using var region = new Region(form.ClientRectangle);
        var suppressPosition = new SuppressPositionChanged();
        suppressPosition.AssignHandle(hwnd);
        try
        {
            form.Region = region;
            Pump(() => Radius() == 0, "square shadow after applying host region");
            RenderingRegression.Require(form.Padding.Bottom < originalPadding, "The GPU edge band retained rounded padding.");
            form.Region = null;
            Pump(() => Radius() == originalRadius, "rounded shadow after clearing host region");
            RenderingRegression.Require(form.Handle == hwnd && form.Bounds == originalBounds && form.Padding.Bottom == originalPadding &&
                ReferenceEquals(state.ShadowForm, shadow), "Region changes replaced the window or changed its settled layout.");
        }
        finally { suppressPosition.ReleaseHandle(); }
        Console.WriteLine($"{backend}: host Region changed both edge padding and layer-shadow radius {originalRadius} -> 0 -> {originalRadius} without a move or resize.");
    }

    private sealed class SuppressPositionChanged : NativeWindow
    {
        protected override void WndProc(ref Message message)
        {
            // Isolate the explicit RegionChanged path from SetWindowRgn's position notifications.
            if (message.Msg == 0x47) { message.Result = 0; return; }
            base.WndProc(ref message);
        }
    }

    internal static void RunShadowSupersede()
    {
        var budget = GlobalOptions.RenderWorkerThreadBudget;
        GlobalOptions.RenderWorkerThreadBudget = 1;
        using var shadow = new ShadowWindow();
        using var entered = new ManualResetEventSlim();
        using var exit = new ManualResetEventSlim();
        using var lifetime = new CancellationTokenSource();
        Task<byte[]>? held = null;
        try
        {
            var initial = new Rectangle(-32000, -32000, 200, 120);
            shadow.UpdateShadow(initial, 12, Color.Black, 80, 8, true);
            RenderingRegression.Require(shadow.AppliedBitmapCount == 1, "Could not publish the initial shadow.");
            var oldBounds = initial with { Width = 280 };
            var oldKey = (oldBounds.Size, 12, 8, Color.Black, (byte)80);
            var token = lifetime.Token;
            // Stage a controllable raster task in place of one that could finish before the resize.
            held = D3D_BackgroundWork.TryRun(() =>
            {
                entered.Set();
                exit.Wait(TimeSpan.FromSeconds(10));
                return ShadowWindow.RenderShadowPixels(oldKey, token);
            }, token);
            RenderingRegression.Require(held is not null && entered.Wait(TimeSpan.FromSeconds(5)), "Could not hold the shadow raster worker.");
            var type = typeof(ShadowWindow);
            type.GetField("_work", Private)!.SetValue(shadow, held);
            type.GetField("_workKey", Private)!.SetValue(shadow, oldKey);
            type.GetField("_workLifetime", Private)!.SetValue(shadow, lifetime);
            _ = held!.ContinueWith(completed => Invoke(shadow, "PostShadowCompletion", completed),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            oldBounds.Offset(5, 7);
            shadow.UpdateShadow(oldBounds, 12, Color.Black, 80, 8, true);
            RenderingRegression.Require(!token.IsCancellationRequested, "Moving the host canceled unchanged shadow pixels.");

            var latest = oldBounds with { Width = 290, Height = 140 };
            shadow.UpdateShadow(latest, 13, Color.Navy, 80, 8, true);
            RenderingRegression.Require(token.IsCancellationRequested, "A superseded shadow raster was not canceled.");
            RenderingRegression.Require(ReferenceEquals(held, Field<Task<byte[]>>(shadow, "_work")) &&
                shadow.AppliedBitmapCount == 1 && D3D_BackgroundWork.ActiveCount == 1 &&
                !Field<System.Windows.Forms.Timer>(shadow, "_workTimer").Enabled,
                "The shadow replaced its in-flight raster before that raster exited.");
            exit.Set();
            Pump(() => shadow.AppliedBitmapCount == 2, "replacement shadow after raster cancellation");
            RenderingRegression.Require(held!.IsCanceled, "The superseded raster did not exit by cancellation.");
            AssertNativeBounds(shadow, latest, 13);
        }
        finally
        {
            exit.Set();
            // Tear down before disposing the borrowed token source or restoring the thread budget.
            shadow.Dispose();
            try { held?.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            finally { GlobalOptions.RenderWorkerThreadBudget = budget; }
        }
        Console.WriteLine("Layer shadow: movement kept the raster; a new footprint canceled it and published only the latest bounds.");
    }

    private static void AssertNativeBounds(ShadowWindow shadow, Rectangle host, int depth)
    {
        var expected = Rectangle.Inflate(host, depth, depth);
        RenderingRegression.Require(GetWindowRect(shadow.Handle, out var actual) &&
            Rectangle.FromLTRB(actual.Left, actual.Top, actual.Right, actual.Bottom) == expected,
            "Native shadow bounds did not match the latest host footprint.");
    }

    private static void Pump(Func<bool> ready, string phase)
    {
        var start = Stopwatch.GetTimestamp();
        while (!ready() && Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(5))
        {
            Application.DoEvents();
            Thread.Sleep(1);
        }
        RenderingRegression.Require(ready(), $"Timed out waiting for {phase}.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hwnd, out NativeRect rect);

    private static void CheckShadowStyle()
    {
        using var host = RenderingRegression.Host();
        using var shadow = new ShadowWindow();
        shadow.HostHandle = host.Handle;
        _ = shadow.Handle;
        var messages = new StyleMessages();
        messages.AssignHandle(shadow.Handle);
        try
        {
            shadow.UpdateHitTestTransparency();
            var initial = messages.Changes;
            for (var i = 0; i < 40; i++) shadow.UpdateHitTestTransparency();
            RenderingRegression.Require(messages.Changes == initial, "相同阴影命中样式不得反复写入。");
            shadow.ResizeWidth = 4;
            shadow.UpdateHitTestTransparency();
            RenderingRegression.Require(messages.Changes > initial, "命中模式变化必须更新原生样式。");
            var changed = messages.Changes;
            shadow.ResizeWidth = 6;
            shadow.UpdateHitTestTransparency();
            RenderingRegression.Require(messages.Changes == changed, "同为可命中时，热区宽度变化不需要重写窗口样式。");
            shadow.ResizeWidth = 0;
            shadow.UpdateHitTestTransparency();
            RenderingRegression.Require(messages.Changes > changed, "恢复穿透必须更新原生样式。");
            shadow.SyncVirtualDesktopWithHost();
            var manager = Field<object?>(shadow, "_桌面管理器");
            shadow.SyncVirtualDesktopWithHost();
            RenderingRegression.Require(manager == null || ReferenceEquals(manager, Field<object?>(shadow, "_桌面管理器")),
                "Shell 正常时应复用当前阴影窗口的桌面管理器。");
        }
        finally { messages.ReleaseHandle(); }
    }


    private sealed class StyleMessages : NativeWindow
    {
        internal int Changes;
        protected override void WndProc(ref Message message)
        {
            if (message.Msg == 0x7D) Changes++;
            base.WndProc(ref message);
        }
    }

}
