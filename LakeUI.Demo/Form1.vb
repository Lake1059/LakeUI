Public Class Form1
    <Runtime.InteropServices.DllImport("user32.dll", CharSet:=Runtime.InteropServices.CharSet.Unicode)>
    Private Shared Function SendMessage(hwnd As IntPtr, message As UInteger, wParam As IntPtr, lParam As IntPtr) As IntPtr
    End Function

    Private Async Sub Form1_Load(sender As Object, e As EventArgs) Handles MyBase.Load
        Dim args = Environment.GetCommandLineArgs()
        Dim smokeScroll = args.Contains("--frame-timeline-smoke", StringComparer.OrdinalIgnoreCase)
        Dim scrollProbeArg = args.FirstOrDefault(Function(arg) arg.StartsWith("--scroll-probe=", StringComparison.OrdinalIgnoreCase))
        Dim scrollProbe = smokeScroll OrElse args.Contains("--scroll-probe", StringComparer.OrdinalIgnoreCase) OrElse scrollProbeArg IsNot Nothing
        If smokeScroll Then
            If Not args.Any(Function(arg) arg.StartsWith("--frame-timeline=", StringComparison.OrdinalIgnoreCase)) Then
                Throw New ArgumentException("The timeline smoke test requires --frame-timeline=<new path>.")
            End If
            StartPosition = FormStartPosition.Manual
            Location = New Point(-32000, -32000)
        End If
        Dim requested = args.FirstOrDefault(Function(arg) arg.StartsWith("--render-backend=", StringComparison.OrdinalIgnoreCase))
        If requested IsNot Nothing Then
            Dim backend As RenderBackend
            Select Case requested.ToLowerInvariant()
                Case "--render-backend=dx11" : backend = RenderBackend.Direct3D11
                Case "--render-backend=dx12" : backend = RenderBackend.Direct3D12
                Case Else : Throw New ArgumentException(requested)
            End Select
            Dim selection = Await GlobalOptions.SetRenderBackendAsync(backend)
            If selection <> BackendSelectionResult.SelectedForStartup Then Throw New InvalidOperationException(selection.ToString())
        End If
        Using D3D_PaintBridge.BeginRenderUpdate(Me)
            LakeUI.GlobalOptions.GlobalTextQuality = LakeUI.GlobalOptions.TextQualityMode.Outline
            Dim borderMode = args.FirstOrDefault(Function(arg) arg.StartsWith("--chrome-border=", StringComparison.OrdinalIgnoreCase))
            If borderMode IsNot Nothing Then
                Select Case borderMode.ToLowerInvariant()
                    Case "--chrome-border=gpu", "--chrome-border=dwm"
                        ThisIsYourWindow1.ShadowMode = ThisIsYourWindow.ShadowModeEnum.DWM
                        ThisIsYourWindow1.UseSystemBorder = borderMode.Equals("--chrome-border=dwm", StringComparison.OrdinalIgnoreCase)
                    Case Else
                        Throw New ArgumentException(borderMode)
                End Select
            End If
            Me.ThisIsYourWindow1.Attach(Me)

            注册页面(1, Function() Form基本信息, Function(page) page.ModernPanel1)
            注册页面(2, Function() Form许可证, Function(page) page.ModernPanel1)

            注册页面(5, Function() Form_ModernButton, Function(page) page.ModernPanel1)
            注册页面(6, Function() Form_ModernTextBox, Function(page) page.ModernPanel1)
            注册页面(7, Function() Form_ModernComboBox, Function(page) page.ModernPanel1)
            注册页面(8, Function() Form_BooleanSwitch, Function(page) page.ModernPanel1)
            注册页面(9, Function() Form_QuantumSwitch, Function(page) page.ModernPanel1)
            注册页面(10, Function() Form_ExcellentTrackBar, Function(page) page.ModernPanel1)
            注册页面(11, Function() Form_ListViewDirectReDraw, Function(page) page.ModernPanel1)
            注册页面(12, Function() Form_ReDrawContextMenuStrip, Function(page) page.ModernPanel1)
            注册页面(13, Function() Form_ModernContextMenu, Function(page) page.ModernPanel1)
            注册页面(14, Function() Form_UltraDetailListView, Function(page) page.ModernPanel1)
            注册页面(15, Function() Form_ModernTabListControl, Function(page) page.ModernPanel1)
            注册页面(16, Function() Form_ModernTabControl, Function(page) page.ModernPanel1)
            注册页面(17, Function() Form_ModernPanel, Function(page) page.ModernPanel1)
            注册页面(18, Function() Form_ModernListBox, Function(page) page.ModernPanel1)
            注册页面(19, Function() Form_HtmlColorLabel, Function(page) page.ModernPanel1)
            注册页面(20, Function() Form_ModernFontDialog, Function(page) page.ModernPanel1)
            注册页面(21, Function() Form_ModernColorDialog, Function(page) page.ModernPanel1)
            注册页面(22, Function() Form_ExcellentProgressBar, Function(page) page.ModernPanel1)
            注册页面(23, Function() Form_RoundDashBoard, Function(page) page.ModernPanel1)
            注册页面(24, Function() Form_JustEmptyControl, Function(page) page.ModernPanel1)
            注册页面(25, Function() Form_ModernCheckBox, Function(page) page.ModernPanel1)
            注册页面(26, Function() Form_ThisIsYourWindow, Function(page) page.ModernPanel1)
            注册页面(27, Function() Form_MarkDownViewer, Function(page) page.ModernPanel1)
            注册页面(28, Function() Form_ProgressRing, Function(page) page.ModernPanel1)
            注册页面(29, Function() Form_SysTaskBarProgress, Function(page) page.ModernPanel1)
            注册页面(30, Function() Form_PixelPictureBox, Function(page) page.ModernPanel1)
            注册页面(31, Function() Form_TaskbarThumbnailToolbar, Function(page) page.ModernPanel1)
            注册页面(32, Function() Form_MsgBox_InputBox_Tip, Function(page) page.ModernPanel1)
            注册页面(33, Function() Form_CpuMonitor, Function(page) page.ModernPanel1)
            注册页面(34, Function() Form_RamMonitor, Function(page) page.ModernPanel1)
            注册页面(35, Function() Form_GpuMonitor, Function(page) page.ModernPanel1)
            注册页面(36, Function() Form_BreadcrumbNavigationBar, Function(page) page.ModernPanel1)
            注册页面(37, Function() Form_PrecisionTimer, Function(page) page.ModernPanel1)
            注册页面(38, Function() Form_AgentRoom, Function(page) page.ModernPanel1)
            注册页面(39, Function() Form_ModernNumericUpDown, Function(page) page.ModernPanel1)
            注册页面(40, Function() Form_MemberWall, Function(page) page.ModernPanel1)
            注册页面(41, Function() Form_EasyStatesPanel, Function(page) page.ModernPanel1)
            注册页面(42, Function() Form_LakeUINotifications, Function(page) page.ModernPanel1)
            注册页面(43, Function() Form_Ultra2DChart, Function(page) page.ModernPanel1)
            Dim probeTarget As Control = Nothing
            If scrollProbeArg IsNot Nothing AndAlso scrollProbeArg.Equals("--scroll-probe=markdown", StringComparison.OrdinalIgnoreCase) Then
                Dim viewer As New MarkdownViewerCore With {.AllowSmoothScroll = True}
                viewer.Size = New Size(Math.Max(800, ClientSize.Width), Math.Max(500, ClientSize.Height))
                Controls.Add(viewer)
                viewer.BringToFront()
                BeginInvoke(New Action(Sub()
                    viewer.Text = String.Join(vbCrLf, Enumerable.Range(1, 180).Select(Function(i) $"## Probe section {i}" & vbCrLf & "Markdown scroll probe content with **formatted text**, a [link](https://example.com), and a short paragraph."))
                    viewer.ScrollToBottom()
                End Sub))
                probeTarget = viewer
            ElseIf scrollProbeArg IsNot Nothing AndAlso scrollProbeArg.Equals("--scroll-probe=agentroom", StringComparison.OrdinalIgnoreCase) Then
                Me.ModernTabListControl1.SelectedIndex = 38
                Form_AgentRoom.ConfigureScrollProbe()
                probeTarget = Form_AgentRoom.AgentRoom1
            Else
                Me.ModernTabListControl1.SelectedIndex = If(scrollProbe, 6, 1)
                If scrollProbe Then Form_ModernTextBox.ConfigureScrollProbe()
                If scrollProbe Then probeTarget = Form_ModernTextBox.ModernTextBox2
            End If
        End Using
        If smokeScroll Then
            Dim target As Control = Form_ModernTextBox.ModernTextBox2
            If scrollProbeArg IsNot Nothing AndAlso scrollProbeArg.Equals("--scroll-probe=markdown", StringComparison.OrdinalIgnoreCase) Then
                target = Controls.OfType(Of MarkdownViewerCore)().First()
            ElseIf scrollProbeArg IsNot Nothing AndAlso scrollProbeArg.Equals("--scroll-probe=agentroom", StringComparison.OrdinalIgnoreCase) Then
                target = Form_AgentRoom.AgentRoom1
            End If
            Dim wheelDelta As Integer = -120
            BeginInvoke(New Action(Sub() StartScrollSmoke(target, wheelDelta)))
        End If
    End Sub

    Private Sub StartScrollSmoke(target As Control, wheelDelta As Integer)
        target.Focus()
        Dim steps = 0
        Dim driver As New Timer With {.Interval = 500}
        Dim warmedUp = False
        AddHandler FormClosed, Sub(sender, e) driver.Dispose()
        AddHandler driver.Tick,
            Sub(sender, e)
                If Not warmedUp Then
                    warmedUp = True
                    driver.Interval = 75
                    Return
                End If
                If steps = 12 Then
                    driver.Stop()
                    Close()
                    Return
                End If
                Dim wheelParam As IntPtr = New IntPtr(CLng(wheelDelta And &HFFFF) << 16)
                SendMessage(target.Handle, &H20AUI, wheelParam, IntPtr.Zero)
                If TypeOf target Is MarkdownViewerCore Then
                    DirectCast(target, MarkdownViewerCore).AppendMarkdown(vbCrLf & $"## Stream probe update {steps + 1}" & vbCrLf & "New streamed content follows the current position smoothly.")
                ElseIf TypeOf target Is AgentRoom Then
                    DirectCast(target, AgentRoom).AppendToLast(vbCrLf & $"## Stream probe update {steps + 1}" & vbCrLf & String.Join(vbCrLf, Enumerable.Range(1, 12).Select(Function(i) $"- streamed paragraph {i}: content grows while the room follows the latest message.")))
                End If
                steps += 1
                If steps = 12 Then driver.Interval = 400
            End Sub
        driver.Start()
    End Sub

    Private Sub Form1_FormClosing(sender As Object, e As FormClosingEventArgs) Handles Me.FormClosing

    End Sub

    Private Sub 注册页面(Of T As Form)(index As Integer, factory As Func(Of T), panel As Func(Of T, ModernPanel))
        Me.ModernTabListControl1.Items(index).BoundControlFactory =
            Function()
                Dim page = factory()
                绑定选项卡窗体背景透明(panel(page))
                Return page
            End Function
    End Sub

    Sub 绑定选项卡窗体背景透明(选项卡的根面板容器 As ModernPanel)
        If 选项卡的根面板容器 Is Nothing Then Return
        选项卡的根面板容器.BackColor = Color.Transparent
        选项卡的根面板容器.BackColor1 = Color.Transparent
        选项卡的根面板容器.BackgroundSource = Me
    End Sub

End Class
