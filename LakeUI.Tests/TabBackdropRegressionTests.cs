using System.Diagnostics;
using LakeUI;
using Vortice.Direct3D12;
using Vortice.DXGI;

internal static class TabBackdropRegressionTests
{
    internal static void Run(string backend)
    {
        var previousSsaa = GlobalOptions.GlobalSSAA;
        GlobalOptions.GlobalSSAA = GlobalOptions.SuperSamplingScaleEnum.OFF;
        try
        {
            RunScoped(backend);
        }
        finally
        {
            GlobalOptions.GlobalSSAA = previousSsaa;
        }
    }

    private static void RunScoped(string backend)
    {
        var selected = backend switch
        {
            "DX11" => RenderBackend.Direct3D11,
            "DX12" => RenderBackend.Direct3D12,
            _ => throw new ArgumentException($"Unknown test backend: {backend}")
        };
        GlobalOptions.SetRenderBackendAsync(selected).GetAwaiter().GetResult();
        CheckForwardedBackground(selected);
        if (selected == RenderBackend.Direct3D12)
        {
            CheckPanelOverlay();
            CheckHostParking();
            CheckInheritedPopup();
            CheckParkedView();
            CheckSharedContent(true);
            CheckSharedContent(false);
            CheckBackgroundMapping();
            CheckAttachedWindowBackground();
            CheckBackgroundBeforeCommit();
        }
        CheckBoundPages(selected, vertical: true);
        CheckBoundPages(selected, vertical: false);
        Console.WriteLine($"Bound-page reuse and background regression ({backend}) passed.");
    }

    private static void CheckHostParking()
    {
        using var form = RenderingRegression.Host();
        using var chrome = new ThisIsYourWindow { ShowAnimation = ThisIsYourWindow.WindowShowAnimationMode.None };
        using var tabs = new ModernTabListControl { Bounds = new Rectangle(3, 40, 280, 150), TabStripWidth = 80 };
        using var page = new Surface { Fill = Color.DarkOrange };
        form.Controls.Add(tabs);
        tabs.Items.Add(new ModernTabListControl.ModernTabPage { Text = "Retained", BoundControl = page });
        tabs.RefreshItems();
        tabs.SelectedIndex = 0;
        chrome.Attach(form);
        form.Show();
        Drain();
        var hwnd = form.Handle;
        var caption = form.Controls.OfType<ThisIsYourWindow.ChromeOverlayControl>().First(c => c.Visible);
        var budget = GlobalOptions.GpuCacheBudgetBytes;
        try
        {
            foreach (var limit in new[] { budget, 0L })
            {
                GlobalOptions.GpuCacheBudgetBytes = limit;
                var groups = new Control[] { caption, tabs, page }.Select(c => D3D12StartupDispatch.FindPresenter(c).Atlas).ToArray();
                RenderingRegression.Require(groups.Distinct().Count() == 3, "Expected separate chrome, strip and page chains.");
                form.Hide();
                Drain();
                RenderingRegression.Require(groups.All(a => a.Count == 0 && !a.HasPendingPublication) && form.IsHandleCreated && form.Handle == hwnd,
                    "Hiding a top-level form must detach all groups without destroying the HWND.");
                if (limit == 0)
                    RenderingRegression.Require(D3D12StartupDispatch.FindPresenter(page) == null, "Zero budget kept a hidden popup texture.");
                else
                    RenderingRegression.Require(D3D12StartupDispatch.FindPresenter(page) is { Atlas: null, RetainedContent: not null },
                        "A reusable popup should keep its budgeted snapshot.");
                page.Fill = limit == 0 ? Color.Indigo : Color.Cyan;
                D3D_V5Presentation.RequestRenderBatched(page);
                form.Show();
                Drain();
                RequireFrame(page, RenderBackend.Direct3D12);
                RequireFrame(caption, RenderBackend.Direct3D12);
                ExpectPixel(page, 4, 4, page.Fill);
            }
        }
        finally { GlobalOptions.GpuCacheBudgetBytes = budget; }
    }

    private static void CheckInheritedPopup()
    {
        using var host = RenderingRegression.Host();
        host.BackColor = Color.Navy;
        using var source = new Surface { Bounds = new Rectangle(0, 0, 170, 95) };
        using var view = new ModernPanel { Bounds = new Rectangle(2, 3, 120, 65), BackColor = Color.Transparent, BackColor1 = Color.Transparent, BorderSize = 0 };
        using var child = new Surface { Bounds = new Rectangle(1, 1, 60, 32) };
        host.Controls.Add(source);
        source.Controls.Add(view);
        view.Controls.Add(child);
        host.Show();
        Drain();
        ExpectPixel(child, 5, 5, Color.Navy);
        var before = (source.DrawCount, child.DrawCount);
        host.Hide();
        Drain();
        host.Show();
        Drain();
        RequireFrame(child, RenderBackend.Direct3D12);
        RenderingRegression.Require((source.DrawCount, child.DrawCount) == before,
            "A static host reveal unnecessarily invalidated inherited content.");
        host.Hide();
        host.BackColor = Color.Orange;
        host.Show();
        Drain();
        ExpectPixel(child, 5, 5, Color.Orange);
    }

    private static void CheckParkedView()
    {
        using var form = RenderingRegression.Host();
        using var tabs = new ModernTabControl { Dock = DockStyle.Fill };
        using var page = new Surface { Fill = Color.Navy };
        using var other = new Surface { Fill = Color.Green };
        using var view = new ModernPanel { Bounds = new Rectangle(3, 4, 120, 60), BackColor = Color.Transparent, BackColor1 = Color.Transparent, BorderSize = 0 };
        using var child = new Surface { Bounds = new Rectangle(1, 1, 40, 30) };
        form.Controls.Add(tabs);
        page.Controls.Add(view);
        view.Controls.Add(child);
        tabs.Items.Add(new ModernTabControl.ModernTab { Text = "View", BoundControl = page });
        tabs.Items.Add(new ModernTabControl.ModernTab { Text = "Other", BoundControl = other });
        tabs.RefreshItems();
        tabs.SelectedIndex = 0;
        form.Show();
        Drain();
        ExpectPixel(child, 4, 4, Color.Navy);
        var original = D3D12StartupDispatch.FindPresenter(child).RetainedContent.NativePointer;
        var draws = child.DrawCount;
        tabs.SelectedIndex = 1;
        Drain();
        RenderingRegression.Require(D3D12StartupDispatch.FindPresenter(view) is { Atlas: null, RetainedContent: null },
            "Parking a shared view must release its reference to the producer.");
        tabs.SelectedIndex = 0;
        Drain();
        RenderingRegression.Require(child.DrawCount == draws && D3D12StartupDispatch.FindPresenter(child).RetainedContent.NativePointer == original,
            "Rebinding a clean view should not repaint its descendants.");
        tabs.SelectedIndex = 1;
        page.Fill = Color.Gold;
        D3D_V5Presentation.RequestRenderBatched(page);
        tabs.SelectedIndex = 0;
        Drain();
        ExpectPixel(child, 4, 4, Color.Gold);
        tabs.SelectedIndex = 1;
        view.OverlayColor = Color.FromArgb(128, Color.Blue);
        tabs.SelectedIndex = 0;
        Drain();
        RenderingRegression.Require(ReadDx12Pixels(child, new Rectangle(4, 4, 1, 1))[0] > 100,
            "An overlay change while parked must invalidate inherited pixels.");
    }

    private static void CheckPanelOverlay()
    {
        using var host = RenderingRegression.Host();
        using var source = new Surface { Bounds = new Rectangle(0, 0, 180, 125), Fill = Color.FromArgb(90, 136, 215) };
        using var panel = new ModernPanel { Bounds = new Rectangle(18, 11, 98, 62), BorderSize = 0,
            BackColor = Color.Transparent, BackColor1 = Color.Transparent, BorderRadius = 12 };
        using var child = new Surface { Dock = DockStyle.Fill };
        panel.Controls.Add(child);
        source.Controls.Add(panel);
        host.Controls.Add(source);
        host.Show();
        Drain();
        var p = D3D12StartupDispatch.FindPresenter(panel)!;
        var parent = D3D12StartupDispatch.FindPresenter(source)!;
        var atlas = p.Atlas;
        RenderingRegression.Require(p.ViewParent == parent && atlas.GetSlotBounds(parent).Contains(atlas.GetSlotBounds(p)),
            "Transparent ModernPanel should share its parent's pixels and atlas slot.");
        var tint = Color.FromArgb(125, 79, 21, 61);
        panel.BackgroundSource = source; // Reference path: render a real surface.
        panel.OverlayColor = tint;
        Drain();
        RenderingRegression.Require(p.ViewParent == null, "Explicit source must use its own surface.");
        var expected = ReadDx12Pixels(panel, panel.ClientRectangle);
        byte[]? captured = null;
        atlas.CopyProbe = (texture, regions) =>
        {
            var bounds = atlas.GetSlotBounds(p);
            if (p.ViewParent != null && regions.Any(r => r.Left == bounds.Left && r.Top == bounds.Top))
                captured = ReadDx12Texture(texture, bounds, ResourceStates.Present);
        };
        try
        {
            panel.BackgroundSource = null;
            D3D_V5Presentation.RequestRender(panel);
            Drain();
        }
        finally { atlas.CopyProbe = null; }
        RenderingRegression.Require(p.ViewParent == parent && !atlas.GetSlotBounds(parent).IntersectsWith(atlas.GetSlotBounds(p)),
            "Tinted panels must use an independent output region, not an independent source texture.");
        RenderingRegression.Require(captured != null && captured.AsSpan().SequenceEqual(expected), "Tinted atlas differs from reference pixels.");
        var actual = ReadDx12Pixels(child, child.ClientRectangle);
        RenderingRegression.Require(actual.AsSpan().SequenceEqual(RenderingRegression.Crop(expected, panel.Width, child.Bounds)), "Inherited tint differs from reference pixels.");
        source.UpdatePatch(new Rectangle(34, 28, 28, 20), Color.Red);
        Drain();
        var updated = ReadDx12Pixels(child, child.ClientRectangle);
        RenderingRegression.Require(!updated.AsSpan().SequenceEqual(actual), "Source damage did not propagate through the tint.");
        panel.OverlayColor = Color.Transparent;
        Drain();
        ExpectPixel(child, 25, 25, Color.Red);
        panel.BorderSize = 2;
        Drain();
        RenderingRegression.Require(p.ViewParent == null, "Adding a border must restore independent rendering.");
        panel.BorderSize = 0;
        panel.Left = 64;
        Drain();
        ExpectPixel(child, 25, 25, source.Fill);
        panel.Left = 100;
        Drain();
        RenderingRegression.Require(p.ViewParent == null, "Out-of-bounds panels cannot share partial crops.");
    }

    private static void CheckSharedContent(bool vertical)
    {
        using var host = RenderingRegression.Host();
        using Control tabs = vertical ? new ModernTabListControl { TabStripWidth = 85 } : new ModernTabControl();
        using var page = new Surface { Fill = Color.Transparent };
        tabs.BackColor = Color.Navy;
        tabs.Dock = DockStyle.Fill;
        host.Controls.Add(tabs);
        void SetContent(Color color)
        {
            if (tabs is ModernTabListControl list) list.ContentBackColor = color;
            else ((ModernTabControl)tabs).ContentBackColor = color;
        }
        SetContent(Color.Transparent);
        if (tabs is ModernTabListControl list)
        {
            list.Items.Add(new ModernTabListControl.ModernTabPage { Text = "A", BoundControl = page });
            list.RefreshItems();
            list.SelectedIndex = 0;
        }
        else
        {
            var strip = (ModernTabControl)tabs;
            strip.Items.Add(new ModernTabControl.ModernTab { Text = "A", BoundControl = page });
            strip.RefreshItems();
            strip.SelectedIndex = 0;
        }
        host.Show();
        Drain();
        var panel = page.Parent!;
        void Check(bool shared, Color color)
        {
            Drain();
            RequireFrame(panel, RenderBackend.Direct3D12);
            var parent = D3D12StartupDispatch.FindPresenter(tabs)!;
            var child = D3D12StartupDispatch.FindPresenter(panel)!;
            RenderingRegression.Require((child.ViewParent == parent) == shared &&
                (parent.RetainedContent.NativePointer == child.RetainedContent.NativePointer) == shared,
                $"{tabs.GetType().Name}: incorrect content sharing, expected {shared}.");
            if (shared)
            {
                var relative = tabs.PointToClient(panel.PointToScreen(Point.Empty));
                RenderingRegression.Require(child.ViewOffset == relative && relative != Point.Empty, "Missing tab strip offset.");
                var atlas = parent.Atlas;
                var parentBounds = atlas.GetSlotBounds(parent);
                var viewBounds = atlas.GetSlotBounds(child);
                relative.Offset(parentBounds.Location);
                RenderingRegression.Require(viewBounds == new Rectangle(relative, panel.ClientSize) && parentBounds.Contains(viewBounds),
                    "The child HWND must sample the producer's atlas rectangle.");
            }
            ExpectPixel(page, 12, 14, color);
        }
        Check(true, Color.Navy);
        host.ClientSize = new Size(host.ClientSize.Width + 51, host.ClientSize.Height + 20);
        tabs.BackColor = Color.Green;
        D3D_V5Presentation.RequestRender(tabs);
        Check(true, Color.Green);
        SetContent(Color.Orange);
        Check(false, Color.Orange);
        SetContent(Color.Transparent);
        Check(true, Color.Green);
        host.BackColor = Color.Maroon;
        void SetSource(Control? source)
        {
            if (tabs is ModernTabListControl v) v.BackgroundSource = source;
            else ((ModernTabControl)tabs).BackgroundSource = source;
        }
        SetSource(host);
        Check(false, Color.Maroon);
        SetSource(null);
        Check(true, Color.Green);
        tabs.Hide();
        Drain();
        tabs.Show();
        Check(true, Color.Green);
        if (vertical)
        {
            foreach (var backend in new[] { RenderBackend.Direct3D11, RenderBackend.Direct3D12 })
            {
                var change = GlobalOptions.SetRenderBackendAsync(backend);
                var start = Stopwatch.GetTimestamp();
                while (!change.IsCompleted && Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(10)) Application.DoEvents();
                RenderingRegression.Require(change.IsCompletedSuccessfully && change.Result == BackendSelectionResult.Switched,
                    $"Transparent tab failed to switch to {backend}: {GlobalOptions.LastBackendSwitch?.Cause}");
                RequireFrame(page, backend);
            }
            Check(true, Color.Green);
        }
    }

    private static void CheckBoundPages(RenderBackend backend, bool vertical)
    {
        using var host = RenderingRegression.Host();
        using var first = new Form { BackColor = Color.Navy };
        using var second = new Form { BackColor = Color.Maroon };
        using var firstLayer = new ModernPanel
        {
            Dock = DockStyle.Fill, BackColor = Color.Transparent, BackColor1 = Color.Transparent,
            TransparentRenderMode = ModernPanel.TransparentRenderModeEnum.SkipWhenFullyTransparent
        };
        using var firstChild = new Surface { Bounds = new Rectangle(4, 4, 50, 30), Fill = Color.Blue };
        using var firstPassive = new Surface { Bounds = new Rectangle(61, 4, 50, 30), Fill = Color.Green };
        using var inherited = new Surface { Bounds = new Rectangle(116, 4, 40, 30) };
        using var secondChild = new Surface { Bounds = new Rectangle(4, 4, 50, 30), Fill = Color.Red };
        using var nestedFirst = new Surface { Fill = Color.Orange };
        using var nestedSecond = new Surface { Fill = Color.Purple };
        using var nested = new ModernTabControl { Bounds = new Rectangle(4, 58, 160, 105) };
        nested.Items.Add(new ModernTabControl.ModernTab { Text = "Nested A", BoundControl = nestedFirst });
        nested.Items.Add(new ModernTabControl.ModernTab { Text = "Nested B", BoundControl = nestedSecond });
        nested.RefreshItems();
        nested.SelectedIndex = 0;
        firstLayer.Controls.Add(nested);
        firstLayer.Controls.Add(firstChild);
        firstLayer.Controls.Add(firstPassive);
        firstLayer.Controls.Add(inherited);
        first.Controls.Add(firstLayer);
        second.Controls.Add(secondChild);

        using Control tabs = vertical ? new ModernTabListControl { TabStripWidth = 90 } : new ModernTabControl();
        tabs.Dock = DockStyle.Fill;
        host.Controls.Add(tabs);
        Action<int> select;
        if (tabs is ModernTabListControl list)
        {
            list.Items.Add(new ModernTabListControl.ModernTabPage { Text = "First", BoundControl = first });
            list.Items.Add(new ModernTabListControl.ModernTabPage { Text = "Second", BoundControl = second });
            list.RefreshItems();
            select = index => list.SelectedIndex = index;
        }
        else
        {
            var strip = (ModernTabControl)tabs;
            strip.Items.Add(new ModernTabControl.ModernTab { Text = "First", BoundControl = first });
            strip.Items.Add(new ModernTabControl.ModernTab { Text = "Second", BoundControl = second });
            strip.RefreshItems();
            select = index => strip.SelectedIndex = index;
        }

        using var chrome = vertical && backend == RenderBackend.Direct3D12
            ? new ThisIsYourWindow { ShowAnimation = ThisIsYourWindow.WindowShowAnimationMode.None } : null;
        chrome?.Attach(host);
        select(0);
        host.Show();
        Drain();
        RequireFrame(firstChild, backend);
        RequireFrame(nestedFirst, backend);
        select(1);
        RequireFrame(secondChild, backend);
        Drain();
        var expected = (firstChild.DrawCount, firstPassive.DrawCount, secondChild.DrawCount, inherited.DrawCount, nestedFirst.DrawCount);
        for (var i = 0; i < 3; i++)
        {
            select(0);
            RequireFrame(firstChild, backend);
            Drain();
            select(1);
            RequireFrame(secondChild, backend);
            Drain();
        }
        var actual = (firstChild.DrawCount, firstPassive.DrawCount, secondChild.DrawCount, inherited.DrawCount, nestedFirst.DrawCount);
        RenderingRegression.Require(actual == expected,
            $"{tabs.GetType().Name} ({backend}) redrew unchanged pages: {expected} -> {actual}.");

        if (backend == RenderBackend.Direct3D12)
        {
            RenderingRegression.Require(D3D12StartupDispatch.FindPresenter(firstChild) is { Atlas: null, RetainedContent: not null },
                "A hidden bound page should retain just a texture, not an active atlas slot.");
            first.BackColor = Color.Purple;
        }
        firstChild.Fill = Color.Yellow;
        D3D_InvalidationRouter.RequestRender(firstChild, firstChild.ClientRectangle);
        Drain();
        RenderingRegression.Require(firstChild.DrawCount == expected.Item1, "Hidden controls should not run their renderer.");
        select(0);
        RequireFrame(firstChild, backend);
        Drain();
        RenderingRegression.Require(firstChild.DrawCount == expected.Item1 + 1 && firstPassive.DrawCount == expected.Item2,
            "A real hidden-page change must be rendered on reveal without redrawing other controls.");
        if (backend == RenderBackend.Direct3D12)
        {
            ExpectPixel(firstChild, 5, 5, Color.Yellow);
            ExpectPixel(inherited, 5, 5, Color.Purple);
            RenderingRegression.Require(inherited.DrawCount == expected.Item4 + 1, "Only consumers of the changed background should redraw.");
        }

        // A full native exposure of a clean surface is not a logical paint request.
        var beforeExposure = firstChild.DrawCount;
        host.Invalidate();
        firstChild.Update();
        Drain();
        RenderingRegression.Require(firstChild.DrawCount == beforeExposure, "Host exposure must not dirty an unchanged child surface.");

        if (backend == RenderBackend.Direct3D12 && vertical)
        {
            select(1);
            Drain();
            var parked = D3D12StartupDispatch.FindPresenter(firstChild);
            RenderingRegression.Require(parked is { Atlas: null, RetainedContent: not null }, "The hidden page must retain its snapshot.");
            var hiddenAt = System.Diagnostics.Stopwatch.StartNew();
            while (hiddenAt.ElapsedMilliseconds < 5200)
            {
                Application.DoEvents();
                Thread.Sleep(15);
            }
            RenderingRegression.Require(ReferenceEquals(parked, D3D12StartupDispatch.FindPresenter(firstChild)),
                "A hidden snapshot must survive the former timeout while the global budget allows it.");
            var drawsBeforeReveal = firstChild.DrawCount;
            select(0);
            RequireFrame(firstChild, backend);
            Drain();
            RenderingRegression.Require(firstChild.DrawCount == drawsBeforeReveal, "The retained snapshot must publish without rerendering.");

            var originalBudget = GlobalOptions.GpuCacheBudgetBytes;
            try
            {
                GlobalOptions.GpuCacheBudgetBytes = 0;
                var outer = D3D12StartupDispatch.FindPresenter(tabs);
                var inner = D3D12StartupDispatch.FindPresenter(nested);
                var outerAtlas = outer.Atlas;
                var innerAtlas = inner.Atlas;
                var outerBounds = outerAtlas.GetSlotBounds(outer);
                var innerBounds = innerAtlas.GetSlotBounds(inner);
                var leafAtlas = D3D12StartupDispatch.FindPresenter(nestedFirst).Atlas;
                using var detail = new Surface { Bounds = new Rectangle(1, 1, 117, 66), Fill = Color.Coral };
                nestedSecond.Controls.Add(detail);
                nested.SelectedIndex = 1;
                Drain();
                RequireFrame(detail, backend);
                var detailAtlas = D3D12StartupDispatch.FindPresenter(detail).Atlas;
                RenderingRegression.Require(outer.Atlas == outerAtlas && inner.Atlas == innerAtlas && outerAtlas != innerAtlas &&
                    innerAtlas != detailAtlas && outerAtlas != detailAtlas && leafAtlas != detailAtlas &&
                    outerAtlas.GetSlotBounds(outer) == outerBounds && innerAtlas.GetSlotBounds(inner) == innerBounds,
                    $"Nested page switch disturbed ancestor atlases: outer moved={outerAtlas.GetSlotBounds(outer) != outerBounds}, " +
                    $"inner moved={innerAtlas.GetSlotBounds(inner) != innerBounds}, shared={innerAtlas == detailAtlas}.");
                RenderingRegression.Require(D3D12StartupDispatch.FindPresenter(nestedFirst) is null && leafAtlas.Count == 0,
                    "Evicted nested pages must not keep presentation slots alive.");
                ExpectPixel(detail, 5, 5, Color.Coral);
                nested.SelectedIndex = 0;
                Drain();
                RequireFrame(nestedFirst, backend);
                ExpectPixel(nestedFirst, 5, 5, Color.Orange);
                var overlays = host.Controls.OfType<ThisIsYourWindow.ChromeOverlayControl>().Where(c => c.Visible).ToArray();
                var caption = overlays.First();
                var frame = D3D12StartupDispatch.FindPresenter(caption);
                var frameAtlas = frame.Atlas;
                var original = frameAtlas.GetSlotBounds(frame);
                var oldPageAtlas = D3D12StartupDispatch.FindPresenter(firstChild).Atlas;
                select(1);
                Drain();
                RequireFrame(caption, backend);
                RequireFrame(tabs, backend);
                var pageAtlas = D3D12StartupDispatch.FindPresenter(secondChild).Atlas;
                RenderingRegression.Require(frameAtlas.GetSlotBounds(frame) == original && frameAtlas != outerAtlas &&
                    overlays.All(c => D3D12StartupDispatch.FindPresenter(c).Atlas == frameAtlas),
                    "Page eviction affected window chrome.");
                RenderingRegression.Require(outer.Atlas == outerAtlas && outerAtlas.GetSlotBounds(outer) == outerBounds &&
                    pageAtlas != outerAtlas && oldPageAtlas != pageAtlas && oldPageAtlas.Count == 0,
                    "Switching the outer tab relocated its strip or retained the old page's slots.");
                RenderingRegression.Require(D3D12StartupDispatch.FindPresenter(firstChild) is null,
                    "Hidden page textures must be evictable under the GPU cache budget.");
                // Like 3FUI's statistics timer, update the title while the content chain
                // is blocked on a larger layout and another HWND is being detached.
                using var extra = new Surface { Bounds = new Rectangle(1, 1, 15, 15), Fill = Color.Green };
                second.Controls.Add(extra);
                Drain();
                RequireFrame(extra, backend);
                pageAtlas.ForcePresentBusyCount = 1000;
                try
                {
                    secondChild.Size = new Size(150, 120);
                    D3D_V5Presentation.RequestRender(secondChild);
                    Drain();
                    RenderingRegression.Require(pageAtlas.ForcePresentBusyCount < 1000 && pageAtlas.HasPendingPublication,
                        "The resized page did not reach a busy Present.");
                    extra.Hide();
                    var draws = frame.RenderCount;
                    var stripDraws = outer.RenderCount;
                    D3D_V5Presentation.RequestRender(tabs);
                    chrome!.TitleTextPrivateProtocol = "GPU 42%";
                    Drain();
                    RenderingRegression.Require(pageAtlas.HasPendingPublication && !frameAtlas.HasPendingPublication &&
                        !outerAtlas.HasPendingPublication && outer.RenderCount > stripDraws && outerAtlas.GetSlotBounds(outer) == outerBounds &&
                        frame.RenderCount > draws && frameAtlas.GetSlotBounds(frame) == original,
                        "A stalled page layout blocked or relocated the tab strip or caption.");
                }
                finally { pageAtlas.ForcePresentBusyCount = 0; }
                Drain();
                RequireFrame(secondChild, backend);
                ExpectPixel(secondChild, 140, 110, Color.Red);
                select(0);
                RequireFrame(firstChild, backend);
                Drain();
                ExpectPixel(firstChild, 5, 5, Color.Yellow);
            }
            finally { GlobalOptions.GpuCacheBudgetBytes = originalBudget; }
        }
    }

    private static void CheckForwardedBackground(RenderBackend backend)
    {
        using var host = RenderingRegression.Host();
        using var source = new Surface { Bounds = new Rectangle(0, 0, 100, 60), Fill = Color.Red };
        using var replacement = new Surface { Bounds = source.Bounds, Fill = Color.Orange };
        using var forwarder = new ModernPanel
        {
            Bounds = new Rectangle(12, 12, 45, 30), BackColor = Color.Transparent, BackColor1 = Color.Transparent,
            TransparentRenderMode = ModernPanel.TransparentRenderModeEnum.SkipWhenFullyTransparent,
            BackgroundSource = source
        };
        using var consumer = new Surface { Bounds = forwarder.Bounds, Source = forwarder };
        host.Controls.AddRange([source, replacement, forwarder, consumer]);
        host.Show();
        Drain();
        ExpectPixel(consumer, 5, 5, Color.Red, backend);
        forwarder.BackgroundSource = replacement;
        Drain();
        ExpectPixel(consumer, 5, 5, Color.Orange, backend);
    }

    private static void CheckBackgroundBeforeCommit()
    {
        using var host = RenderingRegression.Host();
        using var source = new Surface { Bounds = new Rectangle(8, 8, 70, 40), Fill = Color.DarkOrange };
        using var middle = new Surface { Bounds = source.Bounds, Source = source };
        using var consumer = new Surface { Bounds = source.Bounds, Source = middle };
        host.Show();
        using (D3D_PaintBridge.BeginRenderUpdate(host))
        {
            // Same depth, with both consumers queued before their sources.
            host.Controls.AddRange([consumer, middle, source]);
            D3D_V5Presentation.RequestRenderBatched(consumer);
            D3D_V5Presentation.RequestRenderBatched(middle);
            D3D_V5Presentation.RequestRenderBatched(source);
            D3D_RenderUpdate.AfterCommit(() => ExpectPixel(consumer, 6, 6, Color.DarkOrange));
        }
    }

    private static void CheckBackgroundMapping()
    {
        using var host = RenderingRegression.Host();
        using var other = RenderingRegression.Host();
        host.BackColor = Color.Lime;
        using var source = new Surface { Bounds = new Rectangle(20, 20, 54, 60), Fill = Color.Red };
        using var bridge = new ModernPanel
        {
            Bounds = new Rectangle(19, 15, 40, 50), BackColor = Color.Transparent, BackColor1 = Color.Transparent,
            TransparentRenderMode = ModernPanel.TransparentRenderModeEnum.SkipWhenFullyTransparent
        };
        using var consumer = new Surface
        {
            Bounds = new Rectangle(6, 25, 100, 40), Source = bridge, Offset = new Point(8, 0),
            SourceClip = new Rectangle(0, 0, 88, 40)
        };
        using var leaf = new Surface { Bounds = new Rectangle(8, 3, 84, 24) };
        using var embedded = new Form { TopLevel = false, FormBorderStyle = FormBorderStyle.None, Bounds = new Rectangle(142, 24, 75, 60), BackColor = Color.Blue };
        using var explicitForm = new ModernPanel { Bounds = new Rectangle(6, 6, 44, 30), BackColor = Color.Transparent, BackColor1 = Color.Transparent, BackgroundSource = host };
        using var nativeFormChild = new Surface { Bounds = new Rectangle(55, 6, 11, 12) };
        host.Controls.Add(consumer);
        host.Controls.Add(embedded);
        consumer.Controls.Add(leaf);
        embedded.Controls.Add(explicitForm);
        embedded.Controls.Add(nativeFormChild);
        other.Controls.Add(source);
        source.Controls.Add(bridge);
        embedded.Show();
        host.Show();
        other.Show();
        // The explicit source lives in another HWND tree and may publish after its consumers.
        Drain();
        ExpectPixel(leaf, 1, 4, Color.Lime); // outside the partial explicit source
        ExpectPixel(leaf, 15, 4, Color.Red);
        ExpectPixel(leaf, 76, 4, Color.Lime);
        ExpectPixel(explicitForm, 8, 8, Color.Lime);
        ExpectPixel(nativeFormChild, 3, 3, Color.Blue);

        host.Location = new Point(-31999, -32000);
        host.Location = new Point(-32000, -32000);
        Drain();
        ExpectPixel(leaf, 15, 4, Color.Red);
        var count = (consumer.DrawCount, leaf.DrawCount);
        source.UpdatePatch(new Rectangle(0, 50, 8, 8), Color.Fuchsia);
        Drain();
        RenderingRegression.Require((consumer.DrawCount, leaf.DrawCount) == count,
            "Damage outside the sampled region must not wake background consumers.");
        source.UpdatePatch(new Rectangle(9, 8, 12, 12), Color.Yellow);
        Drain();
        ExpectPixel(leaf, 18, 10, Color.Yellow);
        ExpectPixel(leaf, 35, 10, Color.Red);

        using var alternate = new Surface { Bounds = source.Bounds, Fill = Color.Orange };
        other.Controls.Add(alternate);
        bridge.BackgroundSource = alternate;
        Drain();
        ExpectPixel(leaf, 35, 10, Color.Orange);

        // A hidden source may still be required by a visible consumer, even at a zero cache budget.
        var originalBudget = GlobalOptions.GpuCacheBudgetBytes;
        try
        {
            GlobalOptions.GpuCacheBudgetBytes = 0;
            alternate.Hide();
            D3D_V5Presentation.ReleaseHiddenSubtreeResources(alternate);
            Drain();
            RenderingRegression.Require(D3D12StartupDispatch.FindPresenter(alternate) is { Atlas: null, RetainedContent: not null },
                "A sampled source must not be evicted when hidden.");
            alternate.UpdatePatch(new Rectangle(14, 12, 8, 8), Color.Pink);
            Drain();
            ExpectPixel(leaf, 22, 10, Color.Pink);
        }
        finally { GlobalOptions.GpuCacheBudgetBytes = originalBudget; }

        alternate.Dispose();
        Drain();
        ExpectPixel(leaf, 35, 10, Color.Red);
        host.BackColor = Color.Cyan;
        Drain();
        ExpectPixel(leaf, 1, 4, Color.Cyan);
        ExpectPixel(explicitForm, 8, 8, Color.Cyan);
        ExpectPixel(nativeFormChild, 3, 3, Color.Blue);
    }

    private static void CheckAttachedWindowBackground()
    {
        using var host = RenderingRegression.Host();
        using var image = new Bitmap(1, 1);
        using var replacement = new Bitmap(1, 1);
        image.SetPixel(0, 0, Color.Red);
        replacement.SetPixel(0, 0, Color.Blue);
        using var chrome = new ThisIsYourWindow
        {
            ShowAnimation = ThisIsYourWindow.WindowShowAnimationMode.None,
            BackdropMode = ThisIsYourWindow.BackdropModeEnum.Image, BackdropImage = image,
            BackdropTintColor = Color.Transparent, BackdropNoiseOpacity = 0, BackdropBlurPasses = 0
        };
        using var embedded = new Form { TopLevel = false, FormBorderStyle = FormBorderStyle.None, Bounds = new Rectangle(30, 60, 170, 90) };
        using var layer = new ModernPanel { Dock = DockStyle.Fill, BackColor = Color.Transparent, BackColor1 = Color.Transparent, BackgroundSource = host };
        using var child = new Surface { Bounds = new Rectangle(10, 10, 40, 30) };
        host.Controls.Add(embedded);
        embedded.Controls.Add(layer);
        layer.Controls.Add(child);
        embedded.Show();
        host.Load += (_, _) => chrome.Attach(host);
        host.Show();
        Drain();
        ExpectPixel(child, 5, 5, Color.Red);
        chrome.BackdropImage = replacement;
        Drain();
        ExpectPixel(child, 5, 5, Color.Blue);
    }

    private static void Drain()
    {
        var start = Stopwatch.GetTimestamp();
        do
        {
            Application.DoEvents();
            OuterToInnerRefreshScheduler.FlushPendingRequests();
            D3D_V5Presentation.FlushPendingFrame(false);
        } while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromMilliseconds(40));
        RenderingRegression.Require(GlobalOptions.BackendStartupError is null, $"Renderer failed: {GlobalOptions.BackendStartupError}");
    }

    private static void RequireFrame(Control control, RenderBackend backend) => RenderingRegression.Require(
        D3D_V5Presentation.HasPublishedFrame(control, backend), $"{backend} did not publish a frame before revealing a page.");

    internal static void ExpectPixel(Control control, int x, int y, Color expected, RenderBackend backend = RenderBackend.Direct3D12)
    {
        byte[] pixel;
        if (backend == RenderBackend.Direct3D11)
        {
            pixel = [];
            var presenter = D3D_V5Presentation.GetPresenterForDiagnostics(control);
            presenter.SurfaceProbe = (context, bitmap, area) =>
                pixel = RenderingRegression.Read(context, bitmap, new Rectangle(area.X + x, area.Y + y, 1, 1));
            try { D3D_V5Presentation.RequestRender(control); }
            finally { presenter.SurfaceProbe = null; }
        }
        else
        {
            pixel = ReadDx12Pixels(control, new Rectangle(x, y, 1, 1));
        }
        RenderingRegression.Require(pixel.Length == 4, "Expected one BGRA pixel from the presented surface.");
        var actual = Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]);
        RenderingRegression.Require(actual.ToArgb() == expected.ToArgb(),
            $"{backend} {control.GetType().Name} at ({x},{y}) expected {expected.ToArgb():X8}, got {actual.ToArgb():X8}.");
    }

    internal static byte[] ReadDx12Pixels(Control control, Rectangle region)
    {
        var presenter = D3D12StartupDispatch.FindPresenter(control);
        var texture = presenter?.RetainedContent
            ?? throw new InvalidOperationException($"No retained surface for {control.GetType().Name}.");
        region.Offset(presenter!.ViewOffset);
        return ReadDx12Texture(texture, region, ResourceStates.PixelShaderResource);
    }

    internal static byte[] ReadDx12Texture(ID3D12Resource texture, Rectangle region, ResourceStates state)
    {
        var manager = D3D12StartupDispatch.CurrentGroup;
        RenderingRegression.Require(texture.Description.Format == Format.B8G8R8A8_UNorm, "Expected an SDR surface for pixel readback.");
        var stride = (region.Width * 4 + 255) & ~255;
        var length = stride * region.Height;
        using var buffer = manager.Device.CreateCommittedResource(HeapType.Readback, ResourceDescription.Buffer((ulong)length), ResourceStates.CopyDest);
        using var allocator = manager.Device.CreateCommandAllocator(CommandListType.Direct);
        using var commands = manager.Device.CreateCommandList<ID3D12GraphicsCommandList>(0, CommandListType.Direct, allocator, null);
        var layout = new PlacedSubresourceFootPrint { Footprint = new SubresourceFootPrint
        {
            Format = Format.B8G8R8A8_UNorm, Width = (uint)region.Width, Height = (uint)region.Height, Depth = 1, RowPitch = (uint)stride
        } };
        commands.ResourceBarrierTransition(texture, state, ResourceStates.CopySource);
        commands.CopyTextureRegion(new TextureCopyLocation(buffer, layout), 0, 0, 0,
            new TextureCopyLocation(texture, 0), new Vortice.Mathematics.Box(region.Left, region.Top, 0, region.Right, region.Bottom, 1));
        commands.ResourceBarrierTransition(texture, ResourceStates.CopySource, state);
        commands.Close();
        manager.DirectQueue.ExecuteCommandLists([commands]);
        RenderingRegression.Require(manager.WaitForIdle(TimeSpan.FromSeconds(3)), "DX12 readback timed out.");
        var bytes = buffer.Map<byte>(0, length);
        try
        {
            var rowBytes = region.Width * 4;
            var result = new byte[rowBytes * region.Height];
            for (var y = 0; y < region.Height; y++)
                bytes.Slice(y * stride, rowBytes).CopyTo(result.AsSpan(y * rowBytes, rowBytes));
            return result;
        }
        finally { buffer.Unmap(0); }
    }

    private sealed class Surface : Control, V5_IGpuPresentationSource, D3D_IGpuRenderable, ID3D12Renderable,
        D3D_IBackgroundSourceProvider, D3D_IBackgroundOpacitySource, D3D_IGpuDirtyRegionCoverage
    {
        private readonly List<(Rectangle Region, Color Color)> patches = [];
        internal Color Fill = Color.Transparent;
        internal Control? Source;
        internal Point Offset;
        internal Rectangle SourceClip;
        internal int DrawCount;
        public bool IsBackgroundOpaque => Fill.A == 255;
        public bool CoversDirtyRegion(Rectangle dirtyRegion) => true;
        public bool TryGetBackgroundSource(ref Control source) { source = Source!; return Source is not null; }
        internal void UpdatePatch(Rectangle region, Color color)
        {
            patches.Add((region, color));
            D3D_V5Presentation.RequestRender(this, region);
        }
        protected override void OnPaintBackground(PaintEventArgs e) { }
        protected override void OnPaint(PaintEventArgs e) => D3D_PaintBridge.PaintRenderable(e, this, this);
        public void RenderGpu(D3D_PaintContext context)
        {
            DrawCount++;
            if (Source is not null) context.DrawBackgroundSource(this, Source, ClientRectangle);
            if (Fill.A > 0) context.FillRectangle(ClientRectangle, Fill);
            foreach (var (region, color) in patches) context.FillRectangle(region, color);
        }
        public void RenderGpu12(D3D12_PaintContext context)
        {
            DrawCount++;
            if (Source is not null) context.AtOffset(Offset, () => context.DrawBackgroundSource(Source, SourceClip));
            if (Fill.A > 0) context.FillRectangle(ClientRectangle, Fill);
            foreach (var (region, color) in patches) context.FillRectangle(region, color);
        }
    }
}
