using System.Drawing;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using LakeUI;
using static RenderingRegression;

internal static class PopupRegressionTests
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool GetWindowDisplayAffinity(IntPtr hwnd, out uint affinity);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    internal static void Run()
    {
        var previousSsaa = GlobalOptions.GlobalSSAA;
        GlobalOptions.GlobalSSAA = GlobalOptions.SuperSamplingScaleEnum.OFF;
        try
        {
            CheckMenuBorder();
            CheckMenuItemSpacing();
            CheckDropDownPrefix();
        }
        finally
        {
            GlobalOptions.GlobalSSAA = previousSsaa;
        }
    }

    internal static void CheckMenuBackdropBudget(string name)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            Console.WriteLine("Menu backdrop probe requires Windows 10 version 2004 or later.");
            return;
        }
        var backend = name switch { "DX11" => RenderBackend.Direct3D11, "DX12" => RenderBackend.Direct3D12, _ => throw new ArgumentException(name) };
        GlobalOptions.SetRenderBackendAsync(backend).GetAwaiter().GetResult();
        var previous = GlobalOptions.RenderWorkerThreadBudget;
        GlobalOptions.RenderWorkerThreadBudget = 1;
        using var release = new ManualResetEventSlim();
        var blocker = D3D_BackgroundWork.RunAsync(() => release.Wait(TimeSpan.FromSeconds(15)), CancellationToken.None);
        try
        {
            using var menu = new ModernContextMenu { AnimationDuration = 0, BackColor = Color.Black, ShadowEnabled = true };
            menu.Items.Add(new ModernContextMenu.ModernMenuItem { Text = "Menu item" });
            using (var warm = new ModernContextMenu.MenuPopupForm(menu, null))
            {
                warm.ShowAt(-30000, -30000);
                warm.Close();
            }
            menu.BackColor = Color.FromArgb(180, Color.Black);
            using var popup = new ModernContextMenu.MenuPopupForm(menu, null);
            var start = Stopwatch.GetTimestamp();
            popup.ShowAt(-30000, -30000);
            var elapsed = Stopwatch.GetElapsedTime(start);
            var backdrop = (D3D_PopupBackdropRenderer)typeof(ModernContextMenu.MenuPopupForm).GetField("_backdrop", Private)!.GetValue(popup)!;
            Require(popup.Visible && backdrop.Mode == PopupBackdropMode.Auto && !backdrop.HasFrame && !blocker.IsCompleted,
                "The menu did not open while background preparation remained queued.");
            Require(elapsed < TimeSpan.FromMilliseconds(230), $"Menu opening exceeded the no-wait bound: {elapsed.TotalMilliseconds:F1} ms.");
            var shadow = (ShadowWindow)typeof(ModernContextMenu.MenuPopupForm).GetField("_shadow", Private)!.GetValue(popup)!;
            Require(shadow.IsHandleCreated && backdrop.AdditionalTransientExcludeHandle == shadow.Handle,
                "The asynchronous capture did not account for the visible menu's shadow HWND.");
            VerifyExclusion(popup.Handle, "menu");
            VerifyExclusion(shadow.Handle, "shadow");
            popup.Close(); // Cancel the queued request without reading the desktop.
            Console.WriteLine($"{name}: translucent menu opened in {elapsed.TotalMilliseconds:F1} ms with its only backdrop worker slot occupied.");
        }
        finally
        {
            release.Set();
            blocker.GetAwaiter().GetResult();
            GlobalOptions.RenderWorkerThreadBudget = previous;
        }
    }

    private static void VerifyExclusion(IntPtr hwnd, string window)
    {
        Require(GetWindowDisplayAffinity(hwnd, out uint previous), $"Cannot read {window} affinity: {Marshal.GetLastWin32Error()}.");
        Require(SetWindowDisplayAffinity(hwnd, 0x11), $"Cannot exclude {window}: {Marshal.GetLastWin32Error()}.");
        try
        {
            Require(GetWindowDisplayAffinity(hwnd, out uint applied) && applied == 0x11, $"{window} exclusion was not applied.");
        }
        finally
        {
            Require(SetWindowDisplayAffinity(hwnd, previous), $"Cannot restore {window} affinity: {Marshal.GetLastWin32Error()}.");
        }
    }

    private static void CheckMenuBorder()
    {
        using var menu = new ModernContextMenu
        {
            BorderSize = 4, BorderColor = Color.White, BackColor = Color.Black,
            SuperSamplingScale = GlobalOptions.SuperSamplingScaleEnum.OFF
        };
        menu.Items.Add(new ModernContextMenu.ModernMenuItem { Text = "Menu item" });

        foreach (var radius in new[] { 0, 8 })
        {
            menu.CornerRadius = radius;
            using var popup = new ModernContextMenu.MenuPopupForm(menu, null);
            _ = popup.Handle;
            Call(popup, "计算布局");
            Call(popup, "应用弹出区域", -1);
            var pixels = ReadPopup(popup);
            int width = popup.ClientSize.Width, height = popup.ClientSize.Height;
            int border = (int)(menu.BorderSize * D3D_DpiContext.FromControl(popup).Scale);

            for (int i = 0; i < border; i++)
            {
                Require(IsWhite(width / 2, i) && IsWhite(width / 2, height - i - 1) &&
                        IsWhite(i, height / 2) && IsWhite(width - i - 1, height / 2),
                    $"Menu lost border pixels at radius {radius}, depth {i}.");
            }
            var bottom = new Point(width / 2, height - 1);
            Require(popup.Region?.IsVisible(bottom) == true, "Menu region clips the bottom border.");
            popup.GetType().GetField("最终高度", Private)!.SetValue(popup, height);
            Call(popup, "设置展开关闭裁剪高度", height - 1);
            Require(popup.Region?.IsVisible(bottom) == false, "Menu animation did not apply the clip.");
            Call(popup, "清除展开关闭裁剪");
            Require(popup.Region?.IsVisible(bottom) == true, "Menu lost the bottom border after the expand animation.");

            bool IsWhite(int x, int y) => pixels[(y * width + x) * 4] > 240;
        }
    }

    private static void CheckMenuItemSpacing()
    {
        using var menu = new ModernContextMenu
        {
            BackColor = Color.Black, MenuForeColor = Color.White, CheckMarkColor = Color.Red,
            BorderSize = 0, MenuPadding = Padding.Empty, IconSize = 0,
            SuperSamplingScale = GlobalOptions.SuperSamplingScaleEnum.OFF
        };
        var longest = new ModernContextMenu.ModernMenuItem("Menu item with a long caption")
            { ToggleCheckOnClick = true, CloseOnClick = false };
        var other = new ModernContextMenu.ModernMenuItem("Menu");
        menu.Items.Add(longest);
        menu.Items.Add(other);
        using var popup = new ModernContextMenu.MenuPopupForm(menu, null);
        _ = popup.Handle;
        Call(popup, "计算布局");
        int plainWidth = popup.ClientSize.Width;
        other.Checked = true;
        Call(popup, "计算布局");
        Require(popup.ClientSize.Width == plainWidth, "Checking a short row widened the longer unchecked row.");

        var pixels = ReadPopup(popup);
        int rowHeight = popup.ClientSize.Height / 2;
        float scale = D3D_DpiContext.FromControl(popup).Scale;
        int markSpace = (int)Math.Round(20 * scale) + (int)Math.Round(menu.IconTextSpacing * scale);
        Require(FirstTextX(1) - FirstTextX(0) == markSpace, "Only the checked row should indent its caption.");

        var click = new MouseEventArgs(MouseButtons.Left, 1, plainWidth / 2, rowHeight / 2, 0);
        Call(popup, "OnMouseClick", click);
        Require(longest.Checked && popup.ClientSize.Width == plainWidth + markSpace,
            "Checking the longest row in place did not make room for its mark.");
        Call(popup, "OnMouseClick", click);
        Require(!longest.Checked && popup.ClientSize.Width == plainWidth,
            "Unchecking a row left space for another row's mark.");

        int FirstTextX(int row)
        {
            for (int x = 0; x < plainWidth; x++)
                for (int y = row * rowHeight; y < (row + 1) * rowHeight; y++)
                    if (pixels[(y * plainWidth + x) * 4 + 1] > 100) return x;
            throw new InvalidOperationException($"No caption in menu row {row}.");
        }
    }

    private static void CheckDropDownPrefix()
    {
        using var host = Host();
        var workingArea = Screen.PrimaryScreen!.WorkingArea;
        host.Location = new Point(workingArea.Left + workingArea.Width / 3, workingArea.Top + workingArea.Height / 3);
        using var combo = new ModernComboBox
        {
            Width = 200, MaxDropDownItems = 3, DropDownItemHeight = 30,
            DropDownPadding = new Padding(4), DropDownBackColor = Color.Black,
            ForeColor = Color.White, PrefixText = "Prefix", PrefixForeColor = Color.Red,
            SuperSamplingScale = GlobalOptions.SuperSamplingScaleEnum.OFF
        };
        host.Controls.Add(combo);
        host.Show();
        combo.Items.AddRange(Enumerable.Range(0, 10).Select(i => $"Item {i}"));
        combo.SelectedIndex = 4;

        using var classic = NewDropDown(combo);
        combo.DropDownMode = ModernComboBox.DropDownDisplayMode.Overlay;
        using var overlay = NewDropDown(combo);
        int rowHeight = overlay.Height - classic.Height;
        Require(rowHeight == (int)Math.Round(combo.DropDownItemHeight * D3D_DpiContext.FromControl(combo).Scale),
            "Overlay prefix must add exactly one row without using up a candidate slot.");
        int selectedTop = combo.PointToScreen(Point.Empty).Y - overlay.Top;
        Require(Hit(overlay, selectedTop) == 4, "Overlay no longer aligns the selected candidate with the combo box.");
        int firstItemY = selectedTop - rowHeight;
        int prefixY = firstItemY - rowHeight / 2;
        Require(Hit(overlay, prefixY) == -1, "Prefix must not be a mouse target.");
        Require(HasPrefixPixels(), "Overlay prefix is not drawn in PrefixForeColor.");

        var press = new MouseEventArgs(MouseButtons.Left, 1, 20, prefixY, 0);
        Call(overlay, "OnMouseMove", press);
        Call(overlay, "OnMouseDown", press);
        Call(overlay, "OnMouseUp", press);
        Require(combo.SelectedIndex == 4, "Clicking the prefix changed the selection.");

        Call(overlay, "OnMouseWheel", new MouseEventArgs(MouseButtons.None, 0, 20, prefixY, -120));
        Require(Hit(overlay, firstItemY) == 6 && Hit(overlay, prefixY) == -1 && HasPrefixPixels(),
            "Scrolling must move candidates without moving or enabling the prefix row.");

        combo.PrefixText = "";
        using var withoutPrefix = NewDropDown(combo);
        Require(withoutPrefix.Height == classic.Height && Hit(classic, prefixY) >= 0,
            "Classic mode and Overlay without a prefix must not reserve a prefix row.");

        bool HasPrefixPixels()
        {
            byte[] pixels = ReadPopup(overlay);
            int stride = overlay.ClientSize.Width * 4;
            for (int i = (firstItemY - rowHeight) * stride; i < firstItemY * stride; i += 4)
                if (pixels[i + 2] > 150 && pixels[i + 1] < 64 && pixels[i] < 64) return true;
            return false;
        }
    }

    private static Form NewDropDown(ModernComboBox combo) => (Form)Activator.CreateInstance(
        typeof(ModernComboBox).GetNestedType("DropDownListForm", BindingFlags.NonPublic)!, combo)!;

    private static int Hit(Form popup, int y) => (int)Call(popup, "GetItemIndexAtY", y)!;

    private static object? Call(object target, string method, params object[] args) =>
        target.GetType().GetMethod(method, Private)!.Invoke(target, args);

    private static byte[] ReadPopup(Form popup)
    {
        _ = popup.Handle;
        var manager = D3D_RenderCore.DeviceManager;
        using var surface = new D3D_ControlSurface(popup, manager);
        using var context = manager.CreateDeviceContext();
        Require(surface.Render((D3D_IGpuRenderable)popup, popup.ClientRectangle), "Popup render failed.");
        return Read(context, surface.Bitmap, popup.ClientRectangle);
    }
}
