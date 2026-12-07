using System.Diagnostics;
using System.Reflection;
using LakeUI;
using static RenderingRegression;

internal static class ColorDialogWorkerTests
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    private sealed class Dialog : ModernColorDialog
    {
        public void RebuildHandle() => RecreateHandle();
    }

    internal static void Run(string name)
    {
        var backend = name switch { "DX11" => RenderBackend.Direct3D11, "DX12" => RenderBackend.Direct3D12, _ => throw new ArgumentException(name) };
        GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
        var previous = GlobalOptions.RenderWorkerThreadBudget;
        GlobalOptions.RenderWorkerThreadBudget = 1;
        using var release = new ManualResetEventSlim();
        var blocker = D3D_BackgroundWork.RunAsync(() => release.Wait(TimeSpan.FromSeconds(15)), CancellationToken.None);
        try
        {
            using var dialog = new Dialog
            {
                StartPosition = FormStartPosition.Manual, Location = new Point(-30000, -30000),
                ClientSize = new Size(720, 460), ShowInTaskbar = false
            };
            var type = typeof(ModernColorDialog);
            var bitmapField = type.GetField("_chromaticityBitmap", PrivateInstance)!;
            var ctsField = type.GetField("_renderCts", PrivateInstance)!;
            Bitmap? Frame() => (Bitmap?)bitmapField.GetValue(dialog);
            CancellationToken Token() => ((CancellationTokenSource)ctsField.GetValue(dialog)!).Token;
            dialog.Show();
            Application.DoEvents();
            var initial = Token();
            dialog.RenderQuality = 2;
            Require(initial.IsCancellationRequested, "A new quality did not cancel the old preparation.");
            dialog.ClientSize = new Size(840, 540);
            var oldHandle = Token();
            dialog.RebuildHandle();
            Require(oldHandle.IsCancellationRequested, "Handle recreation kept an obsolete render request.");
            dialog.RenderQuality = 8;
            var current = Token();
            var delay = Stopwatch.StartNew();
            while (delay.ElapsedMilliseconds < 200 && Frame() is null)
            {
                Application.DoEvents();
                Thread.Sleep(1);
            }
            Require(Frame() is null && !current.IsCancellationRequested && !blocker.IsCompleted,
                "Chromaticity preparation bypassed the saturated worker budget.");

            release.Set();
            Require(blocker.GetAwaiter().GetResult(), "The worker budget blocker timed out.");
            delay.Restart();
            while (Frame() is null && delay.ElapsedMilliseconds < 5000)
            {
                Application.DoEvents();
                Thread.Sleep(1);
            }
            var frame = Frame() ?? throw new TimeoutException("Latest chromaticity bitmap was not applied.");
            var expected = (Size)type.GetMethod("获取D2D色域图渲染尺寸", PrivateInstance)!.Invoke(dialog, null)!;
            Require(frame.Size == expected && !current.IsCancellationRequested, "The wrong size or render request was applied.");
            using var reference = (Bitmap)type.GetMethod("渲染色域图位图", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [expected.Width, expected.Height, 8, CancellationToken.None])!;
            int samples = 0;
            for (int y = 0; y < expected.Height; y += 13)
                for (int x = 0; x < expected.Width; x += 11)
                {
                    var pixel = reference.GetPixel(x, y);
                    Require(frame.GetPixel(x, y).ToArgb() == pixel.ToArgb(), "Superseded quality changed the final bitmap.");
                    if (pixel.A != 0) samples++;
                }
            Require(samples > 0 && D3D_BackgroundWork.ActiveCount == 0, "Empty chromaticity bitmap or leaked worker slot.");
            dialog.Dispose();
            Require(current.IsCancellationRequested && Frame() is null, "Disposing a dialog retained its worker or bitmap.");
            Console.WriteLine($"{name}: chromaticity respected a saturated budget, canceled obsolete generations, and matched {samples} opaque samples.");
        }
        finally
        {
            release.Set();
            blocker.GetAwaiter().GetResult();
            GlobalOptions.RenderWorkerThreadBudget = previous;
        }
    }
}
