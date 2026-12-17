using System.Diagnostics;
using System.Diagnostics.Tracing;
using System.Reflection;
using System.Runtime.InteropServices;
using LakeUI;
using Vortice.Direct3D12;

internal static class ScrollChromeTests
{
    private const int DwmWindowCornerPreference = 33;

    private sealed class RecreatingChromeHost : Form
    {
        internal void RebuildHandle() => RecreateHandle();
    }

    private sealed class WheelBurstTextBox : ModernTextBox
    {
        internal const int WheelMessage = 0x20a;
        internal Action? AfterWheel;

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            // Post an ordinary refresh before the textbox enqueues interactive damage.
            OuterToInnerRefreshScheduler.Request(Parent, new Rectangle(0, 0, 2, 2));
            base.OnMouseWheel(e);
            AfterWheel?.Invoke();
        }
    }

    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint hwnd, int message, nint wParam, nint lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);

    [DllImport("user32.dll")]
    private static extern int GetWindowRgn(nint hwnd, nint region);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(nint hwnd, int index);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLayeredWindowAttributes(nint hwnd, out int key, out byte alpha, out int flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int width, int height, uint flags);

    [DllImport("gdi32.dll")]
    private static extern int GetRgnBox(nint region, out NativeRect bounds);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    private static RenderBackend ParseBackend(string name) => name switch
    {
        "DX11" => RenderBackend.Direct3D11,
        "DX12" => RenderBackend.Direct3D12,
        _ => throw new ArgumentException("Expected DX11 or DX12.")
    };

    internal static void RunInputBurst(string name)
    {
        var backend = ParseBackend(name);
        GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
        using var host = RenderingRegression.Host();
        using var box = new WheelBurstTextBox
        {
            Bounds = new Rectangle(0, 0, 320, 160), MultiLine = true, AllowSmoothScroll = false,
            Text = string.Join(Environment.NewLine, Enumerable.Range(0, 200).Select(i => $"Line {i}"))
        };
        host.Controls.Add(box);
        host.Show();
        Pump(() => Published(box, backend), "burst first frame");
        var revisionField = typeof(D3D_HwndCompositionPresenter).GetField("_presentedSurfaceRevision",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        long Revision() => backend == RenderBackend.Direct3D12 ? D3D12StartupDispatch.FindPresenter(box).RenderCount :
            (long)revisionField.GetValue(D3D_V5Presentation.GetPresenterForDiagnostics(box))!;
        long initial = Revision(), whileDraining = initial;
        const int wheelCount = 12;
        int delivered = 0;
        bool postFailed = false;
        bool PostWheel() => PostMessage(box.Handle, WheelBurstTextBox.WheelMessage, (nint)((-120 & 0xffff) << 16), 0);
        box.AfterWheel = () =>
        {
            whileDraining = Revision();
            if (++delivered < wheelCount) postFailed = !PostWheel();
        };
        Require(PostWheel(), "Could not queue the first native wheel message.");
        Pump(() => postFailed || (delivered == wheelCount && Revision() > initial), "burst drain and publication");
        Require(!postFailed && delivered == wheelCount, "Native wheel burst was not delivered in full.");
        Require(whileDraining == initial, $"{whileDraining - initial} renders ran before the native input burst drained.");
        Console.WriteLine($"{backend}: {delivered} native wheel messages drained before rendering; pending damage published afterward.");
    }

    internal static void Run(string name)
    {
        var backend = ParseBackend(name);
        GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
        VerifyCompositionSlots();
        VerifyCompositionTimingFallback();
        VerifyCoverage(backend);
        VerifyRichCoverage(backend);
        VerifyCorners(backend);
        VerifyChromeAnimationLayering(backend);
        VerifyAnimationDriverReuse();
        VerifyAfterFrameRotation();
        VerifySharedScrollPrefetch(backend);
        VerifyScrollSettling();
        RunLowRateScroll(name);
        RunInputBurst(name);
        RunScrolling(backend, false);
        RunScrolling(backend, true);
        VerifyColorLookaheadMoves(backend);
        VerifyRichWidths(backend);
        RunLineNumberPrefetch(name);
        RunResidentScrollPrefetch(name);
        RunPrefetchReversal(name);
        RunDirtyRows(name);
        RunTextBoxPrefix(name);
        if (backend == RenderBackend.Direct3D12)
        {
            RunFractionalCaret();
            RunFractionalSelection();
            VerifyPaintBackpressure();
            RunRetryBurst();
            RunScrollPresentBusy();
            RunScrollPresentBusy(atlasFence: true);
            RunMinimizedAtlas();
            VerifyBackpressure();
            VerifyBusyPresentDamage();
            VerifyAtlasRecoveryDoesNotWait(resize: false);
            VerifyAtlasRecoveryDoesNotWait(resize: true);
            VerifyResizeAllocatorPressure();
            VerifyResizeRetirementPressure();
            VerifyAtlasGrowthRetirementPressure();
            VerifySharedResourceRetirement();
            VerifyChartReplay();
        }
        else
        {
            RunScrollCommit();
            RunPaintExposure();
        }
    }

    internal static void RunTextBoxPrefix(string name)
    {
        var backend = ParseBackend(name);
        GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
        using var host = RenderingRegression.Host();
        using var box = new ModernTextBox
        {
            Size = new Size(240, 48), Padding = new Padding(8, 0, 8, 0),
            BackColor = Color.Black, ForeColor = Color.White, BorderSize = 0,
            WaterText = "hint", WaterTextForeColor = Color.Lime, CaretColor = Color.Transparent
        };
        host.Controls.Add(box);
        host.Show();
        Pump(() => Published(box, backend), "text box prefix first frame");

        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        object? Call(string method, params object[] args) => typeof(ModernTextBox).GetMethod(method, flags)!.Invoke(box, args);
        int BodyLeft() => (int)Call("TextAreaLeft", Call("TextAreaRight")!)!;
        int plainLeft = BodyLeft();
        Require(box.PrefixText == "" && box.PrefixForeColor == Color.Silver && box.PrefixGap == 0,
            "Text box prefix defaults differ from the combo box defaults.");
        box.PrefixGap = -1;
        Require(box.PrefixGap == 0, "Negative prefix gap must be clamped to zero.");
        box.PrefixText = "USD";
        box.PrefixForeColor = Color.Red;
        int noGapLeft = BodyLeft();
        box.PrefixGap = 10;
        int bodyLeft = BodyLeft();
        var dpi = D3D_DpiContext.FromControl(box).Scale;
        Require(noGapLeft > plainLeft && bodyLeft - noGapLeft == (int)Math.Round(10 * dpi),
            "The edit viewport must reserve the prefix width and the DPI-scaled gap.");

        var hint = Frame();
        Require(HasInk(hint, 2, plainLeft, noGapLeft) && !HasInk(hint, 1, plainLeft, bodyLeft) &&
            HasInk(hint, 1, bodyLeft, box.Width), "Prefix and placeholder must use separate viewports and colors.");
        Require(box.Text == "", "The prefix must not become the text value.");

        box.Text = "Start " + new string('W', 100);
        box.SelectionStart = box.Text.Length;
        var scrolled = Frame();
        Require((int)typeof(ModernTextBox).GetField("_scrollXOffset", flags)!.GetValue(box)! > 0,
            "The probe must scroll the editable text horizontally.");
        for (int y = 0; y < box.Height; y++)
        {
            int row = y * box.Width * 4;
            Require(scrolled.AsSpan(row, bodyLeft * 4).SequenceEqual(hint.AsSpan(row, bodyLeft * 4)),
                "Scrolling the text moved or painted over the prefix.");
        }
        var click = new MouseEventArgs(MouseButtons.Left, 1, plainLeft + 1, box.Height / 2, 0);
        Call("OnMouseMove", new MouseEventArgs(MouseButtons.None, 0, click.X, click.Y, 0));
        Require(box.Cursor == Cursors.IBeam, "The prefix must show the text selection cursor.");
        Call("OnMouseDown", click);
        Call("OnMouseUp", click);
        Require(box.SelectionStart == 0 && box.SelectionLength == 0,
            "Clicking the prefix must move the caret to the start of the scrolled text.");
        box.SelectionStart = box.Text.Length;
        int startWidth = (int)Call("MeasureLineWidth", 0, 0, "Start".Length)!;
        var drag = new MouseEventArgs(MouseButtons.Left, 0, bodyLeft + startWidth, click.Y, 0);
        Call("OnMouseDown", click);
        Call("OnMouseMove", drag);
        Call("OnMouseUp", drag);
        Require(box.SelectedText == "Start", "Dragging from the prefix must select from the first editable character.");
        box.SelectAll();
        Require(box.SelectedText == box.Text, "Selecting all must not include the prefix.");

        box.Text = "";
        box.MultiLine = true;
        var multiline = Frame();
        Require(BodyLeft() == plainLeft && !HasInk(multiline, 2, plainLeft, bodyLeft) &&
            HasInk(multiline, 1, plainLeft, bodyLeft), "Multiline mode must ignore the prefix and its gap.");
        box.MultiLine = false;
        Require(BodyLeft() == bodyLeft && HasInk(Frame(), 2, plainLeft, noGapLeft),
            "Returning to single-line mode must restore the configured prefix.");
        box.PrefixText = null!;
        Require(box.PrefixText == "" && BodyLeft() == plainLeft && !HasInk(Frame(), 2, plainLeft, bodyLeft),
            "Clearing the prefix must also remove the reserved space.");
        Console.WriteLine($"{name}: text box prefix rendering, layout, and interaction passed.");

        byte[] Frame()
        {
            var presenter = D3D12StartupDispatch.FindPresenter(box);
            long revision = presenter?.RenderCount ?? 0;
            D3D_V5Presentation.RequestRender(box);
            if (presenter is not null)
                Pump(() => presenter.RenderCount > revision && Published(box, backend), "text box prefix publication");
            return Read(box, box.ClientRectangle, backend);
        }

        bool HasInk(byte[] pixels, int channel, int left, int right)
        {
            for (int y = 0; y < box.Height; y++)
            for (int x = left; x < right; x++)
            {
                int i = (y * box.Width + x) * 4;
                if (pixels[i + channel] > 96 && pixels[i + (3 - channel)] < 48 && pixels[i] < 48) return true;
            }
            return false;
        }
    }

    internal static void RunFractionalCaret()
    {
        const RenderBackend backend = RenderBackend.Direct3D12;
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
        using var host = RenderingRegression.Host();
        using var box = new ModernTextBox
        {
            Bounds = new Rectangle(0, 0, 220, 100), MultiLine = true,
            BackColor1 = Color.Black, ForeColor = Color.Transparent, CaretColor = Color.Magenta,
            Text = string.Join('\n', Enumerable.Repeat("caret probe", 20))
        };
        host.Controls.Add(box);
        host.Show();
        host.Activate();
        box.Focus();
        Pump(() => box.Focused && Published(box, backend), "fractional caret setup");
        ((System.Windows.Forms.Timer)typeof(ModernTextBox).GetField("_caretBlinkTimer", fields)!.GetValue(box)!).Stop();
        typeof(ModernTextBox).GetField("_caretVisible", fields)!.SetValue(box, true);
        box.SelectionStart = box.Text.IndexOf('\n') + 2;
        var offset = typeof(ModernTextBox).GetField("_scrollPixelOffset", fields)!;
        var presenter = D3D12StartupDispatch.FindPresenter(box);

        byte[] Draw(float scroll)
        {
            var revision = presenter.RenderCount;
            offset.SetValue(box, scroll);
            D3D_V5Presentation.RequestRender(box);
            Pump(() => presenter.RenderCount > revision && Published(box, backend), "fractional caret frame");
            return TabBackdropRegressionTests.ReadDx12Pixels(box, box.ClientRectangle);
        }

        (double Center, long Ink) Measure(byte[] data, byte[]? background = null)
        {
            long ink = 0, moment = 0;
            for (var y = 0; y < box.Height; y++)
            for (var x = 0; x < box.Width; x++)
            {
                var i = (y * box.Width + x) * 4;
                int Magenta(byte[] pixels) => Math.Max(0, Math.Min(pixels[i], pixels[i + 2]) - pixels[i + 1]);
                var magenta = Math.Max(0, Magenta(data) - (background is null ? 0 : Magenta(background)));
                ink += magenta;
                moment += magenta * y;
            }
            Require(ink > 0, "GPU adornment ink was missing.");
            return ((double)moment / ink, ink);
        }

        Check("caret", Measure(Draw(.125f)), Measure(Draw(.375f)));

        box.CaretColor = Color.Transparent;
        box.LinkDetection = true;
        box.LinkColor = Color.Magenta;
        box.Text = "\nwww.aaaaaa\n" + box.Text;
        var a = DrawUnderline(.125f);
        var b = DrawUnderline(.375f);
        Check("link underline", a, b);

        (double Center, long Ink) DrawUnderline(float scroll)
        {
            box.LinkUnderline = false;
            var background = Draw(scroll);
            box.LinkUnderline = true;
            return Measure(Draw(scroll), background);
        }

        static void Check(string name, (double Center, long Ink) a, (double Center, long Ink) b)
        {
            Require(Math.Abs(a.Center - b.Center - .25) < .03 && Math.Abs(a.Ink - b.Ink) <= a.Ink * .02,
                $"Expected .25px of {name} motion with stable coverage; measured {a.Center - b.Center:F3}px, ink {a.Ink}/{b.Ink}.");
            Console.WriteLine($"DX12 {name}: .25px scroll moved its coverage centroid {a.Center - b.Center:F3}px without losing ink.");
        }
    }

    internal static void RunFractionalSelection()
    {
        const RenderBackend backend = RenderBackend.Direct3D12;
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        const string line = "selection probe";
        GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
        using var host = RenderingRegression.Host();
        using var box = new ModernTextBox
        {
            Bounds = new Rectangle(0, 0, 300, 210), MultiLine = true, LineHeight = 24,
            BackColor1 = Color.Black, ForeColor = Color.Transparent, CaretColor = Color.Transparent,
            SelectionColor = Color.FromArgb(128, Color.Magenta),
            Text = string.Join("\r\n", Enumerable.Repeat(line, 20))
        };
        host.Controls.Add(box);
        host.Show();
        Pump(() => Published(box, backend), "fractional selection setup");
        box.SelectionStart = box.Text.IndexOf('\n') + 3;
        box.SelectionLength = line.Length + 5;
        var offset = typeof(ModernTextBox).GetField("_scrollPixelOffset", fields)!;
        var presenter = D3D12StartupDispatch.FindPresenter(box);
        var recordedRegion = typeof(D3D12_CompositionPresenter).GetField("recordedRegion", fields)!;

        byte[] Draw(float scroll, Rectangle damage = default)
        {
            var revision = presenter.RenderCount;
            offset.SetValue(box, scroll);
            D3D_V5Presentation.RequestRender(box, damage);
            Pump(() => presenter.RenderCount > revision && Published(box, backend), "fractional selection frame");
            if (!damage.IsEmpty)
                Require((Rectangle)recordedRegion.GetValue(presenter)! == damage, "Selection redraw did not use the requested damage.");
            return TabBackdropRegressionTests.ReadDx12Pixels(box, box.ClientRectangle);
        }

        int Coverage(byte[] pixels, int x, int y)
        {
            var i = (y * box.Width + x) * 4;
            return Math.Max(0, Math.Min(pixels[i], pixels[i + 2]) - pixels[i + 1]);
        }

        var aligned = Draw(0);
        (double Center, long Ink) CheckFrame(float scroll)
        {
            var shifted = Draw(scroll);
            long ink = 0, moment = 0;
            int joins = 0;
            int joinY = -1;
            for (var y = 0; y < box.Height - 1; y++)
            {
                bool step = false, overlap = false;
                for (var x = 0; x < box.Width; x++)
                {
                    var top = Coverage(aligned, x, y);
                    var bottom = Coverage(aligned, x, y + 1);
                    step |= (top > 0) != (bottom > 0);
                    overlap |= top > 0 && bottom > 0;
                    var actual = Coverage(shifted, x, y);
                    var expected = top + (bottom - top) * scroll;
                    if (Math.Abs(actual - expected) > 2)
                        throw new InvalidOperationException($"Selection at ({x},{y}), scroll {scroll}: coverage {actual}, expected {expected:F1}.");
                    ink += actual;
                    moment += actual * y;
                }
                if (step && overlap)
                {
                    joins++;
                    joinY = y;
                }
            }
            Require(ink > 0 && joins == 1, $"Expected one unequal-width shared row, found {joins}.");
            var patch = new Rectangle(0, joinY, box.Width, 1);
            Require(Draw(scroll, patch).AsSpan().SequenceEqual(shifted), "A one-scanline redraw changed selection coverage.");
            return ((double)moment / ink, ink);
        }

        var a = CheckFrame(.125f);
        var b = CheckFrame(.375f);
        Require(Math.Abs(a.Center - b.Center - .25) < .03 && Math.Abs(a.Ink - b.Ink) <= a.Ink * .02,
            $"Expected .25px of selection motion with stable coverage; measured {a.Center - b.Center:F3}px, ink {a.Ink}/{b.Ink}.");
        Console.WriteLine($"DX12 selection: centroid moved {a.Center - b.Center:F3}px, ink {a.Ink}/{b.Ink}; unequal-width rows retained coverage at their join.");
    }

    private static void VerifyScrollSettling()
    {
        var settled = false;
        var tail = ModernTextBox.IntegrateScrollOffset(99.48f, 100, 15, 1f / 120, ref settled);
        Require(settled && tail == 100, "A subpixel tail must settle on its next sample, not queue a delayed patch.");
        var reverse = ModernTextBox.IntegrateScrollOffset(100.52f, 100, 15, 1f / 120, ref settled);
        Require(settled && reverse == 100, "A reversed subpixel tail must settle symmetrically.");
        var longStep = ModernTextBox.IntegrateScrollOffset(90, 100, 15, 1f / 120, ref settled);
        Require(!settled && longStep > 90 && longStep < 100, "A visible scroll must still advance continuously.");
        var period = Stopwatch.Frequency / 120;
        var oneMissed = period * 2 + period / 10;
        Require(D3D_CompositionFrameClock.BoundScrollStep(oneMissed, period) == oneMissed,
            "Regular jitter around one missed refresh must not slow the scroll.");
        var stall = Stopwatch.Frequency * 40 / 1000;
        var recoveryStep = (float)D3D_CompositionFrameClock.BoundScrollStep(stall, period) / Stopwatch.Frequency;
        var recovered = ModernTextBox.IntegrateScrollOffset(100, 240, 15, recoveryStep, ref settled);
        var oldSettled = false;
        var unbounded = ModernTextBox.IntegrateScrollOffset(100, 240, 15, .04f, ref oldSettled);
        Require(recovered > 100 && recovered - 100 < (unbounded - 100) / 2,
            "A late frame at 120 Hz must not apply the entire missed motion at once.");
        Require(D3D_CompositionFrameClock.BoundScrollStep(stall, period * 4) == stall,
            "A 40 ms interval must not be treated as a stall at a 30 FPS cap.");
        for (var i = 0; i < 120 && !settled; i++)
        {
            var next = ModernTextBox.IntegrateScrollOffset(recovered, 240, 15, 1f / 120, ref settled);
            Require(next >= recovered && next <= 240, "Post-stall recovery must move towards its target without overshoot.");
            recovered = next;
        }
        Require(settled && recovered == 240, "Post-stall recovery must settle exactly at the original target.");
    }

    private static void VerifyAnimationDriverReuse()
    {
        using var form = RenderingRegression.Host();
        using var owner = new Control();
        form.Controls.Add(owner);
        form.Show();
        _ = owner.Handle;
        using var animation = new D3D_AnimationHelper(owner) { FrameLoopRequestsInvalidate = false };
        var frames = 0;
        animation.StartFrameLoop((_, _) => { frames++; animation.StopFrameLoop(); });
        Pump(() => frames == 1, "first scheduler activation");
        var idle = D3D_AnimationHelper.GetThreadSchedulerSnapshot();
        Require(idle.ActiveHelpers == 0 && idle.DriverMode == "Timer", "The deadline driver must remain parked after a short idle.");
        for (var i = 0; i < 5; i++) { Application.DoEvents(); Thread.Sleep(2); }
        Require(D3D_AnimationHelper.GetThreadSchedulerSnapshot().TickCount == idle.TickCount, "A parked driver must not deliver ticks.");
        animation.StartFrameLoop((_, _) => { frames++; animation.StopFrameLoop(); });
        Pump(() => frames == 2, "parked scheduler activation");
        Pump(() => D3D_AnimationHelper.GetThreadSchedulerSnapshot().DriverMode == "None", "idle scheduler release");
        Console.WriteLine("Animation deadline driver parked without ticks, resumed, then shut down.");
    }

    private static void VerifyAfterFrameRotation()
    {
        using var form = RenderingRegression.Host();
        using var owner = new Control();
        form.Controls.Add(owner);
        form.Show();
        _ = owner.Handle;
        using var first = new D3D_AnimationHelper(owner) { FrameLoopRequestsInvalidate = false, FrameLoopUsesExternalDeadline = true };
        using var second = new D3D_AnimationHelper(owner) { FrameLoopRequestsInvalidate = false, FrameLoopUsesExternalDeadline = true };
        var order = new List<int>();
        var badParticipantCount = false;
        Action<int> Record(int id) => count =>
        {
            badParticipantCount |= count != 2;
            order.Add(id);
            if (order.Count == 12) { first.StopFrameLoop(); second.StopFrameLoop(); }
        };
        var firstCallback = Record(0);
        var secondCallback = Record(1);
        var due = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 120;
        first.SetFrameLoopNotBefore(due);
        second.SetFrameLoopNotBefore(due);
        first.StartFrameLoop((_, _) =>
        {
            due = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 120;
            first.SetFrameLoopNotBefore(due);
            D3D_AnimationHelper.QueueAfterFrame(firstCallback);
        });
        second.StartFrameLoop((_, _) =>
        {
            second.SetFrameLoopNotBefore(due);
            D3D_AnimationHelper.QueueAfterFrame(secondCallback);
        });
        Pump(() => order.Count >= 12, "after-frame callback rotation");
        Require(!badParticipantCount && order.Count == 12, "Each animation tick should have both after-frame participants.");
        for (var i = 0; i < order.Count; i += 2)
            Require(order[i] == (order[0] + i / 2) % 2 && order[i + 1] != order[i], "After-frame priority must rotate without losing callbacks.");
    }

    internal static void RunResidentScrollPrefetch(string name)
    {
        var backend = ParseBackend(name);
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
        using var host = RenderingRegression.Host();
        using var box = new ModernTextBox
        {
            Bounds = new Rectangle(0, 0, 280, 156), MultiLine = true, WordWrap = false,
            AllowSmoothScroll = true, LineHeight = 20, CaretColor = Color.Transparent,
            Text = string.Join('\n', Enumerable.Range(0, 60).Select(i => $"Unique row {i:D3}"))
        };
        host.Controls.Add(box);
        host.Show();
        Pump(() => Published(box, backend), "resident prefetch first frame");
        var presenter = backend == RenderBackend.Direct3D12 ? D3D12StartupDispatch.FindPresenter(box) : null;
        var cache = (D3D_IRenderCacheOwner?)presenter ??
            (D3D_IRenderCacheOwner)typeof(ModernTextBox).GetField("_movingTextCache", fields)!.GetValue(box)!;
        long Revision() => presenter?.RenderCount ?? D3D_ControlSurfaceRegistry.GetCurrentSurface(box)?.Revision ?? 0;
        bool HasCurrentFrame() => presenter is null ? D3D_V5Presentation.HasCommittedCurrentDx11Surface(box) :
            Published(box, backend) && presenter.PendingDamage.IsEmpty;
        foreach (var row in new[] { 6, 12, 0 })
        {
            var before = Revision();
            box.ScrollToLine(row);
            var motion = typeof(ModernTextBox).GetField("_scrollAnimationRunning", fields)!;
            motion.SetValue(box, true);
            D3D_V5Presentation.RequestRender(box);
            Pump(() => Revision() > before && HasCurrentFrame(), $"warm glyphs near row {row}");
            motion.SetValue(box, false);
        }
        var setScroll = typeof(ModernTextBox).GetMethod("SetScrollPixelOffset", fields)!;
        var prepare = typeof(ModernTextBox).GetMethod("PrepareUpcomingScrollRows", fields)!;
        setScroll.Invoke(box, [88f, true, false]);
        var queued = box.PreparedScrollRowsQueued;
        prepare.Invoke(box, [1]);
        Require(box.PreparedScrollRowsQueued == queued, "Lookahead rasterized a row already in the GPU glyph cache.");

        Require(cache.TrimOldest(), "Could not evict the warmed glyphs.");
        prepare.Invoke(box, [1]);
        Require(box.PreparedScrollRowsQueued == queued + 1, "Lookahead did not resume after GPU glyph eviction.");
        Pump(() => box.PreparedScrollRowHits > 0, "consume a prefetched mask after eviction");
        Console.WriteLine($"{name}: warmed lookahead queued no masks, then eviction resumed prefetch and the textbox consumed a prepared row.");
    }

    internal static void RunPrefetchReversal(string name)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var backend = ParseBackend(name);
        GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
        using var host = RenderingRegression.Host();
        using var box = new ModernTextBox
        {
            Dock = DockStyle.Fill, MultiLine = true, AllowSmoothScroll = true,
            AnimationDuration = 280, CaretColor = Color.Transparent,
            Text = string.Join('\n', Enumerable.Range(0, 200).Select(i => $"Row {i:D3} unique text"))
        };
        host.Controls.Add(box);
        host.Show();
        Pump(() => Published(box, backend), "prefetch-reversal first frame");
        var setScroll = typeof(ModernTextBox).GetMethod("SetScrollPixelOffset", fields)!;
        var prepare = typeof(ModernTextBox).GetMethod("PrepareUpcomingScrollRows", fields)!;
        var lifetime = typeof(ModernTextBox).GetField("scrollPreparationLifetime", fields)!;
        var masks = (System.Collections.IDictionary)typeof(ModernTextBox).GetField("preparedScrollRows", fields)!.GetValue(box)!;
        var budget = GlobalOptions.RenderWorkerThreadBudget;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        Task<bool>? held = null;
        try
        {
            GlobalOptions.RenderWorkerThreadBudget = 1;
            setScroll.Invoke(box, [500f, false, false]);
            setScroll.Invoke(box, [750f, true, false]);
            prepare.Invoke(box, [1]);
            Require(masks.Count == 1, "Forward scroll did not prepare a mask.");
            var oldKey = masks.Keys.Cast<ValueTuple<string, bool>>().Single();
            var oldToken = ((CancellationTokenSource)lifetime.GetValue(box)!).Token;
            // Reserve the only worker using the same token real glyph work receives. Hold it
            // across WM_MOUSEWHEEL without relying on the timing of a single DirectWrite call.
            held = D3D_BackgroundWork.RunAsync(() =>
            {
                entered.Set();
                return SpinWait.SpinUntil(() => oldToken.IsCancellationRequested || release.IsSet, TimeSpan.FromSeconds(5)) &&
                    oldToken.IsCancellationRequested;
            }, oldToken);
            Require(entered.Wait(TimeSpan.FromSeconds(5)), "Could not hold the old-direction worker.");
            SendMessage(box.Handle, 0x20a, (nint)(120 << 16), 0);
            Require(oldToken.IsCancellationRequested && masks.Count == 0,
                "Reversed wheel input did not invalidate the old lookahead immediately.");
            Require(held.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() && D3D_BackgroundWork.ActiveCount == 0,
                "The canceled worker did not relinquish the budget.");
            prepare.Invoke(box, [1]);
            var newKey = masks.Keys.Cast<ValueTuple<string, bool>>().Single();
            Require(newKey.Item2 && string.CompareOrdinal(newKey.Item1, oldKey.Item1) < 0,
                $"Reverse lookahead did not move to earlier rows: {oldKey.Item1} -> {newKey.Item1}.");
            Pump(() => box.PreparedScrollRowHits > 0, "consume a reverse-direction mask");
            Console.WriteLine($"{backend}: wheel reversal canceled old lookahead, returned the only worker slot and consumed a reverse mask.");
        }
        finally
        {
            release.Set();
            held?.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            GlobalOptions.RenderWorkerThreadBudget = budget;
        }
    }

    private static void VerifySharedScrollPrefetch(RenderBackend backend)
    {
        using var form = RenderingRegression.Host();
        form.ClientSize = new Size(640, 170);
        using var first = MakeBox(0);
        using var second = MakeBox(320);
        ModernTextBox MakeBox(int x) => new()
        {
            Bounds = new Rectangle(x, 0, 320, 170), MultiLine = true, AllowSmoothScroll = true,
            AnimationDuration = 280, CaretColor = Color.Transparent,
            Text = string.Join('\n', Enumerable.Range(0, 200).Select(i => $"{x}/{i:D3} unique text for scroll prefetch"))
        };
        form.Controls.AddRange([first, second]);
        form.Show();
        Pump(() => Published(first, backend) && Published(second, backend), "shared textbox first frames");
        var budget = GlobalOptions.RenderWorkerThreadBudget;
        try
        {
            GlobalOptions.RenderWorkerThreadBudget = 1;
            var clock = Stopwatch.StartNew();
            var wheels = 0;
            while (clock.ElapsedMilliseconds < 1250)
            {
                if (wheels < 12 && clock.ElapsedMilliseconds >= 65 * wheels)
                {
                    SendMessage(first.Handle, 0x20a, (nint)((-120 & 0xffff) << 16), 0);
                    SendMessage(second.Handle, 0x20a, (nint)((-120 & 0xffff) << 16), 0);
                    wheels++;
                }
                Application.DoEvents();
                Thread.Sleep(1);
            }
            Require(wheels == 12 && first.PreparedScrollRowHits > 0 && second.PreparedScrollRowHits > 0,
                "Both simultaneously scrolling textboxes must consume prepared masks under a single worker slot.");
            Console.WriteLine($"{backend}: shared 1-slot scroll prefetch first={first.PreparedScrollRowHits}/{first.PreparedScrollRowsQueued}, second={second.PreparedScrollRowHits}/{second.PreparedScrollRowsQueued}.");
        }
        finally { GlobalOptions.RenderWorkerThreadBudget = budget; }
    }

    private static void VerifyCompositionSlots()
    {
        var period = Stopwatch.Frequency / 120;
        var previous = Stopwatch.Frequency;
        Require(D3D_CompositionFrameClock.NextCompositionSlot(previous + period * 4 / 5, previous, previous, period, 1) == previous + period,
            "A late wakeup with enough time remaining must not skip the next refresh slot.");
        Require(D3D_CompositionFrameClock.NextCompositionSlot(previous + period * 9 / 10, previous, previous, period, 1) == previous + period * 2,
            "A deadline too close to the current sample must advance to the next slot.");
        Require(D3D_CompositionFrameClock.NextCompositionSlot(previous, previous, previous, period, 2) == previous + period * 2,
            "An explicit FPS cap must still select the configured stride.");
    }

    internal static void VerifyCompositionTimingFallback()
    {
        var frequency = Stopwatch.Frequency;
        var now = frequency * 2;
        var queries = 0;
        int hz = 120;
        bool valid = true, available = true;
        bool ReadTiming(Control owner, ref Vortice.DirectComposition.FrameStatistics stats)
        {
            queries++;
            stats = new()
            {
                CurrentCompositionRate = new((uint)hz, 1),
                CurrentTime = valid ? now : now - frequency,
                NextEstimatedFrameTime = (valid ? now : now - frequency) + frequency / hz,
                TimeFrequency = frequency
            };
            return available;
        }

        var clock = new D3D_CompositionFrameClock(ReadTiming);
        Require(clock.NextDeadline(null!, now, 0) > now && clock.StartupLeadSeconds() < 0.005f,
            "A fresh 120 Hz sample did not drive the clock.");
        available = false;
        now += frequency / 4;
        Require(clock.NextDeadline(null!, now, 0) > now && clock.StartupLeadSeconds() < 0.005f && queries == 2,
            "A single failed query should retain the previous cadence.");
        available = true;
        valid = false;
        now += frequency / 4;
        var fallback = clock.NextDeadline(null!, now, 15);
        var minimumFallbackGap = (frequency / 60 * 4) / 2;
        Require(fallback - now >= minimumFallbackGap && clock.StartupLeadSeconds() > 0.007f && queries == 3,
            "Two invalid queries should expire the old cadence; the 15 FPS fallback must not bunch up.");
        now = fallback;
        Require(clock.NextDeadline(null!, now, 15) - now == frequency / 60 * 4 && queries == 3,
            "Fallback ignored the FPS cap or queried the compositor before the refresh interval.");
        var lowRatePeriod = frequency / 60 * 4;
        Require(clock.ScrollStepTicks(lowRatePeriod, 15) == lowRatePeriod &&
            clock.ScrollStepTicks(lowRatePeriod * 5, 15) == lowRatePeriod,
            "At 15 FPS, normal motion must integrate a full interval and a long stall must not cause a larger jump.");
        Require(D3D_CompositionFrameClock.BoundScrollStep(frequency / 10, frequency / 60) == frequency / 60 * 2 &&
            D3D_CompositionFrameClock.BoundScrollStep(frequency / 16, frequency / 30) == frequency / 20,
            "The high-refresh recovery bound and the ordinary 50 ms cap must remain intact.");
        valid = true;
        hz = 144;
        now += frequency / 4;
        var recovered = clock.NextDeadline(null!, now, 0);
        Require(recovered > now && recovered - now <= frequency / hz * 2 && clock.StartupLeadSeconds() < 0.004f && queries == 4,
            "A fresh 144 Hz estimate did not replace the fallback clock.");
        Console.WriteLine("Composition clock: stale phase expired, 15 FPS cadence and motion honored, high-rate recovery stayed bounded, and 144 Hz recovered.");
    }

    internal static void RunLowRateScroll(string name)
    {
        var backend = ParseBackend(name);
        GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
        using var host = RenderingRegression.Host();
        using var box = new ModernTextBox
        {
            Bounds = new Rectangle(0, 0, 240, 120), MultiLine = true, AllowSmoothScroll = true,
            AnimationFPS = 15, AnimationDuration = 300, CaretColor = Color.Transparent,
            Text = string.Join('\n', Enumerable.Range(0, 200).Select(i => $"Row {i:D3}"))
        };
        host.Controls.Add(box);
        host.Show();
        Pump(() => Published(box, backend), "low-rate first frame");

        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var type = typeof(ModernTextBox);
        var clock = (D3D_CompositionFrameClock)type.GetField("_scrollFrameClock", instance)!.GetValue(box)!;
        var lastSample = type.GetField("_scrollAnimationLastTicks", instance)!;
        var offset = type.GetField("_scrollPixelOffset", instance)!;
        var running = type.GetField("_scrollAnimationRunning", instance)!;
        var setScroll = type.GetMethod("SetScrollPixelOffset", instance)!;
        var sample = type.GetMethod("ScrollAnimationTick", instance)!;
        const float target = 200f;
        setScroll.Invoke(box, [target, true, false]);
        var before = (float)offset.GetValue(box)!;
        // Run one delayed callback without pumping input so elapsed time exceeds a full 15 FPS interval.
        var velocity = (double)type.GetField("_scrollVelocity", instance)!.GetValue(box)!;
        var scriptedGap = Stopwatch.Frequency;
        lastSample.SetValue(box, Stopwatch.GetTimestamp() - scriptedGap);
        var step = clock.ScrollStepTicks(scriptedGap, box.AnimationFPS) / (float)Stopwatch.Frequency;
        double expected = before;
        D3D_SmoothScrollAnimator.IntegrateSpringPosition(ref expected, ref velocity, target, step, box.AnimationDuration);
        sample.Invoke(box, [null, EventArgs.Empty]);
        Require(step > 0.05f && Math.Abs((float)offset.GetValue(box)! - expected) < 0.01f,
            "The textbox callback clipped the clock's bounded 15 FPS step to 50 ms.");

        Pump(() => !(bool)running.GetValue(box)!, "15 FPS scroll landing");
        OuterToInnerRefreshScheduler.FlushPendingRequests();
        D3D_V5Presentation.FlushPendingFrame();
        Pump(() => Published(box, backend), "15 FPS final frame");
        Require((float)offset.GetValue(box)! == target, "The scroll did not land on its exact target.");
        var final = Read(box, box.ClientRectangle, backend);
        D3D_V5Presentation.RequestRender(box);
        Pump(() => Published(box, backend), "15 FPS reference frame");
        Require(final.AsSpan().SequenceEqual(Read(box, box.ClientRectangle, backend)),
            "The 15 FPS final frame differed from the explicit redraw.");
        Console.WriteLine($"{name}: 15 FPS textbox integrated {step * 1000:F2} ms after a delayed callback, settled exactly, and matched the redraw.");
    }

    private static void VerifyColorLookaheadMoves(RenderBackend backend)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        using var host = RenderingRegression.Host();
        using var box = new ModernTextBox
        {
            Dock = DockStyle.Fill, MultiLine = true, SyntaxHighlighter = new ScrollHighlighter(), EnableSyntaxHighlight = true,
            Text = string.Join('\n', Enumerable.Range(0, 200).Select(i => $"{i:D4}  unique color row number {i:D4}"))
        };
        host.Controls.Add(box);
        host.Show();
        Pump(() => Published(box, backend), "color lookahead setup");
        var type = typeof(ModernTextBox);
        var offset = type.GetField("_scrollPixelOffset", fields)!;
        var target = type.GetField("_scrollTargetPixelOffset", fields)!;
        var prepare = type.GetMethod("PrepareUpcomingScrollRows", fields)!;
        var rows = (System.Collections.IDictionary)type.GetField("preparedColorRows", fields)!.GetValue(box)!;

        void Fill(float top)
        {
            offset.SetValue(box, top);
            target.SetValue(box, top + 300f);
            for (var i = 0; i < 32; i++)
            {
                prepare.Invoke(box, [4]);
                Require(SpinWait.SpinUntil(() => D3D_BackgroundWork.ActiveCount == 0, TimeSpan.FromSeconds(3)),
                    "Color lookahead work did not finish.");
                if (rows.Count == 4) break;
            }
            Require(rows.Count == 4, "Color lookahead did not fill its four slots.");
        }

        Fill(0);
        var old = rows.Keys.Cast<(int, int, int)>().ToArray();
        Fill(1500);
        Require(!rows.Keys.Cast<(int, int, int)>().Intersect(old).Any(), "Old color rows held slots after the viewport advanced.");
        Console.WriteLine($"{backend}: color lookahead refilled all four slots after skipping old rows.");
    }

    private static void VerifyRichWidths(RenderBackend backend)
    {
        var richWithoutPrefetch = RunScrolling(backend, false, richText: true);
        var richWithPrefetch = RunScrolling(backend, true, richText: true);
        Require(richWithoutPrefetch.AsSpan().SequenceEqual(richWithPrefetch), "Rich scrolling changed the final GPU pixels when prefetch was enabled.");
    }

    internal static void RunScrollStagingBudget()
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        const int maskLimit = D3D_MovingText.MaxPreparedMaskBytes;
        var oldBudget = GlobalOptions.CpuCacheBudgetBytes;
        var oldWorkers = GlobalOptions.RenderWorkerThreadBudget;
        using var started = new ManualResetEventSlim();
        using var stop = new ManualResetEventSlim();
        using var cancel = new CancellationTokenSource();
        D3D_ScrollPreparationBudget.Entry<byte[]>? inFlight = null;
        try
        {
            Require(D3D_ScrollPreparationBudget.ReservedBytes == 0, "Scroll reservations leaked before setup.");
            GlobalOptions.RenderWorkerThreadBudget = 1;
            GlobalOptions.CpuCacheBudgetBytes = 4L * maskLimit;
            inFlight = D3D_ScrollPreparationBudget.TryStart(maskLimit, token =>
            {
                started.Set();
                stop.Wait(TimeSpan.FromSeconds(10));
                token.ThrowIfCancellationRequested();
                return new byte[32];
            }, bytes => bytes.Length, cancel.Token);
            Require(inFlight is not null && started.Wait(TimeSpan.FromSeconds(5)), "Reservation probe did not start.");
            GlobalOptions.CpuCacheBudgetBytes = 8L * maskLimit;
            using var denied = D3D_ScrollPreparationBudget.TryStart(maskLimit, _ => new byte[32], bytes => bytes.Length, CancellationToken.None);
            Require(denied is null && D3D_ScrollPreparationBudget.ReservedBytes == maskLimit,
                "A saturated worker pool leaked a staging reservation.");
            GlobalOptions.CpuCacheBudgetBytes = 4L * maskLimit;
            cancel.Cancel();
            inFlight!.Dispose();
            Require(D3D_ScrollPreparationBudget.ReservedBytes == maskLimit, "Cancellation released an in-flight reservation early.");
            stop.Set();
            try { inFlight.Work.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
            WaitUntil(() => D3D_ScrollPreparationBudget.ReservedBytes == 0, "return the canceled reservation");

            using var failed = D3D_ScrollPreparationBudget.TryStart<byte[]>(maskLimit,
                _ => throw new InvalidOperationException("Injected staging failure"), bytes => bytes.Length, CancellationToken.None);
            Require(failed is not null, "Could not start the failing staging task.");
            try { failed!.Work.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
            catch (InvalidOperationException ex) when (ex.Message == "Injected staging failure") { }
            Require(failed!.Work.IsFaulted, "The injected staging failure did not fault the task.");
            WaitUntil(() => D3D_ScrollPreparationBudget.ReservedBytes == 0, "return the failed reservation");

            const RenderBackend backend = RenderBackend.Direct3D11;
            GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
            VerifySynchronousMaskFallbackCancellation();
            using var host = RenderingRegression.Host();
            using var left = Box(0);
            using var right = Box(160);
            host.Controls.AddRange([left, right]);
            host.Show();
            Pump(() => Published(left, backend) && Published(right, backend), "staging budget startup");
            var prepare = typeof(ModernTextBox).GetMethod("PrepareUpcomingScrollRows", fields)!;
            var target = typeof(ModernTextBox).GetField("_scrollTargetPixelOffset", fields)!;

            void Prepare(ModernTextBox box)
            {
                target.SetValue(box, 420f);
                prepare.Invoke(box, [1]);
                WaitUntil(() => D3D_BackgroundWork.ActiveCount == 0, "finish the staged mask");
            }

            Prepare(left);
            WaitUntil(() => D3D_ScrollPreparationBudget.ReservedBytes < maskLimit, "settle the reservation to actual bytes");
            var bytes = D3D_ScrollPreparationBudget.ReservedBytes;
            Require(left.PreparedScrollRowsQueued == 1 && bytes > 0, "The first textbox did not retain a staged mask.");
            Prepare(right);
            Require(right.PreparedScrollRowsQueued == 0 && D3D_ScrollPreparationBudget.ReservedBytes == bytes,
                "Another textbox bypassed the shared staging budget.");
            left.Dispose();
            Require(D3D_ScrollPreparationBudget.ReservedBytes == 0, "Destroying a textbox retained its staging reservation.");
            Prepare(right);
            Require(right.PreparedScrollRowsQueued == 1, "The remaining textbox could not reuse the freed reservation.");
            right.Dispose();
            WaitUntil(() => D3D_ScrollPreparationBudget.ReservedBytes == 0, "release all staged bytes");
            Console.WriteLine($"Scroll staging shared {maskLimit} bytes across two textboxes and charged the completed mask at {bytes} bytes.");
        }
        finally
        {
            stop.Set();
            inFlight?.Dispose();
            GlobalOptions.CpuCacheBudgetBytes = oldBudget;
            GlobalOptions.RenderWorkerThreadBudget = oldWorkers;
        }

        static ModernTextBox Box(int x) => new()
        {
            Bounds = new Rectangle(x, 0, 150, 100), MultiLine = true,
            Text = string.Join('\n', Enumerable.Range(0, 80).Select(i => $"Row {x}/{i:D2}"))
        };

        static void WaitUntil(Func<bool> ready, string phase) =>
            Require(SpinWait.SpinUntil(ready, TimeSpan.FromSeconds(5)), $"Timed out waiting to {phase}.");
    }

    private static void VerifySynchronousMaskFallbackCancellation()
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        const int maskLimit = D3D_MovingText.MaxPreparedMaskBytes;
        using var box = new ModernTextBox();
        using var started = new ManualResetEventSlim();
        using var observedCancel = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var parent = new CancellationTokenSource();
        var type = typeof(ModernTextBox);
        type.GetMethod("UpdateScrollPreparationKey", fields)!.Invoke(box, null);
        var masks = (System.Collections.IDictionary)type.GetField("preparedScrollRows", fields)!.GetValue(box)!;
        var maskType = type.GetNestedType("PreparedScrollMask", BindingFlags.NonPublic)!;
        var method = typeof(ScrollChromeTests).GetMethod(nameof(VerifyTypedMaskFallback), BindingFlags.Static | BindingFlags.NonPublic)!;
        method.MakeGenericMethod(maskType).Invoke(null, [box, masks, started, observedCancel, release, parent.Token, maskLimit]);
        Console.WriteLine("Synchronous glyph fallback canceled only its staged row and held both budgets until the worker exited.");
    }

    private static void VerifyTypedMaskFallback<T>(ModernTextBox box, System.Collections.IDictionary masks,
        ManualResetEventSlim started, ManualResetEventSlim observedCancel, ManualResetEventSlim release,
        CancellationToken parent, int maskLimit)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        using var row = D3D_ScrollPreparationBudget.TryStart<T>(maskLimit, token =>
        {
            started.Set();
            if (SpinWait.SpinUntil(() => token.IsCancellationRequested || release.IsSet, TimeSpan.FromSeconds(5)) && token.IsCancellationRequested)
                observedCancel.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            token.ThrowIfCancellationRequested();
            return default!;
        }, _ => 0, parent) ?? throw new InvalidOperationException("Could not start the fallback worker.");
        try
        {
            Require(started.Wait(TimeSpan.FromSeconds(5)), "Fallback worker did not enter preparation.");
            masks.Add(("visible row", true), row);
            var fallback = typeof(ModernTextBox).GetMethod("TakePreparedMask", fields)!;
            Require(fallback.Invoke(box, ["visible row", box.Font, true]) is null && masks.Count == 0,
                "Synchronous fallback waited for or retained an unfinished row.");
            Require(observedCancel.Wait(TimeSpan.FromSeconds(5)) && !parent.IsCancellationRequested,
                "The discarded row was not canceled independently.");
            Require(D3D_ScrollPreparationBudget.ReservedBytes == maskLimit && D3D_BackgroundWork.ActiveCount == 1,
                "Discarding the in-flight row released a budget before the worker exited.");
        }
        finally
        {
            release.Set();
            try { row.Work.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) { }
        }
        Require(row.Work.IsCanceled && SpinWait.SpinUntil(() => D3D_BackgroundWork.ActiveCount == 0 &&
            D3D_ScrollPreparationBudget.ReservedBytes == 0, TimeSpan.FromSeconds(5)), "The canceled row did not release both budgets.");
    }

    internal static void RunLineNumberPrefetch(string name)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var backend = ParseBackend(name);
        GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
        var type = typeof(ModernTextBox);
        var offset = type.GetField("_scrollPixelOffset", fields)!;
        var target = type.GetField("_scrollTargetPixelOffset", fields)!;
        var prepare = type.GetMethod("PrepareUpcomingScrollRows", fields)!;
        var snapshot = type.GetField("preparedLineNumbers", fields)!;
        var lineStarts = type.GetField("_visualLineStarts", fields)!;
        var lineHeight = type.GetField("_scaledLineHeight", fields)!;
        using var gutterFont = new Font(SystemFonts.MessageBoxFont!.FontFamily, 12f, FontStyle.Bold);
        var lines = string.Join('\n', Enumerable.Range(0, 200).Select(i => $"Row {i:D3} contains enough text to wrap at least twice in this viewport."));

        var (prepared, position) = Draw(useWorkers: true, 0);
        var (inline, _) = Draw(useWorkers: false, position);
        Require(prepared.AsSpan().SequenceEqual(inline), $"{backend}: prefetched line numbers changed GPU output.");
        Console.WriteLine($"{backend}: used prefetched line-number widths and glyphs with a separate gutter font and wrapped text; pixels matched.");

        (byte[] Pixels, float Offset) Draw(bool useWorkers, float position)
        {
            using var host = RenderingRegression.Host();
            using var box = new ModernTextBox
            {
                Dock = DockStyle.Fill, MultiLine = true, WordWrap = true, ShowLineNumbers = true,
                CaretColor = Color.Transparent, LineNumberFont = gutterFont, Text = lines
            };
            host.Controls.Add(box);
            host.Show();
            Pump(() => Published(box, backend), "line-number viewport setup");
            var masks = (System.Collections.IDictionary)snapshot.GetValue(box)!;
            var starts = (List<int>)lineStarts.GetValue(box)!;
            Require(starts[1] > 1, "Line-number probe did not exercise wrapped text.");
            if (useWorkers)
            {
                target.SetValue(box, 450f);
                prepare.Invoke(box, [1]);
                Require(masks.Count == 1, "Line-number lookahead did not admit its first task.");
                var label = masks.Keys.Cast<string>().Single();
                var entry = masks[label]!;
                var task = (Task)entry.GetType().GetField("Work", fields)!.GetValue(entry)!;
                task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
                var index = int.Parse(label) - 1;
                position = starts[index] * (int)lineHeight.GetValue(box)! + .375f;
            }

            offset.SetValue(box, position);
            // Exercise the moving mask path for both samples. Static text now uses DrawText.
            type.GetField("_scrollAnimationRunning", fields)!.SetValue(box, true);
            var presenter = D3D12StartupDispatch.FindPresenter(box);
            var revision = presenter?.RenderCount ?? 0;
            D3D_V5Presentation.RequestRender(box);
            if (presenter is not null)
                Pump(() => presenter.RenderCount > revision && Published(box, backend), "line-number viewport publication");
            var pixels = Read(box, box.ClientRectangle, backend);
            Require(useWorkers ? box.PreparedLineNumberWidthHits > 0 && box.PreparedLineNumberHits > 0 :
                box.PreparedLineNumberWidthHits == 0 && box.PreparedLineNumberHits == 0,
                "Line-number drawing did not exercise the selected preparation path.");
            return (pixels, position);
        }
    }

    internal static void RunDirtyRows(string name)
    {
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var backend = ParseBackend(name);
        GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
        using var host = RenderingRegression.Host();
        host.ClientSize = new Size(240, 420);
        using var box = new ModernTextBox
        {
            Dock = DockStyle.Fill, MultiLine = true, WordWrap = true, ShowLineNumbers = true,
            CaretColor = Color.Transparent, LineHeight = 20, SyntaxHighlighter = new ScrollHighlighter(),
            EnableSyntaxHighlight = true,
            Text = string.Join('\n', Enumerable.Range(0, 100).Select(i => $"{i:D4}  {new string((char)('a' + i % 26), 38)}  wrapped text"))
        };
        host.Controls.Add(box);
        host.Show();
        Pump(() => Published(box, backend), "dirty-row textbox startup");
        typeof(ModernTextBox).GetField("_scrollAnimationRunning", fields)!.SetValue(box, true);
        typeof(ModernTextBox).GetField("_scrollPixelOffset", fields)!.SetValue(box, 10.375f);
        var rows = (System.Collections.IDictionary)typeof(ModernTextBox).GetField("_richRows", fields)!.GetValue(box)!;
        var rowOrder = typeof(ModernTextBox).GetMethod("ClearRichRows", fields)!;
        var widthCache = (System.Collections.IDictionary)typeof(ModernTextBox).GetField("_segmentWidthCache", fields)!.GetValue(box)!;
        var gutter = (int)typeof(ModernTextBox).GetMethod("LineNumberGutterWidth", fields)!.Invoke(box, null)!;
        var dx12 = D3D12StartupDispatch.FindPresenter(box);
        using var dc = backend == RenderBackend.Direct3D11 ? D3D_RenderCore.DeviceManager.CreateDeviceContext() : null;

        byte[] Draw(Rectangle patch)
        {
            var revision = dx12?.RenderCount ?? 0;
            D3D_V5Presentation.RequestRender(box, patch);
            if (dx12 is not null)
            {
                Pump(() => dx12.RenderCount > revision && Published(box, backend), "dirty-row DX12 frame");
                return TabBackdropRegressionTests.ReadDx12Pixels(box, box.ClientRectangle);
            }
            var surface = D3D_ControlSurfaceRegistry.RenderControl(box, box);
            Require((surface.LastRenderedDirtyRegion == box.ClientRectangle) == (patch == box.ClientRectangle),
                "DX11 did not use the expected dirty region.");
            return RenderingRegression.Read(dc!, surface.Bitmap, box.ClientRectangle);
        }

        var expected = Draw(box.ClientRectangle);
        var fullRows = rows.Count;
        Require(fullRows > 6, "The reference frame did not construct enough rich rows.");
        foreach (var patch in new[] { new Rectangle(gutter + 14, 91, 10, 6), new Rectangle(0, 91, gutter - 3, 6) })
        {
            rowOrder.Invoke(box, null);
            widthCache.Clear();
            var actual = Draw(patch);
            var body = patch.Left > gutter;
            Require(body ? rows.Count > 0 && rows.Count <= 2 : rows.Count == 0,
                $"{backend}: a {patch.Size} patch rebuilt {rows.Count} of {fullRows} rich rows.");
            if (body)
                Require(!widthCache.Keys.Cast<ValueTuple<string, Font>>().Any(k => k.Item1.Length < 4 && k.Item1.All(char.IsAsciiDigit)),
                    "A body-only patch measured gutter line numbers.");
            Require(actual.AsSpan().SequenceEqual(expected), $"{backend}: partial redraw at {patch} differed from a full frame.");
            Console.WriteLine($"{backend} {patch}: rebuilt {rows.Count}/{fullRows} rich rows; full-surface pixels matched.");
        }
    }

    internal static void VerifyBudget()
    {
        var limit = Math.Min(D3D_BackgroundWork.PhysicalCores, Environment.ProcessorCount);
        var previous = GlobalOptions.RenderWorkerThreadBudget;
        Require(previous == Math.Min(4, limit), "Unexpected default worker budget.");
        using var opened = new ManualResetEventSlim();
        try
        {
            GlobalOptions.RenderWorkerThreadBudget = int.MaxValue;
            Require(GlobalOptions.RenderWorkerThreadBudget == limit, "Worker limit exceeded physical cores.");
            GlobalOptions.RenderWorkerThreadBudget = 0;
            using var entered = new ManualResetEventSlim();
            var running = D3D_BackgroundWork.TryRun(() => { entered.Set(); return opened.Wait(TimeSpan.FromSeconds(5)); });
            Require(running is not null && entered.Wait(5000), "Budgeted worker did not start.");
            Require(D3D_BackgroundWork.TryRun(() => 42) is null, "Speculative work entered a saturated budget.");
            using var cancel = new CancellationTokenSource();
            var canceled = D3D_BackgroundWork.RunAsync<int>(() => throw new InvalidOperationException("Canceled work ran."), cancel.Token);
            cancel.Cancel();
            try { canceled.GetAwaiter().GetResult(); throw new InvalidOperationException("Waiting work was not canceled."); }
            catch (OperationCanceledException) { }
            var waiting = D3D_BackgroundWork.RunAsync(() => 7, CancellationToken.None);
            Require(!waiting.IsCompleted, "Queued work bypassed the budget.");
            opened.Set();
            Require(running!.GetAwaiter().GetResult() && waiting.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult() == 7,
                "Releasing a budget slot did not wake queued work.");
            VerifyQueuedBudget(limit);
            VerifySpeculativeCancellation();
        }
        finally { opened.Set(); GlobalOptions.RenderWorkerThreadBudget = previous; }
        Console.WriteLine($"Worker budget: default={previous}, physical={D3D_BackgroundWork.PhysicalCores}, available={Environment.ProcessorCount}");
    }

    private static void VerifySpeculativeCancellation()
    {
        var timeout = TimeSpan.FromSeconds(5);
        using var cancel = new CancellationTokenSource();
        using var entered = new ManualResetEventSlim();
        using var released = new ManualResetEventSlim();
        var work = D3D_BackgroundWork.TryRun(() =>
        {
            entered.Set();
            if (!released.Wait(timeout)) throw new TimeoutException("Speculative test worker did not get released.");
            cancel.Token.ThrowIfCancellationRequested();
            return 1;
        }, cancel.Token);
        try
        {
            Require(work is not null && entered.Wait(timeout), "Speculative test worker did not start.");
            cancel.Cancel();
        }
        finally { released.Set(); }
        try { work!.WaitAsync(timeout).GetAwaiter().GetResult(); }
        catch (OperationCanceledException) when (work!.IsCanceled) { }
        Require(work!.IsCanceled && D3D_BackgroundWork.ActiveCount == 0, "Canceled speculative work leaked its reservation.");
        Require(D3D_BackgroundWork.TryRun(() => 1, cancel.Token) is null, "Already canceled speculative work reserved a slot.");
    }

    private static void VerifyQueuedBudget(int limit)
    {
        var timeout = TimeSpan.FromSeconds(5);
        var order = new List<int>();
        using var release = new ManualResetEventSlim();
        Task<int> Hold() => D3D_BackgroundWork.RunAsync(() => release.Wait(timeout) ? 1 : -1, CancellationToken.None);
        var blocker = Hold();
        try
        {
            using var canceled = new CancellationTokenSource();
            var skipped = D3D_BackgroundWork.RunAsync<int>(() => throw new InvalidOperationException("Canceled queue head ran."), canceled.Token);
            var queued = Enumerable.Range(0, 64).Select(i => D3D_BackgroundWork.RunAsync(() =>
            {
                order.Add(i);
                return i;
            }, CancellationToken.None)).ToArray();
            Require(queued.All(t => !t.IsCompleted) && D3D_BackgroundWork.ActiveCount == 1,
                "Enqueued work must not reserve a second slot.");
            canceled.Cancel();
            release.Set();
            try { skipped.WaitAsync(timeout).GetAwaiter().GetResult(); throw new InvalidOperationException("Queue head was not canceled."); }
            catch (OperationCanceledException) when (canceled.IsCancellationRequested) { }
            Task.WhenAll(queued).WaitAsync(timeout).GetAwaiter().GetResult();
            Require(order.SequenceEqual(Enumerable.Range(0, 64)), "Single-slot work did not start in FIFO order.");
        }
        finally { release.Set(); blocker.WaitAsync(timeout).GetAwaiter().GetResult(); }

        if (limit >= 2)
        {
            release.Reset();
            blocker = Hold();
            try
            {
                var second = Hold();
                Require(D3D_BackgroundWork.ActiveCount == 1, "Budget increase test must begin saturated.");
                GlobalOptions.RenderWorkerThreadBudget = 2;
                Require(D3D_BackgroundWork.ActiveCount == 2, "Increasing the budget did not reserve the new slot for queued work.");
                GlobalOptions.RenderWorkerThreadBudget = 1;
                Require(D3D_BackgroundWork.ActiveCount == 2 && D3D_BackgroundWork.TryRun(() => 0) is null,
                    "Reducing the budget must let active work finish without admitting more work.");
                var afterShrink = D3D_BackgroundWork.RunAsync(() => 3, CancellationToken.None);
                Require(!afterShrink.IsCompleted, "Reducing the budget admitted a queued job too early.");
                release.Set();
                Require(second.WaitAsync(timeout).GetAwaiter().GetResult() == 1 && afterShrink.WaitAsync(timeout).GetAwaiter().GetResult() == 3,
                    "Queued work did not resume when the reduced budget became available.");
            }
            finally { release.Set(); blocker.WaitAsync(timeout).GetAwaiter().GetResult(); }
        }

        for (var i = 0; i < 32; i++)
        {
            release.Reset();
            blocker = Hold();
            using var cancel = new CancellationTokenSource();
            var racing = D3D_BackgroundWork.RunAsync(() => 2, cancel.Token);
            var following = D3D_BackgroundWork.RunAsync(() => 3, CancellationToken.None);
            var cancellation = Task.Run(cancel.Cancel);
            release.Set();
            cancellation.WaitAsync(timeout).GetAwaiter().GetResult();
            try { racing.WaitAsync(timeout).GetAwaiter().GetResult(); }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            Require(blocker.WaitAsync(timeout).GetAwaiter().GetResult() == 1 && following.WaitAsync(timeout).GetAwaiter().GetResult() == 3 &&
                D3D_BackgroundWork.ActiveCount == 0, "Cancellation during admission leaked a worker slot.");
        }
        Console.WriteLine("Worker queue: FIFO, cancellation at handoff, and budget changes verified.");
    }

    private static void VerifyCoverage(RenderBackend backend)
    {
        const string text = "Scrolling 123 AV    punctuation /";
        var font = SystemFonts.MessageBoxFont!;
        var size = new SizeF(short.MaxValue, 32);
        var uniform = backend == RenderBackend.Direct3D11;
        var expected = new List<(byte[] Pixels, Rectangle Bounds)>();
        using var formats = new D3D_D2DInterop.TextFormatCache();
        D3D_MovingText.Rasterize(text, font, size, 1, uniform,
            (data, bounds) => expected.Add((data.AsSpan(0, bounds.Width * bounds.Height).ToArray(), bounds)), formats);
        var snapshot = new D3D_MovingText.FontSnapshot(font, 1, uniform);
        var quality = D3D_MovingText.Quality();
        try
        {
            D3D_MovingText.Prepare(text, size, snapshot, quality, cancellation: new CancellationToken(true));
            throw new InvalidOperationException("Canceled text preparation must not produce a glyph mask.");
        }
        catch (OperationCanceledException) { }
        var result = D3D_BackgroundWork.RunAsync(() => D3D_MovingText.Prepare(text, size, snapshot, quality), CancellationToken.None)
            .GetAwaiter().GetResult();
        Require(expected.Count > 0 && result.Count == expected.Count, "Background rasterization changed tile count.");
        for (var i = 0; i < expected.Count; i++)
            Require(expected[i].Bounds == result[i].Bounds && expected[i].Pixels.AsSpan().SequenceEqual(result[i].Pixels),
                $"Background rasterization changed coverage tile {i}.");
    }

    private static void VerifyRichCoverage(RenderBackend backend)
    {
        var font = SystemFonts.MessageBoxFont!;
        var uniform = backend == RenderBackend.Direct3D11;
        const int height = 32;
        var row = new D3D_RichTextRow(height, 1);
        var firstInk = Color.FromArgb(168, 40, 220, 70);
        row.Add("AV 123", font, firstInk, 47.5f);
        row.Add("mixed!", font, Color.Gold, 49.25f);
        row.Add(" / def", font, Color.Magenta, 52.75f);
        using var formats = new D3D_D2DInterop.TextFormatCache();
        var description = new D3D_MovingText.FontSnapshot(font, 1, uniform);
        var quality = D3D_MovingText.Quality();
        var masks = D3D_BackgroundWork.RunAsync(() => new[] { "AV 123", "mixed!", " / def" }.ToDictionary(
            text => text, text => D3D_MovingText.Prepare(text, new SizeF(short.MaxValue, height), description, quality, false)),
            CancellationToken.None).GetAwaiter().GetResult();
        var length = row.Size.Width * row.Size.Height * 4;
        byte[]? expected = null, actual = null;
        row.WithPixels(new D3D_RichTextRow.CoverageCache(), uniform, formats, pixels => expected = pixels.AsSpan(0, length).ToArray());
        var cache = new D3D_RichTextRow.CoverageCache();
        var used = 0;
        row.WithPixels(cache, uniform, formats, pixels => actual = pixels.AsSpan(0, length).ToArray(), (text, _) =>
        {
            used++;
            return masks[text];
        });
        Require(used == 3 && expected is not null && expected.Any(b => b != 0) && expected.AsSpan().SequenceEqual(actual),
            "Asynchronous masks changed the blended BGRA rich row.");
        var segments = new List<(float, Color, List<D3D_RichTextRow.Mask>)>
        {
            (0, firstInk, Mask("AV 123")), (47.5f, Color.Gold, Mask("mixed!")), (96.75f, Color.Magenta, Mask(" / def"))
        };
        var size = row.Size;
        var composed = D3D_BackgroundWork.RunAsync(() => D3D_RichTextRow.ComposePrepared(size, segments, CancellationToken.None),
            CancellationToken.None).GetAwaiter().GetResult();
        Require(expected.AsSpan().SequenceEqual(composed), "Background color composition changed the BGRA pixels.");
        row.WithPixels(cache, uniform, formats, _ => { }, (_, _) => throw new InvalidOperationException("A warm rich cache missed."));

        List<D3D_RichTextRow.Mask> Mask(string text) => masks[text].Select(tile =>
            new D3D_RichTextRow.Mask { Bounds = tile.Item2, Pixels = tile.Item1 }).ToList();
    }

    private static void VerifyChromeAnimationLayering(RenderBackend backend)
    {
        const int extendedStyle = -20, layered = 0x80000;
        foreach (var (opacity, key) in new[] { (1.0, Color.Empty), (.75, Color.Empty), (.75, Color.Fuchsia) })
        {
            using var host = new Form
            {
                ClientSize = new Size(220, 110), FormBorderStyle = FormBorderStyle.None,
                ShowInTaskbar = false, StartPosition = FormStartPosition.Manual,
                Location = new Point(-32000, -32000), Opacity = opacity, TransparencyKey = key
            };
            using var chrome = new ThisIsYourWindow
            {
                WindowCornerMode = DwmWindowStyle.CornerMode.Round,
                ShadowMode = ThisIsYourWindow.ShadowModeEnum.DWM,
                BorderSize = 3, BorderColor = Color.Magenta, BorderInactiveColor = Color.Magenta,
                ShowAnimation = ThisIsYourWindow.WindowShowAnimationMode.Win32,
                CloseAnimation = ThisIsYourWindow.WindowCloseAnimationMode.Win32,
                AnimationDuration = 120
            };
            _ = host.Handle;
            bool IsLayered() => (GetWindowLong(host.Handle, extendedStyle) & layered) != 0;
            var originalLayered = IsLayered();
            Require(originalLayered == (opacity < 1), "The fade fixture has an unexpected original window style.");
            (int Key, byte Alpha, int Flags) Attributes()
            {
                Require(GetLayeredWindowAttributes(host.Handle, out var k, out var a, out var f), "Could not read native layered attributes.");
                return ((f & 1) == 0 ? 0 : k, (f & 2) == 0 ? (byte)255 : a, f);
            }
            var original = originalLayered ? Attributes() : default;
            bool IsRestored() => IsLayered() == originalLayered && (!originalLayered || Attributes() == original);
            chrome.Attach(host);
            host.Show();
            var states = (Dictionary<nint, ThisIsYourWindow.PerFormState>)typeof(ThisIsYourWindow)
                .GetField("_forms", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(chrome)!;
            var state = states[host.Handle];
            Pump(() => state.AnimatingShow, "Win32 fade-in began");
            Require(IsLayered(), "Win32 fade-in did not use the layered style.");
            if (!key.IsEmpty) Require(Attributes().Key == original.Key && (Attributes().Flags & 1) != 0,
                "Fade-in dropped the host color key.");
            Pump(() => !state.AnimatingShow, "Win32 fade-in finished");
            Require(IsRestored(), "Fade-in did not restore the original layered state.");
            if (!originalLayered && DwmWindowStyle.IsCornerModeSupported)
            {
                var bottom = host.Controls.OfType<ThisIsYourWindow.ChromeOverlayControl>().Where(c => c.Visible).MaxBy(c => c.Bottom)!;
                Pump(() => Published(bottom, backend), "bottom chrome after fade-in");
                bool IsBorder(int x, int y)
                {
                    var pixel = Read(bottom, new Rectangle(x, y, 1, 1), backend);
                    return pixel[0] >= 210 && pixel[1] < 55 && pixel[2] >= 210;
                }
                Require(!IsBorder(0, bottom.Height - 1) && !IsBorder(bottom.Width - 1, bottom.Height - 1) &&
                    IsBorder(bottom.Width / 2, bottom.Height - 2), "The bottom stroke was missing or square after fade-in.");
            }

            var canceled = 0;
            host.FormClosing += (_, e) => { e.Cancel = true; canceled++; };
            SendMessage(host.Handle, 0x10, 0, 0); // WM_CLOSE on the offscreen fixture.
            Require(state.AnimatingClose && IsLayered(), "Win32 fade-out did not start.");
            Pump(() => canceled == 1 && !state.AnimatingClose, "canceled Win32 fade-out finished");
            Require(host.Visible && IsRestored(), "Canceled fade-out did not restore the original layered state.");
            if (DwmWindowStyle.IsCornerModeSupported)
            {
                Marshal.ThrowExceptionForHR(DwmGetWindowAttribute(host.Handle, DwmWindowCornerPreference, out var preference, sizeof(int)));
                var expected = key.IsEmpty ? DwmWindowStyle.CornerMode.Round : DwmWindowStyle.CornerMode.Square;
                Require(preference == (int)expected, "The fade changed the DWM corner preference selected for the host.");
            }

            chrome.AnimationDuration = 450;
            SendMessage(host.Handle, 0x10, 0, 0);
            Require(state.AnimatingClose && IsLayered(), "A second fade-out did not start.");
            if (originalLayered) Pump(() => state.AnimatingClose && Attributes().Alpha < original.Alpha, "native alpha changed during fade-out");
            chrome.Detach(host);
            Require(IsRestored(), "Detaching during a fade did not restore the original layered state.");
        }
        Console.WriteLine("Native chrome fade: restored animation-owned layered style and preserved host-owned layering.");
    }

    private static void VerifyCorners(RenderBackend backend)
    {
        if (!DwmWindowStyle.IsCornerModeSupported) return;
        using var host = new RecreatingChromeHost
        {
            ClientSize = new Size(320, 220), FormBorderStyle = FormBorderStyle.None,
            ShowInTaskbar = false, ShowIcon = false, StartPosition = FormStartPosition.Manual,
            Location = new Point(-32000, -32000)
        };
        using var chrome = new ThisIsYourWindow
        {
            WindowCornerMode = DwmWindowStyle.CornerMode.Round, BorderSize = 3, BorderColor = Color.Magenta,
            BorderInactiveColor = Color.Magenta, ShadowMode = ThisIsYourWindow.ShadowModeEnum.DWM
        };
        using var docked = new Panel { Dock = DockStyle.Fill };
        host.Controls.Add(docked);
        _ = host.Handle;
        chrome.Attach(host);
        host.Show();
        ExpectNativeCorner(DwmWindowStyle.CornerMode.Round, hasRegion: false);
        foreach (var client in new[] { new Size(331, 231), new Size(387, 241) })
        {
            host.ClientSize = client;
            var overlays = host.Controls.OfType<ThisIsYourWindow.ChromeOverlayControl>().Where(o => o.Visible).ToArray();
            Require(overlays.Length >= 2, "Expected top and bottom chrome bands.");
            Require(!overlays.SelectMany((a, i) => overlays.Skip(i + 1).Select(b => a.Bounds.IntersectsWith(b.Bounds))).Any(b => b),
                "Rounded chrome HWNDs overlap.");
            D3D_V5Presentation.FlushPendingFrame();
            Pump(() => overlays.All(o => Published(o, backend)), "chrome publication");
            var top = overlays.MinBy(o => o.Top)!;
            var bottom = overlays.MaxBy(o => o.Bottom)!;
            Require(docked.Bottom <= bottom.Top, "A docked child can obscure the bottom corner arc.");
            foreach (var (band, lower) in new[] { (top, false), (bottom, true) })
            {
                var left = new Rectangle(0, lower ? band.Height - 9 : 0, 9, 9);
                var right = left with { X = band.Width - 9 };
                foreach (var (region, isRight) in new[] { (left, false), (right, true) })
                {
                    var pixels = Read(band, region, backend);
                    bool Magenta(int x, int y)
                    {
                        var i = ((lower ? 8 - y : y) * 9 + (isRight ? 8 - x : x)) * 4;
                        return pixels[i] >= 210 && pixels[i + 1] < 55 && pixels[i + 2] >= 210;
                    }
                    Require(!Magenta(0, 0) && Magenta(8, 1) && Magenta(1, 8),
                        $"GPU rounded border is clipped or square: {backend}, lower={lower}, right={isRight}.");
                }
            }
        }

        // A short caption must not let Dock=Fill paint over the top corners.
        chrome.CaptionHeight = 0;
        var round = CurrentBands();
        var topBand = round.MinBy(o => o.Top)!;
        var bottomBand = round.MaxBy(o => o.Bottom)!;
        var topBandHeight = topBand.Height;
        Require(docked.Top >= topBand.Bottom && docked.Bottom <= bottomBand.Top && host.Padding.Top == host.Padding.Bottom,
            "A captionless rounded window must reserve both corner bands for docked content.");
        ExpectCorner(round, rounded: true);
        VerifyBorderOwnership();

        chrome.WindowCornerMode = DwmWindowStyle.CornerMode.RoundSmall;
        ExpectNativeCorner(DwmWindowStyle.CornerMode.RoundSmall, hasRegion: false);
        var small = CurrentBands();
        Require(small.MinBy(o => o.Top)!.Height < topBandHeight, "Small round mode did not reduce the top band.");
        ExpectCorner(small, rounded: true);

        chrome.WindowCornerMode = DwmWindowStyle.CornerMode.Round;
        CurrentBands();
        using (var region = new Region(host.ClientRectangle))
        {
            host.Region = region;
            ExpectNativeCorner(DwmWindowStyle.CornerMode.Round, hasRegion: true);
            var square = CurrentBands();
            Require(host.Padding.Top == host.Padding.Bottom && host.Padding.Top < topBandHeight,
                "An application-owned region should release the rounded padding.");
            ExpectCorner(square, rounded: false);
            host.Region = null;
        }
        ExpectNativeCorner(DwmWindowStyle.CornerMode.Round, hasRegion: false);
        Require(host.Padding.Top == topBandHeight, "Removing the host region did not restore the rounded padding.");
        ExpectCorner(CurrentBands(), rounded: true);

        host.TransparencyKey = Color.Cyan;
        Application.DoEvents();
        ExpectNativeCorner(DwmWindowStyle.CornerMode.Square, hasRegion: false, layeredExpected: true);
        Require(host.Padding.Top == host.Padding.Bottom && host.Padding.Top < topBandHeight,
            "A host color key must release the rounded padding.");
        ExpectCorner(CurrentBands(), rounded: false);
        host.TransparencyKey = Color.Empty;
        Application.DoEvents();
        ExpectNativeCorner(DwmWindowStyle.CornerMode.Round, hasRegion: false);
        Require(host.Padding.Top == topBandHeight, "Removing the host color key did not restore rounded padding.");
        ExpectCorner(CurrentBands(), rounded: true);

        host.WindowState = FormWindowState.Maximized;
        Require(host.Padding.Top < topBandHeight && host.Padding.Top == host.Padding.Bottom,
            "Maximizing must switch the host to square padding.");
        host.WindowState = FormWindowState.Normal;
        Require(host.Padding.Top == topBandHeight, "Restoring must recover the rounded padding.");
        ExpectNativeCorner(DwmWindowStyle.CornerMode.Round, hasRegion: false);

        // Exercise the native move/size loop without injecting desktop input or moving onscreen.
        const uint enterSizeMove = 0x231, exitSizeMove = 0x232;
        const uint noSize = 1, noMove = 2, noZOrder = 4, noActivate = 16;
        var oldLocation = host.Location;
        SendMessage(host.Handle, enterSizeMove, 0, 0);
        try
        {
            Require(SetWindowPos(host.Handle, 0, oldLocation.X + 12, oldLocation.Y, 0, 0, noSize | noZOrder | noActivate),
                "Could not move the offscreen chrome probe.");
            Require(host.Location == oldLocation, "A move-only notification must still defer WinForms bounds.");
            foreach (var requested in new[] { new Size(280, 173), new Size(316, 209) })
            {
                Require(SetWindowPos(host.Handle, 0, 0, 0, requested.Width, requested.Height, noMove | noZOrder | noActivate),
                    "Could not resize the offscreen chrome probe.");
                var duringResize = CurrentBands();
                var bottom = duringResize.MaxBy(o => o.Bottom)!;
                Require(host.ClientSize == requested && bottom.Bottom == requested.Height && bottom.Width == requested.Width && docked.Bottom <= bottom.Top,
                    $"Live rounded resize left stale client/overlay bounds: client={host.ClientSize}, bottom={bottom.Bounds}, docked={docked.Bounds}, expected={requested}.");
                ExpectCorner(duringResize, rounded: true);
            }
        }
        finally { SendMessage(host.Handle, exitSizeMove, 0, 0); }
        Require(host.ClientSize == new Size(316, 209), "Leaving the move/size loop lost the last live client size.");
        ExpectCorner(CurrentBands(), rounded: true);

        chrome.WindowCornerMode = DwmWindowStyle.CornerMode.Square;
        SendMessage(host.Handle, enterSizeMove, 0, 0);
        try
        {
            Require(SetWindowPos(host.Handle, 0, 0, 0, 308, 206, noMove | noZOrder | noActivate),
                "Could not resize the square chrome probe.");
            Require(host.ClientSize == new Size(316, 209), "Square chrome should still defer bounds during the move/size loop.");
        }
        finally { SendMessage(host.Handle, exitSizeMove, 0, 0); }
        Require(host.ClientSize == new Size(308, 206), "Square chrome must synchronize deferred client bounds on exit.");
        ExpectCorner(CurrentBands(), rounded: false);
        chrome.WindowCornerMode = DwmWindowStyle.CornerMode.Round;

        var beforeRecreation = CurrentBands();
        var oldBandBounds = beforeRecreation.Select(band => band.Bounds).ToArray();
        var oldHandle = host.Handle;
        var paddingBeforeRecreation = host.Padding;
        var sizeBeforeRecreation = host.ClientSize;
        chrome.UseSystemBorder = true;
        host.RebuildHandle();
        Require(host.IsHandleCreated && host.Handle != oldHandle, "The chrome host did not recreate its HWND.");
        Require(beforeRecreation.All(band => band.IsDisposed), "Chrome bands survived their old host HWND.");
        ExpectNativeCorner(DwmWindowStyle.CornerMode.Round, hasRegion: false);
        Require(host.Padding == paddingBeforeRecreation && host.ClientSize == sizeBeforeRecreation,
            $"Recreating the HWND changed client layout: {host.ClientSize}, {host.Padding}; expected {sizeBeforeRecreation}, {paddingBeforeRecreation}.");
        var rebuilt = CurrentBands();
        Require(rebuilt.Select(band => band.Bounds).SequenceEqual(oldBandBounds),
            "Rebuilt chrome changed the layout of the edge bands.");
        Require(!HasBottomStroke(rebuilt), "The new HWND did not reapply the system border request.");
        chrome.UseSystemBorder = false;
        ExpectCorner(CurrentBands(), rounded: true);

        // A three-pixel stroke can hide missing coverage in the default one-pixel stroke.
        chrome.BorderSize = 1;
        foreach (var mode in new[] { DwmWindowStyle.CornerMode.Round, DwmWindowStyle.CornerMode.RoundSmall })
        {
            chrome.WindowCornerMode = mode;
            VerifyThinCorners(CurrentBands(), mode);
        }
        chrome.WindowCornerMode = DwmWindowStyle.CornerMode.Round;

        // A thick border can cover the entire width of a narrow, tall window.
        chrome.BorderSize = 160;
        host.ClientSize = new Size(180, 270);
        var filled = CurrentBands();
        Require(filled is [var single] && single.Bounds == host.ClientRectangle,
            "A border that consumes the client width must cover the whole viewport in one overlay.");
        var ink = Read(filled[0], new Rectangle(host.ClientSize.Width / 2, host.ClientSize.Height / 2, 1, 1), backend);
        Require(IsBorder(ink), "The center of the thick-border fallback was left unpainted.");
        Console.WriteLine("Native chrome: DWM requests, regions, live resize, HWND recreation, and thin corner coverage verified.");

        void VerifyBorderOwnership()
        {
            (nint Hwnd, int Style, int ExtendedStyle, int Dpi, Size Client, Padding Padding, Rectangle Docked) HostState() =>
                (host.Handle, GetWindowLong(host.Handle, -16), GetWindowLong(host.Handle, -20), host.DeviceDpi,
                 host.ClientSize, host.Padding, docked.Bounds);
            var original = HostState();
            var originalBands = round.Select(band => band.Bounds).ToArray();

            void ExpectStroke(bool gpuStroke)
            {
                var bands = CurrentBands();
                Require(HostState() == original && bands.Select(band => band.Bounds).SequenceEqual(originalBands),
                    "The border ownership probe changed HWND styles, DPI, or layout.");
                ExpectNativeCorner(DwmWindowStyle.CornerMode.Round, hasRegion: false);
                Require(HasBottomStroke(bands) == gpuStroke,
                    "GPU bottom stroke did not match the selected border owner.");
            }

            Require(!chrome.UseSystemBorder, "The system border must be opt-in.");
            ExpectStroke(gpuStroke: true);
            try
            {
                chrome.UseSystemBorder = true;
                ExpectStroke(gpuStroke: false);
                chrome.Refresh(host);
                ExpectStroke(gpuStroke: false);
            }
            finally
            {
                chrome.UseSystemBorder = false;
            }
            ExpectStroke(gpuStroke: true);
            Console.WriteLine("UseSystemBorder suppressed the GPU stroke across Refresh and restored it on disable without changing HWND or layout.");
        }

        bool HasBottomStroke(ThisIsYourWindow.ChromeOverlayControl[] bands)
        {
            var bottom = bands.MaxBy(band => band.Bottom)!;
            return IsBorder(Read(bottom, new Rectangle(bottom.Width / 2, bottom.Height - 2, 1, 1), backend));
        }

        void VerifyThinCorners(ThisIsYourWindow.ChromeOverlayControl[] bands, DwmWindowStyle.CornerMode mode)
        {
            var side = (int)Math.Ceiling(DwmWindowStyle.GetCornerRadiusLogical(mode) * host.DeviceDpi / 96.0);
            var top = bands.MinBy(o => o.Top)!;
            var bottom = bands.MaxBy(o => o.Bottom)!;
            var arcs = new List<int[]>();
            foreach (var (band, lower) in new[] { (top, false), (bottom, true) })
            {
                foreach (var right in new[] { false, true })
                {
                    var corner = new Rectangle(right ? band.Width - side : 0, lower ? band.Height - side : 0, side, side);
                    var pixels = Read(band, corner, backend);
                    var coverage = new int[side * side];
                    for (var y = 0; y < side; y++)
                    for (var x = 0; x < side; x++)
                    {
                        var offset = ((lower ? side - 1 - y : y) * side + (right ? side - 1 - x : x)) * 4;
                        coverage[y * side + x] = Math.Max(0, Math.Min(pixels[offset], pixels[offset + 2]) - pixels[offset + 1]);
                    }
                    var interiorInk = coverage.Where((ink, i) => i / side > 0 && i % side > 0).Max();
                    Require(coverage[0] < 24 && interiorInk > 64,
                        $"Default-width corner has no clear arc: {backend}/{mode}, lower={lower}, right={right}, vertex={coverage[0]}, arc={interiorInk}.");
                    arcs.Add(coverage);
                }
            }
            var total = arcs[0].Sum();
            Require(arcs.Skip(1).All(arc => arc.Zip(arcs[0], (a, b) => Math.Abs(a - b)).Sum() <= total * .25),
                $"Default-width corners disagree after reflecting to the same orientation: {backend}/{mode}; sums={string.Join(',', arcs.Select(a => a.Sum()))}.");
        }

        void ExpectNativeCorner(DwmWindowStyle.CornerMode expected, bool hasRegion, bool layeredExpected = false)
        {
            const int extendedStyle = -20, layered = 0x80000;
            Require(((GetWindowLong(host.Handle, extendedStyle) & layered) != 0) == layeredExpected,
                "The chrome probe HWND did not have the expected layered style.");
            Marshal.ThrowExceptionForHR(DwmGetWindowAttribute(host.Handle, DwmWindowCornerPreference, out var preference, sizeof(int)));
            Require(preference == (int)expected, $"DWM corner preference {preference}, expected {expected}.");
            using var probe = new Region(Rectangle.Empty);
            using var graphics = host.CreateGraphics();
            var hrgn = probe.GetHrgn(graphics);
            try
            {
                var result = GetWindowRgn(host.Handle, hrgn);
                if (!hasRegion)
                {
                    Require(result == 0, "An unexpected native window region can override DWM rounding.");
                    return;
                }
                Require(result == 2 && GetRgnBox(hrgn, out var rect) == 2 &&
                    rect.Left == 0 && rect.Top == 0 && rect.Right == host.ClientSize.Width && rect.Bottom == host.ClientSize.Height,
                    "The application's rectangular region did not reach the native HWND.");
            }
            finally { probe.ReleaseHrgn(hrgn); }
        }

        ThisIsYourWindow.ChromeOverlayControl[] CurrentBands()
        {
            D3D_V5Presentation.FlushPendingFrame();
            var bands = host.Controls.OfType<ThisIsYourWindow.ChromeOverlayControl>().Where(o => o.Visible).ToArray();
            Require(bands.Length > 0, "Window chrome has no active band.");
            Pump(() => bands.All(o => Published(o, backend)), "corner transition publication");
            return bands;
        }

        void ExpectCorner(ThisIsYourWindow.ChromeOverlayControl[] bands, bool rounded)
        {
            var band = bands.MaxBy(o => o.Bottom)!;
            foreach (var x in new[] { 0, band.Width - 1 })
                Require(IsBorder(Read(band, new Rectangle(x, band.Height - 1, 1, 1), backend)) != rounded,
                    $"Unexpected bottom corner after changing eligibility; rounded={rounded}, x={x}.");
        }

        static bool IsBorder(byte[] pixel) => pixel[0] >= 210 && pixel[1] < 55 && pixel[2] >= 210;
    }

    private static byte[] RunScrolling(RenderBackend backend, bool useWorkers, bool richText = false)
    {
        using var host = RenderingRegression.Host();
        host.ClientSize = new Size(620, 405);
        using var box = new ModernTextBox
        {
            Dock = DockStyle.Fill, MultiLine = true, WordWrap = true, ShowLineNumbers = true,
            AllowSmoothScroll = true, AnimationDuration = 280, CaretColor = Color.Transparent,
            Text = string.Join(Environment.NewLine, Enumerable.Range(0, 800).Select(i => $"{i:D4}  {new string((char)('a' + i % 26), 22)}   scrolling unique text"))
        };
        if (richText)
        {
            box.SyntaxHighlighter = new ScrollHighlighter();
            box.EnableSyntaxHighlight = true;
        }
        Require(box.AnimationFPS == 0, "A smooth textbox should follow composition refresh by default.");
        host.Controls.Add(box);
        host.Show();
        Pump(() => Published(box, backend), "initial scroll frame");
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var offset = typeof(ModernTextBox).GetField("_scrollPixelOffset", fields)!;
        var shown = typeof(D3D_HwndCompositionPresenter).GetField("_presentedSurfaceRevision", fields)!;
        long Revision() => backend == RenderBackend.Direct3D12 ? D3D12StartupDispatch.FindPresenter(box).RenderCount :
            (long)shown.GetValue(D3D_V5Presentation.GetPresenterForDiagnostics(box))!;
        var originalBudget = GlobalOptions.RenderWorkerThreadBudget;
        using var stop = new ManualResetEventSlim();
        Task<bool>? blocker = null;
        try
        {
            if (!useWorkers)
            {
                GlobalOptions.RenderWorkerThreadBudget = 1;
                blocker = D3D_BackgroundWork.RunAsync(() => stop.Wait(TimeSpan.FromSeconds(8)), CancellationToken.None);
                Pump(() => D3D_BackgroundWork.ActiveCount == 1, "prefetch-disabled budget gate");
            }
            var timer = Stopwatch.StartNew();
            var previous = Revision();
            int wheel = 0, publications = 0;
            while (timer.ElapsedMilliseconds < 1400)
            {
                if (wheel < 12 && timer.ElapsedMilliseconds >= wheel * 75)
                {
                    var queued = box.PreparedScrollRowsQueued;
                    SendMessage(box.Handle, 0x20A, (nint)((-120 & 0xffff) << 16), 0);
                    if (++wheel == 1)
                        Require(box.PreparedScrollRowsQueued == queued, "The first wheel handler scheduled speculative glyph work.");
                }
                Application.DoEvents();
                var revision = Revision();
                if (revision != previous && Published(box, backend))
                {
                    previous = revision;
                    publications++;
                }
                Thread.Sleep(1);
            }
            Require((float)offset.GetValue(box)! > 200 && publications > 1, "The wheel sequence did not drive actual scrolling frames.");
            var hits = richText ? box.PreparedRichMaskHits + box.PreparedColorRowHits : box.PreparedScrollRowHits;
            Require(useWorkers ? hits > 0 : hits == 0, "Scroll A/B did not exercise the expected preparation path.");
            if (!richText) return [];
            Require(useWorkers ? box.PreparedRichWidthHits > 0 && box.PreparedColorRowHits > 0 :
                box.PreparedRichWidthHits == 0 && box.PreparedColorRowHits == 0,
                "Rich scrolling did not exercise the expected width and color preparation path.");
            // The sampling interval can end mid-animation. Compare the two settled frames.
            Pump(() => !box.HasSmoothScrollMotion, "rich scroll landing");
            OuterToInnerRefreshScheduler.FlushPendingRequests();
            D3D_V5Presentation.FlushPendingFrame();
            Pump(() => Published(box, backend), "rich scroll final publication");
            return Read(box, box.ClientRectangle, backend);
        }
        finally
        {
            stop.Set();
            blocker?.GetAwaiter().GetResult();
            GlobalOptions.RenderWorkerThreadBudget = originalBudget;
        }
    }

    private sealed class ScrollHighlighter : ModernTextBox.ISyntaxHighlighter
    {
        public ModernTextBox.SyntaxHighlightResult HighlightLine(int lineIndex, string lineText, int previousLineState) =>
            new([new(0, 4, Color.Cyan), new(4, 14, Color.Pink), new(18, 12, Color.Gold)], 0);
    }

    private sealed class RenderTrace : EventListener
    {
        private readonly long hwnd;
        public int RenderEntries { get; private set; }
        public List<long> GpuStartDelays { get; } = [];

        public RenderTrace(Control control)
        {
            hwnd = control.Handle.ToInt64();
            EnableEvents(D3D_FrameTimeline.Log, EventLevel.Verbose);
        }

        protected override void OnEventWritten(EventWrittenEventArgs e)
        {
            if (e.Payload is not { Count: >= 2 } || e.Payload[0] is not long owner || owner != hwnd) return;
            if (e.EventName == nameof(D3D_FrameTimeline.RenderStarted)) RenderEntries++;
            if (e.EventName == nameof(D3D_FrameTimeline.TextBoxGpuStartDelay) && e.Payload[1] is long delay)
                GpuStartDelays.Add(delay);
        }
    }

    private static void VerifyPaintBackpressure()
    {
        const RenderBackend backend = RenderBackend.Direct3D12;
        using var host = RenderingRegression.Host();
        using var surface = new BusySurface { Bounds = new Rectangle(0, 0, 100, 64), Ink = Color.Black };
        host.Controls.Add(surface);
        host.Show();
        Pump(() => Published(surface, backend), "single-slot first frame");
        surface.Update();
        var presenter = D3D12StartupDispatch.FindPresenter(surface);
        var manager = D3D12StartupDispatch.CurrentGroup;
        Require(presenter.Atlas.Count == 1 && manager.WaitForIdle(TimeSpan.FromSeconds(3)), "Single-slot Atlas did not settle.");
        var waitRegistration = typeof(D3D12_DeviceManager).GetField("_lastWaitRegistration", BindingFlags.Instance | BindingFlags.NonPublic)!;
        long WaitRegistration() => (long)waitRegistration.GetValue(manager)!;
        var baseline = WaitRegistration();
        var initial = presenter.RenderCount;
        using var gate = manager.Device.CreateFence(0, FenceFlags.None);
        manager.DirectQueue.Wait(gate, 1).CheckError();
        try
        {
            foreach (var ink in new[] { Color.Red, Color.Lime })
            {
                surface.Ink = ink;
                D3D_V5Presentation.RequestRenderBatched(surface);
                D3D_V5Presentation.FlushPendingFrame();
            }
            Require(presenter.RenderCount == initial + 2, "Both recording slots must be busy before WM_PAINT.");
            surface.Ink = Color.Magenta;
            surface.Invalidate();
            surface.Update();
            Require(WaitRegistration() == baseline, "Native WM_PAINT registered a synchronous GPU fence wait.");
            Require(presenter.RenderCount == initial + 2 && !presenter.PendingDamage.IsEmpty,
                "Native WM_PAINT must retain damage without recording into a busy slot.");
            D3D_V5Presentation.RequestRender(surface);
            Require(WaitRegistration() != baseline, "Explicit synchronous refresh no longer attempts a bounded fence wait.");
        }
        finally { gate.Signal(1); }
        Pump(() => presenter.RenderCount == initial + 3 && presenter.PendingDamage.IsEmpty && Published(surface, backend),
            "native paint recovery");
        TabBackdropRegressionTests.ExpectPixel(surface, 50, 32, Color.Magenta);
        Console.WriteLine("DX12 single-slot WM_PAINT did not register a fence wait; explicit refresh retained its bounded wait and retry published the latest pixels.");
    }

    internal static void RunRetryBurst()
    {
        const RenderBackend backend = RenderBackend.Direct3D12;
        GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
        using var host = RenderingRegression.Host();
        var surfaces = Enumerable.Range(0, 16).Select(i => new BusySurface
        {
            Bounds = new Rectangle(i % 8 * 32, i / 8 * 32, 32, 32), Ink = Color.Black
        }).ToArray();
        host.Controls.AddRange(surfaces);
        host.Show();
        Pump(() => surfaces.All(surface => Published(surface, backend)), "retry burst first frames");
        var presenters = surfaces.Select(D3D12StartupDispatch.FindPresenter).ToArray();
        var revisions = presenters.Select(presenter => presenter.RenderCount).ToArray();
        var manager = D3D12StartupDispatch.CurrentGroup;
        Require(manager.WaitForIdle(TimeSpan.FromSeconds(3)), "Retry burst startup work did not settle.");
        var capacity = (int)typeof(D3D12_DeviceManager).GetField("MaxInFlightCommandAllocators", BindingFlags.Static | BindingFlags.NonPublic)!
            .GetRawConstantValue()!;
        var oldProbe = D3D_PaintBridge.V5ProbeEnabled;
        using var gate = manager.Device.CreateFence(0, FenceFlags.None);
        manager.DirectQueue.Wait(gate, 1).CheckError();
        long arms;
        try
        {
            var outstanding = manager.Signal();
            for (var i = 0; i < capacity; i++)
            {
                Require(manager.TryAcquireCommandAllocator(allowWait: false) is not null, "Could not reserve an allocator for the injected stall.");
                manager.CompleteCommandAllocator(outstanding);
            }
            D3D_PaintBridge.V5ProbeEnabled = true;
            D3D_RefreshDiagnostics.Reset();
            foreach (var surface in surfaces)
            {
                surface.Ink = Color.Magenta;
                D3D_V5Presentation.RequestRenderBatched(surface);
            }
            var busyExceptions = 0;
            var ownerThread = Environment.CurrentManagedThreadId;
            void OnFirstChance(object? sender, System.Runtime.ExceptionServices.FirstChanceExceptionEventArgs e)
            {
                if (Environment.CurrentManagedThreadId == ownerThread && e.Exception is TimeoutException) busyExceptions++;
            }
            AppDomain.CurrentDomain.FirstChanceException += OnFirstChance;
            try { D3D_V5Presentation.FlushPendingFrame(); }
            finally { AppDomain.CurrentDomain.FirstChanceException -= OnFirstChance; }
            Require(busyExceptions == 0, $"Expected normal backpressure without exception dispatch; observed {busyExceptions} timeouts.");
            var timings = D3D_PaintBridge.GetV5RefreshTimings();
            Require(timings.Where(t => t.Stage == "Dx12OwnerFenceBusy").Sum(t => t.Count) == surfaces.Length &&
                presenters.All(presenter => !presenter.PendingDamage.IsEmpty), "The allocator burst did not defer every owner.");
            arms = timings.Where(t => t.Stage == "Dx12RetryTimerArmed").Sum(t => t.Count);
            Require(arms == 1, $"Expected one retry timer arm for {surfaces.Length} busy owners; got {arms}.");
        }
        finally { gate.Signal(1); D3D_PaintBridge.V5ProbeEnabled = oldProbe; }

        Pump(() => surfaces.Select((surface, i) => presenters[i].RenderCount > revisions[i] &&
            presenters[i].PendingDamage.IsEmpty && Published(surface, backend)).All(published => published), "timer-only retry burst recovery");
        foreach (var surface in new[] { surfaces[0], surfaces[^1] })
            TabBackdropRegressionTests.ExpectPixel(surface, 16, 16, Color.Magenta);
        Console.WriteLine($"DX12: {surfaces.Length} busy owners armed {arms} retry timer; timer-only recovery published all owners.");
    }

    private static void VerifyBackpressure()
    {
        using var host = RenderingRegression.Host();
        using var box = new ModernTextBox { Bounds = new Rectangle(0, 0, 220, 70), BackColor1 = Color.Black };
        host.Controls.Add(box);
        host.Show();
        Pump(() => Published(box, RenderBackend.Direct3D12), "backpressure first frame");
        using var timeline = new RenderTrace(box);
        var manager = D3D12StartupDispatch.CurrentGroup;
        using var gate = manager.Device.CreateFence(0, FenceFlags.None);
        manager.DirectQueue.Wait(gate, 1).CheckError();
        var diagnostics = D3D_PaintBridge.V5ProbeEnabled;
        D3D_PaintBridge.V5ProbeEnabled = true;
        D3D_RefreshDiagnostics.Reset();
        var retries = (System.Collections.IDictionary)typeof(D3D12StartupDispatch)
            .GetField("ownerRetries", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var presenter = D3D12StartupDispatch.FindPresenter(box);
        void SetRetryDue(long due)
        {
            var state = retries[box] ?? throw new InvalidOperationException("Textbox did not register an owner retry.");
            state.GetType().GetField("Due")!.SetValue(state, due);
            retries[box] = state;
        }
        try
        {
            foreach (var color in new[] { Color.Red, Color.Lime, Color.Blue, Color.Orange, Color.Magenta })
            {
                box.BackColor1 = color;
                D3D_V5Presentation.RequestRenderBatched(box);
                D3D_V5Presentation.FlushPendingFrame();
            }
            Require(D3D_PaintBridge.GetV5RefreshTimings().Any(t => t.Stage == "Dx12OwnerFenceBusy"),
                "The artificial queue stall did not exercise the textbox busy path.");
            SetRetryDue(long.MaxValue);
            var attempts = D3D_PaintBridge.GetV5RefreshTimings().Count(t => t.Stage == "Dx12OwnerFenceBusy");
            foreach (var color in new[] { Color.Orange, Color.Magenta })
            {
                box.BackColor1 = color;
                D3D_V5Presentation.RequestRenderBatched(box);
                D3D_V5Presentation.FlushPendingFrame(retryDx12Atlas: true);
            }
            var timings = D3D_PaintBridge.GetV5RefreshTimings();
            Require(timings.Count(t => t.Stage == "Dx12OwnerFenceBusy") == attempts &&
                timings.Any(t => t.Stage == "Dx12OwnerRetryDeferred") && !presenter.PendingDamage.IsEmpty,
                "New animation batches bypassed the busy deadline or lost the textbox damage.");
            Thread.Sleep(40);
        }
        finally { gate.Signal(1); D3D_PaintBridge.V5ProbeEnabled = diagnostics; }
        Require(manager.WaitForIdle(TimeSpan.FromSeconds(3)), "Injected queue pressure did not drain.");
        SetRetryDue(0);
        var beforeRetry = presenter.RenderCount;
        D3D_V5Presentation.FlushPendingFrame(retryDx12Atlas: true);
        Require(presenter.RenderCount == beforeRetry + 1 && !retries.Contains(box),
            "An empty animation frame did not consume the due owner retry exactly once.");
        Pump(() => Published(box, RenderBackend.Direct3D12) && D3D12StartupDispatch.FindPresenter(box).PendingDamage.IsEmpty,
            "latest frame after blocked GPU");
        TabBackdropRegressionTests.ExpectPixel(box, 100, 30, Color.Magenta);
        // Reuse both frame slots to harvest elapsed GPU timings without adding a fence wait to the recorder.
        for (var i = 0; i < 2; i++)
        {
            var revision = presenter.RenderCount;
            D3D_V5Presentation.RequestRenderBatched(box);
            D3D_V5Presentation.FlushPendingFrame();
            Pump(() => presenter.RenderCount > revision && Published(box, RenderBackend.Direct3D12), "harvest blocked GPU timing");
        }
        ulong calibrationGpu = 0, calibrationQpc = 0;
        if (manager.TryReadClockCalibration(ref calibrationGpu, ref calibrationQpc))
        {
            var delays = timeline.GpuStartDelays;
            Require(delays.Any(ticks => ticks >= Stopwatch.Frequency * 25 / 1000),
                "The GPU timing probe did not attribute the injected queue wait to execute-to-GPU-start.");
            Console.WriteLine($"DX12 injected queue hold: max execute-to-GPU-start={delays.Max() * 1000.0 / Stopwatch.Frequency:F2} ms.");
        }
        Console.WriteLine("DX12 owner retry: animation batches respected backoff, an empty tick retried once, and the latest pixels published.");
    }

    internal static void RunChartWorker()
    {
        GlobalOptions.SetRenderBackendAsync(RenderBackend.Direct3D12).GetAwaiter().GetResult();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var budget = GlobalOptions.RenderWorkerThreadBudget;
        GlobalOptions.RenderWorkerThreadBudget = 1;
        try
        {
            using var work = Ultra2DChart.Dx12LineMeshWork.TryStart(token =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(10));
                var points = new System.Numerics.Vector2[] { new(0, 5), new(5, 10) };
                try { return D3D12_PaintContext.BuildHistoryTriangles(points, points.Length, 0, 1, cancellation: token); }
                finally { stopped.TrySetResult(token.IsCancellationRequested); }
            });
            Require(work is not null && entered.Wait(TimeSpan.FromSeconds(5)), "Chart mesh worker did not start.");
            Require(work!.TakeCompletedOrCancel() is null, "An incomplete chart mesh blocked or replaced inline preparation.");
            release.Set();
            Require(stopped.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult(), "Inline fallback did not cancel the running mesh.");
            Require(SpinWait.SpinUntil(() => D3D_BackgroundWork.ActiveCount == 0, TimeSpan.FromSeconds(5)),
                "The canceled chart mesh did not release its worker slot.");
            VerifyChartReplay();
            Console.WriteLine("DX12 chart: inline fallback canceled the in-flight mesh, released the worker, and cached GPU output matched.");
        }
        finally
        {
            release.Set();
            GlobalOptions.RenderWorkerThreadBudget = budget;
        }
    }

    private static void VerifyChartReplay()
    {
        using var host = RenderingRegression.Host();
        using var chart = new Ultra2DChart
        {
            Dock = DockStyle.Fill, BackColor = Color.White, AutoSkipDenseData = false,
            LegendPosition = Ultra2DChart.LegendPositionEnum.None
        };
        var series = chart.AddSeries("dense", Ultra2DChart.ChartSeriesTypeEnum.Line,
            Enumerable.Range(0, 1600).Select(i => 30.0 + 12 * Math.Sin(i * .021)).ToArray());
        series.Color = Color.Crimson;
        series.MarkerShape = Ultra2DChart.MarkerShapeEnum.None;
        series = chart.AddSeries("second", Ultra2DChart.ChartSeriesTypeEnum.Line,
            Enumerable.Range(0, 1600).Select(i => 28.0 + 9 * Math.Cos(i * .017)).ToArray());
        series.Color = Color.Navy;
        series.MarkerShape = Ultra2DChart.MarkerShapeEnum.None;
        host.Controls.Add(chart);
        host.Show();
        Pump(() => Published(chart, RenderBackend.Direct3D12), "first chart mesh");
        var wanted = TabBackdropRegressionTests.ReadDx12Pixels(chart, chart.ClientRectangle);
        var render = D3D12StartupDispatch.FindPresenter(chart).RenderCount;
        D3D_V5Presentation.RequestRenderBatched(chart);
        D3D_V5Presentation.FlushPendingFrame();
        Pump(() => D3D12StartupDispatch.FindPresenter(chart).RenderCount > render && Published(chart, RenderBackend.Direct3D12), "cached chart mesh");
        var actual = TabBackdropRegressionTests.ReadDx12Pixels(chart, chart.ClientRectangle);
        Require(wanted.AsSpan().SequenceEqual(actual), "Cached chart mesh changed GPU output.");

        var budget = GlobalOptions.CpuCacheBudgetBytes;
        try
        {
            GlobalOptions.CpuCacheBudgetBytes = 0;
            render = D3D12StartupDispatch.FindPresenter(chart).RenderCount;
            chart.RefreshChart(rebuildLayout: true);
            D3D_V5Presentation.FlushPendingFrame();
            Pump(() => D3D12StartupDispatch.FindPresenter(chart).RenderCount > render && Published(chart, RenderBackend.Direct3D12),
                "inline-only chart mesh");
            var inline = TabBackdropRegressionTests.ReadDx12Pixels(chart, chart.ClientRectangle);
            Require(wanted.AsSpan().SequenceEqual(inline), "Inline-only chart preparation changed GPU output.");
        }
        finally { GlobalOptions.CpuCacheBudgetBytes = budget; }
    }

    private static void VerifySharedResourceRetirement()
    {
        const int total = 64, split = total / 2;
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        using var manager = new D3D12_DeviceManager();
        using var gpuGate = manager.Device.CreateFence(0, FenceFlags.None);
        var queueField = typeof(D3D12_DeviceManager).GetField("resourceRetirements", fields)!;
        var workerField = typeof(D3D12_ResourceRetirements).GetField("worker", fields)!;
        var signalField = typeof(D3D12_DeviceManager).GetField("_nextFenceValue", fields)!;
        var pendingField = typeof(D3D12_DeviceManager).GetField("pendingFence", fields)!;
        using var firstAllocator = manager.Device.CreateCommandAllocator<ID3D12CommandAllocator>(CommandListType.Direct);
        using var secondAllocator = manager.Device.CreateCommandAllocator<ID3D12CommandAllocator>(CommandListType.Direct);
        using var firstList = CreateList(firstAllocator);
        using var secondList = CreateList(secondAllocator);
        var released = new System.Collections.Concurrent.ConcurrentQueue<int>();
        Task? worker = null;
        try
        {
            manager.DirectQueue.Wait(gpuGate, 1).CheckError();
            EnqueueList(firstList);
            for (var i = 0; i < total; i++)
            {
                if (i == split)
                {
                    manager.DirectQueue.Wait(gpuGate, 2).CheckError();
                    EnqueueList(secondList);
                }
                var id = i;
                var expectedSignal = (long)signalField.GetValue(manager)!;
                manager.RetireSubmittedResources(() => released.Enqueue(id));
                Require((long)pendingField.GetValue(manager)! == 0 && (long)signalField.GetValue(manager)! == expectedSignal,
                    "Retiring a submitted resource must flush pending work and reuse its fence without allocating another signal.");
                var queue = queueField.GetValue(manager)!;
                var activeWorker = (Task?)workerField.GetValue(queue);
                worker ??= activeWorker;
                Require(worker is not null && ReferenceEquals(worker, activeWorker),
                    "One blocked device generation must not start multiple retirement workers.");
            }
            var beforeExplicit = (long)signalField.GetValue(manager)!;
            manager.RetireAfterGpu(() => released.Enqueue(total));
            Require((long)signalField.GetValue(manager)! == beforeExplicit + 1,
                "Untracked queue work must still get an explicit retirement signal.");
            manager.Dispose();
            Require(released.IsEmpty, "Closing a manager released resources before its GPU fences.");
            gpuGate.Signal(1);
            Require(SpinWait.SpinUntil(() => released.Count >= split, TimeSpan.FromSeconds(5)),
                "Ready retirements did not drain after closing the rendering owner.");
            Require(released.SequenceEqual(Enumerable.Range(0, split)),
                "Retirements did not respect the second unfinished fence.");
        }
        finally { gpuGate.Signal(2); }
        worker!.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        Require(released.SequenceEqual(Enumerable.Range(0, total + 1)),
            "The retired generation did not drain all fenced callbacks exactly once.");
        Console.WriteLine("DX12 retirements: 64 callbacks reused two submission fences; untracked work kept its own signal; one worker drained both stages after disposal.");

        ID3D12GraphicsCommandList CreateList(ID3D12CommandAllocator allocator)
        {
            var list = manager.Device.CreateCommandList<ID3D12GraphicsCommandList>(0, CommandListType.Direct, allocator, null);
            list.Close();
            return list;
        }

        void EnqueueList(ID3D12GraphicsCommandList list)
        {
            var fence = manager.Submit(list, defer: true);
            Require((long)pendingField.GetValue(manager)! == fence, "The retirement fixture needs a deferred command list.");
        }
    }

    private static void VerifyResizeAllocatorPressure()
    {
        using var host = RenderingRegression.Host();
        using var box = new BusySurface { Bounds = new Rectangle(0, 0, 60, 60), Ink = Color.Maroon };
        host.Controls.Add(box);
        host.Show();
        const RenderBackend backend = RenderBackend.Direct3D12;
        Pump(() => Published(box, backend), "initial control frame before allocator pressure");
        var manager = D3D12StartupDispatch.CurrentGroup;
        var presenter = D3D12StartupDispatch.FindPresenter(box);
        Require(manager.WaitForIdle(TimeSpan.FromSeconds(3)), "Initial allocator work did not settle.");
        var lastWait = typeof(D3D12_DeviceManager).GetField("_lastWaitRegistration", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var capacity = (int)typeof(D3D12_DeviceManager).GetField("MaxInFlightCommandAllocators", BindingFlags.Static | BindingFlags.NonPublic)!
            .GetRawConstantValue()!;
        var revision = presenter.RenderCount;
        using var gate = manager.Device.CreateFence(0, FenceFlags.None);
        manager.DirectQueue.Wait(gate, 1).CheckError();
        try
        {
            var outstanding = manager.Signal();
            for (var i = 0; i < capacity; i++)
            {
                Require(manager.TryAcquireCommandAllocator(allowWait: false) is not null, "Could not reserve an allocator for the injected stall.");
                manager.CompleteCommandAllocator(outstanding);
            }
            box.ClientSize = new Size(57, 55);
            box.Ink = Color.Magenta;
            D3D_V5Presentation.RequestRenderBatched(box);
            D3D_V5Presentation.FlushPendingFrame();
            Require((long)lastWait.GetValue(manager)! != outstanding,
                "The first recording after a resize synchronously waited for an allocator.");
            Require(presenter.RenderCount == revision && !presenter.PendingDamage.IsEmpty,
                "A busy allocator must leave the new size's damage available for retry.");
        }
        finally { gate.Signal(1); }

        Pump(() => presenter.RenderCount > revision && presenter.PendingDamage.IsEmpty && Published(box, backend),
            "resized control published after allocator release");
        Require(presenter.BufferSize.Width == box.ClientSize.Width && presenter.BufferSize.Height == box.ClientSize.Height,
            "The retry published an obsolete target size.");
        TabBackdropRegressionTests.ExpectPixel(box, box.Width - 1, box.Height - 1, Color.Magenta, backend);
        Console.WriteLine("DX12 control resize: a full allocator pool deferred recording without a UI wait and recovered the latest pixels.");
    }

    private static void VerifyResizeRetirementPressure()
    {
        using var host = RenderingRegression.Host();
        using var box = new BusySurface { Bounds = new Rectangle(0, 0, 60, 60), Ink = Color.Maroon };
        host.Controls.Add(box);
        host.Show();
        const RenderBackend backend = RenderBackend.Direct3D12;
        Pump(() => Published(box, backend), "initial frame before repeated resize");
        var manager = D3D12StartupDispatch.CurrentGroup;
        var presenter = D3D12StartupDispatch.FindPresenter(box);
        Require(manager.WaitForIdle(TimeSpan.FromSeconds(3)), "Initial resize probe work did not settle.");
        using var gate = manager.Device.CreateFence(0, FenceFlags.None);
        manager.DirectQueue.Wait(gate, 1).CheckError();
        long firstResizeRevision;
        try
        {
            var before = presenter.RenderCount;
            box.Ink = Color.Red;
            D3D_V5Presentation.RequestRenderBatched(box);
            D3D_V5Presentation.FlushPendingFrame();
            Require(presenter.RenderCount == before + 1, "The original target must have a real submission behind the gate.");

            box.ClientSize = new Size(59, 59);
            D3D_V5Presentation.RequestRenderBatched(box);
            D3D_V5Presentation.FlushPendingFrame();
            firstResizeRevision = presenter.RenderCount;
            Require(firstResizeRevision == before + 2 && presenter.BufferSize.Width == 59 && presenter.BufferSize.Height == 59,
                "The first resize must queue a replacement and retire the old target.");

            // Explicit requests can bypass transient retry deadlines. They must not bypass the target limit.
            for (var i = 0; i < 8; i++)
            {
                box.ClientSize = new Size(62 + i, 64 + i);
                box.Ink = i == 7 ? Color.Magenta : Color.Lime;
                D3D_V5Presentation.RequestRender(box);
                Require(presenter.RenderCount == firstResizeRevision && presenter.BufferSize.Width == 59 && presenter.BufferSize.Height == 59,
                    "A second resize replaced the current target before the retired target was released.");
            }
            Require(!presenter.PendingDamage.IsEmpty, "The latest resize lost its pending damage.");
        }
        finally { gate.Signal(1); }

        Pump(() => presenter.RenderCount > firstResizeRevision && presenter.MatchesOwner() && Published(box, backend),
            "latest size after releasing retired target");
        Require(presenter.RenderCount == firstResizeRevision + 1 && presenter.PendingDamage.IsEmpty,
            "Resize recovery must record only the latest target, with no intermediate frames.");
        TabBackdropRegressionTests.ExpectPixel(box, box.Width - 1, box.Height - 1, Color.Magenta, backend);
        Console.WriteLine("DX12 repeated resize: eight updates coalesced behind one retired target; latest size and edge pixels verified.");
    }

    private static void VerifyAtlasGrowthRetirementPressure()
    {
        using var host = RenderingRegression.Host();
        host.ClientSize = new Size(560, 300);
        using var first = new BusySurface { Bounds = new Rectangle(0, 0, 60, 60), Ink = Color.Red };
        using var second = new BusySurface { Bounds = new Rectangle(270, 0, 60, 60), Ink = Color.Blue };
        using var added = new BusySurface { Bounds = new Rectangle(0, 175, 41, 37), Ink = Color.Cyan };
        host.Controls.AddRange([first, second]);
        host.Show();
        const RenderBackend backend = RenderBackend.Direct3D12;
        Pump(() => Published(first, backend) && Published(second, backend), "initial Atlas before repeated growth");
        var manager = D3D12StartupDispatch.CurrentGroup;
        var firstPresenter = D3D12StartupDispatch.FindPresenter(first);
        var secondPresenter = D3D12StartupDispatch.FindPresenter(second);
        var atlas = firstPresenter.Atlas;
        Require(atlas == secondPresenter.Atlas && manager.WaitForIdle(TimeSpan.FromSeconds(3)), "Shared Atlas did not settle.");
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var pendingRetirement = typeof(D3D12_WindowAtlas).GetField("chainRetirementPending", fields)!;
        var layoutDirty = typeof(D3D12_WindowAtlas).GetField("layoutDirty", fields)!;
        var deferredLayout = typeof(D3D12_WindowAtlas).GetField("deferredLayout", fields)!;
        var epoch = typeof(D3D12_WindowAtlas).GetField("timingEpoch", fields)!;
        var retries = (System.Collections.IDictionary)typeof(D3D12StartupDispatch)
            .GetField("atlasRetries", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        // GPU idle does not mean the asynchronous retirement callback has run yet.
        Pump(() => (int)pendingRetirement.GetValue(atlas)! == 0 && !atlas.HasPendingPublication,
            "initial Atlas retirements before injecting growth pressure");
        var originalEpoch = (int)epoch.GetValue(atlas)!;
        var firstRevision = firstPresenter.RenderCount;
        var secondRevision = secondPresenter.RenderCount;
        using var gate = manager.Device.CreateFence(0, FenceFlags.None);
        manager.DirectQueue.Wait(gate, 1).CheckError();
        int expandedEpoch;
        try
        {
            first.ClientSize = new Size(160, 120);
            first.Ink = Color.Magenta;
            D3D_V5Presentation.RequestRenderBatched(first);
            D3D_V5Presentation.FlushPendingFrame();
            expandedEpoch = (int)epoch.GetValue(atlas)!;
            var retiring = (int)pendingRetirement.GetValue(atlas)!;
            Require(firstPresenter.RenderCount == firstRevision + 1 && expandedEpoch != originalEpoch &&
                    retiring == 1, $"The first expansion did not leave one chain in flight: revision {firstRevision}->{firstPresenter.RenderCount}, epoch {originalEpoch}->{expandedEpoch}, retiring={retiring}.");

            // A different presenter can provide new content, even though replacing the shared chain again must wait.
            if (retries[atlas] is { } retry)
            {
                retry.GetType().GetField("Due")!.SetValue(retry, 0L);
                retries[atlas] = retry;
            }
            second.ClientSize = new Size(250, 220);
            second.Ink = Color.Lime;
            D3D_V5Presentation.RequestRenderBatched(second);
            D3D_V5Presentation.FlushPendingFrame();
            Require(secondPresenter.RenderCount == secondRevision + 1 && (bool)layoutDirty.GetValue(atlas)! && atlas.HasPendingPublication,
                "The second expansion must retain its new content for the Atlas retry.");
            Require((int)epoch.GetValue(atlas)! == expandedEpoch && (int)pendingRetirement.GetValue(atlas)! == 1,
                "The second expansion replaced a chain while the previous chain was still retiring.");

            var plan = deferredLayout.GetValue(atlas);
            Require(plan is not null, "A blocked expansion must retain its packing plan.");
            for (var i = 0; i < 8; i++)
            {
                var busy = false;
                Require(!atlas.Flush(ref busy) && busy && ReferenceEquals(plan, deferredLayout.GetValue(atlas)),
                    "A retry with unchanged layout must reuse the packing plan.");
            }

            host.Controls.Add(added);
            D3D_V5Presentation.RequestRenderBatched(added);
            D3D_V5Presentation.FlushPendingFrame();
            var addedPresenter = D3D12StartupDispatch.FindPresenter(added);
            Require(addedPresenter?.Atlas == atlas && addedPresenter.RenderCount == 1,
                "The new slot must stage content while the expansion is deferred.");
            var blocked = false;
            Require(!atlas.Flush(ref blocked) && blocked && deferredLayout.GetValue(atlas) is { } replacement && !ReferenceEquals(plan, replacement),
                "Attaching a slot must invalidate the blocked layout plan.");

            var attachedPlan = deferredLayout.GetValue(atlas);
            added.ClientSize = new Size(47, 43);
            D3D_V5Presentation.RequestRenderBatched(added);
            D3D_V5Presentation.FlushPendingFrame();
            Require(addedPresenter!.RenderCount == 2, "The new slot must stage its updated dimensions before the retry.");
            blocked = false;
            Require(!atlas.Flush(ref blocked) && blocked && deferredLayout.GetValue(atlas) is { } resizedPlan && !ReferenceEquals(attachedPlan, resizedPlan),
                "A recorded size change must invalidate the blocked layout plan.");
        }
        finally { gate.Signal(1); }

        var copiedSlots = new List<(Size Size, int Color)>();
        atlas.CopyProbe = (texture, rectangles) =>
        {
            if ((int)epoch.GetValue(atlas)! == expandedEpoch) return;
            foreach (var r in rectangles)
            {
                var edge = new Rectangle(r.Right - 1, r.Bottom - 1, 1, 1);
                var pixel = TabBackdropRegressionTests.ReadDx12Texture(texture, edge, ResourceStates.Present);
                copiedSlots.Add((new Size(r.Right - r.Left, r.Bottom - r.Top), BitConverter.ToInt32(pixel)));
            }
        };
        try
        {
            Pump(() => Published(first, backend) && Published(second, backend) && Published(added, backend) &&
                       (int)epoch.GetValue(atlas)! != expandedEpoch,
                "publish latest layout after releasing the old Atlas chain");
        }
        finally { atlas.CopyProbe = null; }
        Require(firstPresenter.RenderCount == firstRevision + 1 && secondPresenter.RenderCount == secondRevision + 1,
            "Retrying Atlas growth should reuse the already recorded control frames.");
        Require(copiedSlots.Count == 3 && copiedSlots.Contains((first.ClientSize, Color.Magenta.ToArgb())) &&
            copiedSlots.Contains((second.ClientSize, Color.Lime.ToArgb())) && copiedSlots.Contains((added.ClientSize, Color.Cyan.ToArgb())),
            "The final swap-chain buffer did not contain all three slots and their latest edge pixels.");
        Require(deferredLayout.GetValue(atlas) is null, "The applied layout plan must not remain cached.");
        Console.WriteLine("DX12 Atlas growth: eight retries reused one plan, slot addition and resize invalidated it, and three latest slot pixels published.");
    }

    private static void VerifyAtlasRecoveryDoesNotWait(bool resize)
    {
        using var firstHost = RenderingRegression.Host();
        using var secondHost = RenderingRegression.Host();
        using var first = new BusySurface { Bounds = new Rectangle(0, 0, 60, 60), Ink = Color.Maroon };
        using var second = new BusySurface { Bounds = new Rectangle(0, 0, 48, 36), Ink = Color.Navy };
        firstHost.Controls.Add(first);
        secondHost.Controls.Add(second);
        firstHost.Show();
        secondHost.Show();
        const RenderBackend backend = RenderBackend.Direct3D12;
        Pump(() => Published(first, backend) && Published(second, backend), "initial multi-host frames");
        var manager = D3D12StartupDispatch.CurrentGroup;
        var atlas = D3D12StartupDispatch.FindPresenter(first).Atlas;
        var other = D3D12StartupDispatch.FindPresenter(second).Atlas;
        Require(atlas != other && manager.WaitForIdle(TimeSpan.FromSeconds(3)), "Independent atlases did not settle.");
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var fences = (long[])typeof(D3D12_WindowAtlas).GetField("fences", instance)!.GetValue(atlas)!;
        var layoutNeedsCommit = typeof(D3D12_WindowAtlas).GetField("layoutNeedsCommit", instance)!;
        var timingEpoch = typeof(D3D12_WindowAtlas).GetField("timingEpoch", instance)!;
        var originalEpoch = (int)timingEpoch.GetValue(atlas)!;
        var lastRegistration = typeof(D3D12_DeviceManager).GetField("_lastWaitRegistration", instance)!;
        var retries = (System.Collections.IDictionary)typeof(D3D12StartupDispatch)
            .GetField("atlasRetries", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var retryType = retries.GetType().GetGenericArguments()[1];
        var state = Activator.CreateInstance(retryType)!;
        retryType.GetField("Errors")!.SetValue(state, 3);
        using var gate = manager.Device.CreateFence(0, FenceFlags.None);
        manager.DirectQueue.Wait(gate, 1).CheckError();
        try
        {
            var outstanding = manager.Signal();
            Array.Fill(fences, outstanding);
            if (resize) first.ClientSize = new Size(58, 55);
            else
            {
                retries[atlas] = state;
                D3D12StartupDispatch.QueueAtlas(atlas);
            }
            other.ForcePresentBusyCount = 1;
            first.Ink = Color.Magenta;
            second.Ink = Color.Lime;
            D3D_V5Presentation.RequestRenderBatched(first);
            D3D_V5Presentation.RequestRenderBatched(second);
            D3D_V5Presentation.FlushPendingFrame();
            Require(atlas.HasPendingPublication && other.ForcePresentBusyCount == 0,
                "The other atlas did not reach Present while the first was deferred.");
            if (resize)
                Require((bool)layoutNeedsCommit.GetValue(atlas)! && (int)timingEpoch.GetValue(atlas)! == originalEpoch,
                    "The resize must stage a new layout without publishing or replacing the existing chain.");
            Require((long)lastRegistration.GetValue(manager)! != outstanding,
                "Atlas layout or recovery registered a synchronous wait on the UI thread.");
            var deferred = retries[atlas]!;
            if (resize)
                Require((bool)retryType.GetField("Busy")!.GetValue(deferred)!, "A pending layout must retry as transient fence pressure.");
            else
                Require((int)retryType.GetField("Errors")!.GetValue(deferred)! == 3,
                    "Waiting for the old atlas fence lost the rebuild request.");
        }
        finally { other.ForcePresentBusyCount = 0; gate.Signal(1); }
        Pump(() => !atlas.HasPendingPublication && !other.HasPendingPublication, "both atlases recover");
        TabBackdropRegressionTests.ExpectPixel(first, first.Width - 1, first.Height - 1, Color.Magenta, backend);
        TabBackdropRegressionTests.ExpectPixel(second, 4, 4, Color.Lime, backend);
        if (resize) Require(!(bool)layoutNeedsCommit.GetValue(atlas)!, "The pending layout was not committed on retry.");
        Console.WriteLine($"DX12 Atlas {(resize ? "resize" : "rebuild")}: no CPU fence wait, another host reached Present, and both atlases recovered.");
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InvalidateRect(nint hwnd, nint rect, [MarshalAs(UnmanagedType.Bool)] bool erase);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateWindow(nint hwnd);

    internal static void RunPaintExposure()
    {
        const RenderBackend backend = RenderBackend.Direct3D11;
        GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
        using var host = RenderingRegression.Host();
        using var box = new ModernTextBox
        {
            Bounds = new Rectangle(0, 0, 200, 90), MultiLine = true, BackColor1 = Color.Black,
            Text = "Stable content", CaretColor = Color.Transparent
        };
        host.Controls.Add(box);
        host.Show();
        Pump(() => D3D_V5Presentation.HasCommittedCurrentDx11Surface(box), "committed exposure fixture");
        Application.DoEvents();
        using var timeline = new RenderTrace(box);
        var revision = D3D_ControlSurfaceRegistry.GetRevision(box);
        for (var i = 0; i < 32; i++) Paint();
        Require(timeline.RenderEntries == 0 && D3D_ControlSurfaceRegistry.GetRevision(box) == revision,
            $"32 exposure messages caused {timeline.RenderEntries} render entries.");

        box.BackColor1 = Color.Magenta;
        D3D_ControlSurfaceRegistry.MarkDirty(box, box.ClientRectangle, false);
        Paint();
        Require(timeline.RenderEntries > 0 && D3D_ControlSurfaceRegistry.GetRevision(box) > revision &&
            D3D_V5Presentation.HasCommittedCurrentDx11Surface(box), "A dirty surface did not publish through WM_PAINT.");
        TabBackdropRegressionTests.ExpectPixel(box, box.Width - 12, box.Height - 12, Color.Magenta, backend);

        var before = timeline.RenderEntries;
        D3D_V5Presentation.GetPresenterForDiagnostics(box).HandleDeviceLost();
        Paint();
        Require(timeline.RenderEntries > before && D3D_V5Presentation.HasCommittedCurrentDx11Surface(box),
            "A retained source without a composition target did not republish.");
        Console.WriteLine("DX11: 32 exposure paints skipped render entry; dirty content and a lost composition target still published.");

        void Paint() => Require(InvalidateRect(box.Handle, 0, false) && UpdateWindow(box.Handle), "Native paint dispatch failed.");
    }

    internal static void RunScrollCommit()
    {
        const RenderBackend backend = RenderBackend.Direct3D11;
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
        using var host = RenderingRegression.Host();
        using var box = new ModernTextBox
        {
            Dock = DockStyle.Fill, MultiLine = true, AllowSmoothScroll = true, CaretColor = Color.Transparent,
            Text = string.Join('\n', Enumerable.Range(0, 200).Select(i => $"Row {i:D3} unique text"))
        };
        host.Controls.Add(box);
        host.Show();
        Pump(() => Published(box, backend), "DX11 scroll first publication");
        var presenter = D3D_V5Presentation.GetPresenterForDiagnostics(box);
        var published = typeof(D3D_HwndCompositionPresenter).GetField("_presentedSurfaceRevision", fields)!;
        long PublishedRevision() => (long)published.GetValue(presenter)!;
        var revision = PublishedRevision();
        var queued = box.PreparedScrollRowsQueued;
        var setScroll = typeof(ModernTextBox).GetMethod("SetScrollPixelOffset", fields)!;
        var sample = typeof(ModernTextBox).GetMethod("ScrollAnimationTick", fields)!;
        var prefetch = typeof(ModernTextBox).GetMethod("PrepareScrollAfterFrame", fields)!;
        setScroll.Invoke(box, [500f, true, false]);
        sample.Invoke(box, [null, EventArgs.Empty]);

        D3D_HwndCompositionPresenter.BeginBatch();
        try
        {
            // The public batch flusher intentionally yields to an open composition batch.
            D3D_ControlSurfaceRegistry.MarkDirty(box, box.ClientRectangle, false);
            var surface = D3D_ControlSurfaceRegistry.RenderControl(box, box, box.ClientRectangle);
            Require(presenter.Present(surface, 0), "Could not stage the DX11 surface.");
            Require(D3D_ControlSurfaceRegistry.GetRevision(box) > revision && PublishedRevision() == revision,
                "Did not stage a new DX11 surface without committing it.");
            prefetch.Invoke(box, [1]);
            Require(box.PreparedScrollRowsQueued == queued, "Uncommitted DX11 content admitted glyph prefetch.");
        }
        finally { D3D_HwndCompositionPresenter.EndBatch(); }

        Require(PublishedRevision() == D3D_ControlSurfaceRegistry.GetRevision(box), "DX11 commit did not publish the latest revision.");
        D3D_ControlSurfaceRegistry.MarkDirty(box, box.ClientRectangle, false);
        prefetch.Invoke(box, [1]);
        Require(box.PreparedScrollRowsQueued == queued, "A dirty DX11 surface admitted glyph prefetch against the preceding revision.");
        D3D_V5Presentation.RequestRender(box);
        prefetch.Invoke(box, [1]);
        Require(box.PreparedScrollRowsQueued > queued, "DX11 glyph prefetch did not resume after the current surface published.");
        Console.WriteLine("DX11 scroll prefetch waited for the current composition revision and resumed after Commit.");
    }

    internal static void RunMinimizedAtlas()
    {
        const RenderBackend backend = RenderBackend.Direct3D12;
        GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
        using var host = RenderingRegression.Host();
        using var otherHost = RenderingRegression.Host();
        using var box = new BusySurface { Bounds = new Rectangle(0, 0, 120, 64), Ink = Color.Black };
        using var sampled = new BusySurface { Bounds = new Rectangle(0, 70, 120, 64), Ink = Color.Black };
        using var other = new BusySurface { Bounds = box.Bounds, Ink = Color.Black };
        host.Controls.AddRange([box, sampled]);
        otherHost.Controls.Add(other);
        host.Show();
        otherHost.Show();
        Pump(() => Published(box, backend) && Published(sampled, backend) && Published(other, backend), "two initial Atlas publications");
        var presenter = D3D12StartupDispatch.FindPresenter(box);
        var sampledPresenter = D3D12StartupDispatch.FindPresenter(sampled);
        var otherPresenter = D3D12StartupDispatch.FindPresenter(other);
        var atlas = presenter.Atlas;
        var manager = D3D12StartupDispatch.CurrentGroup;
        var retries = (System.Collections.IDictionary)typeof(D3D12StartupDispatch)
            .GetField("atlasRetries", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;

        host.WindowState = FormWindowState.Minimized;
        Require(host.WindowState == FormWindowState.Minimized && ReferenceEquals(D3D12StartupDispatch.FindPresenter(box), presenter),
            "Minimization must retain the test presenter.");
        Require(manager.WaitForIdle(TimeSpan.FromSeconds(3)), "Initial Atlas work did not settle.");
        atlas.ForcePresentBusyCount = 1;
        try
        {
            var otherBefore = otherPresenter.RenderCount;
            var boxBefore = presenter.RenderCount;
            var sampledBefore = sampledPresenter.RenderCount;
            foreach (var color in new[] { Color.Red, Color.Blue, Color.Gold, Color.Magenta })
            {
                box.Ink = color;
                D3D_V5Presentation.RequestRenderBatched(box);
                D3D_V5Presentation.FlushPendingFrame();
            }
            Require(presenter.RenderCount == boxBefore && !presenter.PendingDamage.IsEmpty,
                "A minimized owner without consumers recorded intermediate content or lost damage.");

            // Register a sampled region directly so the test does not depend on where Windows positions a minimized HWND.
            D3D12_BackgroundDependencies.Sample(other, sampled, D3D12_BackgroundDependencies.NextFrame(),
                sampled.ClientRectangle, Point.Empty, true);
            sampled.Ink = Color.Cyan;
            D3D_V5Presentation.RequestRenderBatched(sampled);
            other.Ink = Color.Lime;
            D3D_V5Presentation.RequestRenderBatched(other);
            D3D_V5Presentation.FlushPendingFrame();
            Require(sampledPresenter.RenderCount > sampledBefore, "A minimized source with a visible consumer stopped recording.");
            TabBackdropRegressionTests.ExpectPixel(sampled, sampled.Width / 2, sampled.Height / 2, Color.Cyan);
            Require(atlas.ForcePresentBusyCount == 1 && atlas.HasPublicationFor(sampledPresenter),
                "A minimized Atlas reached Present or lost its pending state.");
            Pump(() => otherPresenter.RenderCount > otherBefore && Published(other, backend), "independent Atlas publication");
            Require(atlas.ForcePresentBusyCount == 1, "An unrelated host caused the minimized Atlas to present.");

            var entry = retries[atlas] ?? throw new InvalidOperationException("Missing minimized Atlas retry.");
            Require((long)entry.GetType().GetField("Due")!.GetValue(entry)! == long.MaxValue,
                "A minimized Atlas kept a periodic presentation retry.");
            atlas.ForcePresentBusyCount = 0;
            host.WindowState = FormWindowState.Normal;
            Pump(() => presenter.RenderCount > boxBefore && presenter.PendingDamage.IsEmpty && Published(box, backend),
                "restored Atlas publication with the deferred owner's latest content");
            TabBackdropRegressionTests.ExpectPixel(box, box.Width / 2, box.Height / 2, Color.Magenta);
            TabBackdropRegressionTests.ExpectPixel(other, other.Width / 2, other.Height / 2, Color.Lime);

            host.WindowState = FormWindowState.Minimized;
            boxBefore = presenter.RenderCount;
            box.Ink = Color.Orange;
            D3D_V5Presentation.RequestRenderBatched(box);
            D3D_V5Presentation.FlushPendingFrame();
            Require(presenter.RenderCount == boxBefore && atlas.HasDeferredRecordings && !atlas.HasPendingPublication && !retries.Contains(atlas),
                "A recording-only pause must not depend on an existing Atlas publication retry.");
            host.WindowState = FormWindowState.Normal;
            Pump(() => presenter.RenderCount > boxBefore && presenter.PendingDamage.IsEmpty && Published(box, backend),
                "restored recording without a prior Atlas publication retry");
            TabBackdropRegressionTests.ExpectPixel(box, box.Width / 2, box.Height / 2, Color.Orange);
        }
        finally { atlas.ForcePresentBusyCount = 0; }
        Console.WriteLine("DX12: minimized owner deferred recording, sampled source stayed current, and restore published the latest pixels.");
    }

    internal static void RunScrollPresentBusy(bool atlasFence = false)
    {
        const RenderBackend backend = RenderBackend.Direct3D12;
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
        using var host = RenderingRegression.Host();
        using var box = new ModernTextBox
        {
            Bounds = new Rectangle(0, 0, 220, 100), MultiLine = true, AllowSmoothScroll = true,
            BackColor1 = Color.Black, CaretColor = Color.Transparent,
            Text = string.Join('\n', Enumerable.Range(0, 200).Select(i => $"Row {i:D3}"))
        };
        using var neighbor = new BusySurface { Bounds = new Rectangle(240, 0, 40, 40), Ink = Color.Black };
        host.Controls.AddRange([box, neighbor]);
        host.Show();
        Pump(() => Published(box, backend) && Published(neighbor, backend), "scroll Present setup");
        var presenter = D3D12StartupDispatch.FindPresenter(box);
        var other = D3D12StartupDispatch.FindPresenter(neighbor);
        var atlas = presenter.Atlas;
        var manager = D3D12StartupDispatch.CurrentGroup;
        var retries = (System.Collections.IDictionary)typeof(D3D12StartupDispatch)
            .GetField("atlasRetries", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var ownerRetries = (System.Collections.IDictionary)typeof(D3D12StartupDispatch)
            .GetField("ownerRetries", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var offset = typeof(ModernTextBox).GetField("_scrollPixelOffset", instance)!;
        var setScroll = typeof(ModernTextBox).GetMethod("SetScrollPixelOffset", instance)!;
        var sampleScroll = typeof(ModernTextBox).GetMethod("ScrollAnimationTick", instance)!;
        var prefetch = typeof(ModernTextBox).GetMethod("PrepareScrollAfterFrame", instance)!;

        void SetDue(System.Collections.IDictionary table, object key, long due)
        {
            var entry = table[key] ?? throw new InvalidOperationException("Missing pending retry.");
            entry.GetType().GetField("Due")!.SetValue(entry, due);
            table[key] = entry;
        }

        void FlushBox()
        {
            D3D_V5Presentation.RequestRenderBatched(box);
            D3D_V5Presentation.FlushPendingFrame();
        }

        Require(manager.WaitForIdle(TimeSpan.FromSeconds(3)), "Initial scroll Present did not settle.");
        var before = presenter.RenderCount;
        var prefetchBefore = box.PreparedScrollRowsQueued;
        using var gate = atlasFence ? manager.Device.CreateFence(0, FenceFlags.None) : null;
        atlas.ForcePresentBusyCount = atlasFence ? 1 : 2;
        try
        {
            if (gate is not null)
            {
                manager.DirectQueue.Wait(gate, 1).CheckError();
                var fences = (long[])typeof(D3D12_WindowAtlas).GetField("fences", instance)!.GetValue(atlas)!;
                Array.Fill(fences, manager.Signal());
            }
            setScroll.Invoke(box, [500f, true, false]);
            sampleScroll.Invoke(box, [null, EventArgs.Empty]);
            FlushBox();
            Require(presenter.RenderCount == before + 1 && atlas.ForcePresentBusyCount == 1,
                "Did not create a staged scroll frame with publication blocked.");
            Require(atlas.HasPublicationFor(presenter), "Missing staged textbox frame.");
            prefetch.Invoke(box, [1]);
            Require(box.PreparedScrollRowsQueued == prefetchBefore, "A staged, unpublished scroll frame admitted glyph prefetch.");
            SetDue(retries, atlas, long.MaxValue);
            var otherRevision = other.RenderCount;
            neighbor.Ink = Color.Lime;
            D3D_V5Presentation.RequestRenderBatched(neighbor);
            for (var i = 1; i <= 8; i++)
            {
                offset.SetValue(box, 120f + i * 10);
                FlushBox();
            }
            Require(presenter.RenderCount == before + 1 && !presenter.PendingDamage.IsEmpty,
                $"Busy Atlas allowed {presenter.RenderCount - before - 1} superseded scroll recordings or lost damage.");
            Require(other.RenderCount == otherRevision + 1 && atlas.ForcePresentBusyCount == 1,
                "The scroll deferral blocked a neighbor or retried Present early.");
            setScroll.Invoke(box, [200f, false, false]);
            atlas.ForcePresentBusyCount = 0;
            SetDue(retries, atlas, 0);
            SetDue(ownerRetries, box, 0);
            gate?.Signal(1);
            Require(manager.WaitForIdle(TimeSpan.FromSeconds(3)), "Busy Present inputs did not settle.");
            D3D_V5Presentation.FlushPendingFrame(retryDx12Atlas: true);
            Pump(() => presenter.RenderCount == before + 2 && presenter.PendingDamage.IsEmpty && Published(box, backend),
                "latest deferred scroll frame");
            var latest = TabBackdropRegressionTests.ReadDx12Pixels(box, box.ClientRectangle);
            D3D_V5Presentation.RequestRender(box);
            Pump(() => presenter.RenderCount > before + 2 && Published(box, backend), "explicit scroll reference frame");
            Require(latest.AsSpan().SequenceEqual(TabBackdropRegressionTests.ReadDx12Pixels(box, box.ClientRectangle)),
                "The deferred scroll frame did not contain the latest viewport.");

            Require(manager.WaitForIdle(TimeSpan.FromSeconds(3)), "Explicit refresh setup did not settle.");
            atlas.ForcePresentBusyCount = 1;
            setScroll.Invoke(box, [650f, true, false]);
            sampleScroll.Invoke(box, [null, EventArgs.Empty]);
            FlushBox();
            SetDue(retries, atlas, long.MaxValue);
            var stagedRevision = presenter.RenderCount;
            offset.SetValue(box, 250f);
            FlushBox();
            Require(ownerRetries.Contains(box) && presenter.RenderCount == stagedRevision,
                "A new scroll frame was not deferred before the explicit refresh.");
            prefetch.Invoke(box, [1]);
            Require(box.PreparedScrollRowsQueued == prefetchBefore, "A deferred scroll frame admitted glyph prefetch.");
            D3D_V5Presentation.RequestRender(box);
            Require(presenter.RenderCount == stagedRevision + 1 && presenter.PendingDamage.IsEmpty && !ownerRetries.Contains(box),
                "Explicit refresh did not bypass the deferred scroll recording.");
            Require(!atlas.HasPublicationFor(presenter), "The refreshed scroll frame did not publish.");
            // Stage only the neighbor: its pending publication must not block the textbox's prefetch.
            atlas.Stage(other, neighbor.ClientRectangle);
            prefetch.Invoke(box, [1]);
            Require(box.PreparedScrollRowsQueued > prefetchBefore, "Glyph prefetch did not resume for a published textbox frame.");
            setScroll.Invoke(box, [250f, false, false]);
            D3D12StartupDispatch.BeginBatch();
            D3D12StartupDispatch.EndBatch();
            Pump(() => Published(box, backend), "explicit refresh after busy Present");
        }
        finally { atlas.ForcePresentBusyCount = 0; gate?.Signal(1); }
        Console.WriteLine($"DX12 {(atlasFence ? "busy Atlas fence" : "busy Present")}: eight scroll updates coalesced into one retry; neighbor rendered, latest pixels matched, and explicit refresh bypassed deferral.");
    }

    private static void VerifyBusyPresentDamage()
    {
        using var host = RenderingRegression.Host();
        using var first = new BusySurface { Bounds = new Rectangle(0, 0, 48, 36), Ink = Color.Maroon };
        using var second = new BusySurface { Bounds = new Rectangle(80, 0, 48, 36), Ink = Color.Navy };
        host.Controls.AddRange([first, second]);
        host.Show();
        Pump(() => Published(first, RenderBackend.Direct3D12) && Published(second, RenderBackend.Direct3D12), "first dual-slot frame");
        var atlas = D3D12StartupDispatch.FindPresenter(first).Atlas;
        var manager = D3D12StartupDispatch.CurrentGroup;
        var copied = new List<int>();
        Vortice.RawRect[] all = [];
        byte[]? before = null, after = null;
        int rowWidth = 0;
        const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
        var parameters = typeof(D3D12_WindowAtlas).GetField("preparedParameters", fields)!;
        var retries = (System.Collections.IDictionary)typeof(D3D12StartupDispatch)
            .GetField("atlasRetries", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        var noWait = false;
        atlas.CopyProbe = (texture, rectangles) =>
        {
            copied.Add(rectangles.Length);
            rowWidth = (int)texture.Description.Width;
            var read = TabBackdropRegressionTests.ReadDx12Texture(texture,
                new Rectangle(0, 0, rowWidth, (int)texture.Description.Height), ResourceStates.Present);
            if (copied.Count == 1) { all = rectangles; before = read; }
            else after = read;
        };
        atlas.ForcePresentBusyCount = 4;
        try
        {
            Require(manager.WaitForIdle(TimeSpan.FromSeconds(3)), "Initial Atlas work did not finish.");
            first.Ink = Color.Red;
            second.Ink = Color.Lime;
            D3D_V5Presentation.RequestRenderBatched(first);
            D3D_V5Presentation.RequestRenderBatched(second);
            D3D_V5Presentation.FlushPendingFrame();
            Require(copied.SequenceEqual([2]) && atlas.HasPendingPublication, "The first forced busy Present did not retain both copies.");
            for (var i = 0; i < 2; i++)
            {
                Require(!atlas.Flush(ref noWait) && noWait && copied.Count == 1,
                    "Retrying the same busy Present recorded a duplicate copy.");
            }

            first.Ink = Color.Magenta;
            SetDue(long.MaxValue);
            D3D_V5Presentation.RequestRenderBatched(first);
            D3D_V5Presentation.FlushPendingFrame();
            Require(copied.SequenceEqual([2]) && atlas.ForcePresentBusyCount == 1,
                "A new render batch retried Present before the busy deadline.");
            SetDue(0);
            D3D_V5Presentation.FlushPendingFrame(retryDx12Atlas: true);
            Require(copied.SequenceEqual([2, 1]), "New damage should recopy only the changed slot.");
            Require(((Vortice.DXGI.PresentParameters)parameters.GetValue(atlas)!).DirtyRectangles.Length == 2,
                "Present must include both the retained and the newly copied damage.");
            Require(before is not null && after is not null && all.Length == 2, "Missing swap-chain readback.");
            uint Pixel(byte[] image, Vortice.RawRect r) => BitConverter.ToUInt32(image, (r.Top * rowWidth + r.Left) * 4);
            var oldColors = all.Select(r => Pixel(before!, r)).Order().ToArray();
            var newColors = all.Select(r => Pixel(after!, r)).Order().ToArray();
            Require(oldColors.SequenceEqual(new[] { (uint)Color.Red.ToArgb(), (uint)Color.Lime.ToArgb() }.Order()) &&
                newColors.SequenceEqual(new[] { (uint)Color.Magenta.ToArgb(), (uint)Color.Lime.ToArgb() }.Order()),
                "The prepared buffer lost unchanged pixels or failed to copy latest content.");
            SetDue(0);
            D3D_V5Presentation.FlushPendingFrame(retryDx12Atlas: true);
            Pump(() => !atlas.HasPendingPublication, "busy Present recovery");
            Require(copied.SequenceEqual([2, 1]), "Successful retry rerecorded the prepared buffer.");
        }
        finally { atlas.ForcePresentBusyCount = 0; atlas.CopyProbe = null; }
        Console.WriteLine("DX12 busy Present: fresh batches respect retry deadline, an empty animation tick can retry, and retained damage is preserved.");

        void SetDue(long due)
        {
            var state = retries[atlas] ?? throw new InvalidOperationException("Atlas was not scheduled for a retry.");
            state.GetType().GetField("Due")!.SetValue(state, due);
            retries[atlas] = state;
        }
    }

    private sealed class BusySurface : Control, V5_IGpuPresentationSource, D3D_IGpuRenderable, ID3D12Renderable, D3D_IBackgroundOpacitySource
    {
        internal Color Ink;
        public bool IsBackgroundOpaque => true;
        public void RenderGpu(D3D_PaintContext context) => context.FillRectangle(ClientRectangle, Ink);
        public void RenderGpu12(D3D12_PaintContext context) => context.FillRectangle(ClientRectangle, Ink);
        protected override void OnPaint(PaintEventArgs e) => D3D_PaintBridge.PaintRenderable(e, this, this);
        protected override void OnPaintBackground(PaintEventArgs e) { }
    }

    internal static byte[] Read(Control control, Rectangle region, RenderBackend backend)
    {
        if (backend == RenderBackend.Direct3D12) return TabBackdropRegressionTests.ReadDx12Pixels(control, region);
        byte[]? data = null;
        var presenter = D3D_V5Presentation.GetPresenterForDiagnostics(control);
        presenter.SurfaceProbe = (context, bitmap, updated) => data = RenderingRegression.Read(context, bitmap,
            new Rectangle(updated.X + region.X, updated.Y + region.Y, region.Width, region.Height));
        try { D3D_V5Presentation.RequestRender(control); }
        finally { presenter.SurfaceProbe = null; }
        return data ?? throw new InvalidOperationException("Composition readback was not reached.");
    }

    private static bool Published(Control control, RenderBackend backend) => D3D_V5Presentation.HasPublishedFrame(control, backend) &&
        (backend != RenderBackend.Direct3D12 || D3D12StartupDispatch.FindPresenter(control).Atlas?.HasPendingPublication == false);

    private static void Pump(Func<bool> ready, string reason)
    {
        var timer = Stopwatch.StartNew();
        while (!ready() && timer.ElapsedMilliseconds < 5000) { Application.DoEvents(); Thread.Sleep(1); }
        Require(ready(), $"Timed out waiting for {reason}: {GlobalOptions.BackendStartupError}");
    }

    private static void Require(bool condition, string message) => RenderingRegression.Require(condition, message);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SendMessage(nint hwnd, uint message, nint wParam, nint lParam);
}
