using System.Diagnostics;
using LakeUI;
using Vortice.Direct3D12;
using Vortice.Direct3D12.Debug;

internal static class AtlasParallelTests
{
    internal static void Run()
    {
        const int slots = 96;
        RenderingRegression.Require(!GlobalOptions.Dx12ParallelAtlasRecordingEnabled, "Atlas parallel recording should be opt-in.");
        var debugEnabled = Environment.GetEnvironmentVariable("LAKEUI_ATLAS_DEBUG") == "1";
        if (debugEnabled)
        {
            using var debug = D3D12.D3D12GetDebugInterface<ID3D12Debug>();
            debug.EnableDebugLayer();
        }
        GlobalOptions.SetRenderBackendAsync(RenderBackend.Direct3D12).GetAwaiter().GetResult();
        var budget = GlobalOptions.RenderWorkerThreadBudget;
        if (Math.Min(Environment.ProcessorCount, D3D_BackgroundWork.PhysicalCores) < 2)
        {
            Console.WriteLine("Parallel Atlas probe skipped: requires two physical cores.");
            return;
        }
        using var host = RenderingRegression.Host();
        const int columns = 24;
        host.ClientSize = new Size(columns * 23, (slots + columns - 1) / columns * 21);
        var controls = Enumerable.Range(0, slots).Select(i => new Surface(i)
        {
            Bounds = new Rectangle(i % columns * 23, i / columns * 21, 21, 19)
        }).ToArray();
        var previousParallel = GlobalOptions.Dx12ParallelAtlasRecordingEnabled;
        try
        {
            host.Controls.AddRange(controls);
            host.Show();
            D3D_V5Presentation.FlushPendingFrame();
            Pump(() => controls.All(c => D3D_V5Presentation.HasPublishedFrame(c, RenderBackend.Direct3D12)));
            var atlas = D3D12StartupDispatch.FindPresenter(controls[0]).Atlas;
            var device = D3D12StartupDispatch.CurrentGroup.Device;
            using var infoQueue = debugEnabled ? device.QueryInterface<ID3D12InfoQueue>() : null;
            infoQueue?.ClearStoredMessages();
            var snapshots = new List<byte[][]>();
            GlobalOptions.Dx12ParallelAtlasRecordingEnabled = true;
            foreach (var degree in new[] { 1, Math.Max(2, budget) })
            {
                GlobalOptions.RenderWorkerThreadBudget = degree;
                var captured = new Dictionary<int, byte[]>();
                Exception? readError = null;
                atlas.CopyProbe = (texture, regions) =>
                {
                    try
                    {
                        var whole = new Rectangle(0, 0, (int)texture.Description.Width, (int)texture.Description.Height);
                        var pixels = TabBackdropRegressionTests.ReadDx12Texture(texture, whole, ResourceStates.Present);
                        foreach (var r in regions)
                        {
                            var region = RenderingRegression.Crop(pixels, whole.Width, Rectangle.FromLTRB(r.Left, r.Top, r.Right, r.Bottom));
                            if (region[1] == 33) captured[(region[0] << 8) | region[2]] = region;
                        }
                    }
                    catch (Exception ex) { readError = ex; }
                };
                try { Update(33); }
                finally { atlas.CopyProbe = null; }
                RenderingRegression.Require((degree == 1) == (atlas.LastCopyRecorderCount == 1), "Unexpected Atlas recorder count.");
                if (readError is not null) throw new InvalidOperationException("Atlas readback failed.", readError);
                RenderingRegression.Require(captured.Count == controls.Length, $"Captured {captured.Count}/{controls.Length} regions at revision 33.");
                snapshots.Add(captured.OrderBy(pair => pair.Key).Select(pair => pair.Value).ToArray());
            }
            RenderingRegression.Require(snapshots.Count == 2 && snapshots.All(s => s.Length == controls.Length), "Missing copied regions.");
            for (var i = 0; i < controls.Length; i++)
                RenderingRegression.Require(snapshots[0][i].AsSpan().SequenceEqual(snapshots[1][i]), $"Atlas pixels differ for region {i}.");
            RenderingRegression.Require(snapshots[1].Select(region => BitConverter.ToUInt32(region, 0)).Distinct().Count() == controls.Length,
                "The captured Atlas did not contain distinct payloads from all source controls.");
            Console.WriteLine("Serial and parallel production Atlas regions matched byte for byte.");

            // A mixed format batch must stay serial even above the parallel slot threshold.
            controls[0].FloatOutput = true;
            Update(34);
            Update(35);
            RenderingRegression.Require(atlas.ColorSpace == Vortice.DXGI.ColorSpaceType.RgbFullG10NoneP709 &&
                atlas.LastCopyRecorderCount == 1, "The mixed-format Atlas did not use the serial conversion path.");
            controls[0].FloatOutput = false;
            Update(36);
            Update(37);
            RenderingRegression.Require(atlas.ColorSpace == Vortice.DXGI.ColorSpaceType.RgbFullG22NoneP709 &&
                atlas.LastCopyRecorderCount > 1, "The SDR Atlas did not resume parallel recording after the format switch.");
            VerifySparseCopies(controls, atlas, Update);
            VerifyFloatVisibility(controls[0], controls[1], controls[2], atlas);
            if (infoQueue is not null)
            {
                for (ulong i = 0; i < infoQueue.NumStoredMessages; i++)
                {
                    var message = infoQueue.GetMessage(i);
                    RenderingRegression.Require(message.Severity is not (MessageSeverity.Error or MessageSeverity.Corruption),
                        $"D3D12 debug error {message.Id}: {message.Description}");
                }
                Console.WriteLine("D3D12 debug layer reported no error or corruption after the first frame.");
            }

            void Update(int frame)
            {
                foreach (var control in controls)
                {
                    control.Frame = frame;
                    D3D_V5Presentation.RequestRenderBatched(control);
                }
                D3D_V5Presentation.FlushPendingFrame();
                Pump(() => !atlas.HasPendingPublication && controls.All(c => D3D12StartupDispatch.FindPresenter(c).PendingDamage.IsEmpty));
            }
        }
        finally
        {
            GlobalOptions.Dx12ParallelAtlasRecordingEnabled = previousParallel;
            GlobalOptions.RenderWorkerThreadBudget = budget;
            foreach (var control in controls) control.Dispose();
        }
    }

    private static void VerifyFloatVisibility(Surface first, Surface second, Surface sdr, D3D12_WindowAtlas atlas)
    {
        const RenderBackend backend = RenderBackend.Direct3D12;
        const Vortice.DXGI.ColorSpaceType floatSpace = Vortice.DXGI.ColorSpaceType.RgbFullG10NoneP709;
        const Vortice.DXGI.ColorSpaceType sdrSpace = Vortice.DXGI.ColorSpaceType.RgbFullG22NoneP709;
        first.FloatOutput = true;
        second.FloatOutput = true;
        D3D_V5Presentation.RequestRenderBatched(first);
        D3D_V5Presentation.RequestRenderBatched(second);
        FlushAndVerify(floatSpace);
        first.Hide();
        FlushAndVerify(floatSpace);
        second.Hide();
        FlushAndVerify(sdrSpace);
        first.Show();
        FlushAndVerify(floatSpace);
        Console.WriteLine("Atlas format: scRGB retained with one visible float slot, dropped to SDR with none, and restored on reattach.");

        void FlushAndVerify(Vortice.DXGI.ColorSpaceType expected)
        {
            sdr.Frame++;
            D3D_V5Presentation.RequestRenderBatched(sdr);
            D3D_V5Presentation.FlushPendingFrame();
            Pump(() => !atlas.HasPendingPublication &&
                (!first.Visible || D3D_V5Presentation.HasPublishedFrame(first, backend)) &&
                (!second.Visible || D3D_V5Presentation.HasPublishedFrame(second, backend)) &&
                D3D12StartupDispatch.FindPresenter(sdr).PendingDamage.IsEmpty);
            RenderingRegression.Require(atlas.ColorSpace == expected,
                $"Visibility transition expected {expected}, got {atlas.ColorSpace}.");
        }
    }

    private static void VerifySparseCopies(Surface[] controls, D3D12_WindowAtlas atlas, Action<int> update)
    {
        const int steadyFrame = 40;
        var manager = D3D12StartupDispatch.CurrentGroup;
        var staticSlot = Rectangle.Empty;
        Exception? readError = null;
        atlas.CopyProbe = (texture, regions) =>
        {
            try
            {
                var whole = new Rectangle(0, 0, (int)texture.Description.Width, (int)texture.Description.Height);
                var pixels = TabBackdropRegressionTests.ReadDx12Texture(texture, whole, ResourceStates.Present);
                foreach (var region in regions)
                {
                    var i = (region.Top * whole.Width + region.Left) * 4;
                    if (pixels[i] == 0 && pixels[i + 1] == steadyFrame && pixels[i + 2] == 2)
                        staticSlot = Rectangle.FromLTRB(region.Left, region.Top, region.Right, region.Bottom);
                }
            }
            catch (Exception ex) { readError = ex; }
        };
        try { update(steadyFrame); }
        finally { atlas.CopyProbe = null; }
        if (readError is not null) throw new InvalidOperationException("Sparse Atlas setup readback failed.", readError);
        RenderingRegression.Require(!staticSlot.IsEmpty, "Missing static neighbor in the SDR Atlas.");
        RenderingRegression.Require(manager.WaitForIdle(TimeSpan.FromSeconds(3)), "Sparse Atlas setup did not settle.");
        // Flip once more without marking the other slots dirty again in the first buffer.
        atlas.Stage(D3D12StartupDispatch.FindPresenter(controls[0]), controls[0].ClientRectangle);
        D3D12StartupDispatch.BeginBatch();
        D3D12StartupDispatch.EndBatch();
        Pump(() => !atlas.HasPendingPublication);

        var observations = new List<(int Candidates, int Copies, byte NeighborFrame, nint Buffer)>();
        atlas.CopyProbe = (texture, regions) =>
        {
            try
            {
                var sample = TabBackdropRegressionTests.ReadDx12Texture(texture,
                    new Rectangle(staticSlot.X + 1, staticSlot.Y + 1, 1, 1), ResourceStates.Present);
                observations.Add((atlas.LastCopyCandidateCount, regions.Length, sample[1], texture.NativePointer));
            }
            catch (Exception ex) { readError = ex; }
        };
        try
        {
            // Change slot 0 once, then only slot 1. The other back buffer must still copy slot 0 once.
            for (var frame = 41; frame <= 44; frame++)
            {
                RenderingRegression.Require(manager.WaitForIdle(TimeSpan.FromSeconds(3)), "Sparse Atlas work did not settle.");
                var owner = controls[frame == 41 ? 0 : 1];
                var presenter = D3D12StartupDispatch.FindPresenter(owner);
                owner.Frame = frame;
                D3D_V5Presentation.RequestRenderBatched(owner);
                D3D_V5Presentation.FlushPendingFrame();
                Pump(() => !atlas.HasPendingPublication && presenter.PendingDamage.IsEmpty);
            }
        }
        finally { atlas.CopyProbe = null; }
        if (readError is not null) throw new InvalidOperationException("Sparse Atlas readback failed.", readError);
        RenderingRegression.Require(observations.Select(x => x.Candidates).SequenceEqual([1, 2, 1, 1]) &&
            observations.All(x => x.Candidates == x.Copies),
            $"Sparse copy candidates did not follow per-buffer damage: {string.Join(", ", observations)}.");
        RenderingRegression.Require(observations.Select(x => x.Buffer).Distinct().Count() == 2 &&
            observations.All(x => x.NeighborFrame == steadyFrame), "A static neighbor changed or only one buffer was verified.");
        Console.WriteLine($"Sparse Atlas: 1, 2, 1, 1 copy candidates out of {controls.Length} slots; both buffers retained static neighbor pixels.");
    }

    private static void Pump(Func<bool> ready)
    {
        var clock = Stopwatch.StartNew();
        while (!ready() && clock.ElapsedMilliseconds < 5000) { Application.DoEvents(); Thread.Sleep(1); }
        RenderingRegression.Require(ready(), $"Atlas did not publish: {GlobalOptions.BackendStartupError}");
    }

    private sealed class Surface(int id) : Control, V5_IGpuPresentationSource, D3D_IGpuRenderable,
        ID3D12Renderable, D3D_IBackgroundOpacitySource, D3D_IFloatPresentationSource
    {
        internal int Frame;
        internal bool FloatOutput;
        bool D3D_IFloatPresentationSource.UseFloatPresentation => FloatOutput;
        public bool IsBackgroundOpaque => true;
        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) => D3D_PaintBridge.PaintRenderable(e, this, this);
        public void RenderGpu(D3D_PaintContext context) => throw new NotSupportedException();
        public void RenderGpu12(D3D12_PaintContext context) => context.FillRectangle(ClientRectangle, Color.FromArgb(id & 255, Frame, id >> 8));
    }
}
