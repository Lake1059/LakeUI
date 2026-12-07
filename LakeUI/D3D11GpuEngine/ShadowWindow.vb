Imports System.ComponentModel
Imports System.Runtime.InteropServices
Imports System.Threading.Tasks

''' <summary>
''' 分层窗口，用于在宿主窗口后方渲染自定义深度的阴影。
''' 使用 UpdateLayeredWindow + 预乘 Alpha 位图绘制柔和阴影。
''' </summary>
''' <remarks>
''' ShadowWindow 是 <see cref="ThisIsYourWindow"/> 的辅助顶层窗口，不参与兼容 D2D compositor。
''' 它通过一张 32bppPArgb 位图生成阴影，再用 UpdateLayeredWindow 一次性提交给 DWM。
'''
''' 调用契约：
''' • 宿主窗口移动、大小变化、激活状态变化或自动阴影颜色变化时，由 ThisIsYourWindow 调用
'''   UpdateShadow / PlaceBehind 更新。
''' • 最大化、最小化、DWM 原生阴影模式或宿主不可见时应隐藏/销毁本窗口。
''' • ResizeWidth / ResizeFullArea 只决定阴影区域是否转发 hit-test 到宿主窗口，不改变绘制位图大小。
'''
''' 坑点：
''' • 分层窗口透明像素默认不会接收鼠标；需要可调整大小时必须在 WndProc 中显式返回对应 HT*。
''' • UpdateLayeredWindow 使用预乘 alpha。写入像素时若按非预乘 alpha 计算，边缘会发灰或出现黑边。
''' • 该窗口必须放在宿主后方，但又不能抢焦点；PlaceBehind 和 WS_EX_NOACTIVATE 都不能随意删。
''' </remarks>
Friend Class ShadowWindow
    Inherits Form

#Region "Win32"

    <DllImport("user32.dll")>
    Private Shared Function UpdateLayeredWindow(
        hwnd As IntPtr, hdcDst As IntPtr,
        ByRef pptDst As W32Point, ByRef psize As W32Size,
        hdcSrc As IntPtr, ByRef pptSrc As W32Point,
        crKey As Integer, ByRef pblend As BLENDFUNCTION,
        dwFlags As Integer) As Boolean
    End Function

    <DllImport("user32.dll")>
    Private Shared Function GetDC(hWnd As IntPtr) As IntPtr
    End Function

    <DllImport("user32.dll")>
    Private Shared Function ReleaseDC(hWnd As IntPtr, hDC As IntPtr) As Integer
    End Function

    <DllImport("gdi32.dll")>
    Private Shared Function CreateCompatibleDC(hdc As IntPtr) As IntPtr
    End Function

    <DllImport("gdi32.dll")>
    Private Shared Function DeleteDC(hdc As IntPtr) As Boolean
    End Function

    <DllImport("gdi32.dll")>
    Private Shared Function CreateDIBSection(hdc As IntPtr, ByRef info As BitmapInfoHeader, usage As UInteger,
                                             ByRef bits As IntPtr, section As IntPtr, offset As UInteger) As IntPtr
    End Function

    <DllImport("gdi32.dll")>
    Private Shared Function SelectObject(hdc As IntPtr, hgdiobj As IntPtr) As IntPtr
    End Function

    <DllImport("gdi32.dll")>
    Private Shared Function DeleteObject(hObject As IntPtr) As Boolean
    End Function

    <DllImport("user32.dll")>
    Private Shared Function SetWindowPos(hWnd As IntPtr, hWndInsertAfter As IntPtr,
                                         X As Integer, Y As Integer, cx As Integer, cy As Integer,
                                         uFlags As UInteger) As Boolean
    End Function

    <ComImport, Guid("a5cd92ff-29be-454c-8d04-d82879fb3f1b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)>
    Private Interface IVirtualDesktopManager
        <PreserveSig>
        Function IsWindowOnCurrentVirtualDesktop(topLevelWindow As IntPtr,
                                                 <MarshalAs(UnmanagedType.Bool)> ByRef onCurrentDesktop As Boolean) As Integer

        <PreserveSig>
        Function GetWindowDesktopId(topLevelWindow As IntPtr, ByRef desktopId As Guid) As Integer

        <PreserveSig>
        Function MoveWindowToDesktop(topLevelWindow As IntPtr, ByRef desktopId As Guid) As Integer
    End Interface

    <ComImport, Guid("aa509086-5ca9-4c25-8f95-589d3c07b48a")>
    Private Class CVirtualDesktopManager
    End Class

    <StructLayout(LayoutKind.Sequential)>
    Private Structure W32Point
        Public X, Y As Integer
    End Structure

    <StructLayout(LayoutKind.Sequential)>
    Private Structure W32Size
        Public Width, Height As Integer
    End Structure

    <StructLayout(LayoutKind.Sequential)>
    Private Structure BitmapInfoHeader
        Public Size As UInteger
        Public Width, Height As Integer
        Public Planes, BitCount As UShort
        Public Compression, ImageSize As UInteger
        Public XPelsPerMeter, YPelsPerMeter As Integer
        Public ColorsUsed, ColorsImportant As UInteger
    End Structure

    <StructLayout(LayoutKind.Sequential)>
    Private Structure BLENDFUNCTION
        Public BlendOp As Byte
        Public BlendFlags As Byte
        Public SourceConstantAlpha As Byte
        Public AlphaFormat As Byte
    End Structure

    Private Const WS_EX_LAYERED As Integer = &H80000
    Private Const WS_EX_TOOLWINDOW As Integer = &H80
    Private Const WS_EX_NOACTIVATE As Integer = &H8000000
    Private Const WS_EX_TRANSPARENT As Integer = &H20

    Private Const AC_SRC_OVER As Byte = 0
    Private Const AC_SRC_ALPHA As Byte = 1
    Private Const ULW_ALPHA As Integer = 2

    Private Const SWP_NOACTIVATE As UInteger = &H10
    Private Const SWP_NOMOVE As UInteger = &H2
    Private Const SWP_NOSIZE As UInteger = &H1

    Private Const WM_NCHITTEST As Integer = &H84
    Private Const WM_LBUTTONDOWN As Integer = &H201
    Private Const WM_NCLBUTTONDOWN As Integer = &HA1
    Private Const HTTRANSPARENT As Integer = -1
    Private Const HTCLIENT As Integer = 1
    Private Const HTCAPTION As Integer = 2
    Private Const HTLEFT As Integer = 10
    Private Const HTRIGHT As Integer = 11
    Private Const HTTOP As Integer = 12
    Private Const HTTOPLEFT As Integer = 13
    Private Const HTTOPRIGHT As Integer = 14
    Private Const HTBOTTOM As Integer = 15
    Private Const HTBOTTOMLEFT As Integer = 16
    Private Const HTBOTTOMRIGHT As Integer = 17

    <DllImport("user32.dll")>
    Private Shared Function SendMessageW(hWnd As IntPtr, msg As Integer, wParam As IntPtr, lParam As IntPtr) As IntPtr
    End Function

    <DllImport("user32.dll", EntryPoint:="GetWindowLongPtrW")>
    Private Shared Function GetWindowLongPtr(hWnd As IntPtr, nIndex As Integer) As IntPtr
    End Function

    <DllImport("user32.dll", EntryPoint:="SetWindowLongPtrW")>
    Private Shared Function SetWindowLongPtr(hWnd As IntPtr, nIndex As Integer, dwNewLong As IntPtr) As IntPtr
    End Function

    Private Const GWL_EXSTYLE As Integer = -20
    Private Const SWP_FRAMECHANGED As UInteger = &H20
    Private Const SWP_NOZORDER As UInteger = &H4

#End Region

    Private _applied As (HostSize As Size, Depth As Integer, Radius As Integer, Ink As Color, Opacity As Byte)?
    Private _requested As (HostSize As Size, Depth As Integer, Radius As Integer, Ink As Color, Opacity As Byte)?
    Private _requestedPosition As Point
    Private _workKey As (HostSize As Size, Depth As Integer, Radius As Integer, Ink As Color, Opacity As Byte)
    Private _work As Task(Of Byte())
    Private _workLifetime As Threading.CancellationTokenSource
    Private _workTimer As Timer
    Friend AppliedBitmapCount As Integer
    Private _globalAlpha As Byte = 255
    Private _desktopVisibilityTimer As Timer
    Private _desiredVisible As Boolean = False
    Private _桌面管理器 As IVirtualDesktopManager

    ''' <summary>宿主窗口句柄，用于转发调整大小消息。</summary>
    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Property HostHandle As IntPtr = IntPtr.Zero

    ''' <summary>阴影扩展深度（逻辑像素）。</summary>
    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Property ShadowDepth As Integer = 0

    ''' <summary>阴影区域中可触发大小调整的热区宽度（逻辑像素）。0 = 鼠标穿透。</summary>
    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Property ResizeWidth As Integer = 0

    ''' <summary>是否将整个阴影绘制区域作为窗口大小调整热区（忽略 <see cref="ResizeWidth"/> 上限）。</summary>
    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Property ResizeFullArea As Boolean = False

    Public Sub New()
        Me.FormBorderStyle = FormBorderStyle.None
        Me.ShowInTaskbar = False
        Me.StartPosition = FormStartPosition.Manual
    End Sub

    Protected Overrides ReadOnly Property CreateParams As CreateParams
        Get
            Dim cp = MyBase.CreateParams
            cp.ExStyle = cp.ExStyle Or WS_EX_LAYERED Or WS_EX_TOOLWINDOW Or WS_EX_NOACTIVATE Or WS_EX_TRANSPARENT
            Return cp
        End Get
    End Property

    Protected Overrides ReadOnly Property ShowWithoutActivation As Boolean
        Get
            Return True
        End Get
    End Property

    Public Sub SetDesktopAwareVisible(visible As Boolean)
        _desiredVisible = visible
        If visible Then
            EnsureDesktopVisibilityTimer()
        Else
            StopDesktopVisibilityTimer()
            CancelShadowPreparation()
        End If
        ApplyDesktopAwareVisibility()
    End Sub

    Private Function 获取桌面管理器() As IVirtualDesktopManager
        If _桌面管理器 Is Nothing Then _桌面管理器 = DirectCast(New CVirtualDesktopManager(), IVirtualDesktopManager)
        Return _桌面管理器
    End Function

    Private Sub 释放桌面管理器()
        If _桌面管理器 Is Nothing Then Return
        Try
            Marshal.FinalReleaseComObject(_桌面管理器)
        Catch
        End Try
        _桌面管理器 = Nothing
    End Sub

    Public Sub SyncVirtualDesktopWithHost()
        If HostHandle = IntPtr.Zero Then Return
        Try
            Dim 管理器 = 获取桌面管理器()
            Dim 宿主桌面 As Guid
            Dim 阴影桌面 As Guid
            If 管理器.GetWindowDesktopId(HostHandle, 宿主桌面) <> 0 Then Return
            Dim 阴影句柄 = Me.Handle
            If 管理器.GetWindowDesktopId(阴影句柄, 阴影桌面) = 0 AndAlso 阴影桌面 = 宿主桌面 Then Return
            管理器.MoveWindowToDesktop(阴影句柄, 宿主桌面)
        Catch 异常 As Exception
            ' Shell 重启后重新获取 COM 对象，下一次同步继续尝试。
            释放桌面管理器()
        End Try
    End Sub

    Private Sub EnsureDesktopVisibilityTimer()
        If _desktopVisibilityTimer IsNot Nothing Then Return
        _desktopVisibilityTimer = New Timer() With {.Interval = 120}
        AddHandler _desktopVisibilityTimer.Tick, AddressOf DesktopVisibilityTimerTick
        _desktopVisibilityTimer.Start()
    End Sub

    Private Sub StopDesktopVisibilityTimer()
        If _desktopVisibilityTimer Is Nothing Then Return
        RemoveHandler _desktopVisibilityTimer.Tick, AddressOf DesktopVisibilityTimerTick
        _desktopVisibilityTimer.Stop()
        _desktopVisibilityTimer.Dispose()
        _desktopVisibilityTimer = Nothing
    End Sub

    Private Sub DesktopVisibilityTimerTick(sender As Object, e As EventArgs)
        ApplyDesktopAwareVisibility()
    End Sub

    Private Sub ApplyDesktopAwareVisibility()
        If Me.IsDisposed Then Return

        Dim shouldShow As Boolean = _desiredVisible AndAlso _applied.HasValue AndAlso
            (Not _requested.HasValue OrElse SameFootprint(_applied.Value, _requested.Value)) AndAlso IsHostOnCurrentVirtualDesktop()
        If shouldShow Then
            If Not MyBase.Visible Then
                Me.Show()
                If HostHandle <> IntPtr.Zero Then PlaceBehind(HostHandle)
            End If
        ElseIf MyBase.Visible Then
            MyBase.Visible = False
        End If
    End Sub

    Private Function IsHostOnCurrentVirtualDesktop() As Boolean
        If HostHandle = IntPtr.Zero Then Return False
        Try
            Dim 当前桌面 As Boolean = True
            If 获取桌面管理器().IsWindowOnCurrentVirtualDesktop(HostHandle, 当前桌面) <> 0 Then Return True
            Return 当前桌面
        Catch 异常 As Exception
            释放桌面管理器()
            Return True
        End Try
    End Function

    ''' <summary>根据 ResizeWidth / ResizeFullArea 更新是否允许鼠标命中测试。</summary>
    Public Sub UpdateHitTestTransparency()
        If Not Me.IsHandleCreated Then
            Dim unused = Me.Handle
        End If
        Dim 窗口句柄 = Me.Handle
        Dim 原样式 = GetWindowLongPtr(窗口句柄, GWL_EXSTYLE).ToInt64()
        Dim 新样式 As Long
        If ResizeWidth <= 0 AndAlso Not ResizeFullArea Then
            新样式 = 原样式 Or WS_EX_TRANSPARENT
        Else
            新样式 = 原样式 And Not CLng(WS_EX_TRANSPARENT)
        End If
        If 原样式 = 新样式 Then Return
        SetWindowLongPtr(窗口句柄, GWL_EXSTYLE, New IntPtr(新样式))
        SetWindowPos(窗口句柄, IntPtr.Zero, 0, 0, 0, 0,
                     SWP_FRAMECHANGED Or SWP_NOMOVE Or SWP_NOSIZE Or SWP_NOZORDER Or SWP_NOACTIVATE)
    End Sub

    Protected Overrides Sub WndProc(ByRef m As Message)
        If m.Msg = WM_NCHITTEST AndAlso ShadowDepth > 0 AndAlso HostHandle <> IntPtr.Zero AndAlso (ResizeWidth > 0 OrElse ResizeFullArea) Then
            ' 使用屏幕坐标解析
            Dim lp As Long = m.LParam.ToInt64()
            Dim sx As Integer = CInt(lp And &HFFFF) : If sx > 32767 Then sx -= 65536
            Dim sy As Integer = CInt((lp >> 16) And &HFFFF) : If sy > 32767 Then sy -= 65536

            ' 阴影窗口的客户端坐标
            Dim clientPt As Point = Me.PointToClient(New Point(sx, sy))
            Dim totalW As Integer = Me.Width
            Dim totalH As Integer = Me.Height
            Dim d As Integer = ShadowDepth
            ' 启用 ResizeFullArea 时整个阴影绘制区域都参与调整大小
            Dim rw As Integer = If(ResizeFullArea, d, ResizeWidth)

            ' 鼠标在阴影区域（窗口本体之外的部分）
            Dim inLeft As Boolean = (clientPt.X < d)
            Dim inRight As Boolean = (clientPt.X >= totalW - d)
            Dim inTop As Boolean = (clientPt.Y < d)
            Dim inBottom As Boolean = (clientPt.Y >= totalH - d)
            Dim inShadow As Boolean = inLeft OrElse inRight OrElse inTop OrElse inBottom

            If Not inShadow Then
                ' 在窗口本体范围内，让点击穿透到宿主窗口
                m.Result = New IntPtr(HTTRANSPARENT)
                Return
            End If

            Dim hit As Integer = HTTRANSPARENT

            If rw > 0 Then
                ' 只有在距离窗口本体 rw 像素以内的阴影区域才触发调整
                Dim nearLeft As Boolean = inLeft AndAlso (d - clientPt.X) <= rw
                Dim nearRight As Boolean = inRight AndAlso (clientPt.X - (totalW - d - 1)) <= rw
                Dim nearTop As Boolean = inTop AndAlso (d - clientPt.Y) <= rw
                Dim nearBottom As Boolean = inBottom AndAlso (clientPt.Y - (totalH - d - 1)) <= rw

                If nearTop AndAlso nearLeft Then
                    hit = HTTOPLEFT
                ElseIf nearTop AndAlso nearRight Then
                    hit = HTTOPRIGHT
                ElseIf nearBottom AndAlso nearLeft Then
                    hit = HTBOTTOMLEFT
                ElseIf nearBottom AndAlso nearRight Then
                    hit = HTBOTTOMRIGHT
                ElseIf nearLeft Then
                    hit = HTLEFT
                ElseIf nearRight Then
                    hit = HTRIGHT
                ElseIf nearTop Then
                    hit = HTTOP
                ElseIf nearBottom Then
                    hit = HTBOTTOM
                End If
            End If

            m.Result = New IntPtr(hit)
            Return
        End If

        If m.Msg = WM_NCLBUTTONDOWN AndAlso HostHandle <> IntPtr.Zero AndAlso (ResizeWidth > 0 OrElse ResizeFullArea) Then
            Dim hit As Integer = m.WParam.ToInt32()
            ' 阴影窗口承担的调整热区一律转交给宿主，避免拖动阴影窗口自身
            If hit >= HTLEFT AndAlso hit <= HTBOTTOMRIGHT Then
                ReleaseCapture()
                SendMessageW(HostHandle, WM_NCLBUTTONDOWN, New IntPtr(hit), m.LParam)
                m.Result = IntPtr.Zero
                Return
            End If
        End If

        MyBase.WndProc(m)
    End Sub

    <DllImport("user32.dll")>
    Private Shared Function ReleaseCapture() As <MarshalAs(UnmanagedType.Bool)> Boolean
    End Function

    ''' <summary>
    ''' 更新阴影。首张位图同步生成；启用后台更新时，仅准备最新请求并在窗口线程提交。
    ''' </summary>
    Public Sub UpdateShadow(hostBounds As Rectangle, depth As Integer, color As Color, opacity As Byte,
                            Optional cornerRadius As Integer = 0, Optional prepareInBackground As Boolean = False)
        If depth <= 0 Then
            SetDesktopAwareVisible(False)
            Return
        End If

        Dim totalW As Integer = hostBounds.Width + depth * 2
        Dim totalH As Integer = hostBounds.Height + depth * 2
        If totalW <= 0 OrElse totalH <= 0 Then Return

        _requestedPosition = New Point(hostBounds.X - depth, hostBounds.Y - depth)
        cornerRadius = Math.Max(0, Math.Min(cornerRadius, Math.Min(hostBounds.Width, hostBounds.Height) \ 2))

        Dim key = (HostSize:=hostBounds.Size, Depth:=depth, Radius:=cornerRadius, Ink:=color, Opacity:=opacity)
        _requested = key
        If _work IsNot Nothing AndAlso Not _work.IsCompleted AndAlso Not _workKey.Equals(key) Then
            ' Keep the in-flight slot until the raster observes cancellation and exits.
            _workLifetime.Cancel()
        End If
        If _applied.HasValue AndAlso _applied.Value.Equals(key) Then
            MoveToPosition(_requestedPosition.X, _requestedPosition.Y)
        ElseIf prepareInBackground AndAlso _applied.HasValue Then
            If SameFootprint(_applied.Value, key) Then MoveToPosition(_requestedPosition.X, _requestedPosition.Y)
            If _workTimer Is Nothing Then
                _workTimer = New Timer With {.Interval = 16}
                AddHandler _workTimer.Tick, AddressOf ProcessShadowPreparation
            End If
            ProcessShadowPreparation(Me, EventArgs.Empty)
        Else
            PublishShadow(key, RenderShadowPixels(key, Nothing))
        End If
    End Sub

    Private Shared Function SameFootprint(left As (Size, Integer, Integer, Color, Byte), right As (Size, Integer, Integer, Color, Byte)) As Boolean
        Return left.Item1 = right.Item1 AndAlso left.Item2 = right.Item2 AndAlso left.Item3 = right.Item3
    End Function

    Private Sub ProcessShadowPreparation(sender As Object, e As EventArgs)
        If _work IsNot Nothing AndAlso _work.IsCompleted Then
            Dim completed = _work
            _work = Nothing
            _workLifetime.Dispose()
            _workLifetime = Nothing
            If completed.IsFaulted Then
                Diagnostics.Trace.TraceWarning("Shadow preparation failed: {0}", completed.Exception.GetBaseException().Message)
                If _requested.HasValue AndAlso _requested.Value.Equals(_workKey) Then
                    _workTimer.Stop()
                    Return
                End If
            ElseIf completed.IsCompletedSuccessfully AndAlso _requested.HasValue AndAlso _requested.Value.Equals(_workKey) Then
                If Not PublishShadow(_workKey, completed.Result) Then
                    _workTimer.Stop()
                    Return
                End If
                ApplyDesktopAwareVisibility()
            End If
        End If

        If _work Is Nothing AndAlso _requested.HasValue AndAlso Not _applied.Equals(_requested) Then
            Dim key = _requested.Value
            Dim lifetime As New Threading.CancellationTokenSource()
            Dim token = lifetime.Token
            _work = D3D_BackgroundWork.TryRun(Function() RenderShadowPixels(key, token), token)
            If _work Is Nothing Then
                lifetime.Dispose()
            Else
                _workKey = key
                _workLifetime = lifetime
                _work.ContinueWith(AddressOf PostShadowCompletion, Threading.CancellationToken.None,
                                   TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default)
            End If
        End If
        ' Poll only for admission when the shared worker pool is full, not for raster completion.
        If _work Is Nothing AndAlso _requested.HasValue AndAlso Not _applied.Equals(_requested) Then
            _workTimer.Start()
        Else
            _workTimer.Stop()
        End If
    End Sub

    Private Sub PostShadowCompletion(completed As Task(Of Byte()))
        Try
            BeginInvoke(New MethodInvoker(
                Sub()
                    If IsDisposed OrElse Not IsHandleCreated OrElse Not ReferenceEquals(_work, completed) Then Return
                    ProcessShadowPreparation(Me, EventArgs.Empty)
                End Sub))
        Catch ex As InvalidOperationException
            ' The HWND may have been destroyed before the worker finished.
            GC.KeepAlive(completed.Exception)
        End Try
    End Sub

    Private Sub CancelShadowPreparation()
        _requested = Nothing
        _workTimer?.Stop()
        If _work Is Nothing Then Return
        _workLifetime.Cancel()
        _workLifetime.Dispose()
        _workLifetime = Nothing
        _work.ContinueWith(Sub(failed) GC.KeepAlive(failed.Exception), TaskContinuationOptions.OnlyOnFaulted Or TaskContinuationOptions.ExecuteSynchronously)
        _work = Nothing
    End Sub

    Private Function PublishShadow(key As (HostSize As Size, Depth As Integer, Radius As Integer, Ink As Color, Opacity As Byte), pixels As Byte()) As Boolean
        Dim size = New Size(key.HostSize.Width + key.Depth * 2, key.HostSize.Height + key.Depth * 2)
        If Not ApplyLayeredBitmap(pixels, _requestedPosition, size) Then Return False
        _applied = key
        AppliedBitmapCount += 1
        Return True
    End Function

    ''' <summary>将阴影窗口放置在宿主窗口的 Z 序后方。</summary>
    Public Sub PlaceBehind(hostHandle As IntPtr)
        SetWindowPos(Me.Handle, hostHandle, 0, 0, 0, 0,
                     SWP_NOMOVE Or SWP_NOSIZE Or SWP_NOACTIVATE)
    End Sub

    ''' <summary>仅移动阴影窗口位置，不重新渲染。</summary>
    Public Sub MoveToPosition(x As Integer, y As Integer)
        SetWindowPos(Me.Handle, IntPtr.Zero, x, y, 0, 0,
                     SWP_NOSIZE Or SWP_NOACTIVATE Or &H4UI)
    End Sub

    ''' <summary>强制下次 UpdateShadow 时重新渲染。</summary>
    Public Sub ForceReset()
        CancelShadowPreparation()
        _applied = Nothing
    End Sub

    Protected Overrides Sub OnHandleDestroyed(e As EventArgs)
        ForceReset()
        MyBase.OnHandleDestroyed(e)
    End Sub

    Protected Overrides Sub Dispose(disposing As Boolean)
        If disposing Then
            CancelShadowPreparation()
            _workTimer?.Dispose()
            _workTimer = Nothing
            StopDesktopVisibilityTimer()
            释放桌面管理器()
        End If
        MyBase.Dispose(disposing)
    End Sub

    <DllImport("user32.dll", EntryPoint:="UpdateLayeredWindow")>
    Private Shared Function UpdateLayeredWindowBlend(
        hwnd As IntPtr, hdcDst As IntPtr,
        pptDst As IntPtr, psize As IntPtr,
        hdcSrc As IntPtr, pptSrc As IntPtr,
        crKey As Integer, ByRef pblend As BLENDFUNCTION,
        dwFlags As Integer) As Boolean
    End Function

    ''' <summary>设置阴影窗口的全局透明度乘数（0=完全透明，255=完全不透明）。</summary>
    Public Sub SetGlobalAlpha(alpha As Byte)
        _globalAlpha = alpha
        Dim blend As New BLENDFUNCTION() With {
            .BlendOp = AC_SRC_OVER,
            .BlendFlags = 0,
            .SourceConstantAlpha = alpha,
            .AlphaFormat = AC_SRC_ALPHA
        }
        UpdateLayeredWindowBlend(Me.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                                 IntPtr.Zero, IntPtr.Zero, 0, blend, ULW_ALPHA)
    End Sub

    ''' <summary>渲染阴影位图（预乘 Alpha）。</summary>
    Friend Shared Function RenderShadowPixels(key As (HostSize As Size, Depth As Integer, Radius As Integer, Ink As Color, Opacity As Byte),
                                               token As Threading.CancellationToken) As Byte()
        token.ThrowIfCancellationRequested()
        Dim depth = key.Depth, hostW = key.HostSize.Width, hostH = key.HostSize.Height
        Dim cornerRadius = key.Radius, color = key.Ink, maxAlpha = key.Opacity
        Dim w = hostW + depth * 2, h = hostH + depth * 2
        Dim stride = w * 4
        Dim pixels(stride * h - 1) As Byte
        If maxAlpha = 0 Then Return pixels
        Dim invDepth As Double = 1.0 / depth

        ' 与宿主的 DWM/GPU 圆角使用同一个半径。通过 rounded-box SDF 求每个阴影像素
        ' 到宿主轮廓的距离，避免 DWM 已裁圆但 Layer 阴影仍按矩形宿主计算而露出方角。
        Dim radius As Double = Math.Max(0, Math.Min(cornerRadius, Math.Min(hostW, hostH) / 2.0R))
        Dim halfW As Double = hostW / 2.0R
        Dim halfH As Double = hostH / 2.0R
        Dim innerHalfW = halfW - radius
        Dim innerHalfH = halfH - radius
        Dim edge = depth + CInt(Math.Floor(radius))
        Dim palette(255 * 4 + 3) As Byte
        For alpha = 1 To maxAlpha
            Dim index = alpha * 4
            palette(index) = CByte(color.B * alpha \ 255)
            palette(index + 1) = CByte(color.G * alpha \ 255)
            palette(index + 2) = CByte(color.R * alpha \ 255)
            palette(index + 3) = CByte(alpha)
        Next

        ' Only the upper-left corner needs the 2-D distance calculation.
        ' Straight strips repeat along one axis, and the opposite edges are exact mirrors.
        For y = 0 To edge - 1
            token.ThrowIfCancellationRequested()
            Dim rowOffset = y * stride
            Dim qy = Math.Abs(y - depth + 0.5R - halfH) - innerHalfH
            For x = 0 To edge - 1
                Dim qx = Math.Abs(x - depth + 0.5R - halfW) - innerHalfW
                Dim colorOffset = ShadowPaletteOffset(Math.Sqrt(qx * qx + qy * qy) - radius, depth, invDepth, maxAlpha)
                If colorOffset = 0 Then Continue For
                Buffer.BlockCopy(palette, colorOffset, pixels, rowOffset + x * 4, 4)
                Buffer.BlockCopy(palette, colorOffset, pixels, rowOffset + (w - 1 - x) * 4, 4)
            Next
            Dim middleBytes = (w - edge * 2) * 4
            Dim straightColor = ShadowPaletteOffset(Math.Sqrt(qy * qy) - radius, depth, invDepth, maxAlpha)
            If middleBytes > 0 AndAlso straightColor <> 0 Then
                Dim middle = rowOffset + edge * 4
                Buffer.BlockCopy(palette, straightColor, pixels, middle, 4)
                Dim filled = 4
                While filled < middleBytes
                    Dim copy = Math.Min(filled, middleBytes - filled)
                    Buffer.BlockCopy(pixels, middle, pixels, middle + filled, copy)
                    filled += copy
                End While
            End If
            Buffer.BlockCopy(pixels, rowOffset, pixels, (h - 1 - y) * stride, stride)
        Next

        If h > edge * 2 Then
            Dim middleRow = edge * stride
            For x = 0 To depth - 1
                Dim qx = Math.Abs(x - depth + 0.5R - halfW) - innerHalfW
                Dim colorOffset = ShadowPaletteOffset(Math.Sqrt(qx * qx) - radius, depth, invDepth, maxAlpha)
                Buffer.BlockCopy(palette, colorOffset, pixels, middleRow + x * 4, 4)
                Buffer.BlockCopy(palette, colorOffset, pixels, middleRow + (w - 1 - x) * 4, 4)
            Next
            For y = edge + 1 To h - edge - 1
                token.ThrowIfCancellationRequested()
                Dim sideBytes = depth * 4
                Buffer.BlockCopy(pixels, middleRow, pixels, y * stride, sideBytes)
                Buffer.BlockCopy(pixels, middleRow + stride - sideBytes, pixels, (y + 1) * stride - sideBytes, sideBytes)
            Next
        End If
        token.ThrowIfCancellationRequested()
        Return pixels
    End Function

    Private Shared Function ShadowPaletteOffset(distance As Double, depth As Integer, invDepth As Double, opacity As Byte) As Integer
        If distance <= 0.0R OrElse distance >= depth Then Return 0
        Dim t = (depth - distance) * invDepth
        Return CInt(opacity * t * t) * 4
    End Function

    ''' <summary>通过 UpdateLayeredWindow 将位图应用到分层窗口。</summary>
    Private Function ApplyLayeredBitmap(pixels As Byte(), position As Point, bmpSize As Size) As Boolean
        If bmpSize.Width <= 0 OrElse bmpSize.Height <= 0 OrElse pixels.Length Mod 4 <> 0 OrElse
           pixels.Length \ 4 <> CLng(bmpSize.Width) * bmpSize.Height Then Return False
        Dim screenDC As IntPtr = GetDC(IntPtr.Zero)
        If screenDC = IntPtr.Zero Then Return False
        Dim memDC, hBmp, prev As IntPtr

        Try
            memDC = CreateCompatibleDC(screenDC)
            If memDC = IntPtr.Zero Then Return False
            ' A top-down 32-bit BI_RGB DIB matches the prepared premultiplied BGRA byte layout.
            Dim info As New BitmapInfoHeader With {
                .Size = CUInt(Marshal.SizeOf(Of BitmapInfoHeader)()), .Width = bmpSize.Width,
                .Height = -bmpSize.Height, .Planes = 1, .BitCount = 32
            }
            Dim bits As IntPtr
            hBmp = CreateDIBSection(screenDC, info, 0UI, bits, IntPtr.Zero, 0UI)
            If hBmp = IntPtr.Zero OrElse bits = IntPtr.Zero Then Return False
            Marshal.Copy(pixels, 0, bits, pixels.Length)
            prev = SelectObject(memDC, hBmp)
            If prev = IntPtr.Zero OrElse prev = New IntPtr(-1) Then Return False
            Dim ptDst As New W32Point With {.X = position.X, .Y = position.Y}
            Dim sz As New W32Size With {.Width = bmpSize.Width, .Height = bmpSize.Height}
            Dim ptSrc As New W32Point()
            Dim blend As New BLENDFUNCTION() With {
                .BlendOp = AC_SRC_OVER,
                .BlendFlags = 0,
                .SourceConstantAlpha = _globalAlpha,
                .AlphaFormat = AC_SRC_ALPHA
            }
            Return UpdateLayeredWindow(Me.Handle, screenDC, ptDst, sz, memDC, ptSrc, 0, blend, ULW_ALPHA)
        Finally
            If prev <> IntPtr.Zero AndAlso prev <> New IntPtr(-1) Then SelectObject(memDC, prev)
            If memDC <> IntPtr.Zero Then DeleteDC(memDC)
            If hBmp <> IntPtr.Zero Then DeleteObject(hBmp)
            Dim unused = ReleaseDC(IntPtr.Zero, screenDC)
        End Try
    End Function

End Class
