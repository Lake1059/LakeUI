using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LakeUI;

internal static class MarkdownWorkerTests
{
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
