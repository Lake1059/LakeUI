using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using LakeUI;

internal static class ListPrefetchTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
    private static readonly MethodInfo Trim = typeof(UltraDetailListView).GetMethod("截断文本到宽度", Private)!;
    private static readonly FieldInfo Scroll = typeof(UltraDetailListView).GetField("_scrollOffset", Private)!;

    internal static void Run(string name)
    {
        var backend = name switch
        {
            "DX11" => RenderBackend.Direct3D11,
            "DX12" => RenderBackend.Direct3D12,
            _ => throw new ArgumentException("Expected DX11 or DX12.")
        };
        GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
        VerifyMeasurements();
        var baseline = RunList(backend, false);
        var prepared = RunList(backend, true);
        Require(baseline.Offset == prepared.Offset && baseline.Pixels.AsSpan().SequenceEqual(prepared.Pixels),
            "Background truncation changed the final list scroll position or GPU pixels.");
        Require(prepared.SyncClips < baseline.SyncClips, "List prefetch did not reduce synchronous truncation calls.");
        Console.WriteLine($"{name}: final GPU pixels matched after scrolling {prepared.Offset} rows.");
    }

    private static void VerifyMeasurements()
    {
        using var list = new UltraDetailListView();
        using var font = new Font(SystemFonts.MessageBoxFont!.FontFamily, 11.25f, FontStyle.Italic);
        var texts = new[] { "AV ffi   whitespace", "\u6e56\u754c with a long filename.txt", "emoji \U0001f642 quality", "\u0627\u0644\u0639\u0631\u0628\u064a\u0629 mixed RTL", "a\u0301bc def\tmore", "short", "", "with\nnewline" };
        var requests = texts.SelectMany(t => new[] { 0, 1, 25, 61, 80, 140, 500 }.Select(w => (Text: t, Width: w))).ToArray();
        var expected = requests.Select(q => (string)Trim.Invoke(list, [q.Text, font, q.Width])!).ToArray();
        var fontData = new D3D_TextSupport.FontSnapshot(font, 1f, true);
        var actual = D3D_BackgroundWork.RunAsync(() => UltraDetailListView.PrepareClipText(requests, fontData), CancellationToken.None)
            .GetAwaiter().GetResult();
        Require(expected.SequenceEqual(actual), "DirectWrite snapshot did not match the synchronous ellipsis path.");
    }

    private static (int Offset, int SyncClips, byte[] Pixels) RunList(RenderBackend backend, bool workers)
    {
        using var form = RenderingRegression.Host();
        form.ClientSize = new Size(502, 406);
        using var font = new Font(SystemFonts.MessageBoxFont!.FontFamily, 11.25f);
        using var list = new UltraDetailListView { Dock = DockStyle.Fill, HeaderVisible = false, WordWrap = false, AnimationDuration = 0 };
        list.Columns.Add(new UltraDetailListView.ListColumn { Width = 210 });
        list.Columns.Add(new UltraDetailListView.ListColumn { Width = 170 });
        list.BeginUpdate();
        for (var i = 0; i < 640; i++)
            list.Items.Add(new UltraDetailListView.ListItem(new UltraDetailListView.ListSubItem($"{i:D3} detailed filename to truncate using exact widths"),
                new UltraDetailListView.ListSubItem($"{i:D3} distinct second column to truncate as well")));
        list.EndUpdate();
        form.Controls.Add(list);
        var cpuCache = GlobalOptions.CpuCacheBudgetBytes;
        try
        {
            if (!workers) GlobalOptions.CpuCacheBudgetBytes = 0;
            form.Show();
            WaitForFrame(list, backend);
            list.PreparedClipTextHits = 0;
            list.SyncClipTextCalls = 0;
            for (var i = 0; i < 20; i++)
            {
                Thread.Sleep(15);
                if (i == 10)
                {
                    list.Columns[0].Width = 150;
                    list.Font = font;
                    list.Items[42].SubItems[0].Text = "Updated text requiring a different truncation after invalidation";
                }
                var delta = i < 15 ? -120 : 120;
                SendMessage(list.Handle, 0x20A, (nint)((delta & 0xffff) << 16), 0);
                D3D_V5Presentation.RequestRender(list);
                WaitForFrame(list, backend);
            }
            var hits = list.PreparedClipTextHits;
            Require(workers ? hits > 0 : hits == 0, $"List did not exercise the expected path (workers={workers}, hits={hits}).");
            var clips = list.SyncClipTextCalls;
            var pixels = ScrollChromeTests.Read(list, list.ClientRectangle, backend);
            Console.WriteLine($"{backend} prefetch={workers}: {hits} prepared hits, {clips} synchronous truncation calls in 20 wheel steps.");
            return ((int)Scroll.GetValue(list)!, clips, pixels);
        }
        finally { GlobalOptions.CpuCacheBudgetBytes = cpuCache; }
    }

    private static void WaitForFrame(Control control, RenderBackend backend)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            Application.DoEvents();
            if (D3D_V5Presentation.HasPublishedFrame(control, backend) &&
                (backend == RenderBackend.Direct3D11 || D3D12StartupDispatch.FindPresenter(control).Atlas?.HasPendingPublication == false)) return;
            Thread.Sleep(1);
        } while (timer.ElapsedMilliseconds < 5000);
        throw new TimeoutException($"List frame did not publish: {GlobalOptions.BackendStartupError}");
    }

    private static void Require(bool condition, string message) => RenderingRegression.Require(condition, message);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessage(nint hwnd, uint message, nint wParam, nint lParam);
}
