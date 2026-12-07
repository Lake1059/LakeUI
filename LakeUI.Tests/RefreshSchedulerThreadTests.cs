using System.Collections.Concurrent;
using LakeUI;

internal static class RefreshSchedulerThreadTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    internal static void RunBatch()
    {
        const int batches = 512;
        using var host = RenderingRegression.Host();
        using var parent = new Panel { Bounds = new Rectangle(0, 0, 80, 80) };
        using var child = new Control { Bounds = new Rectangle(0, 0, 40, 40) };
        using var sibling = new Control { Bounds = new Rectangle(100, 0, 40, 40) };
        host.Controls.AddRange([parent, sibling]);
        parent.Controls.Add(child);
        host.Show();
        Application.DoEvents();
        var order = new List<string>();
        bool reenter = true;
        parent.Invalidated += (_, _) =>
        {
            order.Add("parent");
            if (reenter) OuterToInnerRefreshScheduler.Request(child, new Rectangle(1, 1, 2, 2));
        };
        child.Invalidated += (_, _) =>
        {
            order.Add("child");
            if (reenter) OuterToInnerRefreshScheduler.Request(sibling, new Rectangle(1, 1, 2, 2));
        };
        sibling.Invalidated += (_, _) => order.Add("sibling");
        OuterToInnerRefreshScheduler.Request(child, new Rectangle(0, 0, 8, 8));
        OuterToInnerRefreshScheduler.RequestFull(parent, invalidateChildren: true);
        OuterToInnerRefreshScheduler.FlushPendingRequests();
        Require(order.SequenceEqual(["parent", "child", "sibling"]),
            $"Expansion and reentrant dispatch order: {string.Join(", ", order)}.");
        reenter = false;
        for (var i = 0; i < 32; i++) Dispatch();
        var start = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < batches; i++) Dispatch();
        var allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        // Allow for WinForms invalidation and timer overhead, but not the old per-batch snapshots.
        Require(allocated <= batches * 384L, $"Single-control refreshes allocated {allocated} B across {batches} batches.");
        Console.WriteLine($"Refresh scheduler: {batches} single-control input flushes allocated {allocated} B; expansion and reentrant order verified.");

        void Dispatch()
        {
            order.Clear();
            OuterToInnerRefreshScheduler.RequestInteractiveFrame(child, new Rectangle(0, 0, 8, 8));
            OuterToInnerRefreshScheduler.FlushPendingRequests();
            Require(order.Count == 1 && order[0] == "child", "Single-control flush lost or repeated the invalidation.");
        }
    }

    internal static void Run()
    {
        using var first = new UiLoop();
        using var second = new UiLoop();
        using var firstQueued = new ManualResetEventSlim();
        using var secondFlushed = new ManualResetEventSlim();
        var firstBefore = first.Events.Count;
        var secondBefore = second.Events.Count;
        var firstRun = first.InvokeAsync(() =>
        {
            OuterToInnerRefreshScheduler.Request(first.Target, new Rectangle(2, 3, 8, 9));
            firstQueued.Set();
            Require(secondFlushed.Wait(Timeout), "Second STA did not flush its queue.");
            Require(first.Events.Count == firstBefore, "The second STA drained the first STA's queue.");
            OuterToInnerRefreshScheduler.FlushPendingRequests();
        });
        var secondRun = second.InvokeAsync(() =>
        {
            Require(firstQueued.Wait(Timeout), "First STA did not queue its request.");
            try
            {
                OuterToInnerRefreshScheduler.Request(second.Target, new Rectangle(4, 5, 6, 7));
                OuterToInnerRefreshScheduler.FlushPendingRequests();
                Require(second.Events.Count == secondBefore + 1, "Second STA did not dispatch its own request.");
            }
            finally { secondFlushed.Set(); }
        });
        Task.WhenAll(firstRun, secondRun).WaitAsync(Timeout).GetAwaiter().GetResult();
        Require(first.Events.Count == firstBefore + 1, "First STA lost its request.");
        Require(first.Events.All(t => t == first.ThreadId) && second.Events.All(t => t == second.ThreadId),
            "An invalidation ran off the target HWND's owner thread.");

        var ownerCount = first.Events.Count;
        OuterToInnerRefreshScheduler.Request(first.Target, new Rectangle(2, 3, 3, 3), immediate: true);
        Require(first.Events.Count == ownerCount + 1, "Immediate cross-thread request returned before owner dispatch.");
        ownerCount = first.Events.Count;
        OuterToInnerRefreshScheduler.Request(first.Target, new Rectangle(2, 3, 3, 3));
        Require(SpinWait.SpinUntil(() => first.Events.Count > ownerCount, Timeout), "Asynchronous cross-thread request did not reach the owner.");
        Require(first.Events.All(t => t == first.ThreadId), "A cross-thread request invalidated outside the owner.");

        ownerCount = first.Events.Count;
        first.InvokeAsync(() =>
        {
            using var disappearing = new Control { Bounds = new Rectangle(0, 42, 20, 20) };
            first.Form.Controls.Add(disappearing);
            _ = disappearing.Handle;
            OuterToInnerRefreshScheduler.Request(disappearing);
            OuterToInnerRefreshScheduler.Request(first.Target, new Rectangle(1, 1, 5, 5));
        }).WaitAsync(Timeout).GetAwaiter().GetResult();
        Require(SpinWait.SpinUntil(() => first.Events.Count > ownerCount, Timeout), "Destroying the first requested HWND stranded the remaining requests.");
        Console.WriteLine("Two STA refresh queues isolated; foreign requests marshal correctly; disposal does not strand pending work.");
    }

    private sealed class UiLoop : IDisposable
    {
        private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Thread thread;
        internal Form Form { get; private set; } = null!;
        internal Control Target { get; private set; } = null!;
        internal int ThreadId => thread.ManagedThreadId;
        internal ConcurrentQueue<int> Events { get; } = new();

        internal UiLoop()
        {
            thread = new Thread(Run) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Task.WaitAsync(Timeout).GetAwaiter().GetResult();
        }

        private void Run()
        {
            try
            {
                using var form = RenderingRegression.Host();
                using var target = new Control { Bounds = new Rectangle(0, 0, 40, 40) };
                Form = form;
                Target = target;
                form.Controls.Add(target);
                form.Show();
                _ = target.Handle;
                target.Update();
                target.Invalidated += (_, _) => Events.Enqueue(Environment.CurrentManagedThreadId);
                form.BeginInvoke(() => ready.TrySetResult());
                Application.Run(form);
            }
            catch (Exception ex) { ready.TrySetException(ex); }
        }

        internal Task InvokeAsync(Action action)
        {
            var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Form.BeginInvoke(() =>
            {
                try { action(); completed.SetResult(); }
                catch (Exception ex) { completed.SetException(ex); }
            });
            return completed.Task;
        }

        public void Dispose()
        {
            if (!thread.IsAlive) return;
            Form.BeginInvoke(Form.Close);
            Require(thread.Join(Timeout), "Test STA did not exit.");
        }
    }

    private static void Require(bool state, string message) => RenderingRegression.Require(state, message);
}
