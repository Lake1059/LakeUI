using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LakeUI;

internal static class MarkdownWorkerTests
{
    private sealed class WheelRoom : AgentRoom
    {
        public void Wheel(int delta) => OnMouseWheel(new MouseEventArgs(MouseButtons.None, 0, 10, 10, delta));

        public void ClickMarkdown(int x, int y)
        {
            var mouse = new MouseEventArgs(MouseButtons.Left, 1, x, y, 0);
            OnMouseDown(mouse);
            Require(_mouseSelectingMarkdown, "Scaled Markdown selection missed the right side of the text.");
            OnMouseUp(mouse);
        }
    }

    internal static void RunControls()
    {
        using var host = RenderingRegression.Host();
        using var viewer = new MarkDownViewer { Size = new Size(300, 100), Padding = Padding.Empty };
        using var room = new WheelRoom
        {
            Bounds = new Rectangle(0, 100, 300, 120), Font = viewer.Font, Padding = Padding.Empty,
            AllowSmoothScroll = true, AnimationDuration = 80
        };
        host.Controls.AddRange([viewer, room]);
        host.Show();
        CheckWheelFollow(room);
        room.Clear();
        var originalScale = GlobalOptions.UIScale;
        try { CheckScaledLayout(room, viewer); }
        finally { GlobalOptions.UIScale = originalScale; }
        Console.WriteLine("Markdown layout scaled in both controls and smooth wheel scrolling resumed stream following.");
    }

    private static void CheckWheelFollow(WheelRoom room)
    {
        var item = room.AddAssistantMessage(string.Join("\n\n", Enumerable.Repeat("line", 15)));
        room.ScrollToBottom();
        var bottom = room._滚动偏移;
        Require(bottom > 0, "Expected a scrollable chat.");
        room.Wheel(120);
        Require(!room.IsPinnedToBottom, "Scrolling up did not suspend following.");
        var reading = bottom - (int)Math.Round(room.WheelStep * D3D_DpiContext.FromControl(room).Scale);
        Pump(() => room._滚动偏移 == reading, "scroll up");
        room.AppendToItem(item, "\n\nwhile reading");
        Pump(() => item.MarkdownRendererAppliedTextVersion == item.TextVersion, "apply text while reading");
        Require(!room.IsPinnedToBottom && room._滚动偏移 == reading, "An append interrupted reading.");
        room.Wheel(-120);
        Require(!room.IsPinnedToBottom, "A partial wheel return resumed following too early.");
        room.WheelStep = 1000;
        room.Wheel(-120);
        Require(room.IsPinnedToBottom, "A smooth wheel target at the bottom did not resume following.");
        foreach (var text in new[] { "during the animation", "after reaching the bottom" })
        {
            var before = room._contentHeight;
            room.AppendToItem(item, "\n\n" + text);
            Pump(() => room.IsPinnedToBottom && room._contentHeight > before &&
                       room._滚动偏移 == room._contentHeight - room.DeviceLayout.Height, "follow text " + text);
        }
    }

    private static void CheckScaledLayout(WheelRoom room, MarkDownViewer viewer)
    {
        const string markdown = "one<br>two\n\nthree";
        var item = room.AddAssistantMessage(markdown);
        viewer.SetMarkdownImmediate(markdown);
        room.BlockSpacing = viewer.BlockSpacing = 17;
        room.InlineLineSpacing = viewer.InlineLineSpacing = 9;
        // The two nearby zooms round to the same integer DPI at 96 DPI but need different paragraph gaps.
        foreach (var zoom in new[] { 1f, 1.5f, .75f, 1.735f, 1.736f, 1f })
        {
            GlobalOptions.UIScale = zoom;
            room.ScrollToBottom();
            var scale = D3D_DpiContext.FromControl(room).Scale;
            var line = (int)Math.Ceiling(D3D_D2DInterop.GetDWriteLineHeightPx(viewer.Font, scale));
            var expected = 3 * line + (int)Math.Round(17 * scale) + (int)Math.Round(9 * scale);
            Require(viewer.ContentHeight == expected && item.MarkdownRenderer.ContentHeight == expected,
                $"Markdown at {scale}: viewer={viewer.ContentHeight}, embedded={item.MarkdownRenderer.ContentHeight}, expected={expected}.");
        }

        GlobalOptions.UIScale = 2f;
        room.Clear();
        const string blocks = "- a\n- b\n\n| col | value |\n| --- | --- |\n| a | b |\n\n```\na\nb";
        item = room.AddAssistantMessage(blocks);
        room.ScrollToBottom();
        viewer.SetMarkdownImmediate(blocks);
        var spaced = viewer.ContentHeight;
        viewer.InlineLineSpacing = 0;
        var gap = (int)Math.Round(room.InlineLineSpacing * D3D_DpiContext.FromControl(room).Scale);
        Require(spaced - viewer.ContentHeight == 4 * gap,
            $"Expected four {gap}px gaps in lists, tables and code, got {spaced - viewer.ContentHeight}px ({spaced} vs {viewer.ContentHeight}).");
        viewer.InlineLineSpacing = room.InlineLineSpacing;
        room.AppendToItem(item, "\nc");
        Pump(() => item.MarkdownRendererAppliedTextVersion == item.TextVersion, "append a scaled code line");
        viewer.SetMarkdownImmediate(blocks + "\nc");
        Require(viewer.ContentHeight == item.MarkdownRenderer.ContentHeight, "Streaming and full code layouts diverged.");

        room.Clear();
        item = room.AddAssistantMessage($"[{new string('W', 30)}](test-link)");
        room.ScrollToBottom();
        string? clicked = null;
        room.LinkClicked += (_, e) => clicked = e.Url;
        room.ClickMarkdown(room.DeviceLayout.Width * 3 / 4, item.TextOriginY + 5);
        Require(clicked == "test-link", "Scaled Markdown link missed the right side of the text.");
    }

    internal static void RunImages()
    {
        var budget = GlobalOptions.RenderWorkerThreadBudget;
        var diagnostics = D3D_PaintBridge.V5ProbeEnabled;
        var path = Path.Combine(Path.GetTempPath(), $"lakeui-md-{Guid.NewGuid():N}.png");
        using var picture = new Bitmap(24, 96);
        picture.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        var bytes = File.ReadAllBytes(path);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var releaseNetwork = new SemaphoreSlim(0);
        using var releaseWorker = new ManualResetEventSlim();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var serverTask = ServeImage();
        GlobalOptions.RenderWorkerThreadBudget = 1;
        try
        {
            GlobalOptions.SetRenderBackendAsync(RenderBackend.Direct3D11).GetAwaiter().GetResult();
            using var host = RenderingRegression.Host();
            host.Show();
            using var remote = new MarkdownViewerCore();
            using var local = new MarkdownViewerCore();
            remote.PrepareEmbeddedContent(160, 96, host);
            local.PrepareEmbeddedContent(160, 96, host);
            var port = ((IPEndPoint)server.LocalEndpoint).Port;
            remote.SetMarkdownImmediate($"![remote](http://127.0.0.1:{port}/image.png)");
            Pump(() => requested.Task.IsCompleted, "receive the loopback image request");
            Require(D3D_BackgroundWork.ActiveCount == 0, "A stalled HTTP image occupied the render worker.");

            D3D_PaintBridge.V5ProbeEnabled = true;
            D3D_RefreshDiagnostics.Reset();
            var blocker = D3D_BackgroundWork.RunAsync(() => releaseWorker.Wait(TimeSpan.FromSeconds(10)), CancellationToken.None);
            try
            {
                local.BasePath = Path.GetDirectoryName(path)!;
                local.SetMarkdownImmediate($"![local]({Path.GetFileName(path)})");
                var localSlots = (SemaphoreSlim)typeof(MarkdownViewerCore)
                    .GetField("_fileImageSlots", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!
                    .GetValue(null)!;
                var freeSlots = localSlots.CurrentCount;
                Pump(() => localSlots.CurrentCount < 4, "admit the obsolete local image load");
                Require(freeSlots > 0 && DecodeCount() == 0, "The obsolete load bypassed the decode budget.");
                var obsoleteHeight = local.ContentHeight;
                local.SetMarkdownImmediate("replacement");
                local.ClearImageCache();
                Pump(() => localSlots.CurrentCount == 4, "release the canceled file slot before freeing the render worker");
                Require(local.CacheBytes == 0 && remote.CacheBytes == 0 && DecodeCount() == 0,
                    "An image decoded while the only worker slot was occupied.");
                releaseWorker.Set();
                Require(blocker.GetAwaiter().GetResult(), "Image worker blocker timed out.");
                local.SetMarkdownImmediate($"![local]({Path.GetFileName(path)})");
                Pump(() => local.CacheBytes == 24 * 96 * 4, "decode the current local image while HTTP is stalled");
                Require(local.ContentHeight != obsoleteHeight && DecodeCount() == 1 && remote.CacheBytes == 0,
                    "An obsolete input decoded or the local image did not update layout independently.");
                releaseNetwork.Release();
                Pump(() => remote.CacheBytes == local.CacheBytes, "decode and apply the loopback image");
                Require(DecodeCount() == 2, "Expected exactly one decode for each current image.");
                serverTask.GetAwaiter().GetResult();
                local.PrepareEmbeddedContent(160, 144, host);
                Require(local.ContentHeight == 144, "Natural image dimensions did not follow the host DPI.");
                local.SetMarkdownImmediate($"<img src='{Path.GetFileName(path)}' width='12'>");
                Require(local.ContentHeight == 72, "Scaled image width did not preserve the aspect ratio.");
                local.SetMarkdownImmediate($"<img src='{Path.GetFileName(path)}' width='60' height='40'>");
                Require(local.ContentHeight == 60, "Explicit image dimensions did not follow the host DPI.");
            }
            finally { releaseWorker.Set(); blocker.GetAwaiter().GetResult(); }
            Console.WriteLine("Markdown images: stalled HTTP used no render worker; only current local and remote images decoded and updated layout.");
        }
        finally
        {
            stop.Cancel();
            try { serverTask.GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            finally
            {
                GlobalOptions.RenderWorkerThreadBudget = budget;
                D3D_PaintBridge.V5ProbeEnabled = diagnostics;
                File.Delete(path);
            }
        }

        long DecodeCount() => D3D_PaintBridge.GetV5RefreshTimings().Where(t => t.Stage == "MarkdownImageDecode").Sum(t => t.Count);

        async Task ServeImage()
        {
            using var connection = await server.AcceptTcpClientAsync(stop.Token).ConfigureAwait(false);
            await using var stream = connection.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            while (await reader.ReadLineAsync(stop.Token).ConfigureAwait(false) is { Length: > 0 }) { }
            requested.TrySetResult();
            await releaseNetwork.WaitAsync(stop.Token).ConfigureAwait(false);
            var headers = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: image/png\r\nContent-Length: {bytes.Length}\r\nConnection: close\r\n\r\n");
            await stream.WriteAsync(headers, stop.Token).ConfigureAwait(false);
            await stream.WriteAsync(bytes, stop.Token).ConfigureAwait(false);
        }
    }

    internal static void Run()
    {
        var previousBudget = GlobalOptions.RenderWorkerThreadBudget;
        GlobalOptions.RenderWorkerThreadBudget = 1;
        using var gate = new ManualResetEventSlim();
        using var parserGate = new ManualResetEventSlim();
        var blocker = D3D_BackgroundWork.RunAsync(() => gate.Wait(TimeSpan.FromSeconds(10)), CancellationToken.None);
        try
        {
            GlobalOptions.SetRenderBackendAsync(RenderBackend.Direct3D11).GetAwaiter().GetResult();
            using var host = RenderingRegression.Host();
            var parser = new RecordingParser(parserGate);
            using var viewer = new MarkdownViewerCore { Bounds = new Rectangle(0, 0, 160, 120), Parser = parser };
            using var removed = new MarkdownViewerCore { Bounds = new Rectangle(160, 0, 160, 120), Parser = parser };
            host.Controls.AddRange([viewer, removed]);
            host.Show();
            parser.Calls.Clear(); // Ignore synchronous setup before handle creation.
            var applied = 0;
            var owner = Environment.CurrentManagedThreadId;
            viewer.EmbeddedContentApplied += (_, _) =>
            {
                Require(Environment.CurrentManagedThreadId == owner, "Markdown layout was applied off the UI owner.");
                applied++;
            };
            viewer.Text = "queued obsolete";
            viewer.Text = "running old";
            removed.Text = "disposed before parsing";
            removed.Dispose();
            Require(parser.Calls.IsEmpty && applied == 0 && D3D_BackgroundWork.ActiveCount == 1,
                "Markdown bypassed the occupied render worker budget.");

            gate.Set();
            Pump(() => parser.Calls.Any(call => call.Text == "running old"), "start the latest queued parse");
            viewer.Text = "latest";
            parserGate.Set();
            Pump(() => applied == 1 && D3D_BackgroundWork.ActiveCount == 0, "apply the latest parse");
            viewer.SelectAllEmbeddedText();
            var selected = viewer.GetSelectedText().Trim();
            Require(selected == "latest", $"Expected latest rendered content, got '{selected}'.");
            var calls = parser.Calls.ToArray();
            Require(calls.Select(call => call.Text).SequenceEqual(["running old", "latest"]) &&
                calls.All(call => call.Thread != owner), "Queued stale/disposed work ran or parsing used the UI thread.");
            Console.WriteLine("Markdown parser respected the one-worker budget, skipped queued stale/disposed work, and applied only the latest document on the UI thread.");
        }
        finally
        {
            gate.Set();
            parserGate.Set();
            blocker.GetAwaiter().GetResult();
            GlobalOptions.RenderWorkerThreadBudget = previousBudget;
        }
    }

    private sealed class RecordingParser(ManualResetEventSlim gate) : MarkdownViewerCore.MarkdownParser
    {
        internal ConcurrentQueue<(string Text, int Thread)> Calls { get; } = new();

        public override MarkdownViewerCore.MarkdownDocument Parse(string markdown)
        {
            Calls.Enqueue((markdown, Environment.CurrentManagedThreadId));
            if (markdown == "running old") gate.Wait(TimeSpan.FromSeconds(10));
            return base.Parse(markdown);
        }
    }

    private static void Pump(Func<bool> ready, string phase)
    {
        var start = Stopwatch.GetTimestamp();
        while (!ready() && Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(5))
        {
            Application.DoEvents();
            Thread.Sleep(1);
        }
        Require(ready(), $"Timed out waiting to {phase}.");
    }

    private static void Require(bool condition, string message) => RenderingRegression.Require(condition, message);
}
