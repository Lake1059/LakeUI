Imports System.ComponentModel
Imports System.Numerics
Imports Vortice.Direct2D1

<ToolboxItem(True)>
Public Class ProgressRing
    Implements D3D_IGpuRenderable, D3D_IGpuInvalidationSource, D3D_ISuperSamplingSource, D3D_IBackgroundSourceProvider, D3D_IGpuDirtyRegionCoverage, V5_IGpuPresentationSource

    Public Sub New()
        动画调度器 = New D3D_AnimationHelper(Me) With {.FPS = 动画帧率值, .FrameLoopRequestsInvalidate = False}
        InitializeComponent()
    End Sub

#Region "背景源"
    Private _backgroundSource As Control = Nothing
    ''' <summary>
    ''' 背景采样源。GPU 渲染保留该关系，具体背景图由窗口级合成器统一调度。
    ''' </summary>
    <Category("渲染"),
     Description("背景采样源。设置后记录关联源控件；GPU 渲染由窗口合成器统一调度。"),
     DefaultValue(GetType(Control), Nothing), Browsable(True)>
    Public Property BackgroundSource As Control
        Get
            Return _backgroundSource
        End Get
        Set(value As Control)
            If _backgroundSource IsNot value Then
                _backgroundSource = D3D_BackgroundPenetration.SetBackgroundSource(Me, _backgroundSource, value)
                请求GPU渲染()
            End If
        End Set
    End Property

    Public Function TryGetBackgroundSource(ByRef source As Control) As Boolean Implements D3D_IBackgroundSourceProvider.TryGetBackgroundSource
        source = _backgroundSource
        Return source IsNot Nothing
    End Function

    Protected Overrides Sub OnPaintBackground(e As PaintEventArgs)
        If _backgroundSource IsNot Nothing Then Return
        MyBase.OnPaintBackground(e)
    End Sub
#End Region

#Region "绘制"
    Protected Overrides Sub OnPaint(e As PaintEventArgs)
        If Not D3D_PaintBridge.PaintRenderable(e, Me, Me) Then MyBase.OnPaint(e)
    End Sub

    Public Sub RenderGpu(context As D3D_PaintContext) Implements D3D_IGpuRenderable.RenderGpu
        If context Is Nothing OrElse Me.DeviceLayout.Width < 1 OrElse Me.DeviceLayout.Height < 1 Then Return

        If _backgroundSource IsNot Nothing Then
            context.DrawBackgroundSource(Me, _backgroundSource, New RectangleF(0, 0, Me.DeviceLayout.Width, Me.DeviceLayout.Height))
        ElseIf MyBase.BackColor.A > 0 Then
            context.FillRectangle(New RectangleF(0, 0, Me.DeviceLayout.Width, Me.DeviceLayout.Height), MyBase.BackColor)
        End If

        ProgressRingRenderer.DrawFrame(context, GetRingFrame(), 圆弧颜色)

        If Not Enabled AndAlso 禁用时遮罩颜色.A > 0 Then
            Dim brush = context.Compositor.BrushCache.GetSolidBrush(context.DeviceContext, 禁用时遮罩颜色, context.DeviceGeneration)
            context.DeviceContext.FillEllipse(New Ellipse(New Vector2(Me.DeviceLayout.Width / 2.0F, Me.DeviceLayout.Height / 2.0F),
                                                          Math.Max(0, (Me.DeviceLayout.Width - 1) / 2.0F),
                                                          Math.Max(0, (Me.DeviceLayout.Height - 1) / 2.0F)),
                                             brush)
        End If
    End Sub

    Public Function GetRenderBounds() As Rectangle Implements D3D_IGpuInvalidationSource.GetRenderBounds
        Return New Rectangle(Point.Empty, Me.DeviceLayout.Size)
    End Function

    Public Function CoversDirtyRegion(dirtyRegion As Rectangle) As Boolean Implements D3D_IGpuDirtyRegionCoverage.CoversDirtyRegion
        Return dirtyRegion.Width > 0 AndAlso dirtyRegion.Height > 0
    End Function

    Private Function SampleRingFrame() As ProgressRingRenderer.RingFrame
        If 圆弧颜色.A = 0 OrElse (动画样式 <> StyleEnum.Win11 AndAlso 动画样式 <> StyleEnum.Win10) Then Return Nothing
        Return ProgressRingRenderer.SampleFrame(获取内容绘制区域(), 圆弧厚度值 * DpiScale(),
                                                 动画运行中, 秒表.Elapsed.TotalMilliseconds,
                                                 DesignMode, 动画周期时长, 动画样式 = StyleEnum.Win10)
    End Function

    Private Function GetRingFrame() As ProgressRingRenderer.RingFrame
        If _hasAnimationFrame Then Return _animationFrame
        Return SampleRingFrame()
    End Function

    Private Function 获取内容绘制区域() As RectangleF
        Return New RectangleF(
            DeviceLayout.Padding.Left,
            DeviceLayout.Padding.Top,
            Math.Max(0.0F, CSng(Me.DeviceLayout.Width - DeviceLayout.Padding.Horizontal)),
            Math.Max(0.0F, CSng(Me.DeviceLayout.Height - DeviceLayout.Padding.Vertical)))
    End Function

#End Region

#Region "通用"
    Private ReadOnly 秒表 As New Stopwatch()
    Private ReadOnly 动画调度器 As D3D_AnimationHelper
    Private 动画运行中 As Boolean = False
    Private _animationFrame As ProgressRingRenderer.RingFrame
    Private _lastFrameBounds As Rectangle
    Private _hasAnimationFrame As Boolean

    Private Sub SetValue(Of T)(ByRef field As T, value As T)
        If Not EqualityComparer(Of T).Default.Equals(field, value) Then
            field = value
            请求GPU渲染()
        End If
    End Sub

    Private Function DpiScale() As Single
        Return D3D_DpiContext.FromControl(Me).Scale
    End Function

    Private Sub 请求GPU渲染(Optional immediate As Boolean = False)
        请求GPU渲染(New Rectangle(Point.Empty, Me.DeviceLayout.Size), immediate)
    End Sub

    Private Sub 请求GPU渲染(dirtyRect As Rectangle, Optional immediate As Boolean = False)
        If Me.IsDisposed Then Return
        D3D_InvalidationRouter.RequestRender(Me, dirtyRect)
    End Sub

    ''' <summary>开始播放动画</summary>
    Public Sub StartAnimation()
        If Not 动画运行中 Then
            动画运行中 = True
            秒表.Restart()
        End If
        更新动画计时器状态()
    End Sub

    ''' <summary>停止播放动画</summary>
    Public Sub StopAnimation()
        If Not 动画运行中 Then Return
        动画运行中 = False
        动画调度器.StopFrameLoop()
        秒表.Stop()
        ResetAnimationFrame()
    End Sub

    ''' <summary>当前动画是否正在播放</summary>
    <Browsable(False)>
    Public ReadOnly Property IsAnimating As Boolean
        Get
            Return 动画运行中
        End Get
    End Property

    Private Sub 动画帧回调(sender As Object, e As EventArgs)
        If Not 应运行动画计时器() Then
            动画调度器.StopFrameLoop()
            Return
        End If

        Dim sampledAt = Stopwatch.GetTimestamp()
        Dim frame = SampleRingFrame()
        Dim nextBounds = Rectangle.Intersect(ClientRectangle, frame.DirtyBounds())
        If nextBounds.Width > 0 AndAlso nextBounds.Height > 0 Then
            Dim dirty = If(_hasAnimationFrame, Rectangle.Union(_lastFrameBounds, nextBounds), ClientRectangle)
            _animationFrame = frame
            _lastFrameBounds = nextBounds
            _hasAnimationFrame = True
            D3D_InvalidationRouter.RequestRender(Me, dirty, queueForAnimationFrame:=RenderBackendStartup.Requested = RenderBackend.Direct3D12)
        End If

        If 动画帧率值 = 0 Then
            ' Easing yields at most 2005 degrees per Win11 cycle at either arc endpoint.
            ' Win10 dot speed peaks at 1260 degrees. Below 0.35 px of possible motion, let the clock sleep.
            Dim peakAngle = If(动画样式 = StyleEnum.Win10, 1260.0, 2005.0)
            Dim speed = peakAngle * (Math.PI / 180.0) * (frame.Orbit.Width / 2.0)
            Dim interval = If(speed > 0, 0.35 * 动画周期时长 / speed, 0.0)
            动画调度器.SetFrameLoopNotBefore(If(interval > 1.0, sampledAt + CLng(Math.Ceiling(interval * Stopwatch.Frequency / 1000.0)), 0L))
        End If
    End Sub

    Private Function 应运行动画计时器() As Boolean
        Return 动画运行中 AndAlso Not IsDisposed AndAlso IsHandleCreated AndAlso Visible AndAlso Enabled
    End Function

    Private Sub 更新动画计时器状态()
        If 动画调度器 Is Nothing Then Return
        If 应运行动画计时器() AndAlso Not SampleRingFrame().IsEmpty Then
            动画调度器.FPS = 动画帧率值
            If Not 动画调度器.IsFrameLoopRunning Then 动画调度器.StartFrameLoop(AddressOf 动画帧回调)
        Else
            动画调度器.StopFrameLoop()
        End If
    End Sub

    Private Sub ResetAnimationFrame()
        _hasAnimationFrame = False
        动画调度器?.SetFrameLoopNotBefore(0)
        更新动画计时器状态()
        请求GPU渲染()
    End Sub

    Private Sub 释放描边样式()
    End Sub

    Protected Overrides Sub OnHandleCreated(e As EventArgs)
        MyBase.OnHandleCreated(e)
        If 自动启动 AndAlso Not DesignMode AndAlso Not 动画运行中 Then
            StartAnimation()
        Else
            更新动画计时器状态()
        End If
    End Sub

    Protected Overrides Sub OnHandleDestroyed(e As EventArgs)
        动画调度器.StopFrameLoop()
        _hasAnimationFrame = False
        MyBase.OnHandleDestroyed(e)
    End Sub

    Protected Overrides Sub OnVisibleChanged(e As EventArgs)
        MyBase.OnVisibleChanged(e)
        _hasAnimationFrame = False
        更新动画计时器状态()
    End Sub

    Protected Overrides Sub OnParentChanged(e As EventArgs)
        MyBase.OnParentChanged(e)
        更新动画计时器状态()
    End Sub

    Protected Overrides Sub OnEnabledChanged(e As EventArgs)
        MyBase.OnEnabledChanged(e)
        If Not Enabled Then
            StopAnimation()
        Else
            更新动画计时器状态()
        End If
        请求GPU渲染()
    End Sub

    Protected Overrides Sub OnUIScaleChanged()
        ResetAnimationFrame()
    End Sub

    Protected Overrides Sub OnPaddingChanged(e As EventArgs)
        MyBase.OnPaddingChanged(e)
        ResetAnimationFrame()
    End Sub

    Protected Overrides Sub OnSizeChanged(e As EventArgs)
        MyBase.OnSizeChanged(e)
        ResetAnimationFrame()
    End Sub

    Protected Overrides Sub OnFontChanged(e As EventArgs)
        MyBase.OnFontChanged(e)
        请求GPU渲染()
    End Sub
#End Region

#Region "属性"
    Public Enum StyleEnum
        ''' <summary>Win11 样式：单段弧线旋转伸缩</summary>
        Win11
        ''' <summary>Win10 样式：多个圆点追逐旋转</summary>
        Win10
    End Enum

    Private 动画样式 As StyleEnum = StyleEnum.Win11
    <Category("动画"), Description("加载动画样式"), DefaultValue(GetType(StyleEnum), "Win11"), Browsable(True)>
    Public Property AnimationStyle As StyleEnum
        Get
            Return 动画样式
        End Get
        Set(value As StyleEnum)
            Dim updated = value
            If 动画样式 = updated Then Return
            动画样式 = updated
            ResetAnimationFrame()
        End Set
    End Property

    Private 圆弧颜色 As Color = Color.FromArgb(0, 120, 215)
    <Category("外观"), Description("圆弧/圆点颜色"), DefaultValue(GetType(Color), "0, 120, 215"), Browsable(True)>
    Public Property RingColor As Color
        Get
            Return 圆弧颜色
        End Get
        Set(value As Color)
            Dim updated = value
            If 圆弧颜色 = updated Then Return
            圆弧颜色 = updated
            ResetAnimationFrame()
        End Set
    End Property

    Private 禁用时遮罩颜色 As Color = Color.FromArgb(120, 0, 0, 0)
    <Category("外观"), Description("禁用（Enabled = False）时覆盖在主体区域上的遮罩颜色（受圆角裁剪，不影响圆角外的透明区域）。"), DefaultValue(GetType(Color), "120, 0, 0, 0"), Browsable(True)>
    Public Property DisabledOverlayColor As Color
        Get
            Return 禁用时遮罩颜色
        End Get
        Set(value As Color)
            SetValue(禁用时遮罩颜色, value)
        End Set
    End Property

    Private 圆弧厚度值 As Single = 3.0F
    <Category("布局"), Description("圆弧厚度（Win11 样式为弧线宽度，Win10 样式为圆点直径）"), DefaultValue(3.0F), Browsable(True)>
    Public Property RingThickness As Single
        Get
            Return 圆弧厚度值
        End Get
        Set(value As Single)
            Dim updated = Math.Max(1.0F, value)
            If 圆弧厚度值 = updated Then Return
            圆弧厚度值 = updated
            ResetAnimationFrame()
        End Set
    End Property

    Private 动画周期时长 As Integer = 1500
    <Category("动画"), Description("动画正好转一圈的时长 (毫秒)"), DefaultValue(1500), Browsable(True)>
    Public Property AnimationDuration As Integer
        Get
            Return 动画周期时长
        End Get
        Set(value As Integer)
            value = Math.Max(100, value)
            If 动画周期时长 = value Then Return
            动画周期时长 = value
            ResetAnimationFrame()
        End Set
    End Property

    Private 动画帧率值 As Integer = 60
    <Category("动画"), Description(GlobalOptions.动画帧率描述词), DefaultValue(60), Browsable(True)>
    Public Property AnimationFPS As Integer
        Get
            Return 动画帧率值
        End Get
        Set(value As Integer)
            ' 与其他动画控件保持一致：0 表示不限制帧率。
            value = Math.Max(0, value)
            If 动画帧率值 = value Then Return
            动画帧率值 = value
            动画调度器.SetFrameLoopNotBefore(0)
            更新动画计时器状态()
        End Set
    End Property

    Private 自动启动 As Boolean = True
    <Category("动画"), Description("控件创建后是否自动开始动画"), DefaultValue(True), Browsable(True)>
    Public Property AutoStart As Boolean
        Get
            Return 自动启动
        End Get
        Set(value As Boolean)
            自动启动 = value
        End Set
    End Property

    Private 超采样倍率 As Integer = 1
    <Category("渲染"), Description(GlobalOptions.超采样抗锯齿描述词), DefaultValue(GetType(GlobalOptions.SuperSamplingScaleEnum), "OFF"), Browsable(True)>
    Public Property SuperSamplingScale As GlobalOptions.SuperSamplingScaleEnum Implements D3D_ISuperSamplingSource.SuperSamplingScale
        Get
            Return 超采样倍率
        End Get
        Set(value As GlobalOptions.SuperSamplingScaleEnum)
            SetValue(超采样倍率, value)
        End Set
    End Property
#End Region

#Region "禁用属性"
    <Browsable(False), EditorBrowsable(EditorBrowsableState.Never), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Shadows Property AutoScroll As Boolean
        Get
            Return Nothing
        End Get
        Set(value As Boolean)
        End Set
    End Property
    <Browsable(False), EditorBrowsable(EditorBrowsableState.Never), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Shadows Property AutoScrollMargin As Size
        Get
            Return Nothing
        End Get
        Set(value As Size)
        End Set
    End Property
    <Browsable(False), EditorBrowsable(EditorBrowsableState.Never), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Shadows Property AutoScrollMinSize As Size
        Get
            Return Nothing
        End Get
        Set(value As Size)
        End Set
    End Property
    <Browsable(False), EditorBrowsable(EditorBrowsableState.Never), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Shadows Property AutoSize As Boolean
        Get
            Return Nothing
        End Get
        Set(value As Boolean)
        End Set
    End Property
    <Browsable(False), EditorBrowsable(EditorBrowsableState.Never), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Shadows Property AutoSizeMode As AutoSizeMode
        Get
            Return Nothing
        End Get
        Set(value As AutoSizeMode)
        End Set
    End Property
    <Browsable(False), EditorBrowsable(EditorBrowsableState.Never), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Shadows Property BorderStyle As BorderStyle
        Get
            Return Nothing
        End Get
        Set(value As BorderStyle)
        End Set
    End Property
    <Browsable(False), EditorBrowsable(EditorBrowsableState.Never), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Shadows Property BackgroundImage As Image
        Get
            Return Nothing
        End Get
        Set(value As Image)
        End Set
    End Property
    <Browsable(False), EditorBrowsable(EditorBrowsableState.Never), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Shadows Property BackgroundImageLayout As ImageLayout
        Get
            Return Nothing
        End Get
        Set(value As ImageLayout)
        End Set
    End Property
#End Region

End Class
