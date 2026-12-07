Imports System.ComponentModel
Imports System.ComponentModel.Design
Imports System.Numerics
Imports Vortice.Direct2D1

<ToolboxItem(True)>
<Designer("System.Windows.Forms.Design.ComponentDesigner, System.Design", GetType(IDesigner))>
<ProvideProperty("EnableMenu", GetType(Control))>
Public Class ModernContextMenu
    Inherits Component
    Implements D3D_ISuperSamplingSource
    Implements IExtenderProvider

    Public Enum BackdropModeEnum
        None = 0
        Auto = 1
        Image = 2
    End Enum

    Private ReadOnly 项目列表 As New List(Of ModernMenuItem)

    <Category("LakeUI"), Description("菜单项集合"), Browsable(True)>
    <DesignerSerializationVisibility(DesignerSerializationVisibility.Content)>
    Public ReadOnly Property Items As List(Of ModernMenuItem)
        Get
            Return 项目列表
        End Get
    End Property

    Private Shared Sub SetValue(Of T)(ByRef field As T, value As T)
        If Not EqualityComparer(Of T).Default.Equals(field, value) Then
            field = value
        End If
    End Sub

#Region "属性"

    Private 背景底色 As Color = Color.FromArgb(36, 36, 36)
    <Category("LakeUI"), Description("背景底色。非不透明时会先取样菜单下方的画面，再按 Alpha 叠加此颜色。"), DefaultValue(GetType(Color), "36, 36, 36"), Browsable(True)>
    Public Property BackColor As Color
        Get
            Return 背景底色
        End Get
        Set(value As Color)
            SetValue(背景底色, value)
        End Set
    End Property

    Private 背景颜色 As Color = Color.Transparent
    <Category("LakeUI"), Description("背景覆盖颜色，绘制在 BackColor 或 Backdrop 之上。"), DefaultValue(GetType(Color), "Transparent"), Browsable(True)>
    Public Property BackColor1 As Color
        Get
            Return 背景颜色
        End Get
        Set(value As Color)
            SetValue(背景颜色, value)
        End Set
    End Property

    Private 边框颜色 As Color = Color.FromArgb(80, 80, 80)
    <Category("LakeUI"), Description("边框颜色"), DefaultValue(GetType(Color), "80, 80, 80"), Browsable(True)>
    Public Property BorderColor As Color
        Get
            Return 边框颜色
        End Get
        Set(value As Color)
            SetValue(边框颜色, value)
        End Set
    End Property

    Private 边框宽度 As Integer = 1
    <Category("LakeUI"), Description("边框宽度"), DefaultValue(GetType(Integer), "1"), Browsable(True)>
    Public Property BorderSize As Integer
        Get
            Return 边框宽度
        End Get
        Set(value As Integer)
            If value < 0 Then value = 0
            SetValue(边框宽度, value)
        End Set
    End Property

    Private 项目高度 As Integer = 30
    <Category("LakeUI"), Description("项目高度"), DefaultValue(GetType(Integer), "30"), Browsable(True)>
    Public Property ItemHeight As Integer
        Get
            Return 项目高度
        End Get
        Set(value As Integer)
            If value < 1 Then value = 1
            SetValue(项目高度, value)
        End Set
    End Property

    Private 说明项高度 As Integer = 22
    <Category("LakeUI"), Description("小字说明项高度"), DefaultValue(GetType(Integer), "22"), Browsable(True)>
    Public Property DescriptionItemHeight As Integer
        Get
            Return 说明项高度
        End Get
        Set(value As Integer)
            If value < 1 Then value = 1
            SetValue(说明项高度, value)
        End Set
    End Property

    Private Shared ReadOnly 默认字体 As New Font("Microsoft YaHei UI", 9)
    Private 菜单字体 As New Font("Microsoft YaHei UI", 9)
    <Category("LakeUI"), Description("菜单字体"), Browsable(True)>
    Public Property MenuFont As Font
        Get
            Return 菜单字体
        End Get
        Set(value As Font)
            If value Is Nothing Then Return
            SetValue(菜单字体, value)
            InvalidateFontResources()
        End Set
    End Property
    Private Function ShouldSerializeMenuFont() As Boolean
        Return Not 菜单字体.Equals(默认字体)
    End Function
    Public Sub ResetMenuFont()
        MenuFont = New Font("Microsoft YaHei UI", 9)
    End Sub

    Private 文本颜色 As Color = Color.Silver
    <Category("LakeUI"), Description("文本颜色"), DefaultValue(GetType(Color), "Silver"), Browsable(True)>
    Public Property MenuForeColor As Color
        Get
            Return 文本颜色
        End Get
        Set(value As Color)
            SetValue(文本颜色, value)
        End Set
    End Property

    Private Shared ReadOnly 默认说明字体 As New Font("Microsoft YaHei UI", 8)
    Private 说明字体 As New Font("Microsoft YaHei UI", 8)
    <Category("LakeUI"), Description("小字说明项的字体"), Browsable(True)>
    Public Property DescriptionFont As Font
        Get
            Return 说明字体
        End Get
        Set(value As Font)
            If value Is Nothing Then Return
            SetValue(说明字体, value)
            InvalidateFontResources()
        End Set
    End Property
    Private Function ShouldSerializeDescriptionFont() As Boolean
        Return Not 说明字体.Equals(默认说明字体)
    End Function
    Public Sub ResetDescriptionFont()
        DescriptionFont = New Font("Microsoft YaHei UI", 8)
    End Sub

    Private 说明文本颜色 As Color = Color.CornflowerBlue
    <Category("LakeUI"), Description("小字说明项的文本颜色"), DefaultValue(GetType(Color), "CornflowerBlue"), Browsable(True)>
    Public Property DescriptionForeColor As Color
        Get
            Return 说明文本颜色
        End Get
        Set(value As Color)
            SetValue(说明文本颜色, value)
        End Set
    End Property

    Private 悬停背景颜色 As Color = Color.FromArgb(64, 64, 64)
    <Category("LakeUI"), Description("悬停背景颜色"), DefaultValue(GetType(Color), "64, 64, 64"), Browsable(True)>
    Public Property HoverBackColor As Color
        Get
            Return 悬停背景颜色
        End Get
        Set(value As Color)
            SetValue(悬停背景颜色, value)
        End Set
    End Property

    Private 按下背景颜色 As Color = Color.FromArgb(80, 80, 80)
    <Category("LakeUI"), Description("鼠标按下背景颜色"), DefaultValue(GetType(Color), "80, 80, 80"), Browsable(True)>
    Public Property PressedBackColor As Color
        Get
            Return 按下背景颜色
        End Get
        Set(value As Color)
            SetValue(按下背景颜色, value)
        End Set
    End Property

    Private 分割线颜色 As Color = Color.FromArgb(80, 80, 80)
    <Category("LakeUI"), Description("分割线颜色"), DefaultValue(GetType(Color), "80, 80, 80"), Browsable(True)>
    Public Property SeparatorColor As Color
        Get
            Return 分割线颜色
        End Get
        Set(value As Color)
            SetValue(分割线颜色, value)
        End Set
    End Property

    Private 分割线高度 As Integer = 2
    <Category("LakeUI"), Description("分割线高度"), DefaultValue(GetType(Integer), "2"), Browsable(True)>
    Public Property SeparatorHeight As Integer
        Get
            Return 分割线高度
        End Get
        Set(value As Integer)
            If value < 1 Then value = 1
            SetValue(分割线高度, value)
        End Set
    End Property

    Private 勾选颜色 As Color = Color.Silver
    <Category("LakeUI"), Description("勾选标记颜色"), DefaultValue(GetType(Color), "Silver"), Browsable(True)>
    Public Property CheckMarkColor As Color
        Get
            Return 勾选颜色
        End Get
        Set(value As Color)
            SetValue(勾选颜色, value)
        End Set
    End Property

    Private 勾选大小 As Integer = 10
    <Category("LakeUI"), Description("勾选标记大小"), DefaultValue(GetType(Integer), "10"), Browsable(True)>
    Public Property CheckMarkSize As Integer
        Get
            Return 勾选大小
        End Get
        Set(value As Integer)
            If value < 2 Then value = 2
            SetValue(勾选大小, value)
        End Set
    End Property

    Private 箭头颜色 As Color = Color.Silver
    <Category("LakeUI"), Description("子菜单箭头颜色"), DefaultValue(GetType(Color), "Silver"), Browsable(True)>
    Public Property ArrowColor As Color
        Get
            Return 箭头颜色
        End Get
        Set(value As Color)
            SetValue(箭头颜色, value)
        End Set
    End Property

    Private 箭头大小 As Integer = 10
    <Category("LakeUI"), Description("子菜单箭头大小"), DefaultValue(GetType(Integer), "10"), Browsable(True)>
    Public Property ArrowSize As Integer
        Get
            Return 箭头大小
        End Get
        Set(value As Integer)
            If value < 2 Then value = 2
            SetValue(箭头大小, value)
        End Set
    End Property

    Private 子菜单水平偏移 As Integer = 0
    <Category("LakeUI"), Description("子菜单相对父级菜单边缘的水平修正距离；正数远离，负数靠近。"), DefaultValue(GetType(Integer), "0"), Browsable(True)>
    Public Property SubMenuHorizontalOffset As Integer
        Get
            Return 子菜单水平偏移
        End Get
        Set(value As Integer)
            SetValue(子菜单水平偏移, value)
        End Set
    End Property

    Private 图标大小 As Integer = 24
    <Category("LakeUI"), Description("图标绘制大小，同时决定图标列宽度；0 = 不保留图标列"), DefaultValue(GetType(Integer), "24"), Browsable(True)>
    Public Property IconSize As Integer
        Get
            Return 图标大小
        End Get
        Set(value As Integer)
            If value < 0 Then value = 0
            SetValue(图标大小, value)
        End Set
    End Property

    Private 图标文字间距 As Integer = 10
    <Category("LakeUI"), Description("图标与文字之间的间距"), DefaultValue(GetType(Integer), "10"), Browsable(True)>
    Public Property IconTextSpacing As Integer
        Get
            Return 图标文字间距
        End Get
        Set(value As Integer)
            If value < 0 Then value = 0
            SetValue(图标文字间距, value)
        End Set
    End Property

    Private Const 勾选最小宽度 As Integer = 20

    Friend ReadOnly Property 有效图标列宽度 As Integer
        Get
            For Each item In 项目列表
                If Not item.IsSeparator AndAlso Not item.IsDescription AndAlso item.Checked Then
                    Return Math.Max(图标大小, Math.Max(勾选最小宽度, 勾选大小))
                End If
            Next
            Return 图标大小
        End Get
    End Property

    Private 内边距 As New Padding(1)
    <Category("LakeUI"), Description("菜单内边距"), DefaultValue(GetType(Padding), "1, 1, 1, 1"), Browsable(True)>
    Public Property MenuPadding As Padding
        Get
            Return 内边距
        End Get
        Set(value As Padding)
            SetValue(内边距, value)
        End Set
    End Property

    Private 菜单圆角半径 As Integer = 0
    <Category("LakeUI"), Description("菜单弹出界面圆角半径，0 = 直角矩形"), DefaultValue(GetType(Integer), "0"), Browsable(True)>
    Public Property CornerRadius As Integer
        Get
            Return 菜单圆角半径
        End Get
        Set(value As Integer)
            value = Math.Max(0, value)
            If 菜单圆角半径 = value Then Return
            菜单圆角半径 = value
            If 当前弹出窗口 IsNot Nothing AndAlso Not 当前弹出窗口.IsDisposed Then 当前弹出窗口.RefreshAppearance()
        End Set
    End Property

    Private 菜单阴影启用 As Boolean = False
    <Category("LakeUI - Shadow"), Description("是否显示菜单弹出界面阴影"), DefaultValue(False), Browsable(True)>
    Public Property ShadowEnabled As Boolean
        Get
            Return 菜单阴影启用
        End Get
        Set(value As Boolean)
            If 菜单阴影启用 = value Then Return
            菜单阴影启用 = value
            If 当前弹出窗口 IsNot Nothing AndAlso Not 当前弹出窗口.IsDisposed Then 当前弹出窗口.RefreshShadowSettings()
        End Set
    End Property

    Private 菜单阴影颜色 As Color = Color.Black
    <Category("LakeUI - Shadow"), Description("菜单弹出界面阴影颜色"), DefaultValue(GetType(Color), "Black"), Browsable(True)>
    Public Property ShadowColor As Color
        Get
            Return 菜单阴影颜色
        End Get
        Set(value As Color)
            If 菜单阴影颜色 = value Then Return
            菜单阴影颜色 = value
            If 当前弹出窗口 IsNot Nothing AndAlso Not 当前弹出窗口.IsDisposed Then 当前弹出窗口.RefreshShadowSettings()
        End Set
    End Property

    Private 菜单阴影深度 As Integer = 12
    <Category("LakeUI - Shadow"), Description("菜单弹出界面阴影扩展深度（逻辑像素）"), DefaultValue(12), Browsable(True)>
    Public Property ShadowDepth As Integer
        Get
            Return 菜单阴影深度
        End Get
        Set(value As Integer)
            value = Math.Max(0, value)
            If 菜单阴影深度 = value Then Return
            菜单阴影深度 = value
            If 当前弹出窗口 IsNot Nothing AndAlso Not 当前弹出窗口.IsDisposed Then 当前弹出窗口.RefreshShadowSettings()
        End Set
    End Property

    Private 菜单阴影不透明度 As Byte = 80
    <Category("LakeUI - Shadow"), Description("菜单弹出界面阴影不透明度（0-255）"), DefaultValue(CByte(80)), Browsable(True)>
    Public Property ShadowOpacity As Byte
        Get
            Return 菜单阴影不透明度
        End Get
        Set(value As Byte)
            If 菜单阴影不透明度 = value Then Return
            菜单阴影不透明度 = value
            If 当前弹出窗口 IsNot Nothing AndAlso Not 当前弹出窗口.IsDisposed Then 当前弹出窗口.RefreshShadowSettings()
        End Set
    End Property

    Private 超采样倍率 As Integer = 1
    <Category("LakeUI"), Description(GlobalOptions.超采样抗锯齿描述词), DefaultValue(GetType(GlobalOptions.SuperSamplingScaleEnum), "OFF"), Browsable(True)>
    Public Property SuperSamplingScale As GlobalOptions.SuperSamplingScaleEnum Implements D3D_ISuperSamplingSource.SuperSamplingScale
        Get
            Return 超采样倍率
        End Get
        Set(value As GlobalOptions.SuperSamplingScaleEnum)
            SetValue(超采样倍率, value)
        End Set
    End Property

    Private 悬停圆角半径 As Integer = 0
    <Category("LakeUI"), Description("悬停高亮圆角半径，0 = 直角矩形"), DefaultValue(GetType(Integer), "0"), Browsable(True)>
    Public Property HoverRadius As Integer
        Get
            Return 悬停圆角半径
        End Get
        Set(value As Integer)
            If value < 0 Then value = 0
            SetValue(悬停圆角半径, value)
        End Set
    End Property

    Private 项目内边距 As New Padding(5, 0, 0, 0)
    <Category("LakeUI"), Description("菜单项内边距"), DefaultValue(GetType(Padding), "5, 0, 0, 0"), Browsable(True)>
    Public Property ItemPadding As Padding
        Get
            Return 项目内边距
        End Get
        Set(value As Padding)
            SetValue(项目内边距, value)
        End Set
    End Property

    Private 动画时长 As Integer = 300
    <Category("LakeUI"), Description("菜单悬停、展开和关闭动画时长（毫秒），0 = 无动画"), DefaultValue(GetType(Integer), "300"), Browsable(True)>
    Public Property AnimationDuration As Integer
        Get
            Return 动画时长
        End Get
        Set(value As Integer)
            SetValue(动画时长, Math.Max(0, value))
        End Set
    End Property

    Private 动画帧率 As Integer = 60
    <Category("LakeUI"), Description(GlobalOptions.动画帧率描述词), DefaultValue(60), Browsable(True)>
    Public Property AnimationFPS As Integer
        Get
            Return 动画帧率
        End Get
        Set(value As Integer)
            动画帧率 = Math.Max(0, value)
        End Set
    End Property

    Private 毛玻璃模式 As BackdropModeEnum = BackdropModeEnum.None
    <Category("LakeUI - Backdrop"), Description("毛玻璃 / 亚克力背景模式。Auto = Show 时截取菜单所在屏幕区域；Image = 使用 BackdropImage。"), DefaultValue(GetType(BackdropModeEnum), "None"), Browsable(True)>
    Public Property BackdropMode As BackdropModeEnum
        Get
            Return 毛玻璃模式
        End Get
        Set(value As BackdropModeEnum)
            SetValue(毛玻璃模式, value)
        End Set
    End Property

    Private 毛玻璃图片 As Image = Nothing
    <Category("LakeUI - Backdrop"), Description("Image 模式下作为模糊源的图片（cover 撑满菜单）。"), DefaultValue(GetType(Image), Nothing), Browsable(True)>
    Public Property BackdropImage As Image
        Get
            Return 毛玻璃图片
        End Get
        Set(value As Image)
            SetValue(毛玻璃图片, value)
        End Set
    End Property

    Private 毛玻璃Tint颜色 As Color = Color.FromArgb(120, 32, 32, 32)
    <Category("LakeUI - Backdrop"), Description("毛玻璃背景 tint 叠加颜色（含 Alpha）。"), DefaultValue(GetType(Color), "120, 32, 32, 32"), Browsable(True)>
    Public Property BackdropTintColor As Color
        Get
            Return 毛玻璃Tint颜色
        End Get
        Set(value As Color)
            SetValue(毛玻璃Tint颜色, value)
        End Set
    End Property

    Private 毛玻璃模糊半径 As Integer = 24
    <Category("LakeUI - Backdrop"), Description("毛玻璃模糊半径（逻辑像素）。1 - 96。"), DefaultValue(24), Browsable(True)>
    Public Property BackdropBlurRadius As Integer
        Get
            Return 毛玻璃模糊半径
        End Get
        Set(value As Integer)
            value = Math.Max(1, Math.Min(96, value))
            SetValue(毛玻璃模糊半径, value)
        End Set
    End Property

    Private 毛玻璃模糊次数 As Integer = 3
    <Category("LakeUI - Backdrop"), Description("box blur 通过次数（1=方框, 3≈高斯）。"), DefaultValue(3), Browsable(True)>
    Public Property BackdropBlurPasses As Integer
        Get
            Return 毛玻璃模糊次数
        End Get
        Set(value As Integer)
            value = Math.Max(1, Math.Min(5, value))
            SetValue(毛玻璃模糊次数, value)
        End Set
    End Property

    Private 毛玻璃下采样 As Integer = 4
    <Category("LakeUI - Backdrop"), Description("下采样倍率（建议 1/2/4/6/8，越大越快越糊）。"), DefaultValue(4), Browsable(True)>
    Public Property BackdropDownsampleFactor As Integer
        Get
            Return 毛玻璃下采样
        End Get
        Set(value As Integer)
            value = Math.Max(1, value)
            SetValue(毛玻璃下采样, value)
        End Set
    End Property

    Private 毛玻璃噪点不透明度 As Byte = 18
    <Category("LakeUI - Backdrop"), Description("噪点叠加层不透明度 (0-255)。0 = 关闭噪点。"), DefaultValue(GetType(Byte), "18"), Browsable(True)>
    Public Property BackdropNoiseOpacity As Byte
        Get
            Return 毛玻璃噪点不透明度
        End Get
        Set(value As Byte)
            SetValue(毛玻璃噪点不透明度, value)
        End Set
    End Property

    Private 毛玻璃噪点缩放 As Single = 1.0F
    <Category("LakeUI - Backdrop"), Description("噪点 tile 缩放（>1 颗粒变粗）。"), DefaultValue(1.0F), Browsable(True)>
    Public Property BackdropNoiseScale As Single
        Get
            Return 毛玻璃噪点缩放
        End Get
        Set(value As Single)
            value = Math.Max(0.1F, value)
            SetValue(毛玻璃噪点缩放, value)
        End Set
    End Property

#End Region

#Region "绑定控件（IExtenderProvider）"

    Private ReadOnly 绑定控件集合 As New Dictionary(Of Control, Boolean)

    Public Function CanExtend(extendee As Object) As Boolean Implements IExtenderProvider.CanExtend
        Return TypeOf extendee Is Control
    End Function

    <Category("LakeUI"), Description("启用后右键该控件将自动弹出此 ModernContextMenu")>
    <DefaultValue(False)>
    Public Function GetEnableMenu(control As Control) As Boolean
        Dim result As Boolean = False
        绑定控件集合.TryGetValue(control, result)
        Return result
    End Function

    Public Sub SetEnableMenu(control As Control, value As Boolean)
        If value Then
            If Not 绑定控件集合.ContainsKey(control) Then
                AddHandler control.MouseUp, AddressOf 绑定控件_MouseUp
                AddHandler control.Disposed, AddressOf 绑定控件_Disposed
            End If
            绑定控件集合(control) = True
        Else
            If 绑定控件集合.ContainsKey(control) Then
                RemoveHandler control.MouseUp, AddressOf 绑定控件_MouseUp
                RemoveHandler control.Disposed, AddressOf 绑定控件_Disposed
                绑定控件集合.Remove(control)
            End If
        End If
    End Sub

    Private Sub 绑定控件_MouseUp(sender As Object, e As MouseEventArgs)
        If e.Button = MouseButtons.Right Then
            Dim ctrl = DirectCast(sender, Control)
            Show(ctrl, e.Location)
        End If
    End Sub

    Private Sub 绑定控件_Disposed(sender As Object, e As EventArgs)
        Dim ctrl = DirectCast(sender, Control)
        SetEnableMenu(ctrl, False)
    End Sub

#End Region

#Region "事件"

    Public Event MenuClosed As EventHandler

    Friend Sub 通知菜单关闭()
        当前弹出窗口 = Nothing
        RaiseEvent MenuClosed(Me, EventArgs.Empty)
    End Sub

#End Region

#Region "显示与关闭"

    Private 当前弹出窗口 As MenuPopupForm = Nothing

    Friend Sub EnsureItemOwners()
        For Each item In 项目列表
            If item IsNot Nothing Then item.Owner = Me
        Next
    End Sub

    Friend Sub InvalidateFontResources()
        EnsureItemOwners()
        If 当前弹出窗口 IsNot Nothing AndAlso Not 当前弹出窗口.IsDisposed Then
            当前弹出窗口.RefreshFontResources()
        End If
    End Sub

    Public Sub Show(x As Integer, y As Integer)
        Close()
        If 项目列表.Count = 0 Then Return
        EnsureItemOwners()
        当前弹出窗口 = New MenuPopupForm(Me, Nothing)
        当前弹出窗口.ShowAt(x, y)
    End Sub

    Public Sub Show(control As Control, location As Point)
        Dim screenPoint = control.PointToScreen(location)
        Show(screenPoint.X, screenPoint.Y)
    End Sub

    Public Sub Show(control As Control, x As Integer, y As Integer)
        Show(control, New Point(x, y))
    End Sub

    Public Sub Close()
        If 当前弹出窗口 IsNot Nothing AndAlso Not 当前弹出窗口.IsDisposed Then
            当前弹出窗口.关闭全部()
        End If
        当前弹出窗口 = Nothing
    End Sub

#End Region

#Region "弹出窗口"

    Friend Class MenuPopupForm
        Inherits PopupForm
        Implements IMessageFilter, D3D_IGpuRenderable, D3D_IGpuInvalidationSource, D3D_ISuperSamplingSource, V5_IGpuPresentationSource

        Private ReadOnly 菜单 As ModernContextMenu

        Private ReadOnly Property SuperSamplingScale As GlobalOptions.SuperSamplingScaleEnum Implements D3D_ISuperSamplingSource.SuperSamplingScale
            Get
                Return If(菜单 Is Nothing, GlobalOptions.SuperSamplingScaleEnum.OFF, 菜单.SuperSamplingScale)
            End Get
        End Property
        Private ReadOnly 父弹窗 As MenuPopupForm
        Private 悬停索引 As Integer = -1
        Private 子菜单弹窗 As MenuPopupForm = Nothing
        Private 正在关闭子菜单弹窗 As MenuPopupForm = Nothing
        Private ReadOnly 项目区域列表 As New List(Of Rectangle)
        Private 正在关闭 As Boolean = False
        Private 鼠标按下 As Boolean = False
        Private 关闭后触发项目 As ModernMenuItem = Nothing

        ' 悬停动画相关
        Private ReadOnly 动画秒表 As New Stopwatch()
        Private 动画计时器 As D3D_AnimationHelper
        Private 动画起始Y As Single = -1
        Private 动画目标Y As Single = -1
        Private 动画当前Y As Single = -1
        Private 动画起始高度 As Single = 0
        Private 动画目标高度 As Single = 0
        Private 动画当前高度 As Single = 0
        Private 动画中 As Boolean = False
        Private 动画显示高亮 As Boolean = False

        ' 展开关闭动画相关
        Private ReadOnly 展开关闭秒表 As New Stopwatch()
        Private 展开关闭计时器 As D3D_AnimationHelper
        Private 展开关闭动画中 As Boolean = False
        Private 正在关闭动画 As Boolean = False
        Private 最终高度 As Integer
        Private 展开关闭起始高度 As Single = 1.0F
        Private 展开关闭目标高度 As Single = 1.0F
        Private 展开关闭当前高度 As Single = 1.0F
        Private 动画裁剪高度 As Integer = -1

        Private _backdrop As D3D_PopupBackdropRenderer
        Private _shadow As ShadowWindow

        Private Sub 释放D2D资源()
            If _backdrop IsNot Nothing Then
                Try : _backdrop.Dispose() : Catch : End Try
                _backdrop = Nothing
            End If
        End Sub

        Private Const WM_LBUTTONDOWN As Integer = &H201
        Private Const WM_RBUTTONDOWN As Integer = &H204
        Private Const WM_MBUTTONDOWN As Integer = &H207
        Private Const WM_NCLBUTTONDOWN As Integer = &HA1
        Private Const WM_KEYDOWN As Integer = &H100
        Private Const WM_ACTIVATEAPP As Integer = &H1C

        Protected Overrides ReadOnly Property CreateParams As CreateParams
            Get
                Dim cp = MyBase.CreateParams
                cp.ClassStyle = cp.ClassStyle Or &H20000
                Return cp
            End Get
        End Property

        Protected Overrides Sub WndProc(ByRef m As Message)
            MyBase.WndProc(m)
            If m.Msg = WM_ACTIVATEAPP AndAlso m.WParam = IntPtr.Zero Then
                ' 显示阶段可能收到一次应用失活消息（顶层 NOACTIVATE 弹窗常见）。
                ' 展开动画尚未完成时不能把它当作外部关闭，否则展开计时器会被
                ' 反向关闭逻辑抢先停止，表现为只有时长、没有展开画面。
                If Not 正在关闭 AndAlso Not 正在关闭动画 AndAlso Not 展开关闭动画中 Then BeginInvoke(Sub() 关闭全部())
            End If
        End Sub

        Friend Sub New(menu As ModernContextMenu, parent As MenuPopupForm)
            菜单 = menu
            父弹窗 = parent
            ' 顶层 Form 不接受透明 BackColor；实际透明效果由背景抓取帧完成。
            BackColor = 获取窗体回退背景色(menu)
            SetStyle(ControlStyles.AllPaintingInWmPaint Or ControlStyles.UserPaint Or ControlStyles.OptimizedDoubleBuffer, True)

            动画计时器 = 创建动画计时器(menu.动画帧率)
            展开关闭计时器 = 创建动画计时器(menu.动画帧率)
        End Sub

        Protected Overrides Sub OnHandleCreated(e As EventArgs)
            MyBase.OnHandleCreated(e)
            If DwmWindowStyle.IsCornerModeSupported Then
                DwmWindowStyle.SetCornerMode(Handle, DwmWindowStyle.CornerMode.Square)
            End If
        End Sub

        Private Shared Function 获取窗体回退背景色(menu As ModernContextMenu) As Color
            If menu.背景底色.A = 255 Then Return menu.背景底色
            If menu.背景颜色.A = 255 Then Return menu.背景颜色
            Return Color.FromArgb(36, 36, 36)
        End Function

        Private Shared Function FrameIntervalMilliseconds(fps As Integer) As Integer
            If fps <= 0 Then Return 1
            fps = Math.Max(1, fps)
            Return Math.Max(1, CInt(Math.Ceiling(1000.0R / fps)))
        End Function

        Private Function 创建动画计时器(fps As Integer) As D3D_AnimationHelper
            Return New D3D_AnimationHelper(Me) With {.FPS = fps, .FrameLoopRequestsInvalidate = False}
        End Function

        Private Function DpiScale() As Single
            Return D3D_DpiContext.FromControl(Me).Scale
        End Function

        Private Function GetMenuBorderWidth(scale As Single) As Single
            Return If(菜单.边框宽度 > 0, Math.Max(1.0F, 菜单.边框宽度 * scale), 0.0F)
        End Function

        Friend Sub ShowAt(x As Integer, y As Integer)
            菜单.EnsureItemOwners()
            计算布局()
            最终高度 = Me.Height
            Me.Location = New Point(x, y)
            Dim scr = Screen.FromPoint(New Point(x, y)).WorkingArea
            If Me.Right > scr.Right Then Me.Left = scr.Right - Me.Width
            If Me.Bottom > scr.Bottom Then Me.Top = y - Me.Height
            If Me.Left < scr.Left Then Me.Left = scr.Left
            If Me.Top < scr.Top Then Me.Top = scr.Top
            应用弹出区域()
            Dim captureAfterShow = 准备毛玻璃背景()
            If 父弹窗 Is Nothing Then Application.AddMessageFilter(Me)
            If 菜单.动画时长 > 0 Then
                展开关闭起始高度 = 1.0F
                展开关闭目标高度 = 最终高度
                展开关闭当前高度 = 展开关闭起始高度
                展开关闭动画中 = True
                正在关闭动画 = False
                Me.Size = New Size(Me.Width, 最终高度)
                设置展开关闭裁剪高度(1)
                Me.Show()
                更新阴影()
                ' Show 可能触发失活回调并重入关闭；不要覆盖已经建立的关闭状态。
                If Not 正在关闭动画 AndAlso Not 正在关闭 AndAlso Not IsDisposed Then
                    展开关闭秒表.Restart()
                    启动展开关闭驱动()
                End If
            Else
                Me.Show()
                更新阴影()
            End If
            If captureAfterShow Then QueueVisibleBackdrop()
        End Sub

        Friend Sub ShowSubMenuAt(parentBounds As Rectangle, y As Integer, offsetX As Integer)
            菜单.EnsureItemOwners()
            计算布局()
            最终高度 = Me.Height

            Dim scr = Screen.FromRectangle(parentBounds).WorkingArea
            Dim rightX As Integer = parentBounds.Right + offsetX
            Dim leftX As Integer = parentBounds.Left - Me.Width - offsetX
            Dim canOpenRight As Boolean = rightX + Me.Width <= scr.Right
            Dim canOpenLeft As Boolean = leftX >= scr.Left
            Dim x As Integer = If(canOpenRight OrElse Not canOpenLeft, rightX, leftX)

            Me.Location = New Point(x, y)
            If Me.Right > scr.Right Then Me.Left = scr.Right - Me.Width
            If Me.Bottom > scr.Bottom Then Me.Top = y - Me.Height
            If Me.Left < scr.Left Then Me.Left = scr.Left
            If Me.Top < scr.Top Then Me.Top = scr.Top
            应用弹出区域()
            Dim captureAfterShow = 准备毛玻璃背景()
            If 菜单.动画时长 > 0 Then
                展开关闭起始高度 = 1.0F
                展开关闭目标高度 = 最终高度
                展开关闭当前高度 = 展开关闭起始高度
                展开关闭动画中 = True
                正在关闭动画 = False
                Me.Size = New Size(Me.Width, 最终高度)
                设置展开关闭裁剪高度(1)
                Me.Show()
                更新阴影()
                If Not 正在关闭动画 AndAlso Not 正在关闭 AndAlso Not IsDisposed Then
                    展开关闭秒表.Restart()
                    启动展开关闭驱动()
                End If
            Else
                Me.Show()
                更新阴影()
            End If
            If captureAfterShow Then QueueVisibleBackdrop()
        End Sub

        Friend Sub RefreshFontResources()
            菜单.EnsureItemOwners()
            计算布局()
            最终高度 = Me.Height
            If 子菜单弹窗 IsNot Nothing AndAlso Not 子菜单弹窗.IsDisposed Then
                子菜单弹窗.RefreshFontResources()
            End If
            InvalidateGpuTextResources()
            RequestGpuRender()
        End Sub

        Private Shared Function ToPopupBackdropMode(mode As BackdropModeEnum) As PopupBackdropMode
            Select Case mode
                Case BackdropModeEnum.Auto
                    Return PopupBackdropMode.Auto
                Case BackdropModeEnum.Image
                    Return PopupBackdropMode.Image
                Case Else
                    Return PopupBackdropMode.None
            End Select
        End Function

        Private Function HasBackdropFrame() As Boolean
            Return _backdrop IsNot Nothing AndAlso _backdrop.HasFrame
        End Function

        Private Function 准备毛玻璃背景() As Boolean
            If _backdrop Is Nothing Then _backdrop = New D3D_PopupBackdropRenderer(Me)
            Dim samplesUnderlyingBackground As Boolean =
                菜单.毛玻璃模式 = BackdropModeEnum.None AndAlso 菜单.背景底色.A < 255
            _backdrop.TransientExcludeOnCapture = samplesUnderlyingBackground
            _backdrop.RequireTransientExclusion = samplesUnderlyingBackground AndAlso OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)
            _backdrop.AdditionalTransientExcludeHandle = IntPtr.Zero

            If samplesUnderlyingBackground Then
                ' 与控件 BackgroundSource 的语义一致：先取得底层成品画面，再叠加半透明背景色。
                ' passes=0 会保留原始像素，并强制使用 1:1 采样，不产生 Backdrop 模糊。
                _backdrop.Configure(PopupBackdropMode.Auto,
                                    Nothing,
                                    Color.Transparent,
                                    1,
                                    0,
                                    1,
                                    0,
                                    1.0F)
            Else
                _backdrop.Configure(ToPopupBackdropMode(菜单.毛玻璃模式),
                                    菜单.毛玻璃图片,
                                    菜单.毛玻璃Tint颜色,
                                    菜单.毛玻璃模糊半径,
                                    菜单.毛玻璃模糊次数,
                                    菜单.毛玻璃下采样,
                                    菜单.毛玻璃噪点不透明度,
                                    菜单.毛玻璃噪点缩放)
            End If
            If _backdrop.RequireTransientExclusion Then Return True
            _backdrop.Prepare(Me.Bounds, True)
            If samplesUnderlyingBackground Then _backdrop.WaitForFrame(250)
            Return False
        End Function

        Private Sub QueueVisibleBackdrop()
            If IsDisposed OrElse Not IsHandleCreated OrElse Not Visible OrElse 正在关闭 OrElse 正在关闭动画 OrElse _backdrop Is Nothing Then Return
            ' Capture after Show so the worker can exclude the actual menu and shadow HWNDs.
            If _shadow IsNot Nothing AndAlso Not _shadow.IsDisposed AndAlso _shadow.IsHandleCreated Then
                _backdrop.AdditionalTransientExcludeHandle = _shadow.Handle
            End If
            _backdrop.Prepare(Me.Bounds, True)
        End Sub

        Private Sub 计算布局()
            Dim s As Single = DpiScale()
            Dim padL As Integer = CInt(菜单.内边距.Left * s)
            Dim padR As Integer = CInt(菜单.内边距.Right * s)
            Dim padT As Integer = CInt(菜单.内边距.Top * s)
            Dim padB As Integer = CInt(菜单.内边距.Bottom * s)
            Dim border As Integer = CInt(Math.Ceiling(GetMenuBorderWidth(s)))
            Dim currentY As Integer = padT + border
            Dim maxContentWidth As Integer = CInt(80 * s)
            项目区域列表.Clear()

            Dim iconCol As Integer = CInt(菜单.有效图标列宽度 * s)
            Dim ipL As Integer = CInt(菜单.项目内边距.Left * s)
            Dim ipR As Integer = CInt(菜单.项目内边距.Right * s)
            Dim iconTextGap As Integer = If(iconCol > 0, CInt(菜单.图标文字间距 * s), 0)
            Dim arrowExtra As Integer = CInt(20 * s)

            For Each item In 菜单.项目列表
                If item.IsSeparator Then
                    Dim sepH As Integer = CInt(菜单.分割线高度 * s)
                    项目区域列表.Add(New Rectangle(0, currentY, 0, sepH))
                    currentY += sepH
                Else
                    Dim font = If(item.IsDescription, If(item.Font, 菜单.说明字体), If(item.Font, 菜单.菜单字体))
                    Dim textWidth = TextRenderer.MeasureText(item.Text, font).Width
                    Dim w = ipL + iconCol + iconTextGap + textWidth + ipR + arrowExtra
                    If Not item.IsDescription AndAlso item.SubMenu IsNot Nothing Then w += arrowExtra
                    maxContentWidth = Math.Max(maxContentWidth, w)
                    Dim h As Integer = CInt(If(item.IsDescription, 菜单.说明项高度, 菜单.项目高度) * s)
                    项目区域列表.Add(New Rectangle(0, currentY, 0, h))
                    currentY += h
                End If
            Next

            Dim contentWidth = maxContentWidth + padL + padR
            Dim totalWidth = contentWidth + border * 2
            Dim totalHeight = currentY + padB + border
            Dim itemX = border + padL
            Dim itemWidth = totalWidth - border * 2 - padL - padR

            For i = 0 To 项目区域列表.Count - 1
                Dim r = 项目区域列表(i)
                项目区域列表(i) = New Rectangle(itemX, r.Y, itemWidth, r.Height)
            Next

            Me.ClientSize = New Size(totalWidth, totalHeight)
        End Sub

#Region "绘制"

        Protected Overrides Sub OnPaint(e As PaintEventArgs)
            If Not D3D_PaintBridge.PaintRenderable(e, Me, Me) Then MyBase.OnPaint(e)
        End Sub

        Public Sub RenderGpu(context As D3D_PaintContext) Implements D3D_IGpuRenderable.RenderGpu
            If ClientSize.Width <= 0 OrElse ClientSize.Height <= 0 Then Return

            Dim hasBackdrop = DrawBackdrop_GPU(context)
            DrawGraphicsContent_GPU(context, hasBackdrop)
            DrawAllText_GPU(context)
        End Sub

        Private Function 获取菜单圆角() As Single
            Dim radius As Single = 菜单.菜单圆角半径 * DpiScale()
            Return Math.Max(0.0F, Math.Min(radius, Math.Min(ClientSize.Width, ClientSize.Height) / 2.0F))
        End Function

        Private Sub 应用弹出区域(Optional clippedHeight As Integer = -1)
            If IsDisposed OrElse Width <= 0 OrElse Height <= 0 Then Return
            Dim oldRegion As Region = Me.Region
            Dim bounds As New Rectangle(0, 0, Width, Height)
            Dim radius As Single = 获取菜单圆角()
            Dim visibleBounds As New Rectangle(0, 0, Width, If(clippedHeight > 0, Math.Min(clippedHeight, Height), Height))
            Dim newRegion As Region
            If radius > 0 Then
                Using path = D3D_RectangleRenderer.创建圆角矩形路径(bounds, radius)
                    newRegion = New Region(path)
                End Using
                If visibleBounds <> bounds Then newRegion.Intersect(visibleBounds)
            Else
                newRegion = New Region(visibleBounds)
            End If
            Me.Region = newRegion
            If oldRegion IsNot Nothing Then oldRegion.Dispose()
        End Sub

        Friend Sub RefreshAppearance()
            应用弹出区域(If(动画裁剪高度 > 0, 动画裁剪高度, -1))
            RequestGpuRender()
        End Sub

        Friend Sub RefreshShadowSettings()
            _shadow?.ForceReset()
            更新阴影()
        End Sub

        Public Function GetRenderBounds() As Rectangle Implements D3D_IGpuInvalidationSource.GetRenderBounds
            Return New Rectangle(Point.Empty, Me.Size)
        End Function

        Private Sub RequestGpuRender(Optional immediate As Boolean = False)
            RequestGpuRender(New Rectangle(Point.Empty, Me.Size), immediate)
        End Sub

        Private Sub RequestGpuRender(dirtyRect As Rectangle, Optional immediate As Boolean = False)
            If IsDisposed OrElse Disposing Then Return
            D3D_InvalidationRouter.RequestRender(Me, dirtyRect)
        End Sub

        Private Sub InvalidateGpuTextResources()
            D3D_RenderCore.InvalidateExistingTextResources(Me)
        End Sub

        Private Function DrawBackdrop_GPU(context As D3D_PaintContext) As Boolean
            If Not HasBackdropFrame() Then Return False
            Return _backdrop.Draw(context, New RectangleF(0, 0, ClientSize.Width, ClientSize.Height))
        End Function

        Private Sub DrawGraphicsContent_GPU(context As D3D_PaintContext, hasBackdrop As Boolean)
            Dim bounds As New RectangleF(0, 0, ClientSize.Width, ClientSize.Height)
            Dim explicitBackdrop As Boolean = 菜单.毛玻璃模式 <> BackdropModeEnum.None

            Dim radius As Single = 获取菜单圆角()
            If Not hasBackdrop Then
                If 菜单.背景底色.A > 0 Then FillRoundedRect_GPU(context, bounds, radius, 菜单.背景底色)
            ElseIf Not explicitBackdrop AndAlso 菜单.背景底色.A > 0 Then
                FillRoundedRect_GPU(context, bounds, radius, 菜单.背景底色)
            End If

            If 菜单.背景颜色.A > 0 Then FillRoundedRect_GPU(context, bounds, radius, 菜单.背景颜色)

            MessageDialogRendering.DrawRoundedRectangle(context, bounds, 菜单.边框颜色, GetMenuBorderWidth(DpiScale()), radius)

            DrawHoverHighlight_GPU(context)

            For i = 0 To 菜单.项目列表.Count - 1
                If i >= 项目区域列表.Count Then Exit For
                Dim item = 菜单.项目列表(i)
                Dim rect = 项目区域列表(i)
                If item.IsSeparator Then
                    DrawSeparator_GPU(context, rect)
                ElseIf Not item.IsDescription Then
                    DrawItemGraphics_GPU(context, item, rect)
                End If
            Next
        End Sub

        Private Sub DrawSeparator_GPU(context As D3D_PaintContext, rect As Rectangle)
            Dim lineY As Single = rect.Y + (rect.Height - 1) / 2.0F
            context.FillRectangle(New RectangleF(rect.X, lineY, rect.Width, 1.0F), 菜单.分割线颜色)
        End Sub

        Private Sub DrawHoverHighlight_GPU(context As D3D_PaintContext)
            If Not 动画显示高亮 OrElse 项目区域列表.Count = 0 Then Return
            Dim highlightRect As New RectangleF(
                项目区域列表(0).X, 动画当前Y,
                项目区域列表(0).Width, 动画当前高度)
            Dim highlightColor As Color = If(鼠标按下, 菜单.按下背景颜色, 菜单.悬停背景颜色)
            If highlightColor.A = 0 Then Return

            If 菜单.悬停圆角半径 > 0 Then
                Dim radius As Single = Math.Min(菜单.悬停圆角半径 * DpiScale(), highlightRect.Height / 2.0F)
                FillRoundedRect_GPU(context, highlightRect, radius, highlightColor)
            Else
                context.FillRectangle(highlightRect, highlightColor)
            End If
        End Sub

        Private Sub DrawItemGraphics_GPU(context As D3D_PaintContext, item As ModernMenuItem, rect As Rectangle)
            Dim s As Single = DpiScale()
            Dim ipL As Integer = CInt(菜单.项目内边距.Left * s)
            Dim iconCol As Integer = CInt(菜单.有效图标列宽度 * s)

            If iconCol > 0 Then
                Dim iconX As Integer = rect.X + ipL
                Dim iconY As Integer = rect.Y + (rect.Height - iconCol) \ 2
                Dim iconRect As New RectangleF(iconX, iconY, iconCol, iconCol)

                If item.Checked Then DrawCheckMark_GPU(context, iconRect)
                If item.Icon IsNot Nothing Then context.DrawImage(item.Icon, iconRect)
            End If

            If item.SubMenu IsNot Nothing Then
                Dim arrowW As Integer = CInt(16 * s)
                DrawArrow_GPU(context, New Rectangle(rect.Right - arrowW, rect.Y, arrowW, rect.Height))
            End If
        End Sub

        Private Sub DrawAllText_GPU(context As D3D_PaintContext)
            Dim s As Single = DpiScale()
            Dim iconCol As Integer = CInt(菜单.有效图标列宽度 * s)
            Dim ipL As Integer = CInt(菜单.项目内边距.Left * s)
            Dim ipR As Integer = CInt(菜单.项目内边距.Right * s)
            Dim ipT As Integer = CInt(菜单.项目内边距.Top * s)
            Dim ipB As Integer = CInt(菜单.项目内边距.Bottom * s)
            Dim iconTextGap As Integer = If(iconCol > 0, CInt(菜单.图标文字间距 * s), 0)

            For i = 0 To 菜单.项目列表.Count - 1
                If i >= 项目区域列表.Count Then Exit For
                Dim item = 菜单.项目列表(i)
                If item.IsSeparator Then Continue For
                Dim rect = 项目区域列表(i)
                Dim x As Integer = rect.X + ipL + iconCol + iconTextGap
                Dim font As Font
                Dim foreColor As Color
                If item.IsDescription Then
                    font = If(item.Font, 菜单.说明字体)
                    foreColor = If(item.ForeColor <> Color.Empty, item.ForeColor, 菜单.说明文本颜色)
                Else
                    font = If(item.Font, 菜单.菜单字体)
                    foreColor = If(item.ForeColor <> Color.Empty, item.ForeColor, 菜单.文本颜色)
                End If
                If font Is Nothing OrElse foreColor.A = 0 Then Continue For

                Dim arrowSpace As Integer = If(Not item.IsDescription AndAlso item.SubMenu IsNot Nothing, CInt(20 * s), 0)
                Dim textRect As New RectangleF(x, rect.Y + ipT, rect.Width - ipL - iconCol - iconTextGap - ipR - arrowSpace, rect.Height - ipT - ipB)
                If textRect.Width <= 0 OrElse textRect.Height <= 0 Then Continue For

                context.DrawText(If(item.Text, ""), font, foreColor, textRect,
                                 Vortice.DirectWrite.TextAlignment.Leading,
                                 Vortice.DirectWrite.ParagraphAlignment.Center)
            Next
        End Sub

        Private Sub DrawCheckMark_GPU(context As D3D_PaintContext, rect As RectangleF)
            Dim cx As Single = rect.X + rect.Width / 2.0F
            Dim cy As Single = rect.Y + rect.Height / 2.0F
            Dim markSize As Single = 菜单.勾选大小 * DpiScale()
            Dim s As Single = markSize / 2.0F
            Dim pw As Single = Math.Max(1.6F * DpiScale(), markSize * 0.2F)
            Dim b = context.Compositor.BrushCache.GetSolidBrush(context.DeviceContext, 菜单.勾选颜色, context.DeviceGeneration)
            Dim key = $"modern-context-checkmark:{BitConverter.SingleToInt32Bits(cx)}:{BitConverter.SingleToInt32Bits(cy)}:{BitConverter.SingleToInt32Bits(s)}"
            Dim geo = context.Compositor.GeometryCache.GetOrCreateGeometry(key, Function() 创建勾选几何_GPU(cx, cy, s))
            If geo IsNot Nothing AndAlso b IsNot Nothing Then
                context.DeviceContext.DrawGeometry(geo, b, pw, D3D_D2DInterop.GetRoundStrokeStyle())
            End If
        End Sub

        Private Shared Function 创建勾选几何_GPU(cx As Single, cy As Single, s As Single) As ID2D1Geometry
            Dim geo = D3D_RenderCore.DeviceManager.D2DFactory.CreatePathGeometry()
            Using sink = geo.Open()
                sink.BeginFigure(New Vector2(cx - s, cy), FigureBegin.Hollow)
                sink.AddLine(New Vector2(cx - s * 0.35F, cy + s * 0.85F))
                sink.AddLine(New Vector2(cx + s, cy - s))
                sink.EndFigure(FigureEnd.Open)
                sink.Close()
            End Using
            Return geo
        End Function

        Private Sub DrawArrow_GPU(context As D3D_PaintContext, rect As Rectangle)
            Dim cx As Single = rect.X + rect.Width / 2.0F
            Dim cy As Single = rect.Y + rect.Height / 2.0F
            Dim arrSize As Single = 菜单.箭头大小 * DpiScale()
            Dim arrH As Single = arrSize
            Dim arrW As Single = CSng(arrSize * Math.Sqrt(3.0) / 2.0)
            Dim b = context.Compositor.BrushCache.GetSolidBrush(context.DeviceContext, 菜单.箭头颜色, context.DeviceGeneration)
            Dim key = $"modern-context-arrow:{BitConverter.SingleToInt32Bits(cx)}:{BitConverter.SingleToInt32Bits(cy)}:{BitConverter.SingleToInt32Bits(arrSize)}"
            Dim geo = context.Compositor.GeometryCache.GetOrCreateGeometry(key, Function() 创建箭头几何_GPU(cx, cy, arrW, arrH))
            If geo IsNot Nothing AndAlso b IsNot Nothing Then context.DeviceContext.FillGeometry(geo, b)
        End Sub

        Private Shared Function 创建箭头几何_GPU(cx As Single, cy As Single, arrW As Single, arrH As Single) As ID2D1Geometry
            Dim geo = D3D_RenderCore.DeviceManager.D2DFactory.CreatePathGeometry()
            Using sink = geo.Open()
                sink.BeginFigure(New Vector2(cx - arrW / 2.0F, cy - arrH / 2.0F), FigureBegin.Filled)
                sink.AddLine(New Vector2(cx - arrW / 2.0F, cy + arrH / 2.0F))
                sink.AddLine(New Vector2(cx + arrW / 2.0F, cy))
                sink.EndFigure(FigureEnd.Closed)
                sink.Close()
            End Using
            Return geo
        End Function

        Private Sub FillRoundedRect_GPU(context As D3D_PaintContext, rect As RectangleF, radius As Single, color As Color)
            If color.A = 0 OrElse rect.Width <= 0 OrElse rect.Height <= 0 Then Return
            Dim brush = context.Compositor.BrushCache.GetSolidBrush(context.DeviceContext, color, context.DeviceGeneration)
            If radius <= 0 Then
                context.DeviceContext.FillRectangle(D3D_PaintContext.ToRawRect(rect), brush)
                Return
            End If
            context.FillRoundedRectangle(rect, radius, brush)
        End Sub

#End Region

#Region "鼠标交互"

        Protected Overrides Sub OnMouseMove(e As MouseEventArgs)
            MyBase.OnMouseMove(e)
            Dim newIndex = 获取项目索引(e.Location, True)
            If newIndex <> 悬停索引 Then
                悬停索引 = newIndex
                更新悬停动画()
                RequestGpuRender()
                处理子菜单悬停()
            End If
        End Sub

        Protected Overrides Sub OnMouseDown(e As MouseEventArgs)
            MyBase.OnMouseDown(e)
            If e.Button = MouseButtons.Left OrElse e.Button = MouseButtons.Right Then
                鼠标按下 = True
                RequestGpuRender()
            End If
        End Sub

        Protected Overrides Sub OnMouseUp(e As MouseEventArgs)
            MyBase.OnMouseUp(e)
            鼠标按下 = False
            RequestGpuRender()
        End Sub

        Protected Overrides Sub OnMouseClick(e As MouseEventArgs)
            MyBase.OnMouseClick(e)
            If e.Button <> MouseButtons.Left AndAlso e.Button <> MouseButtons.Right Then Return
            Dim index = 获取项目索引(e.Location)
            If index < 0 OrElse index >= 菜单.项目列表.Count Then Return
            Dim item = 菜单.项目列表(index)
            If item.IsSeparator Then Return
            If item.SubMenu IsNot Nothing Then Return
            If item.CloseOnClick Then
                获取根弹窗().关闭后触发项目 = item
                关闭全部()
            Else
                item.PerformClick()
                RequestGpuRender()
            End If
        End Sub

        Protected Overrides Sub OnMouseLeave(e As EventArgs)
            MyBase.OnMouseLeave(e)
            If 子菜单弹窗 Is Nothing OrElse 子菜单弹窗.IsDisposed Then
                悬停索引 = -1
                更新悬停动画()
                RequestGpuRender()
            End If
        End Sub

        Private Function 获取项目索引(location As Point, Optional 包含横向内边距 As Boolean = False) As Integer
            For i = 0 To 项目区域列表.Count - 1
                Dim rect = 项目区域列表(i)
                If 包含横向内边距 Then
                    rect = New Rectangle(0, rect.Y, ClientSize.Width, rect.Height)
                End If
                If rect.Contains(location) Then
                    If i < 菜单.项目列表.Count AndAlso (菜单.项目列表(i).IsSeparator OrElse 菜单.项目列表(i).IsDescription) Then Return -1
                    Return i
                End If
            Next
            Return -1
        End Function

#End Region

#Region "子菜单管理"

        Private Sub 处理子菜单悬停()
            If 子菜单弹窗 IsNot Nothing AndAlso Not 子菜单弹窗.IsDisposed Then
                Dim oldPopup = 子菜单弹窗
                子菜单弹窗 = Nothing
                正在关闭子菜单弹窗 = oldPopup
                AddHandler oldPopup.FormClosed, AddressOf 子菜单关闭后显示当前悬停子菜单
                oldPopup.关闭自身及子菜单()
                Return
            End If
            If 正在关闭子菜单弹窗 IsNot Nothing AndAlso Not 正在关闭子菜单弹窗.IsDisposed Then
                Return
            End If
            显示当前悬停子菜单()
        End Sub

        Private Sub 子菜单关闭后显示当前悬停子菜单(sender As Object, e As FormClosedEventArgs)
            Dim popup = TryCast(sender, MenuPopupForm)
            If popup IsNot Nothing Then RemoveHandler popup.FormClosed, AddressOf 子菜单关闭后显示当前悬停子菜单
            If 正在关闭子菜单弹窗 Is popup Then 正在关闭子菜单弹窗 = Nothing
            If 正在关闭 OrElse 正在关闭动画 OrElse IsDisposed OrElse Not IsHandleCreated Then Return
            Try
                BeginInvoke(Sub()
                                If 正在关闭 OrElse 正在关闭动画 OrElse IsDisposed Then Return
                                显示当前悬停子菜单()
                            End Sub)
            Catch ex As InvalidOperationException
            End Try
        End Sub

        Private Sub 显示当前悬停子菜单()
            If 子菜单弹窗 IsNot Nothing AndAlso Not 子菜单弹窗.IsDisposed Then Return
            If 正在关闭子菜单弹窗 IsNot Nothing AndAlso Not 正在关闭子菜单弹窗.IsDisposed Then Return
            If 正在关闭 OrElse 正在关闭动画 OrElse IsDisposed Then Return
            If 悬停索引 < 0 OrElse 悬停索引 >= 菜单.项目列表.Count Then Return
            If 悬停索引 >= 项目区域列表.Count Then Return
            Dim item = 菜单.项目列表(悬停索引)
            If item.IsSeparator Then Return
            If item.SubMenu Is Nothing OrElse item.SubMenu.Items.Count = 0 Then Return
            Dim rect = 项目区域列表(悬停索引)
            Dim offsetX As Integer = CInt(菜单.子菜单水平偏移 * DpiScale())
            Dim screenPt = Me.PointToScreen(New Point(0, rect.Top))
            子菜单弹窗 = New MenuPopupForm(item.SubMenu, Me)
            子菜单弹窗.ShowSubMenuAt(Me.Bounds, screenPt.Y, offsetX)
        End Sub

#End Region

#Region "悬停动画"

        Private Sub 更新悬停动画()
            If 悬停索引 >= 0 AndAlso 悬停索引 < 项目区域列表.Count Then
                Dim rect = 项目区域列表(悬停索引)
                Dim targetY As Single = rect.Y
                Dim targetH As Single = rect.Height

            If 菜单.动画时长 <= 0 OrElse Not 动画显示高亮 Then
                    ' 无动画或首次出现，直接跳到目标
                    动画起始Y = targetY
                    动画目标Y = targetY
                    动画当前Y = targetY
                    动画起始高度 = targetH
                    动画目标高度 = targetH
                    动画当前高度 = targetH
                    动画显示高亮 = True
                    停止动画()
                    Return
                End If

                动画起始Y = 动画当前Y
                动画目标Y = targetY
                动画起始高度 = 动画当前高度
                动画目标高度 = targetH
                动画显示高亮 = True
                动画秒表.Restart()
                If Not 动画中 Then
                    动画中 = True
                    启动悬停驱动()
                End If
            Else
                ' 悬停离开
                动画显示高亮 = False
                停止动画()
            End If
        End Sub

        Private Sub 动画更新帧(sender As Object, e As EventArgs)
            Dim duration = 菜单.动画时长
            If duration <= 0 Then
                动画当前Y = 动画目标Y
                动画当前高度 = 动画目标高度
                停止动画()
                RequestGpuRender()
                Return
            End If

            Dim elapsed As Double = 动画秒表.Elapsed.TotalMilliseconds
            Dim t As Single = CSng(Math.Min(elapsed / duration, 1.0))
            ' ease-out cubic
            Dim eased As Single = 1.0F - CSng(Math.Pow(1.0 - t, 3))
            动画当前Y = 动画起始Y + (动画目标Y - 动画起始Y) * eased
            动画当前高度 = 动画起始高度 + (动画目标高度 - 动画起始高度) * eased

            If t >= 1.0F Then
                动画当前Y = 动画目标Y
                动画当前高度 = 动画目标高度
                停止动画()
            End If
            RequestGpuRender()
        End Sub

        Private Sub 停止动画()
            If 动画中 Then
                动画中 = False
                停止悬停驱动()
                动画秒表.Stop()
            End If
        End Sub

#End Region

#Region "展开关闭动画"

        Private Sub 展开关闭帧更新(sender As Object, e As EventArgs)
            Dim duration As Integer = 菜单.动画时长
            If duration <= 0 Then
                停止展开关闭驱动()
                展开关闭动画中 = False
                If 正在关闭动画 Then
                    完成关闭()
                Else
                    展开关闭当前高度 = 展开关闭目标高度
                    清除展开关闭裁剪()
                End If
                Return
            End If

            Dim elapsed As Double = 展开关闭秒表.Elapsed.TotalMilliseconds
            Dim t As Single = CSng(Math.Min(elapsed / duration, 1.0))
            Dim eased As Single = 1.0F - CSng(Math.Pow(1.0 - t, 3))

            展开关闭当前高度 = 展开关闭起始高度 +
                                (展开关闭目标高度 - 展开关闭起始高度) * eased
            Dim newHeight As Integer = Math.Max(1, CInt(Math.Round(展开关闭当前高度, MidpointRounding.AwayFromZero)))
            If t < 1.0F AndAlso (正在关闭动画 OrElse newHeight < 最终高度) Then
                设置展开关闭裁剪高度(newHeight)
            ElseIf Not 正在关闭动画 Then
                清除展开关闭裁剪()
            End If

            If t >= 1.0F Then
                停止展开关闭驱动()
                展开关闭动画中 = False
                If 正在关闭动画 Then
                    完成关闭()
                Else
                    展开关闭当前高度 = 展开关闭目标高度
                    清除展开关闭裁剪()
                End If
            End If
        End Sub

        Private Sub 开始关闭动画()
            If 正在关闭动画 Then Return
            正在关闭动画 = True
            展开关闭动画中 = True
            展开关闭起始高度 = Math.Max(1.0F, 展开关闭当前高度)
            展开关闭目标高度 = 1.0F
            展开关闭秒表.Restart()
            启动展开关闭驱动()
        End Sub

        Private Sub 完成关闭()
            正在关闭动画 = False
            展开关闭动画中 = False
            执行关闭()
        End Sub

        Private Sub 设置展开关闭裁剪高度(height As Integer)
            If IsDisposed OrElse Width <= 0 OrElse Height <= 0 OrElse 最终高度 <= 0 Then Return
            Dim clippedHeight = Math.Max(1, Math.Min(最终高度, height))
            If 动画裁剪高度 = clippedHeight Then Return

            ' 保持 HWND / swap chain 尺寸稳定，只更新可见区域，避免动画中重建
            ' 交换链和文字栅格造成抖动。
            动画裁剪高度 = clippedHeight
            应用弹出区域(clippedHeight)
            更新阴影()
            ' RenderGpu 已生成完整尺寸的表面。展开只改变 HWND 可见区域，
            ' 不改变内容或背景坐标；真实内容和背景失效仍走正常刷新入口。
        End Sub

        Private Sub 清除展开关闭裁剪()
            If 动画裁剪高度 < 0 Then Return
            动画裁剪高度 = -1
            Try
                If Not IsDisposed Then
                    应用弹出区域()
                End If
            Catch
            End Try
            更新阴影()
        End Sub

        Private Sub 更新阴影()
            If IsDisposed OrElse Not IsHandleCreated Then Return
            If Not 菜单.菜单阴影启用 OrElse 菜单.菜单阴影深度 <= 0 OrElse Not Visible Then
                If _shadow IsNot Nothing Then _shadow.SetDesktopAwareVisible(False)
                Return
            End If

            Dim visibleHeight As Integer = If(动画裁剪高度 > 0, Math.Min(动画裁剪高度, Height), Height)
            If visibleHeight <= 0 Then
                If _shadow IsNot Nothing Then _shadow.SetDesktopAwareVisible(False)
                Return
            End If

            If _shadow Is Nothing OrElse _shadow.IsDisposed Then
                _shadow = New ShadowWindow()
                _shadow.HostHandle = Handle
                _shadow.ResizeWidth = 0
                _shadow.ResizeFullArea = False
            End If

            Dim bounds As New Rectangle(Left, Top, Width, visibleHeight)
            Dim depth As Integer = Math.Max(0, CInt(Math.Round(菜单.菜单阴影深度 * DpiScale())))
            Dim radius As Integer = CInt(Math.Round(Math.Min(获取菜单圆角(), Math.Min(bounds.Width, bounds.Height) / 2.0F)))
            _shadow.ShadowDepth = depth
            _shadow.UpdateShadow(bounds, depth, 菜单.菜单阴影颜色, 菜单.菜单阴影不透明度, radius)
            _shadow.SyncVirtualDesktopWithHost()
            _shadow.PlaceBehind(Handle)
            _shadow.SetDesktopAwareVisible(True)
        End Sub

#End Region

#Region "动画驱动"

        Private Sub 启动悬停驱动()
            动画计时器.FPS = 菜单.动画帧率
            If Not 动画计时器.IsFrameLoopRunning Then 动画计时器.StartFrameLoop(AddressOf 动画更新帧)
        End Sub

        Private Sub 停止悬停驱动()
            动画计时器.StopFrameLoop()
        End Sub

        Private Sub 启动展开关闭驱动()
            展开关闭计时器.FPS = 菜单.动画帧率
            If Not 展开关闭计时器.IsFrameLoopRunning Then 展开关闭计时器.StartFrameLoop(AddressOf 展开关闭帧更新)
        End Sub

        Private Sub 停止展开关闭驱动()
            展开关闭计时器.StopFrameLoop()
        End Sub

#End Region

#Region "关闭逻辑"

        Public Function PreFilterMessage(ByRef m As Message) As Boolean Implements IMessageFilter.PreFilterMessage
            Select Case m.Msg
                Case WM_LBUTTONDOWN, WM_RBUTTONDOWN, WM_MBUTTONDOWN, WM_NCLBUTTONDOWN
                    If Not 点击在菜单链内(Control.MousePosition) Then
                        BeginInvoke(Sub() 关闭全部())
                    End If
                Case WM_KEYDOWN
                    If CInt(m.WParam) = Keys.Escape Then
                        BeginInvoke(Sub() 关闭全部())
                        Return True
                    End If
            End Select
            Return False
        End Function

        Private Function 点击在菜单链内(screenPos As Point) As Boolean
            If Not IsDisposed AndAlso Bounds.Contains(screenPos) Then Return True
            If 子菜单弹窗 IsNot Nothing AndAlso Not 子菜单弹窗.IsDisposed Then
                Return 子菜单弹窗.点击在菜单链内(screenPos)
            End If
            Return False
        End Function

        Friend Sub 关闭全部()
            获取根弹窗().关闭自身及子菜单()
        End Sub

        Friend Sub 关闭自身及子菜单()
            If 正在关闭 Then Return
            If 子菜单弹窗 IsNot Nothing AndAlso Not 子菜单弹窗.IsDisposed Then
                子菜单弹窗.关闭自身及子菜单()
                子菜单弹窗 = Nothing
            End If
            If 正在关闭子菜单弹窗 IsNot Nothing AndAlso Not 正在关闭子菜单弹窗.IsDisposed Then
                正在关闭子菜单弹窗.关闭自身及子菜单()
                正在关闭子菜单弹窗 = Nothing
            End If
            If Not 正在关闭动画 AndAlso 菜单.动画时长 > 0 AndAlso IsHandleCreated AndAlso Not IsDisposed Then
                开始关闭动画()
                Return
            End If
            执行关闭()
        End Sub

        Private Sub 执行关闭()
            If 正在关闭 Then Return
            正在关闭 = True
            停止动画()
            停止展开关闭驱动()
            If 动画计时器 IsNot Nothing Then 动画计时器.Dispose()
            If 展开关闭计时器 IsNot Nothing Then 展开关闭计时器.Dispose()
            If _shadow IsNot Nothing Then
                _shadow.SetDesktopAwareVisible(False)
                _shadow.Dispose()
                _shadow = Nothing
            End If
            释放D2D资源()
            If 父弹窗 Is Nothing Then
                Application.RemoveMessageFilter(Me)
                菜单.通知菜单关闭()
            End If
            If Not IsDisposed Then Close()
            执行关闭后点击()
        End Sub

        Private Function 获取根弹窗() As MenuPopupForm
            If 父弹窗 IsNot Nothing Then Return 父弹窗.获取根弹窗()
            Return Me
        End Function

        Private Sub 执行关闭后点击()
            If 父弹窗 IsNot Nothing Then Return
            Dim item = 关闭后触发项目
            关闭后触发项目 = Nothing
            item?.PerformClick()
        End Sub

        Protected Overrides Sub OnDeactivate(e As EventArgs)
            MyBase.OnDeactivate(e)
            ' 展开阶段保持弹出窗稳定，避免失活回调重入关闭逻辑导致展开动画
            ' 尚未绘制就被反向驱动，表现为只有时长、没有可见动画。
            If 正在关闭 OrElse 正在关闭动画 OrElse 展开关闭动画中 OrElse IsDisposed OrElse Not IsHandleCreated Then Return
            Try
                BeginInvoke(Sub()
                                If 正在关闭 OrElse 正在关闭动画 Then Return
                                Dim root = 获取根弹窗()
                                If Not root.链中有活动窗口() Then
                                    root.关闭自身及子菜单()
                                End If
                            End Sub)
            Catch ex As InvalidOperationException
            End Try
        End Sub

        Private Function 链中有活动窗口() As Boolean
            If Not IsDisposed AndAlso Me Is Form.ActiveForm Then Return True
            If 子菜单弹窗 IsNot Nothing AndAlso Not 子菜单弹窗.IsDisposed Then
                Return 子菜单弹窗.链中有活动窗口()
            End If
            Return False
        End Function

        Protected Overrides Sub OnFormClosed(e As FormClosedEventArgs)
            MyBase.OnFormClosed(e)
            If 父弹窗 Is Nothing AndAlso Not 正在关闭 Then
                Application.RemoveMessageFilter(Me)
            End If
            清除展开关闭裁剪()
            释放D2D资源()
        End Sub

        Protected Overrides Sub OnHandleDestroyed(e As EventArgs)
            释放D2D资源()
            MyBase.OnHandleDestroyed(e)
        End Sub

#End Region

    End Class

#End Region

#Region "释放资源"

    Protected Overrides Sub Dispose(disposing As Boolean)
        If disposing Then
            Close()
            For Each ctrl In 绑定控件集合.Keys.ToList()
                RemoveHandler ctrl.MouseUp, AddressOf 绑定控件_MouseUp
                RemoveHandler ctrl.Disposed, AddressOf 绑定控件_Disposed
            Next
            绑定控件集合.Clear()
            If 菜单字体 IsNot Nothing Then
                菜单字体.Dispose()
                菜单字体 = Nothing
            End If
            If 说明字体 IsNot Nothing Then
                说明字体.Dispose()
                说明字体 = Nothing
            End If
        End If
        MyBase.Dispose(disposing)
    End Sub

#End Region

    Public Class ModernMenuItem

        <Category("LakeUI"), Description("是否是分割线"), DefaultValue(False), Browsable(True)>
        Public Property IsSeparator As Boolean = False

        <Category("LakeUI"), Description("是否是描述文本"), DefaultValue(False), Browsable(True)>
        Public Property IsDescription As Boolean = False

        <Category("LakeUI"), Description("文本"), DefaultValue(GetType(String), ""), Browsable(True)>
        Public Property Text As String = ""

        Friend Property Owner As ModernContextMenu

        Private _font As Font = Nothing
        <Category("LakeUI"), Description("字体"), Browsable(True)>
        Public Property Font As Font
            Get
                Return _font
            End Get
            Set(value As Font)
                _font = value
                Owner?.InvalidateFontResources()
            End Set
        End Property

        <Category("LakeUI"), Description("文本颜色"), DefaultValue(GetType(Color), ""), Browsable(True)>
        Public Property ForeColor As Color = Color.Empty

        <Category("LakeUI"), Description("图标"), DefaultValue(GetType(Image), Nothing), Browsable(True)>
        Public Property Icon As Image = Nothing

        <Category("LakeUI"), Description("是否选中"), DefaultValue(False), Browsable(True)>
        Public Property Checked As Boolean = False

        <Category("LakeUI"), Description("点击后自动切换勾选状态"), DefaultValue(False), Browsable(True)>
        Public Property ToggleCheckOnClick As Boolean = False

        <Category("LakeUI"), Description("点击后关闭所在菜单"), DefaultValue(True), Browsable(True)>
        Public Property CloseOnClick As Boolean = True

        <Category("LakeUI"), Description("绑定的子菜单"), DefaultValue(GetType(ModernContextMenu), Nothing), Browsable(True)>
        Public Property SubMenu As ModernContextMenu = Nothing

        Public Event Click As EventHandler

        Friend Sub PerformClick()
            If ToggleCheckOnClick Then Checked = Not Checked
            RaiseEvent Click(Me, EventArgs.Empty)
        End Sub

        Public Sub New()
        End Sub

        Public Sub New(text As String)
            Me.Text = text
        End Sub

        Public Sub New(text As String, icon As Image)
            Me.Text = text
            Me.Icon = icon
        End Sub

        Public Overrides Function ToString() As String
            If IsSeparator Then Return "─── Separator ───"
            If IsDescription Then Return $"[说明] {Text}"
            Return If(String.IsNullOrEmpty(Text), "ModernMenuItem", Text)
        End Function

    End Class

End Class
