using System.Reflection;
using System.Runtime.InteropServices;
using LakeUI;
using Microsoft.VisualBasic;
using static RenderingRegression;

internal static class DialogLayoutTests
{
    private const BindingFlags Instance = BindingFlags.NonPublic | BindingFlags.Instance;
    private const int OkCancel = (int)MsgBoxStyle.OkCancel;

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint hwnd, int message, nint wParam, int[] suggestedRect);

    internal static void Run(string backend)
    {
        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);
        var target = backend == "DX11" ? RenderBackend.Direct3D11 : RenderBackend.Direct3D12;
        GlobalOptions.SetRenderBackendAsync(target).GetAwaiter().GetResult();
        using var owner = Host();
        owner.ClientSize = new Size(1350, 850);
        owner.Show();
        Application.DoEvents();
        try
        {
            foreach (var zoom in new[] { 1f, 1.5f, .75f, 2f })
            {
                GlobalOptions.UIScale = zoom;
                var theme = new ExOverlayMsgBoxTheme();
                using var overlay = new ExOverlayBackdropForm(owner.Bounds, theme, false, owner);
                CheckModalMessage(owner);
                Check(new ExMsgBoxForm("消息", OkCancel, "标题", new(), null));
                Check(new ExInputBoxForm("输入", "标题", "value", -1, -1, new(), null));
                Check(new ExFloatingBoxForm("浮动", OkCancel, "标题", new(), owner));
                Check(new ExOverlayMsgBoxForm("覆盖", OkCancel, "标题", theme, overlay, owner));
                Check(new ExOverlayMsgBoxHostForm("覆盖", OkCancel, "标题", theme, owner));
                string[] labels = ["取消", "保存并继续执行", "跳过"];
                Check(new ExMsgBoxForm("消息", 0, "标题", new(), null,
                    [new(labels[0]), new(labels[1], true) { Index = 1 }, new(labels[2]) { Index = 2 }]), true);
                Check(new ExFloatingBoxForm("浮动", labels, "标题", new(), owner, 0, 1), true);
                Check(new ExOverlayMsgBoxForm("覆盖", labels, "标题", theme, overlay, owner, 0, 1), true);
                Check(new ExOverlayMsgBoxHostForm("覆盖", labels, "标题", theme, owner, 0, 1), true);
                CheckDrawnButtons(new ModernColorDialog());
                CheckDrawnButtons(new ModernFontDialog());
                if (zoom == 1.5f)
                {
                    using var chrome = new ThisIsYourWindow();
                    CheckDrawnButtons(new ModernColorDialog(), chrome);
                    CheckDrawnButtons(new ModernFontDialog(), chrome);
                }
                Console.WriteLine($"{backend} startup {owner.DeviceDpi} DPI × {zoom}: dialog geometry, hit tests and results passed.");
            }
            Require(GlobalOptions.ActiveBackend == target, $"Expected {target}, got {GlobalOptions.ActiveBackend}");
        }
        finally { GlobalOptions.UIScale = 1; }
    }

    private static void CheckModalMessage(Form owner)
    {
        using var dialog = new ExMsgBoxForm("消息", (int)MsgBoxStyle.OkOnly, "标题", new(), null)
        {
            StartPosition = FormStartPosition.Manual, Location = new(-12000, -12000)
        };
        dialog.Shown += (_, _) =>
        {
            var buttons = dialog.Controls.OfType<ModernButton>().ToArray();
            VerifyButtons(dialog, buttons, 1);
            Click(buttons.Single());
        };
        dialog.ShowDialog(owner);
        Require(dialog.Result == MsgBoxResult.Ok, "Modal message did not return OK");
    }

    private static void Click(ModernButton button) =>
        typeof(ModernButton).GetMethod("OnClick", Instance)!.Invoke(button, [EventArgs.Empty]);

    private static void ShowOffscreen(Form dialog)
    {
        dialog.StartPosition = FormStartPosition.Manual;
        dialog.Location = new(-12000, -12000);
        dialog.ShowInTaskbar = false;
        dialog.TopMost = false;
        dialog.Show();
        Application.DoEvents();
    }

    private static void Check(Form dialog, bool custom = false)
    {
        using (dialog)
        {
            var buttons = dialog.Controls.OfType<ModernButton>().OrderBy(b => b.TabIndex).ToArray();
            var original = buttons.Select(b => b.DeviceLayout.Bounds).ToArray();
            int count = custom ? 3 : 2;
            var zoom = GlobalOptions.UIScale;
            ShowOffscreen(dialog);
            VerifyButtons(dialog, buttons, count);
            var initialDpi = dialog.DeviceDpi;
            var initialSize = dialog.ClientSize;
            if (zoom == 1.5f)
            {
                GlobalOptions.UIScale = .875f;
                Application.DoEvents();
                VerifyButtons(dialog, buttons, count);
                foreach (int dpi in new[] { 144, 192, 96, initialDpi })
                {
                    if (dialog.DeviceDpi == dpi) continue;
                    SendMessage(dialog.Handle, 0x2e0, dpi * 65537,
                        [dialog.Left, dialog.Top, dialog.Right, dialog.Bottom]);
                    Application.DoEvents();
                    Require(dialog.DeviceDpi == dpi, $"DPI {dialog.DeviceDpi} != {dpi}");
                    VerifyButtons(dialog, buttons, count);
                }
                GlobalOptions.UIScale = zoom;
                Application.DoEvents();
                VerifyButtons(dialog, buttons, count);
            }
            Require(initialSize == dialog.ClientSize && original.SequenceEqual(buttons.Select(b => b.DeviceLayout.Bounds)),
                $"{dialog.GetType().Name}: initial {original[0]}, actual {buttons[0].DeviceLayout.Bounds}");
            var click = buttons[custom ? 1 : 0];
            Click(click);
            bool result = dialog switch
            {
                ExMsgBoxForm msg => custom ? msg.CustomResultIndex == 1 : msg.Result == MsgBoxResult.Ok,
                ExInputBoxForm input => input.Result == "value",
                ExFloatingBoxForm box => custom ? box.CustomButtonResult == 1 : box.Result == MsgBoxResult.Ok,
                ExOverlayMsgBoxForm card => custom ? card.CustomButtonResult == 1 : card.Result == MsgBoxResult.Ok,
                ExOverlayMsgBoxHostForm host => custom ? host.CustomButtonResult == 1 : host.Result == MsgBoxResult.Ok,
                _ => false
            };
            Require(result, $"{dialog.GetType().Name}: wrong result for {click.Text}");
        }
    }

    private static void VerifyButtons(Form dialog, ModernButton[] buttons, int count)
    {
        float scale = dialog.DeviceDpi / 96f * GlobalOptions.UIScale;
        int Px(int value) => (int)Math.Round(value * scale);
        var label = $"{dialog.GetType().Name} at {scale} client={dialog.ClientSize}";
        bool overlay = dialog is ExOverlayMsgBoxForm or ExOverlayMsgBoxHostForm;
        var area = dialog is ExFloatingBoxForm ? dialog.ClientRectangle :
            (Rectangle)dialog.GetType().GetField("按钮区域", Instance)!.GetValue(dialog)!;
        Require(buttons.Length == count && dialog.ClientRectangle.Contains(area), $"{label} footer={area}");
        int lastRight = 0;
        foreach (var button in buttons)
        {
            var b = button.DeviceLayout.Bounds;
            var hit = dialog.GetChildAtPoint(new Point(b.Left + b.Width / 2, b.Top + b.Height / 2), GetChildAtPointSkip.Invisible);
            Require(button.Visible && button.Enabled && hit == button && b.Left >= lastRight && area.Contains(b) &&
                b.Height == Px(dialog is ExFloatingBoxForm ? 30 : 32) && b.Width >= Px(overlay ? 100 : 88),
                $"{label} footer={area}, {button.Text}={b}, hit={hit?.Text}, visible={button.Visible}");
            lastRight = b.Right;
        }
        Require(area.Right - lastRight == Px(overlay ? 28 : dialog is ExFloatingBoxForm ? 15 : 24), $"{label} right={lastRight} footer={area}");
        if (dialog is ExInputBoxForm)
        {
            var editor = dialog.Controls.OfType<ModernTextBox>().Single();
            var b = editor.DeviceLayout.Bounds;
            Require(dialog.ClientRectangle.Contains(b) && b.Bottom <= area.Top && b.Height == Px(30) &&
                editor.Padding.Left == 5 && editor.Text == "value", $"{label} input={b} padding={editor.Padding}");
        }
    }

    private static void CheckDrawnButtons(Form dialog, ThisIsYourWindow? chrome = null)
    {
        using (dialog)
        {
            chrome?.Attach(dialog);
            ShowOffscreen(dialog);
            VerifyDrawnButtons(dialog);
            if (GlobalOptions.UIScale == 1.5f)
            {
                GlobalOptions.UIScale = 1f;
                Application.DoEvents();
                VerifyDrawnButtons(dialog);
                GlobalOptions.UIScale = 1.5f;
                Application.DoEvents();
                VerifyDrawnButtons(dialog);
            }
        }
    }

    private static void VerifyDrawnButtons(Form dialog)
    {
        var type = dialog.GetType();
        type.GetMethod("确保D2D布局", Instance)!.Invoke(dialog, null);
        var layout = type.GetField("_d2dLayout", Instance)!.GetValue(dialog)!;
        foreach (var name in new[] { "OK", "Cancel" })
        {
            var b = (RectangleF)layout.GetType().GetField("Button" + name)!.GetValue(layout)!;
            var center = new Point((int)(b.Left + b.Width / 2), (int)(b.Top + b.Height / 2));
            var hit = type.GetMethod("命中按钮", Instance)!.Invoke(dialog, [center]);
            Require(((RectangleF)dialog.ClientRectangle).Contains(b) && hit?.ToString() == name,
                $"{type.Name} {name}={b} hit={hit} client={dialog.ClientSize}");
        }
    }
}
