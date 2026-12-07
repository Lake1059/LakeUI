using System.Collections.Concurrent;
using LakeUI;

internal static class TileViewportTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private static readonly PixelPictureColorEncoding Encoding = new();

    internal static void Run()
    {
        var budget = GlobalOptions.RenderWorkerThreadBudget;
        try
        {
            // Pending asynchronous I/O must not hold the only CPU slot.
            GlobalOptions.RenderWorkerThreadBudget = 1;
            VerifyViewportChanges();
            VerifyInvalidation();
            VerifyPreparedCacheBudget();
            VerifyCanceledPreparation();
        }
        finally { GlobalOptions.RenderWorkerThreadBudget = budget; }
        Console.WriteLine("Tile viewport: bounded replacement, nonblocking cancellation, stale-result rejection, and CPU staging budget verified.");
    }

    private static void VerifyCanceledPreparation()
    {
        var tile = MakeTile(new PixelPictureTileRequest(0, 0, 0, 0, 32), .5f, 32);
        try
        {
            tile.PrepareUpload(new CancellationToken(true));
            throw new InvalidOperationException("Canceled tile preparation must not produce upload data.");
        }
        catch (OperationCanceledException) { }
    }

    private static void VerifyViewportChanges()
    {
        var entered = new ConcurrentDictionary<PixelPictureTileRequest, CancellationToken>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var callbackEntered = new ManualResetEventSlim();
        using var finishCallback = new ManualResetEventSlim();
        using var source = new PixelPictureTiledSource(1024, 32, async (request, token) =>
        {
            using var registration = request.Level == 0 && request.Column == 0 ? token.Register(() =>
            {
                callbackEntered.Set();
                if (!finishCallback.Wait(Timeout)) throw new TimeoutException("Test cancellation callback did not get released.");
            }) : default;
            entered[request] = token;
            await release.Task;
            return MakeTile(request, .5f, imageWidth: 1024);
        }, Encoding, 32);

        void View(int x) => source.PresentVisibleTiles(new RectangleF(0, 0, 96, 32),
            new PixelPictureRegion(x, 0, 96, 32), 0, _ => false);
        var old = new PixelPictureTileRequest(0, 0, 0, 0, 32);
        var next = new PixelPictureTileRequest(0, 4, 0, 0, 32);
        try
        {
            View(0);
            WaitFor(() => entered.Count == 4, "first viewport did not saturate its four requests");
            var move = Task.Run(() => View(128));
            Require(callbackEntered.Wait(Timeout), "old viewport did not cancel its provider");
            move.WaitAsync(TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            WaitFor(() => entered.ContainsKey(next), "new viewport did not start while the old provider was still running");
            Require(entered[old].IsCancellationRequested && !entered[next].IsCancellationRequested,
                "Cancellation must target only stale requests.");
            for (var i = 2; i <= 7; i++)
            {
                View(i * 128);
                Require(source.PendingTileCount <= 8, "Rapid viewport changes exceeded the total outstanding limit.");
            }
        }
        finally
        {
            finishCallback.Set();
            release.TrySetResult();
            WaitFor(() => source.PendingTileCount == 0, "retired viewport work did not drain");
        }

        View(896);
        WaitFor(() => source.PendingTileCount == 0, "newest viewport did not drain");
        Require(Sample(source, 896, out var current) && current.Red == .5f,
            "Latest viewport content was not cached.");
        Require(!Sample(source, 0, out _), "Stale viewport content was cached.");
        WaitFor(() => source.PendingTileCount == 0, "sampling retry did not drain");
    }

    private static void VerifyInvalidation()
    {
        var called = 0;
        var first = new TaskCompletionSource<PixelPictureTile>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var source = new PixelPictureTiledSource(32, 32, (request, _) => Interlocked.Increment(ref called) == 1
            ? first.Task : Task.FromResult(MakeTile(request, .75f, imageWidth: 32)), Encoding, 32);
        try
        {
            Require(!Sample(source, 0, out _), "Initial sample should queue a tile.");
            WaitFor(() => Volatile.Read(ref called) == 1, "original provider did not start");
            source.InvalidateTiles();
            Require(!Sample(source, 0, out _), "The invalidation should queue a replacement for the same key.");
            WaitFor(() => source.PendingTileCount == 1 && Volatile.Read(ref called) == 2, "replacement stalled behind its old revision");
            Require(Sample(source, 0, out var fresh) && fresh.Red == .75f, "Replacement revision was not visible.");
        }
        finally
        {
            first.TrySetResult(MakeTile(new PixelPictureTileRequest(0, 0, 0, 0, 32), .25f, imageWidth: 32));
            WaitFor(() => source.PendingTileCount == 0, "the old revision did not drain");
        }
        Require(Sample(source, 0, out var final) && final.Red == .75f,
            "Late provider completion replaced newer data.");
    }

    private static void VerifyPreparedCacheBudget()
    {
        const int edge = 32;
        const long bytesPerTile = edge * edge * 24L;
        const long budget = bytesPerTile * 5;
        var calls = 0;
        using var source = new PixelPictureTiledSource(edge * 8, edge, (request, _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(MakeTile(request, .5f, edge * 8));
        }, Encoding, edge, cpuCacheBudgetBytes: budget);
        for (var col = 0; col < 8; col++)
        {
            Require(!Sample(source, col * edge, out _), "Each new tile should start cold.");
            WaitFor(() => source.PendingTileCount == 0, "budget probe tile did not finish preparation");
            Require(source.CpuCacheBytes == Math.Min(col + 1, 5) * bytesPerTile,
                "Prepared bytes must count toward the CPU tile cache limit.");
        }
        Require(Sample(source, edge * 7, out _) && calls == 8, "The newest tile must survive CPU cache trimming.");
        Require(!Sample(source, 0, out _), "The oldest tile must be evicted once its source and staging exceed the budget.");
        WaitFor(() => source.PendingTileCount == 0, "evicted tile did not load again");
        Require(Sample(source, 0, out _) && calls == 9 && source.CpuCacheBytes == budget,
            "Rebuilding an evicted CPU tile must restore the same bounded footprint.");
    }

    private static PixelPictureTile MakeTile(PixelPictureTileRequest request, float red, int imageWidth)
    {
        var width = Math.Min(32, (int)Math.Ceiling(imageWidth / request.Scale) - (int)request.Column * 32);
        var height = Math.Min(32, (int)Math.Ceiling(32 / request.Scale) - (int)request.Row * 32);
        var pixels = new float[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4) { pixels[i] = red; pixels[i + 3] = 1; }
        return new PixelPictureTile(width, height, pixels, Encoding);
    }

    private static void WaitFor(Func<bool> condition, string message) => Require(SpinWait.SpinUntil(condition, Timeout), message);
    private static bool Sample(PixelPictureTiledSource source, int x, out PixelPicturePixel pixel)
    {
        pixel = default;
        return source.TryGetPixel(x, 0, 0, ref pixel);
    }
    private static void Require(bool condition, string message) => RenderingRegression.Require(condition, message);
}
