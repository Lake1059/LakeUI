using System.Diagnostics;
using System.Reflection;
using LakeUI;
using static RenderingRegression;

internal static class BackdropWorkerTests
{
    internal static void Run()
    {
        var oldBudget = GlobalOptions.RenderWorkerThreadBudget;
        GlobalOptions.RenderWorkerThreadBudget = 1;
        using var release = new ManualResetEventSlim();
        using var host = Host();
        using var button = new ModernButton { Bounds = new Rectangle(0, 0, 80, 40) };
        using var bitmap = new Bitmap(24, 24);
        using (var graphics = Graphics.FromImage(bitmap)) graphics.Clear(Color.MediumVioletRed);
        using var renderer = new D3D_BackdropSurfaceRenderer(host);
        using var obsolete = new D3D_BackdropSurfaceRenderer(host);
        var blocker = D3D_BackgroundWork.RunAsync(() => release.Wait(TimeSpan.FromSeconds(15)), CancellationToken.None);
        try
        {
            renderer.ApplyParameters(30, 1, 4, 1.0f);
            GlobalOptions.SetRenderBackendAsync(RenderBackend.Direct3D11).GetAwaiter().GetResult();
            host.Controls.Add(button);
            host.Show();
            Pump(() => GlobalOptions.ActiveBackend == RenderBackend.Direct3D11, "initial DX11 frame");
            renderer.EnableDx12FrameProduction();
            renderer.SetSource(true, bitmap);
            obsolete.SetSource(true, bitmap);
            renderer.RequestFrame(new Rectangle(0, 0, 320, 180), true);
            obsolete.RequestFrame(new Rectangle(0, 0, 320, 180), true);
            Require(!renderer.WaitForIdle(200) && !renderer.HasFrame && !obsolete.HasFrame,
                "Backdrop preparation bypassed the only occupied render worker slot.");
            obsolete.Dispose();

            var switching = GlobalOptions.SetRenderBackendAsync(RenderBackend.Direct3D12);
            Pump(() => switching.IsCompleted, "backend switch while the worker budget remains occupied");
            Require(switching.GetAwaiter().GetResult() == BackendSelectionResult.Switched && !blocker.IsCompleted && !renderer.HasFrame,
                "The backend switch did not cancel a still-queued backdrop admission.");

            var commits = 0;
            renderer.AverageCommitted += (_, _) => commits++;
            for (var i = 0; i < 8; i++) renderer.RequestFrame(new Rectangle(0, 0, 68 + 4 * i, 96), false);
            release.Set();
            Require(blocker.GetAwaiter().GetResult(), "The worker blocker timed out.");
            Pump(() => renderer.WaitForIdle(0) && commits > 0, "replay the newest backdrop frame");
            var result = (Bitmap)typeof(D3D_BackdropSurfaceRenderer)
                .GetField("_currentFrame", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(renderer)!;
            Require(result.Size == bitmap.Size && commits == 1 &&
                result.GetPixel(12, 12).ToArgb() == Color.MediumVioletRed.ToArgb(),
                $"Expected one commit with the latest backdrop size and pixels; got {commits} commits and {result.Size}.");
            Require(!obsolete.HasFrame && D3D_BackgroundWork.ActiveCount == 0,
                "A disposed renderer published, or a worker slot leaked.");
            Console.WriteLine("Backdrop worker: saturated budget enforced, backend switch canceled queued admission, and only the latest live frame published.");
        }
        finally
        {
            release.Set();
            blocker.GetAwaiter().GetResult();
            GlobalOptions.RenderWorkerThreadBudget = oldBudget;
        }
    }

    private static void Pump(Func<bool> condition, string phase)
    {
        var elapsed = Stopwatch.StartNew();
        while (!condition())
        {
            if (elapsed.ElapsedMilliseconds > 5000) throw new TimeoutException(phase);
            Application.DoEvents();
            Thread.Sleep(1);
        }
    }
}
