Imports System.ComponentModel
Imports System.Numerics
Imports Vortice.Direct2D1

<DefaultEvent("SelectedIndexChanged")>
<ToolboxItem(True)>
Public Class ModernComboBox
    Implements D3D_IGpuRenderable, D3D_IGpuInvalidationSource, D3D_ISuperSamplingSource, D3D_IBackgroundSourceProvider, V5_IGpuPresentationSource

    Public Event SelectedIndexChanged As EventHandler
    Public Shadows Event TextChanged As EventHandler
    Public Event DropDownOpened As EventHandler
    Public Event DropDownClosed As EventHandler

    Public Class ItemCollection
        Inherits ObjectModel.Collection(Of String)

        Private _owner As ModernComboBox

        Friend Sub New(owner As ModernComboBox)
            _owner = owner
        End Sub

        Private Sub InvalidateOwner()
            If _owner._updateCount <= 0 Then _owner.请求GPU渲染()
        End Sub

        Public Overloads Sub AddRange(collection As IEnumerable(Of String))
            _owner.BeginInternalUpdate()
            Try
                For Each s In collection
                    Add(s)
                Next
            Finally
                _owner.EndInternalUpdate(True)
            End Try
        End Sub

        Protected Overrides Sub InsertItem(index As Integer, item As String)
            MyBase.InsertItem(index, item)
            If _owner._selectedIndex >= 0 AndAlso index <= _owner._selectedIndex Then
                _owner._selectedIndex += 1
            End If
            InvalidateOwner()
        End Sub

        Protected Overrides Sub RemoveItem(index As Integer)
            MyBase.RemoveItem(index)
            If _owner._selectedIndex = index Then
                _owner._selectedIndex = -1
                _owner.SetDisplayedText(String.Empty)
                _owner.OnItemsTextChanged()
            ElseIf _owner._selectedIndex > index Then
                _owner._selectedIndex -= 1
            End If
            InvalidateOwner()
        End Sub

        Protected Overrides Sub ClearItems()
            Dim hadItems As Boolean = Count > 0
            MyBase.ClearItems()
            Dim hadSelection As Boolean = _owner._selectedIndex >= 0
            _owner._selectedIndex = -1
            If hadSelection Then
                _owner.SetDisplayedText(String.Empty)
                _owner.OnItemsTextChanged()
            End If
            If hadItems Then
                _owner.OnSelectedIndexChangedExternal()
            End If
            InvalidateOwner()
        End Sub

        Protected Overrides Sub SetItem(index As Integer, item As String)
            MyBase.SetItem(index, item)
            If _owner._selectedIndex = index Then
                _owner.SetDisplayedText(item)
            End If
            InvalidateOwner()
        End Sub
    End Class

    <TypeConverter(GetType(ExpandableObjectConverter))>
    Public Class ToolTipEntry
        Private _itemText As String = ""
        Private _toolTipText As String = ""

        Public Sub New()
        End Sub

        Public Sub New(itemText As String, toolTipText As String)
            _itemText = If(itemText, "")
            _toolTipText = If(toolTipText, "")
        End Sub

        <Category("文本"), Description("对应的下拉项文本")>
        Public Property ItemText As String
            Get
                Return _itemText
            End Get
            Set(value As String)
                _itemText = If(value, "")
            End Set
        End Property

        <Category("文本"), Description("工具提示内容")>
        Public Property ToolTipText As String
            Get
                Return _toolTipText
            End Get
            Set(value As String)
                _toolTipText = If(value, "")
            End Set
        End Property

        Public Overrides Function ToString() As String
            If String.IsNullOrEmpty(_itemText) Then Return "(空)"
            Return _itemText
        End Function
    End Class

    Public Class ToolTipEntryCollection
        Inherits ObjectModel.Collection(Of ToolTipEntry)

        Private ReadOnly _dict As New Dictionary(Of String, String)(StringComparer.Ordinal)

        Public Sub New()
        End Sub

        Public Function TryGetToolTip(itemText As String, ByRef tipText As String) As Boolean
            Return _dict.TryGetValue(itemText, tipText)
        End Function

        Public Overloads Sub AddRange(collection As IEnumerable(Of ToolTipEntry))
            If collection Is Nothing Then Return
            For Each entry In collection
                AddEntry(entry)
            Next
            RebuildDictionary()
        End Sub

        Public Overloads Sub AddRange(entries As IEnumerable(Of KeyValuePair(Of String, String)))
            If entries Is Nothing Then Return
            For Each kv In entries
                AddEntry(New ToolTipEntry(kv.Key, kv.Value))
            Next
            RebuildDictionary()
        End Sub

        Public Overloads Sub AddRange(ParamArray entries As ToolTipEntry())
            AddRange(DirectCast(entries, IEnumerable(Of ToolTipEntry)))
        End Sub

        Public Overloads Sub Add(itemText As String, toolTipText As String)
            MyBase.Add(New ToolTipEntry(itemText, toolTipText))
        End Sub

        Private Sub AddEntry(entry As ToolTipEntry)
            If entry IsNot Nothing Then MyBase.Add(entry)
        End Sub

        Private Sub RebuildDictionary()
            _dict.Clear()
            For Each entry In Me
                If Not String.IsNullOrEmpty(entry.ItemText) Then
                    _dict(entry.ItemText) = entry.ToolTipText
                End If
            Next
        End Sub

        Protected Overrides Sub InsertItem(index As Integer, item As ToolTipEntry)
            MyBase.InsertItem(index, item)
            RebuildDictionary()
        End Sub

        Protected Overrides Sub RemoveItem(index As Integer)
            MyBase.RemoveItem(index)
            RebuildDictionary()
        End Sub

        Protected Overrides Sub ClearItems()
            MyBase.ClearItems()
            _dict.Clear()
        End Sub

        Protected Overrides Sub SetItem(index As Integer, item As ToolTipEntry)
            MyBase.SetItem(index, item)
            RebuildDictionary()
        End Sub
    End Class

#Region "字段"
    Private ReadOnly _textRenderer As SingleLineTextBoxRenderer
    Private _mouseDownSelecting As Boolean = False
    Private _imeComposing As Boolean = False

    Private _items As ItemCollection
    Private _selectedIndex As Integer = -1
    Private _pendingSelectedIndexChanged As Boolean = False
    Private _droppedDown As Boolean = False
    Private _dropDownForm As DropDownListForm = Nothing
    Private _updateCount As Integer = 0

    Private Enum MouseStateEnum
        Normal
        Hover
        Pressed
    End Enum
    Private 鼠标状态 As MouseStateEnum = MouseStateEnum.Normal
    Private _mouseOverArrow As Boolean = False
    Private _itemToolTips As ToolTipEntryCollection

    Private 前置文本 As String = String.Empty
    Private 前置文本颜色 As Color = Color.Silver
    Private 前置文本间距 As Integer = 0

    Private Sub RefreshDropDownShadow()
        If _dropDownForm IsNot Nothing AndAlso Not _dropDownForm.IsDisposed Then
            _dropDownForm.RefreshShadowSettings()
        End If
    End Sub

    ' GPU：窗口级 D3D compositor 统一持有图形资源，本控件不再持有 _dcRT / _ssaaCache。
#End Region

#Region "单行文本内核适配"
    Private ReadOnly Property _text As String
        Get
            Return _textRenderer.Text
        End Get
    End Property

#End Region

#Region "属性"
    <Category("文本"), Description("主要文本"), DefaultValue(GetType(String), ""), Browsable(True),
     DesignerSerializationVisibility(DesignerSerializationVisibility.Visible)>
    Public Overrides Property Text As String
        Get
            Return _text
        End Get
        Set(value As String)
            Dim v As String = If(value, "")
            Dim textChanged As Boolean = _text <> v
            Dim matchIndex As Integer = FindItemIndexExact(v)
            Dim selectedIndexChanged As Boolean = _selectedIndex <> matchIndex
            If Not textChanged AndAlso Not selectedIndexChanged Then Return

            If textChanged Then
                SetDisplayedText(v)
            End If
            _selectedIndex = matchIndex
            请求GPU渲染()
            If textChanged Then RaiseEvent textChanged(Me, EventArgs.Empty)
            If selectedIndexChanged Then RaiseEvent selectedIndexChanged(Me, EventArgs.Empty)
        End Set
    End Property
    Private Function ShouldSerializeText() As Boolean
        Return Not String.IsNullOrEmpty(Text)
    End Function
    Public Overrides Sub ResetText()
        Text = String.Empty
    End Sub

    <DesignerSerializationVisibility(DesignerSerializationVisibility.Content),
     Editor("System.Windows.Forms.Design.StringCollectionEditor, System.Design", "System.Drawing.Design.UITypeEditor, System.Drawing"),
     Category("数据"), Description("下拉列表项"), Browsable(True)>
    Public ReadOnly Property Items As ItemCollection
        Get
            Return _items
        End Get
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Property SelectedIndex As Integer
        Get
            Return _selectedIndex
        End Get
        Set(value As Integer)
            SetSelectedIndexCore(value, False)
        End Set
    End Property

    <Category("选择"), Description("选中文本"), Browsable(False)>
    Public ReadOnly Property SelectedItem As String
        Get
            If _selectedIndex >= 0 AndAlso _selectedIndex < _items.Count Then
                Return _items(_selectedIndex)
            End If
            Return Nothing
        End Get
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Property DroppedDown As Boolean
        Get
            Return _droppedDown
        End Get
        Set(value As Boolean)
            If value Then
                OpenDropDown()
            Else
                CloseDropDown()
            End If
        End Set
    End Property

    Private 背景颜色 As Color = Color.FromArgb(36, 36, 36)
    <Category("外观"), Description("背景基础颜色"), DefaultValue(GetType(Color), "36,36,36"), Browsable(True)>
    Public Property BackColor1 As Color
        Get
            Return 背景颜色
        End Get
        Set(value As Color)
            SetValue(背景颜色, value)
        End Set
    End Property

    Private 背景渐变颜色 As Color = Color.Empty
    <Category("外观"), Description("背景渐变颜色"), DefaultValue(GetType(Color), ""), Browsable(True)>
    Public Property BackColor2 As Color
        Get
            Return 背景渐变颜色
        End Get
        Set(value As Color)
            SetValue(背景渐变颜色, value)
        End Set
    End Property

    Private 渐变方向 As System.Windows.Forms.Orientation = System.Windows.Forms.Orientation.Vertical
    <Category("外观"), Description("渐变方向"), DefaultValue(GetType(System.Windows.Forms.Orientation), "Vertical"), Browsable(True)>
    Public Property BackColorOrientation As System.Windows.Forms.Orientation
        Get
            Return 渐变方向
        End Get
        Set(value As System.Windows.Forms.Orientation)
            SetValue(渐变方向, value)
        End Set
    End Property

    Private 文本颜色 As Color = Color.Silver
    <Category("外观"), Description("文本颜色"), DefaultValue(GetType(Color), "Silver"), Browsable(True)>
    Public Overrides Property ForeColor As Color
        Get
            Return 文本颜色
        End Get
        Set(value As Color)
            SetValue(文本颜色, value)
        End Set
    End Property

    Private 行高 As Integer = 25
    <Category("布局"), Description("行高"), DefaultValue(GetType(Integer), "25"), Browsable(True)>
    Public Property LineHeight As Integer
        Get
            Return 行高
        End Get
        Set(value As Integer)
            行高 = Math.Max(10, value)
            请求GPU渲染()
        End Set
    End Property

    Private 光标线宽 As Integer = 2
    <Category("布局"), Description("光标线宽"), DefaultValue(GetType(Integer), "2"), Browsable(True)>
    Public Property CaretWidth As Integer
        Get
            Return 光标线宽
        End Get
        Set(value As Integer)
            光标线宽 = Math.Max(1, value)
            请求GPU渲染()
        End Set
    End Property

    Private Shared ReadOnly 默认光标颜色 As Color = Color.FromArgb(220, 220, 220)
    Private 光标颜色 As Color = 默认光标颜色
    <Category("外观"), Description("光标颜色"), Browsable(True)>
    Public Property CaretColor As Color
        Get
            Return 光标颜色
        End Get
        Set(value As Color)
            SetValue(光标颜色, value)
            If _textRenderer IsNot Nothing Then _textRenderer.CaretColor = 光标颜色
        End Set
    End Property

    Private Function ShouldSerializeCaretColor() As Boolean
        Return 光标颜色 <> 默认光标颜色
    End Function

    Private Sub ResetCaretColor()
        CaretColor = 默认光标颜色
    End Sub

    Private 选区背景色 As Color = Color.FromArgb(80, 80, 80)
    <Category("选择"), Description("选区背景色"), DefaultValue(GetType(Color), "80,80,80"), Browsable(True)>
    Public Property SelectionColor As Color
        Get
            Return 选区背景色
        End Get
        Set(value As Color)
            SetValue(选区背景色, value)
        End Set
    End Property

    Private 边框颜色 As Color = Color.Gray
    <Category("外观"), Description("边框颜色"), DefaultValue(GetType(Color), "Gray"), Browsable(True)>
    Public Property BorderColor As Color
        Get
            Return 边框颜色
        End Get
        Set(value As Color)
            SetValue(边框颜色, value)
        End Set
    End Property

    Private 有焦点时边框颜色 As Color = Color.Gray
    <Category("外观"), Description("有焦点时边框颜色"), DefaultValue(GetType(Color), "Gray"), Browsable(True)>
    Public Property BorderColorFocus As Color
        Get
            Return 有焦点时边框颜色
        End Get
        Set(v As Color)
            SetValue(有焦点时边框颜色, v)
        End Set
    End Property

    Private 边框宽度 As Integer = 1
    <Category("布局"), Description("边框宽度"), DefaultValue(GetType(Integer), "1"), Browsable(True)>
    Public Property BorderSize As Integer
        Get
            Return 边框宽度
        End Get
        Set(value As Integer)
            SetValue(边框宽度, value)
        End Set
    End Property

    Private 边框圆角半径 As Integer = 0
    <Category("布局"), Description("边框圆角半径"), DefaultValue(GetType(Integer), "0"), Browsable(True)>
    Public Property BorderRadius As Integer
        Get
            Return 边框圆角半径
        End Get
        Set(value As Integer)
            SetValue(边框圆角半径, value)
        End Set
    End Property

    Private 启用编辑 As Boolean = False
    <Category("行为"), Description("是否允许用户编辑文本"), DefaultValue(GetType(Boolean), "False"), Browsable(True)>
    Public Property Editable As Boolean
        Get
            Return 启用编辑
        End Get
        Set(value As Boolean)
            If 启用编辑 = value Then Return
            启用编辑 = value
            _textRenderer.Editable = value
            EnsureCaretVisible()
            请求GPU渲染()
        End Set
    End Property

    Public Enum TextAlignMode
        Left = 0
        Center = 1
        Right = 2
    End Enum
    Private 文本对齐 As TextAlignMode = TextAlignMode.Left
    <Category("布局"), Description("文本对齐方式"), DefaultValue(TextAlignMode.Left), Browsable(True)>
    Public Property TextAlign As TextAlignMode
        Get
            Return 文本对齐
        End Get
        Set(value As TextAlignMode)
            If 文本对齐 = value Then Return
            文本对齐 = value
            EnsureCaretVisible()
            请求GPU渲染()
        End Set
    End Property

    Private 水印文本 As String = ""
    <Category("文本"), Description("水印文本"), DefaultValue(GetType(String), ""), Browsable(True)>
    Public Property WaterText As String
        Get
            Return 水印文本
        End Get
        Set(value As String)
            SetValue(水印文本, value)
        End Set
    End Property

    Private 水印颜色 As Color = Color.Gray
    <Category("外观"), Description("水印颜色"), DefaultValue(GetType(Color), "Gray"), Browsable(True)>
    Public Property WaterTextForeColor As Color
        Get
            Return 水印颜色
        End Get
        Set(value As Color)
            SetValue(水印颜色, value)
        End Set
    End Property

    <Category("文本"), Description("绘制在 Text 之前的独立前置文本；Overlay 下拉时在顶部显示为不可选的信息行。"), DefaultValue(GetType(String), ""), Browsable(True)>
    Public Property PrefixText As String
        Get
            Return 前置文本
        End Get
        Set(value As String)
            Dim v As String = If(value, String.Empty)
            If 前置文本 = v Then Return
            前置文本 = v
            EnsureCaretVisible()
            请求GPU渲染()
        End Set
    End Property

    <Category("外观"), Description("前置文本颜色"), DefaultValue(GetType(Color), "Silver"), Browsable(True)>
    Public Property PrefixForeColor As Color
        Get
            Return 前置文本颜色
        End Get
        Set(value As Color)
            SetValue(前置文本颜色, value)
        End Set
    End Property

    <Category("布局"), Description("前置文本与 Text 文本之间的距离（96 DPI 像素，随 DPI 缩放）"), DefaultValue(GetType(Integer), "0"), Browsable(True)>
    Public Property PrefixGap As Integer
        Get
            Return 前置文本间距
        End Get
        Set(value As Integer)
            Dim v As Integer = Math.Max(0, value)
            If 前置文本间距 = v Then Return
            前置文本间距 = v
            EnsureCaretVisible()
            请求GPU渲染()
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

    Private 箭头颜色 As Color = Color.Silver
    <Category("外观"), Description("下拉箭头颜色"), DefaultValue(GetType(Color), "Silver"), Browsable(True)>
    Public Property ArrowColor As Color
        Get
            Return 箭头颜色
        End Get
        Set(value As Color)
            SetValue(箭头颜色, value)
        End Set
    End Property

    Private 箭头大小 As Integer = 15
    <Category("布局"), Description("下拉箭头大小"), DefaultValue(GetType(Integer), "15"), Browsable(True)>
    Public Property ArrowSize As Integer
        Get
            Return 箭头大小
        End Get
        Set(value As Integer)
            箭头大小 = Math.Max(4, value)
            请求GPU渲染()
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

    Private 鼠标移上时背景颜色 As Color = Color.Empty
    <Category("外观"), Description("鼠标移上时背景颜色"), DefaultValue(GetType(Color), ""), Browsable(True)>
    Public Property HoverBackColor1 As Color
        Get
            Return 鼠标移上时背景颜色
        End Get
        Set(value As Color)
            SetValue(鼠标移上时背景颜色, value)
        End Set
    End Property

    Private 鼠标移上时渐变颜色 As Color = Color.Empty
    <Category("外观"), Description("鼠标移上时渐变颜色"), DefaultValue(GetType(Color), ""), Browsable(True)>
    Public Property HoverBackColor2 As Color
        Get
            Return 鼠标移上时渐变颜色
        End Get
        Set(value As Color)
            SetValue(鼠标移上时渐变颜色, value)
        End Set
    End Property

    Private 鼠标移上时边框颜色 As Color = Color.Empty
    <Category("外观"), Description("鼠标移上时边框颜色"), DefaultValue(GetType(Color), ""), Browsable(True)>
    Public Property HoverBorderColor As Color
        Get
            Return 鼠标移上时边框颜色
        End Get
        Set(value As Color)
            SetValue(鼠标移上时边框颜色, value)
        End Set
    End Property

    Private 鼠标按下时背景颜色 As Color = Color.Empty
    <Category("外观"), Description("鼠标按下时背景颜色"), DefaultValue(GetType(Color), ""), Browsable(True)>
    Public Property PressedBackColor1 As Color
        Get
            Return 鼠标按下时背景颜色
        End Get
        Set(value As Color)
            SetValue(鼠标按下时背景颜色, value)
        End Set
    End Property

    Private 鼠标按下时渐变颜色 As Color = Color.Empty
    <Category("外观"), Description("鼠标按下时渐变颜色"), DefaultValue(GetType(Color), ""), Browsable(True)>
    Public Property PressedBackColor2 As Color
        Get
            Return 鼠标按下时渐变颜色
        End Get
        Set(value As Color)
            SetValue(鼠标按下时渐变颜色, value)
        End Set
    End Property

    Private 鼠标按下时边框颜色 As Color = Color.Empty
    <Category("外观"), Description("鼠标按下时边框颜色"), DefaultValue(GetType(Color), ""), Browsable(True)>
    Public Property PressedBorderColor As Color
        Get
            Return 鼠标按下时边框颜色
        End Get
        Set(value As Color)
            SetValue(鼠标按下时边框颜色, value)
        End Set
    End Property

    Private 鼠标移上时箭头颜色 As Color = Color.Empty
    <Category("外观"), Description("鼠标移上时箭头颜色"), DefaultValue(GetType(Color), ""), Browsable(True)>
    Public Property HoverArrowColor As Color
        Get
            Return 鼠标移上时箭头颜色
        End Get
        Set(value As Color)
            SetValue(鼠标移上时箭头颜色, value)
        End Set
    End Property

    Private 鼠标按下时箭头颜色 As Color = Color.Empty
    <Category("外观"), Description("鼠标按下时箭头颜色"), DefaultValue(GetType(Color), ""), Browsable(True)>
    Public Property PressedArrowColor As Color
        Get
            Return 鼠标按下时箭头颜色
        End Get
        Set(value As Color)
            SetValue(鼠标按下时箭头颜色, value)
        End Set
    End Property

    Private 显示分隔线 As Boolean = False
    <Category("行为"), Description("是否显示箭头区域旁的分隔线"), DefaultValue(GetType(Boolean), "False"), Browsable(True)>
    Public Property ShowSeparator As Boolean
        Get
            Return 显示分隔线
        End Get
        Set(value As Boolean)
            SetValue(显示分隔线, value)
        End Set
    End Property

    Private 下拉背景颜色 As Color = Color.FromArgb(36, 36, 36)
    <Category("外观"), Description("下拉列表背景颜色"), DefaultValue(GetType(Color), "36,36,36"), Browsable(True)>
    Public Property DropDownBackColor As Color
        Get
            Return 下拉背景颜色
        End Get
        Set(value As Color)
            SetValue(下拉背景颜色, value)
        End Set
    End Property

    Private 下拉圆角半径 As Integer = 0
    <Category("布局"), Description("下拉列表本体圆角半径，0 = 直角矩形"), DefaultValue(GetType(Integer), "0"), Browsable(True)>
    Public Property DropDownBorderRadius As Integer
        Get
            Return 下拉圆角半径
        End Get
        Set(value As Integer)
            SetValue(下拉圆角半径, Math.Max(0, value))
            RefreshDropDownShadow()
        End Set
    End Property

    Private 下拉阴影启用 As Boolean = False
    <Category("外观"), Description("是否显示下拉列表阴影"), DefaultValue(False), Browsable(True)>
    Public Property DropDownShadowEnabled As Boolean
        Get
            Return 下拉阴影启用
        End Get
        Set(value As Boolean)
            SetValue(下拉阴影启用, value)
            RefreshDropDownShadow()
        End Set
    End Property

    Private 下拉阴影颜色 As Color = Color.Black
    <Category("外观"), Description("下拉列表阴影颜色"), DefaultValue(GetType(Color), "Black"), Browsable(True)>
    Public Property DropDownShadowColor As Color
        Get
            Return 下拉阴影颜色
        End Get
        Set(value As Color)
            SetValue(下拉阴影颜色, value)
            RefreshDropDownShadow()
        End Set
    End Property

    Private 下拉阴影深度 As Integer = 12
    <Category("布局"), Description("下拉列表阴影扩展深度（逻辑像素）"), DefaultValue(12), Browsable(True)>
    Public Property DropDownShadowDepth As Integer
        Get
            Return 下拉阴影深度
        End Get
        Set(value As Integer)
            SetValue(下拉阴影深度, Math.Max(0, value))
            RefreshDropDownShadow()
        End Set
    End Property

    Private 下拉阴影不透明度 As Byte = 80
    <Category("外观"), Description("下拉列表阴影不透明度（0-255）"), DefaultValue(CByte(80)), Browsable(True)>
    Public Property DropDownShadowOpacity As Byte
        Get
            Return 下拉阴影不透明度
        End Get
        Set(value As Byte)
            SetValue(下拉阴影不透明度, value)
            RefreshDropDownShadow()
        End Set
    End Property

    Private 下拉毛玻璃模式 As PopupBackdropMode = PopupBackdropMode.None
    <Category("外观"), Description("下拉列表毛玻璃背景模式。Auto = 展开前截取下拉所在屏幕区域；Image = 使用 DropDownBackdropImage。"), DefaultValue(GetType(PopupBackdropMode), "None"), Browsable(True)>
    Public Property DropDownBackdropMode As PopupBackdropMode
        Get
            Return 下拉毛玻璃模式
        End Get
        Set(value As PopupBackdropMode)
            SetValue(下拉毛玻璃模式, value)
        End Set
    End Property

    Private 下拉毛玻璃图片 As Image = Nothing
    <Category("外观"), Description("Image 模式下作为下拉列表毛玻璃源的图片。"), DefaultValue(GetType(Image), Nothing), Browsable(True)>
    Public Property DropDownBackdropImage As Image
        Get
            Return 下拉毛玻璃图片
        End Get
        Set(value As Image)
            SetValue(下拉毛玻璃图片, value)
        End Set
    End Property

    Private 下拉毛玻璃Tint颜色 As Color = Color.FromArgb(120, 0, 0, 0)
    <Category("外观"), Description("下拉列表毛玻璃 tint 叠加颜色（含 Alpha）。"), DefaultValue(GetType(Color), "120,0,0,0"), Browsable(True)>
    Public Property DropDownBackdropTintColor As Color
        Get
            Return 下拉毛玻璃Tint颜色
        End Get
        Set(value As Color)
            SetValue(下拉毛玻璃Tint颜色, value)
        End Set
    End Property

    Private 下拉毛玻璃模糊半径 As Integer = 10
    <Category("布局"), Description("下拉列表毛玻璃模糊半径（逻辑像素）。1 - 96。"), DefaultValue(10), Browsable(True)>
    Public Property DropDownBackdropBlurRadius As Integer
        Get
            Return 下拉毛玻璃模糊半径
        End Get
        Set(value As Integer)
            SetValue(下拉毛玻璃模糊半径, Math.Max(1, Math.Min(96, value)))
        End Set
    End Property

    Private 下拉毛玻璃模糊次数 As Integer = 1
    <Category("交互"), Description("下拉列表毛玻璃 box blur 通过次数（0=不模糊，3≈高斯）。"), DefaultValue(1), Browsable(True)>
    Public Property DropDownBackdropBlurPasses As Integer
        Get
            Return 下拉毛玻璃模糊次数
        End Get
        Set(value As Integer)
            SetValue(下拉毛玻璃模糊次数, Math.Max(0, Math.Min(5, value)))
        End Set
    End Property

    Private 下拉毛玻璃下采样 As Integer = 4
    <Category("交互"), Description("下拉列表毛玻璃下采样倍率（建议 1/2/4/6/8）。"), DefaultValue(4), Browsable(True)>
    Public Property DropDownBackdropDownsampleFactor As Integer
        Get
            Return 下拉毛玻璃下采样
        End Get
        Set(value As Integer)
            SetValue(下拉毛玻璃下采样, Math.Max(1, value))
        End Set
    End Property

    Private 下拉毛玻璃噪点不透明度 As Byte = 0
    <Category("外观"), Description("下拉列表毛玻璃噪点叠加层不透明度 (0-255)。0 = 关闭噪点。"), DefaultValue(CByte(0)), Browsable(True)>
    Public Property DropDownBackdropNoiseOpacity As Byte
        Get
            Return 下拉毛玻璃噪点不透明度
        End Get
        Set(value As Byte)
            SetValue(下拉毛玻璃噪点不透明度, value)
        End Set
    End Property

    Private 下拉毛玻璃噪点缩放 As Single = 1.0F
    <Category("交互"), Description("下拉列表毛玻璃噪点 tile 缩放（>1 颗粒变粗）。"), DefaultValue(1.0F), Browsable(True)>
    Public Property DropDownBackdropNoiseScale As Single
        Get
            Return 下拉毛玻璃噪点缩放
        End Get
        Set(value As Single)
            SetValue(下拉毛玻璃噪点缩放, Math.Max(0.1F, value))
        End Set
    End Property

    Private 下拉悬停颜色 As Color = Color.FromArgb(60, 60, 60)
    <Category("外观"), Description("下拉列表悬停颜色"), DefaultValue(GetType(Color), "60,60,60"), Browsable(True)>
    Public Property DropDownHoverColor As Color
        Get
            Return 下拉悬停颜色
        End Get
        Set(value As Color)
            SetValue(下拉悬停颜色, value)
        End Set
    End Property

    Private 下拉按下颜色 As Color = Color.FromArgb(80, 80, 80)
    <Category("外观"), Description("下拉列表项鼠标按下颜色"), DefaultValue(GetType(Color), "80,80,80"), Browsable(True)>
    Public Property DropDownPressedColor As Color
        Get
            Return 下拉按下颜色
        End Get
        Set(value As Color)
            SetValue(下拉按下颜色, value)
        End Set
    End Property

    Private 下拉悬停圆角半径 As Integer = 0
    <Category("布局"), Description("下拉列表悬停高亮圆角半径，0 = 直角矩形"), DefaultValue(GetType(Integer), "0"), Browsable(True)>
    Public Property DropDownHoverRadius As Integer
        Get
            Return 下拉悬停圆角半径
        End Get
        Set(value As Integer)
            SetValue(下拉悬停圆角半径, Math.Max(0, value))
        End Set
    End Property

    Private 下拉选中颜色 As Color = Color.FromArgb(80, 80, 80)
    <Category("选择"), Description("下拉列表选中颜色"), DefaultValue(GetType(Color), "80,80,80"), Browsable(True)>
    Public Property DropDownSelectedColor As Color
        Get
            Return 下拉选中颜色
        End Get
        Set(value As Color)
            SetValue(下拉选中颜色, value)
        End Set
    End Property

    Private 下拉选中文字颜色 As Color = Color.Empty
    <Category("选择"), Description("下拉列表选中项文字颜色，Empty 时使用 ForeColor"), DefaultValue(GetType(Color), ""), Browsable(True)>
    Public Property DropDownSelectedForeColor As Color
        Get
            Return 下拉选中文字颜色
        End Get
        Set(value As Color)
            SetValue(下拉选中文字颜色, value)
        End Set
    End Property

    Private 下拉项高度 As Integer = 30
    <Category("布局"), Description("下拉列表项高度"), DefaultValue(GetType(Integer), "30"), Browsable(True)>
    Public Property DropDownItemHeight As Integer
        Get
            Return 下拉项高度
        End Get
        Set(value As Integer)
            SetValue(下拉项高度, Math.Max(10, value))
        End Set
    End Property

    Private 最大下拉项数 As Integer = 8
    <Category("交互"), Description("下拉列表最大可见项数"), DefaultValue(GetType(Integer), "8"), Browsable(True)>
    Public Property MaxDropDownItems As Integer
        Get
            Return 最大下拉项数
        End Get
        Set(value As Integer)
            SetValue(最大下拉项数, Math.Max(1, value))
        End Set
    End Property

    Private 下拉边框颜色 As Color = Color.Gray
    <Category("外观"), Description("下拉列表边框颜色"), DefaultValue(GetType(Color), "Gray"), Browsable(True)>
    Public Property DropDownBorderColor As Color
        Get
            Return 下拉边框颜色
        End Get
        Set(value As Color)
            SetValue(下拉边框颜色, value)
        End Set
    End Property

    Private 下拉边框宽度 As Integer = 1
    <Category("布局"), Description("下拉列表边框宽度"), DefaultValue(GetType(Integer), "1"), Browsable(True)>
    Public Property DropDownBorderSize As Integer
        Get
            Return 下拉边框宽度
        End Get
        Set(value As Integer)
            SetValue(下拉边框宽度, value)
        End Set
    End Property

    Private 下拉高亮左侧偏移 As Integer = 0
    <Category("布局"), Description("下拉列表高亮区域左侧偏移量（正值外扩，负值内缩）"), DefaultValue(GetType(Integer), "0"), Browsable(True)>
    Public Property DropDownHighlightInsetLeft As Integer
        Get
            Return 下拉高亮左侧偏移
        End Get
        Set(value As Integer)
            SetValue(下拉高亮左侧偏移, value)
        End Set
    End Property

    Private 下拉高亮右侧偏移 As Integer = 0
    <Category("布局"), Description("下拉列表高亮区域右侧偏移量（正值外扩，负值内缩）"), DefaultValue(GetType(Integer), "0"), Browsable(True)>
    Public Property DropDownHighlightInsetRight As Integer
        Get
            Return 下拉高亮右侧偏移
        End Get
        Set(value As Integer)
            SetValue(下拉高亮右侧偏移, value)
        End Set
    End Property

    Private 下拉高亮兼容内边距 As Boolean = False
    <Category("布局"), Description("是否让选项高亮区域兼容内边距（左右方向随 DropDownPadding 收缩）"), DefaultValue(GetType(Boolean), "False"), Browsable(True)>
    Public Property DropDownHighlightMatchPadding As Boolean
        Get
            Return 下拉高亮兼容内边距
        End Get
        Set(value As Boolean)
            SetValue(下拉高亮兼容内边距, value)
        End Set
    End Property

    Private 下拉间距 As Integer = 0
    <Category("布局"), Description("下拉列表与主体的垂直间距"), DefaultValue(GetType(Integer), "0"), Browsable(True)>
    Public Property DropDownGap As Integer
        Get
            Return 下拉间距
        End Get
        Set(value As Integer)
            SetValue(下拉间距, value)
        End Set
    End Property

    Private 下拉滚动条宽度 As Integer = 10
    <Category("滚动"), Description("下拉列表滚动条宽度"), DefaultValue(GetType(Integer), "10"), Browsable(True)>
    Public Property DropDownScrollBarWidth As Integer
        Get
            Return 下拉滚动条宽度
        End Get
        Set(value As Integer)
            SetValue(下拉滚动条宽度, Math.Max(2, value))
        End Set
    End Property

    Private Shared ReadOnly 默认下拉滚动条颜色 As Color = Color.FromArgb(140, 140, 140)
    Private 下拉滚动条颜色 As Color = 默认下拉滚动条颜色
    <Category("滚动"), Description("下拉列表滚动条滑块颜色"), Browsable(True)>
    Public Property DropDownScrollBarColor As Color
        Get
            Return 下拉滚动条颜色
        End Get
        Set(value As Color)
            下拉滚动条颜色 = value
        End Set
    End Property

    Private Function ShouldSerializeDropDownScrollBarColor() As Boolean
        Return 下拉滚动条颜色 <> 默认下拉滚动条颜色
    End Function

    Private Sub ResetDropDownScrollBarColor()
        下拉滚动条颜色 = 默认下拉滚动条颜色
    End Sub

    Private Shared ReadOnly 默认下拉滚动条悬停颜色 As Color = Color.FromArgb(200, 200, 200)
    Private 下拉滚动条悬停颜色 As Color = 默认下拉滚动条悬停颜色
    <Category("滚动"), Description("下拉列表滚动条滑块悬停/拖拽颜色"), Browsable(True)>
    Public Property DropDownScrollBarHoverColor As Color
        Get
            Return 下拉滚动条悬停颜色
        End Get
        Set(value As Color)
            下拉滚动条悬停颜色 = value
        End Set
    End Property

    Private Function ShouldSerializeDropDownScrollBarHoverColor() As Boolean
        Return 下拉滚动条悬停颜色 <> 默认下拉滚动条悬停颜色
    End Function

    Private Sub ResetDropDownScrollBarHoverColor()
        下拉滚动条悬停颜色 = 默认下拉滚动条悬停颜色
    End Sub

    Private Shared ReadOnly 默认下拉滚动条轨道颜色 As Color = Color.FromArgb(20, 255, 255, 255)
    Private _allowSmoothScroll As Boolean = False
    <Category("滚动"), Description("启用下拉列表平滑滚动。"), DefaultValue(False), Browsable(True)>
    Public Property AllowSmoothScroll As Boolean
        Get
            Return _allowSmoothScroll
        End Get
        Set(value As Boolean)
            If _allowSmoothScroll = value Then Return
            _allowSmoothScroll = value
            _dropDownForm?.SetSmoothScroll(value)
        End Set
    End Property

    Private 下拉滚动条轨道颜色 As Color = 默认下拉滚动条轨道颜色
    <Category("滚动"), Description("下拉列表滚动条轨道颜色"), Browsable(True)>
    Public Property DropDownScrollBarTrackColor As Color
        Get
            Return 下拉滚动条轨道颜色
        End Get
        Set(value As Color)
            下拉滚动条轨道颜色 = value
        End Set
    End Property

    Private Function ShouldSerializeDropDownScrollBarTrackColor() As Boolean
        Return 下拉滚动条轨道颜色 <> 默认下拉滚动条轨道颜色
    End Function

    Private Sub ResetDropDownScrollBarTrackColor()
        下拉滚动条轨道颜色 = 默认下拉滚动条轨道颜色
    End Sub

    Private 下拉内边距 As Padding = Padding.Empty
    <Category("布局"), Description("下拉列表内边距"), DefaultValue(GetType(Padding), "0, 0, 0, 0"), Browsable(True)>
    Public Property DropDownPadding As Padding
        Get
            Return 下拉内边距
        End Get
        Set(value As Padding)
            SetValue(下拉内边距, value)
        End Set
    End Property

    Private Function ShouldSerializeDropDownPadding() As Boolean
        Return 下拉内边距 <> Padding.Empty
    End Function

    Private Sub ResetDropDownPadding()
        下拉内边距 = Padding.Empty
    End Sub

    Private 下拉展开关闭动画时长 As Integer = 300
    <Category("动画"), Description("下拉列表展开/关闭动画时长（毫秒），0 = 无动画"), DefaultValue(GetType(Integer), "300"), Browsable(True)>
    Public Property DropDownAnimationDuration As Integer
        Get
            Return 下拉展开关闭动画时长
        End Get
        Set(value As Integer)
            If value < 0 Then value = 0
            SetValue(下拉展开关闭动画时长, value)
        End Set
    End Property

    Private 下拉悬停动画时长 As Integer = 200
    <Category("动画"), Description("下拉列表悬停高亮移动动画时长（毫秒），0 = 无动画"), DefaultValue(GetType(Integer), "200"), Browsable(True)>
    Public Property DropDownHoverAnimationDuration As Integer
        Get
            Return 下拉悬停动画时长
        End Get
        Set(value As Integer)
            If value < 0 Then value = 0
            SetValue(下拉悬停动画时长, value)
        End Set
    End Property

    Private 动画帧率 As Integer = 0
    <Category("滚动"), Description("0 跟随合成刷新率（默认）；正数限制下拉动画和平滑滚动帧率。"), DefaultValue(0), Browsable(True)>
    Public Property AnimationFPS As Integer
        Get
            Return 动画帧率
        End Get
        Set(value As Integer)
            动画帧率 = Math.Max(0, value)
            _dropDownForm?.UpdateAnimationFPS(动画帧率)
        End Set
    End Property

    Public Enum DropDownDisplayMode
        Classic = 0
        Overlay = 1
    End Enum

    Public Enum ToolTipSideEnum
        Left = 0
        Right = 1
    End Enum

    Private 下拉显示模式 As DropDownDisplayMode = DropDownDisplayMode.Classic
    <Category("选择"), Description("下拉列表显示模式（Classic = 常规下拉；Overlay = 选中项与控件重合）"), DefaultValue(DropDownDisplayMode.Classic), Browsable(True)>
    Public Property DropDownMode As DropDownDisplayMode
        Get
            Return 下拉显示模式
        End Get
        Set(value As DropDownDisplayMode)
            SetValue(下拉显示模式, value)
        End Set
    End Property

    <DesignerSerializationVisibility(DesignerSerializationVisibility.Content),
     Editor("System.ComponentModel.Design.CollectionEditor, System.Design", "System.Drawing.Design.UITypeEditor, System.Drawing"),
     Category("数据"), Description("下拉项工具提示映射（ItemText → ToolTipText）"), Browsable(True)>
    Public ReadOnly Property ItemToolTips As ToolTipEntryCollection
        Get
            Return _itemToolTips
        End Get
    End Property

    Private 提示背景颜色 As Color = Color.FromArgb(48, 48, 48)
    <Category("外观"), Description("工具提示背景颜色"), DefaultValue(GetType(Color), "48,48,48"), Browsable(True)>
    Public Property ToolTipBackColor As Color
        Get
            Return 提示背景颜色
        End Get
        Set(value As Color)
            SetValue(提示背景颜色, value)
        End Set
    End Property

    Private 提示文本颜色 As Color = Color.Silver
    <Category("外观"), Description("工具提示文本颜色"), DefaultValue(GetType(Color), "Silver"), Browsable(True)>
    Public Property ToolTipForeColor As Color
        Get
            Return 提示文本颜色
        End Get
        Set(value As Color)
            SetValue(提示文本颜色, value)
        End Set
    End Property

    Private 提示边框颜色 As Color = Color.Gray
    <Category("外观"), Description("工具提示边框颜色"), DefaultValue(GetType(Color), "Gray"), Browsable(True)>
    Public Property ToolTipBorderColor As Color
        Get
            Return 提示边框颜色
        End Get
        Set(value As Color)
            SetValue(提示边框颜色, value)
        End Set
    End Property

    Private 提示边框宽度 As Integer = 1
    <Category("布局"), Description("工具提示边框宽度"), DefaultValue(GetType(Integer), "1"), Browsable(True)>
    Public Property ToolTipBorderSize As Integer
        Get
            Return 提示边框宽度
        End Get
        Set(value As Integer)
            SetValue(提示边框宽度, value)
        End Set
    End Property

    Private 提示圆角半径 As Integer = 0
    <Category("布局"), Description("工具提示圆角半径"), DefaultValue(GetType(Integer), "0"), Browsable(True)>
    Public Property ToolTipBorderRadius As Integer
        Get
            Return 提示圆角半径
        End Get
        Set(value As Integer)
            SetValue(提示圆角半径, value)
        End Set
    End Property

    Private 提示内边距 As New Padding(10, 10, 10, 10)
    <Category("布局"), Description("工具提示内边距"), DefaultValue(GetType(Padding), "10, 10, 10, 10"), Browsable(True)>
    Public Property ToolTipPadding As Padding
        Get
            Return 提示内边距
        End Get
        Set(value As Padding)
            SetValue(提示内边距, value)
        End Set
    End Property

    Private 提示最大宽度 As Integer = 300
    <Category("布局"), Description("工具提示最大宽度"), DefaultValue(GetType(Integer), "300"), Browsable(True)>
    Public Property ToolTipMaxWidth As Integer
        Get
            Return 提示最大宽度
        End Get
        Set(value As Integer)
            SetValue(提示最大宽度, Math.Max(50, value))
        End Set
    End Property

    Private 提示间距 As Integer = 0
    <Category("布局"), Description("工具提示与下拉列表的水平间距（逻辑像素，可为负数）"), DefaultValue(GetType(Integer), "0"), Browsable(True)>
    Public Property ToolTipGap As Integer
        Get
            Return 提示间距
        End Get
        Set(value As Integer)
            SetValue(提示间距, value)
        End Set
    End Property

    Private 提示默认侧 As ToolTipSideEnum = ToolTipSideEnum.Right
    <Category("交互"), Description("工具提示默认显示在下拉列表左侧还是右侧"), DefaultValue(GetType(ToolTipSideEnum), "Right"), Browsable(True)>
    Public Property ToolTipSide As ToolTipSideEnum
        Get
            Return 提示默认侧
        End Get
        Set(value As ToolTipSideEnum)
            SetValue(提示默认侧, value)
        End Set
    End Property

    Private _backgroundSource As Control = Nothing
    ''' <summary>
    ''' 背景采样源（超容器背景映射）。透明背景模式下，控件会调用此控件的绘制流程取像素作为底图，
    ''' 从而实现跨越任意层级的"穿透显示"效果。
    ''' 为 Nothing 时不进行背景采样。
    ''' </summary>
    <Category("渲染"),
                  Description("背景采样源（超容器背景映射）。设置后将跨越任意层级直接采样此控件的绘制内容作为透明背景；为空时不进行背景采样。"),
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
#End Region

#Region "初始化"
    Public Sub New()
        _textRenderer = New SingleLineTextBoxRenderer(Me)
        _textRenderer.Editable = 启用编辑
        _textRenderer.TextAreaProvider = AddressOf 获取文本区域
        _textRenderer.DpiScaleProvider = AddressOf DpiScale
        AddHandler _textRenderer.TextChanged, Sub() NotifyTextChanged()
        InitializeComponent()
        _items = New ItemCollection(Me)
        _itemToolTips = New ToolTipEntryCollection()
        SetStyle(ControlStyles.OptimizedDoubleBuffer Or
                 ControlStyles.AllPaintingInWmPaint Or
                 ControlStyles.UserPaint Or
                 ControlStyles.Selectable Or
                 ControlStyles.StandardClick Or
                 ControlStyles.SupportsTransparentBackColor, True)
        UpdateStyles()
    End Sub

    Protected Overrides Sub OnHandleCreated(e As EventArgs)
        MyBase.OnHandleCreated(e)
        If 启用编辑 Then
            ImeHelper.AssociateDefault(Handle)
        End If
        _textRenderer.StartCaretBlink()
    End Sub

    Protected Overrides Sub OnHandleDestroyed(e As EventArgs)
        _textRenderer.StopCaretBlink()
        CloseDropDown()
        MyBase.OnHandleDestroyed(e)
    End Sub
#End Region

#Region "绘制"
    Protected Overrides Sub OnPaintBackground(e As PaintEventArgs)
        If _backgroundSource IsNot Nothing Then Return
        MyBase.OnPaintBackground(e)
    End Sub

    Protected Overrides Sub OnPaint(e As PaintEventArgs)
        If Not D3D_PaintBridge.PaintRenderable(e, Me, Me) Then MyBase.OnPaint(e)
    End Sub

    Public Sub RenderGpu(context As D3D_PaintContext) Implements D3D_IGpuRenderable.RenderGpu
        If context Is Nothing Then Return
        Dim w As Integer = ClientRectangle.Width
        Dim h As Integer = ClientRectangle.Height
        If w <= 0 OrElse h <= 0 Then Return
        Dim hasRadius As Boolean = 边框圆角半径 > 0
        Dim sourceRect As New RectangleF(0, 0, w, h)
        Dim boundsRect As New RectangleF(0, 0, w, h)
        Dim s As Single = DpiScale()
        If 边框宽度 > 0 Then
            Dim half As Single = 边框宽度 * s / 2.0F
            boundsRect.Inflate(-half, -half)
        End If
        Dim bc As Color = If(Focused, 有焦点时边框颜色, 边框颜色)
        Dim effBg As Color = 背景颜色
        Dim effBg2 As Color = 背景渐变颜色

        If Not 启用编辑 Then
            Select Case 鼠标状态
                Case MouseStateEnum.Hover
                    If 鼠标移上时背景颜色 <> Color.Empty Then effBg = 鼠标移上时背景颜色
                    If 鼠标移上时渐变颜色 <> Color.Empty Then effBg2 = 鼠标移上时渐变颜色
                    If 鼠标移上时边框颜色 <> Color.Empty Then bc = 鼠标移上时边框颜色
                Case MouseStateEnum.Pressed
                    If 鼠标按下时背景颜色 <> Color.Empty Then effBg = 鼠标按下时背景颜色
                    If 鼠标按下时渐变颜色 <> Color.Empty Then effBg2 = 鼠标按下时渐变颜色
                    If 鼠标按下时边框颜色 <> Color.Empty Then bc = 鼠标按下时边框颜色
            End Select
        End If

        绘制背景_GPU(context, hasRadius, sourceRect, boundsRect, effBg, effBg2)
        SyncTextRenderer()
        If Not RenderCustomSelectionContentGpu(context, New RectangleF(0, 0, w, h)) Then _textRenderer.DrawGpu(context)
        绘制前置文本_GPU(context)
        绘制分隔线与箭头_GPU(context, w, h, bc)
        绘制边框_GPU(context, hasRadius, boundsRect, bc)
        If Not Enabled AndAlso 禁用时遮罩颜色.A > 0 Then
            填充圆角矩形_GPU(context, boundsRect, If(hasRadius, 边框圆角半径 * s, 0.0F), 禁用时遮罩颜色)
        End If
    End Sub

    Protected Overridable Function RenderCustomSelectionContentGpu(context As D3D_PaintContext, bounds As RectangleF) As Boolean
        Return False
    End Function

    Protected Friend Overridable Function RenderCustomDropDownItemGpu(context As D3D_PaintContext, itemIndex As Integer, itemRect As RectangleF, textColor As Color) As Boolean
        Return False
    End Function

    Public Function GetRenderBounds() As Rectangle Implements D3D_IGpuInvalidationSource.GetRenderBounds
        Return New Rectangle(Point.Empty, Me.DeviceLayout.Size)
    End Function

    Friend Sub 请求GPU渲染(Optional immediate As Boolean = False)
        请求GPU渲染(New Rectangle(Point.Empty, Me.DeviceLayout.Size), immediate)
    End Sub

    Friend Sub 请求GPU渲染(dirtyRect As Rectangle, Optional immediate As Boolean = False)
        If Me.IsDisposed Then Return
        D3D_InvalidationRouter.RequestRender(Me, dirtyRect)
    End Sub

    Private Sub 绘制背景_GPU(context As D3D_PaintContext, hasRadius As Boolean, sourceRect As RectangleF, boundsRect As RectangleF, bgClr As Color, bgClr2 As Color)
        Dim backColorMask As Color = MyBase.BackColor
        Dim hasMask As Boolean = _backgroundSource Is Nothing AndAlso backColorMask.A > 0 AndAlso backColorMask.A < 255
        Dim hasFill As Boolean = bgClr.A > 0 OrElse (bgClr2 <> Color.Empty AndAlso bgClr2.A > 0)
        Dim hasBackgroundSource As Boolean = _backgroundSource IsNot Nothing
        Dim arrowBgClr As Color = Color.Empty
        Dim arrowBgClr2 As Color = Color.Empty
        Dim hasArrowFill As Boolean = 获取箭头区域背景颜色(arrowBgClr, arrowBgClr2)
        If Not hasBackgroundSource AndAlso Not hasMask AndAlso Not hasFill AndAlso Not hasArrowFill Then Return

        Dim s As Single = DpiScale()
        Dim fillRect As RectangleF = boundsRect
        Dim radius As Single = If(hasRadius, 边框圆角半径 * s, 0.0F)
        If hasBackgroundSource Then context.DrawBackgroundSource(Me, _backgroundSource, sourceRect)
        If hasMask Then 填充圆角矩形_GPU(context, fillRect, radius, backColorMask)
        If hasFill Then 填充圆角矩形_GPU(context, fillRect, radius, bgClr, bgClr2, 渐变方向)

        If hasArrowFill Then
            Using context.PushClip(获取箭头区域背景矩形(fillRect))
                填充圆角矩形_GPU(context, fillRect, radius, arrowBgClr, arrowBgClr2, 渐变方向)
            End Using
        End If
    End Sub

    Private Sub 绘制边框_GPU(context As D3D_PaintContext, hasRadius As Boolean, boundsRect As RectangleF, borderClr As Color)
        If 边框宽度 <= 0 OrElse borderClr.A = 0 Then Return
        Dim s As Single = DpiScale()
        绘制圆角边框_GPU(context, boundsRect, If(hasRadius, 边框圆角半径 * s, 0.0F), borderClr, 边框宽度 * s)
    End Sub

    Private Sub 绘制分隔线与箭头_GPU(context As D3D_PaintContext, w As Integer, h As Integer, borderClr As Color)
        Dim s As Single = DpiScale()
        Dim aaw As Integer = ArrowAreaWidth
        Dim bi As Integer = CInt(边框宽度 * s)
        Dim sepX As Single = w - aaw - If(bi > 0, bi / 2.0F, 0)
        Dim topInset As Integer = Math.Max(DeviceLayout.Padding.Top, bi)
        Dim bottomInset As Integer = Math.Max(DeviceLayout.Padding.Bottom, bi)

        If 显示分隔线 AndAlso 边框宽度 > 0 Then
            Dim br = context.Compositor.BrushCache.GetSolidBrush(context.DeviceContext, borderClr, context.DeviceGeneration)
            If br IsNot Nothing Then context.DeviceContext.DrawLine(New Vector2(sepX, topInset), New Vector2(sepX, h - bottomInset), br, 边框宽度 * s)
        End If

        Dim effArrowClr As Color = 箭头颜色
        Dim isArrowActive As Boolean = Not 启用编辑 OrElse _mouseOverArrow
        If isArrowActive Then
            Select Case 鼠标状态
                Case MouseStateEnum.Hover
                    If 鼠标移上时箭头颜色 <> Color.Empty Then effArrowClr = 鼠标移上时箭头颜色
                Case MouseStateEnum.Pressed
                    If 鼠标按下时箭头颜色 <> Color.Empty Then effArrowClr = 鼠标按下时箭头颜色
            End Select
        End If
        If effArrowClr.A = 0 Then Return

        Dim squareLeft As Single = w - aaw
        Dim centerX As Single = squareLeft + aaw / 2.0F
        Dim centerY As Single = h / 2.0F
        Dim path = 获取箭头几何_GPU(context, New PointF(centerX, centerY))
        Dim arrowBrush = context.Compositor.BrushCache.GetSolidBrush(context.DeviceContext, effArrowClr, context.DeviceGeneration)
        If path IsNot Nothing AndAlso arrowBrush IsNot Nothing Then context.DeviceContext.FillGeometry(path, arrowBrush)
    End Sub

    Private Function 获取箭头几何_GPU(context As D3D_PaintContext, center As PointF) As ID2D1Geometry
        Dim scaledArrow As Single = 箭头大小 * DpiScale()
        Dim key = $"modern-combo-arrow:{BitConverter.SingleToInt32Bits(center.X)}:{BitConverter.SingleToInt32Bits(center.Y)}:{BitConverter.SingleToInt32Bits(scaledArrow)}"
        Return context.Compositor.GeometryCache.GetOrCreateGeometry(key, Function() 创建箭头几何(center))
    End Function

    Private Function 创建箭头几何(center As PointF) As ID2D1PathGeometry
        Dim s As Single = DpiScale()
        Dim scaledArrow As Single = 箭头大小 * s
        Dim arrW As Single = scaledArrow
        Dim arrH As Single = CSng(scaledArrow * Math.Sqrt(3.0) / 2.0)
        Dim verts() As PointF = {
            New PointF(center.X - arrW / 2.0F, center.Y - arrH / 2.0F),
            New PointF(center.X + arrW / 2.0F, center.Y - arrH / 2.0F),
            New PointF(center.X, center.Y + arrH / 2.0F)
        }
        Dim cr As Single = Math.Max(scaledArrow * 0.2F, 1.0F)
        Dim path As ID2D1PathGeometry = D3D_RenderCore.DeviceManager.D2DFactory.CreatePathGeometry()
        Dim sink As ID2D1GeometrySink = path.Open()
        Try
            For i As Integer = 0 To 2
                Dim curr As PointF = verts(i)
                Dim prv As PointF = verts((i + 2) Mod 3)
                Dim nxt As PointF = verts((i + 1) Mod 3)
                Dim d1x As Single = prv.X - curr.X, d1y As Single = prv.Y - curr.Y
                Dim d2x As Single = nxt.X - curr.X, d2y As Single = nxt.Y - curr.Y
                Dim l1 As Single = CSng(Math.Sqrt(d1x * d1x + d1y * d1y))
                Dim l2 As Single = CSng(Math.Sqrt(d2x * d2x + d2y * d2y))
                Dim a As New Vector2(curr.X + cr * d1x / l1, curr.Y + cr * d1y / l1)
                Dim b As New Vector2(curr.X + cr * d2x / l2, curr.Y + cr * d2y / l2)
                Dim cp1 As New Vector2(a.X + 2.0F / 3.0F * (curr.X - a.X), a.Y + 2.0F / 3.0F * (curr.Y - a.Y))
                Dim cp2 As New Vector2(b.X + 2.0F / 3.0F * (curr.X - b.X), b.Y + 2.0F / 3.0F * (curr.Y - b.Y))
                If i = 0 Then
                    sink.BeginFigure(a, FigureBegin.Filled)
                Else
                    sink.AddLine(a)
                End If
                sink.AddBezier(New BezierSegment With {.Point1 = cp1, .Point2 = cp2, .Point3 = b})
            Next
            sink.EndFigure(FigureEnd.Closed)
            sink.Close()
        Finally
            sink.Dispose()
        End Try
        Return path
    End Function

    Private Sub 填充圆角矩形_GPU(context As D3D_PaintContext,
                         rect As RectangleF,
                         radius As Single,
                         color As Color,
                         Optional gradientColor As Color = Nothing,
                         Optional gradientDirection As System.Windows.Forms.Orientation = System.Windows.Forms.Orientation.Horizontal)
        If rect.Width <= 0 OrElse rect.Height <= 0 Then Return
        If color.A = 0 AndAlso (gradientColor = Color.Empty OrElse gradientColor.A = 0) Then Return

        Dim brush As ID2D1Brush = Nothing
        If gradientColor <> Color.Empty AndAlso gradientColor.A > 0 Then
            brush = 创建线性渐变画刷_GPU(context, rect, color, gradientColor, gradientDirection)
        Else
            brush = context.Compositor.BrushCache.GetSolidBrush(context.DeviceContext, color, context.DeviceGeneration)
        End If

        If radius <= 0 Then
            context.DeviceContext.FillRectangle(D3D_PaintContext.ToRawRect(rect), brush)
            Return
        End If
        context.FillRoundedRectangle(rect, radius, brush)
    End Sub

    Private Shared Function 创建线性渐变画刷_GPU(context As D3D_PaintContext,
                                             bounds As RectangleF,
                                             baseColor As Color,
                                             gradColor As Color,
                                             gradDir As System.Windows.Forms.Orientation) As ID2D1LinearGradientBrush
        Return context.GetLinearGradientBrush(bounds, baseColor, gradColor, gradDir)
    End Function

    Private Sub 绘制圆角边框_GPU(context As D3D_PaintContext, rect As RectangleF, radius As Single, color As Color, strokeWidth As Single)
        If color.A = 0 OrElse strokeWidth <= 0 OrElse rect.Width <= 0 OrElse rect.Height <= 0 Then Return
        Dim brush = context.Compositor.BrushCache.GetSolidBrush(context.DeviceContext, color, context.DeviceGeneration)
        If radius <= 0 Then
            context.DeviceContext.DrawRectangle(D3D_PaintContext.ToRawRect(rect), brush, strokeWidth)
            Return
        End If
        context.DrawRoundedRectangle(rect, radius, brush, strokeWidth)
    End Sub


    Private Function 获取箭头区域背景颜色(ByRef bgClr As Color, ByRef bgClr2 As Color) As Boolean
        bgClr = Color.Empty
        bgClr2 = Color.Empty
        If Not 启用编辑 OrElse Not _mouseOverArrow Then Return False

        Select Case 鼠标状态
            Case MouseStateEnum.Hover
                bgClr = 鼠标移上时背景颜色
                bgClr2 = 鼠标移上时渐变颜色
            Case MouseStateEnum.Pressed
                bgClr = 鼠标按下时背景颜色
                bgClr2 = 鼠标按下时渐变颜色
        End Select

        Return bgClr.A > 0 OrElse (bgClr2 <> Color.Empty AndAlso bgClr2.A > 0)
    End Function

    Private Function 获取箭头区域背景矩形(fillRect As RectangleF) As RectangleF
        Dim arrowX As Single = Math.Max(fillRect.X, ClientRectangle.Width - ArrowAreaWidth)
        Dim arrowRight As Single = fillRect.Right
        Return New RectangleF(arrowX, fillRect.Y, Math.Max(0, arrowRight - arrowX), fillRect.Height)
    End Function

#End Region

#Region "消息处理 (WndProc)"
    Protected Overrides Sub WndProc(ByRef m As Message)
        Select Case m.Msg
            Case WM_GETDLGCODE
                m.Result = New IntPtr(DLGC_WANTCHARS Or DLGC_WANTALLKEYS)
                Return
            Case WM_IME_STARTCOMPOSITION
                If 启用编辑 Then
                    _imeComposing = True
                    UpdateImeWindow()
                End If
                MyBase.WndProc(m)
            Case WM_IME_ENDCOMPOSITION
                _imeComposing = False
                MyBase.WndProc(m)
            Case WM_IME_COMPOSITION
                If 启用编辑 Then
                    Dim lp As Integer = m.LParam.ToInt32()
                    UpdateImeWindow()
                    If (lp And GCS_RESULTSTR) <> 0 Then
                        Dim result As String = ImeHelper.GetResultString(Handle)
                        If result IsNot Nothing Then
                            SyncTextRenderer()
                            _textRenderer.InsertText(result)
                        End If
                    Else
                        MyBase.WndProc(m)
                    End If
                Else
                    MyBase.WndProc(m)
                End If
            Case WM_CHAR
                If Not _imeComposing Then
                    HandleWmChar(m.WParam.ToInt32())
                End If
            Case Else
                MyBase.WndProc(m)
        End Select
    End Sub
#End Region

#Region "字符输入 (WM_CHAR)"
    Private Sub HandleWmChar(charCode As Integer)
        SyncTextRenderer()
        Select Case charCode
            Case 1  ' Ctrl+A
                SelectAll()
            Case 3  ' Ctrl+C
                _textRenderer.CopySelection()
            Case 22 ' Ctrl+V
                If 启用编辑 Then _textRenderer.PasteText()
            Case 24 ' Ctrl+X
                If 启用编辑 Then _textRenderer.CutSelection()
            Case 8  ' Backspace
                If 启用编辑 Then _textRenderer.HandleBackspace()
            Case Else
                If 启用编辑 Then
                    Dim ch As Char = ChrW(charCode)
                    If Not Char.IsControl(ch) Then
                        _textRenderer.InsertText(ch.ToString())
                    End If
                End If
        End Select
        _textRenderer.ResetCaretBlink()
    End Sub
#End Region

#Region "键盘导航 (OnKeyDown)"
    Protected Overrides Sub OnKeyDown(e As KeyEventArgs)
        MyBase.OnKeyDown(e)
        Select Case e.KeyCode
            Case Keys.Down
                If Not _droppedDown Then
                    OpenDropDown()
                ElseIf _selectedIndex < _items.Count - 1 Then
                    SetSelectedIndexFromUser(_selectedIndex + 1)
                End If
                e.Handled = True
            Case Keys.Up
                If _droppedDown AndAlso _selectedIndex > 0 Then SetSelectedIndexFromUser(_selectedIndex - 1)
                e.Handled = True
            Case Keys.Escape
                If _droppedDown Then CloseDropDown()
                e.Handled = True
            Case Keys.Enter
                If 启用编辑 Then
                    If _droppedDown Then CloseDropDown()
                Else
                    DroppedDown = Not _droppedDown
                End If
                e.Handled = True
            Case Keys.Space
                If Not 启用编辑 Then
                    DroppedDown = Not _droppedDown
                    e.Handled = True
                End If
            Case Else
                If Not 启用编辑 Then Return
                SyncTextRenderer()
                Select Case e.KeyCode
                    Case Keys.Left
                        If e.Control Then _textRenderer.MoveCaretWordLeft(e.Shift) Else _textRenderer.MoveCaret(-1, e.Shift)
                    Case Keys.Right
                        If e.Control Then _textRenderer.MoveCaretWordRight(e.Shift) Else _textRenderer.MoveCaret(1, e.Shift)
                    Case Keys.Home
                        _textRenderer.MoveCaretHome(e.Shift)
                    Case Keys.End
                        _textRenderer.MoveCaretEnd(e.Shift)
                    Case Keys.Delete
                        _textRenderer.HandleDelete()
                    Case Else
                        Return
                End Select
                e.Handled = True
        End Select
        If 启用编辑 AndAlso e.Handled Then _textRenderer.ResetCaretBlink()
    End Sub

    Protected Overrides Function IsInputKey(keyData As Keys) As Boolean
        Select Case keyData And Keys.KeyCode
            Case Keys.Left, Keys.Right, Keys.Up, Keys.Down,
                 Keys.Home, Keys.End, Keys.Delete, Keys.Enter,
                 Keys.Escape, Keys.Space
                Return True
        End Select
        Return MyBase.IsInputKey(keyData)
    End Function

    Protected Overrides Function IsInputChar(charCode As Char) As Boolean
        Return True
    End Function
#End Region

#Region "鼠标处理"
    Protected Overrides Sub OnMouseEnter(e As EventArgs)
        MyBase.OnMouseEnter(e)
        鼠标状态 = MouseStateEnum.Hover
        请求GPU渲染()
    End Sub

    Protected Overrides Sub OnMouseLeave(e As EventArgs)
        MyBase.OnMouseLeave(e)
        鼠标状态 = MouseStateEnum.Normal
        _mouseOverArrow = False
        请求GPU渲染()
    End Sub

    Protected Overrides Sub OnMouseDown(e As MouseEventArgs)
        MyBase.OnMouseDown(e)
        If Not Enabled Then Return
        Focus()
        鼠标状态 = MouseStateEnum.Pressed
        If e.Button = MouseButtons.Left Then
            If 获取箭头区域().Contains(e.Location) OrElse Not 启用编辑 Then
                DroppedDown = Not _droppedDown
                请求GPU渲染()
                Return
            End If
            Dim textArea As RectangleF = 获取文本区域()
            If textArea.Width <= 0 OrElse Not textArea.Contains(e.Location) Then Return
            _mouseDownSelecting = True
            SyncTextRenderer()
            _textRenderer.BeginMouseSelection(e.X)
            _textRenderer.ResetCaretBlink()
            请求GPU渲染()
        End If
    End Sub

    Protected Overrides Sub OnMouseMove(e As MouseEventArgs)
        MyBase.OnMouseMove(e)
        Dim prevOverArrow As Boolean = _mouseOverArrow
        _mouseOverArrow = 获取箭头区域().Contains(e.Location)
        If 启用编辑 Then
            Dim textArea As RectangleF = 获取文本区域()
            Cursor = If(Not _mouseOverArrow AndAlso textArea.Contains(e.Location), Cursors.IBeam, Cursors.Default)
        Else
            Cursor = Cursors.Default
        End If
        If _mouseDownSelecting AndAlso e.Button = MouseButtons.Left AndAlso 启用编辑 Then
            SyncTextRenderer()
            _textRenderer.UpdateMouseSelection(e.X)
        ElseIf _mouseOverArrow <> prevOverArrow Then
            请求GPU渲染()
        End If
    End Sub

    Protected Overrides Sub OnMouseUp(e As MouseEventArgs)
        MyBase.OnMouseUp(e)
        _mouseDownSelecting = False
        鼠标状态 = If(ClientRectangle.Contains(e.Location), MouseStateEnum.Hover, MouseStateEnum.Normal)
        请求GPU渲染()
    End Sub

#End Region
#Region "选区"
    Public Sub SelectAll()
        _textRenderer.SelectAll()
    End Sub

#End Region

#Region "查找"
    Public Function FindString(s As String) As Integer
        Return FindString(s, -1)
    End Function

    Public Function FindString(s As String, startIndex As Integer) As Integer
        If String.IsNullOrEmpty(s) Then Return -1
        For i As Integer = startIndex + 1 To _items.Count - 1
            If _items(i).StartsWith(s, StringComparison.CurrentCultureIgnoreCase) Then
                Return i
            End If
        Next
        Return -1
    End Function

    Public Function FindStringExact(s As String) As Integer
        Return FindStringExact(s, -1)
    End Function

    Public Function FindStringExact(s As String, startIndex As Integer) As Integer
        If s Is Nothing Then Return -1
        For i As Integer = startIndex + 1 To _items.Count - 1
            If String.Equals(_items(i), s, StringComparison.CurrentCultureIgnoreCase) Then
                Return i
            End If
        Next
        Return -1
    End Function

    Private Function FindItemIndexExact(s As String) As Integer
        If _items Is Nothing Then Return -1
        For i As Integer = 0 To _items.Count - 1
            If String.Equals(_items(i), s, StringComparison.Ordinal) Then
                Return i
            End If
        Next
        Return -1
    End Function
#End Region

#Region "下拉列表"
    Private Sub OpenDropDown()
        If _items.Count = 0 Then Return
        If _droppedDown Then Return

        _droppedDown = True
        _dropDownForm = New DropDownListForm(Me)
        _dropDownForm.ShowDropDown()
        RaiseEvent DropDownOpened(Me, EventArgs.Empty)
    End Sub

    Friend Sub CloseDropDown()
        If Not _droppedDown Then Return
        If _dropDownForm IsNot Nothing Then
            If _dropDownForm.正在关闭动画 Then Return
            If 下拉展开关闭动画时长 > 0 AndAlso _dropDownForm.IsHandleCreated AndAlso Not _dropDownForm.IsDisposed Then
                _dropDownForm.开始关闭动画()
                Return
            End If
            _droppedDown = False
            _dropDownForm.关闭并释放()
            _dropDownForm = Nothing
        Else
            _droppedDown = False
        End If
        请求GPU渲染()
        RaisePendingSelectedIndexChanged()
    End Sub

    Friend Sub OnDropDownClosed()
        _droppedDown = False
        _dropDownForm = Nothing
        请求GPU渲染()
        RaiseEvent DropDownClosed(Me, EventArgs.Empty)
        RaisePendingSelectedIndexChanged()
    End Sub

    Friend Sub OnDropDownItemClicked(index As Integer)
        If index >= 0 AndAlso index < _items.Count Then
            SetSelectedIndexFromUser(index)
        End If
        CloseDropDown()
    End Sub

    Private Class DropDownListForm
        Inherits PopupForm
        Implements IMessageFilter, D3D_IGpuRenderable, D3D_IGpuInvalidationSource, D3D_ISuperSamplingSource, V5_IGpuPresentationSource

        Private _owner As ModernComboBox

        Private ReadOnly Property SuperSamplingScale As GlobalOptions.SuperSamplingScaleEnum Implements D3D_ISuperSamplingSource.SuperSamplingScale
            Get
                Return If(_owner Is Nothing, GlobalOptions.SuperSamplingScaleEnum.OFF, _owner.SuperSamplingScale)
            End Get
        End Property
        Private _hoverIndex As Integer = -1
        Private _pressedIndex As Integer = -1
        Private _scrollOffset As Integer = 0
        Private _scrollPosition As Single
        Private _scrollTarget As Single
        Private _scrollAnimationRunning As Boolean
        Private _scrollAnimationLastTicks As Long
        Private _scrollVelocity As Double
        Private ReadOnly _scrollAnimationHelper As New D3D_AnimationHelper(Me) With {.Duration = 300, .FPS = 0, .FrameLoopUsesExternalDeadline = True, .FrameLoopRequestsInvalidate = False}
        Private ReadOnly _scrollFrameClock As New D3D_CompositionFrameClock()
        Private _thumbTargetOffset As Integer
        Private _thumbFrameDeadline As Long
        Private ReadOnly _thumbFrameHelper As New D3D_AnimationHelper(Me) With {.FrameLoopUsesExternalDeadline = True, .FrameLoopRequestsInvalidate = False}
        Private ReadOnly _thumbFrameClock As New D3D_CompositionFrameClock()
        Private _scrollBarVisible As Boolean = False
        Private _scrollBar As New D3D_ScrollBarRenderer()

        Private _finalHeight As Integer
        Private _originPt As Point
        Private _suppressBoundsRender As Boolean = False
        Private _animationClipRegion As Region
        Private _animationClipRect As Rectangle = Rectangle.Empty

        ' Overlay 模式
        Private _overlayMode As Boolean = False
        Private ReadOnly _hasPrefixRow As Boolean
        Private _overlayControlTop, _overlayControlBottom As Integer

        ' 展开/关闭动画
        Private ReadOnly 展开关闭秒表 As New Stopwatch()
        Private 展开关闭计时器 As D3D_AnimationHelper
        Private 展开关闭动画中 As Boolean = False
        Private _closingStartClip As Rectangle
        Friend 正在关闭动画 As Boolean = False

        ' 悬停动画
        Private ReadOnly 悬停秒表 As New Stopwatch()
        Private 悬停计时器 As D3D_AnimationHelper
        Private 悬停动画起始Y As Single = -1, 悬停动画目标Y As Single = -1, 悬停动画当前Y As Single = -1
        Private 悬停动画起始高度, 悬停动画目标高度, 悬停动画当前高度 As Single
        Private 悬停动画中 As Boolean = False
        Private 悬停动画显示 As Boolean = False

        Private _backdrop As D3D_PopupBackdropRenderer
        Private _shadow As ShadowWindow

        Private Structure DropDownLayout
            Public ReadOnly Bw, Inset, RightCorr, ScrollW, ItemH, VisCount, HlL, HlR, PrefixH, FirstItemY As Integer
            Public ReadOnly Pad As Padding

            Public Sub New(ownerForm As DropDownListForm, w As Integer)
                Dim owner = ownerForm._owner
                Dim s As Single = owner.DpiScale()
                Bw = CInt(owner.下拉边框宽度 * s)
                Pad = owner.下拉内边距
                Inset = Math.Max(Bw, 1)
                RightCorr = If(Bw >= 2, 1, 0)
                ScrollW = If(ownerForm._scrollBarVisible, ownerForm._scrollBar.GetReservedWidth(w, Inset), 0)
                ItemH = CInt(owner.下拉项高度 * s)
                PrefixH = If(ownerForm._hasPrefixRow, ItemH, 0)
                FirstItemY = Bw + Pad.Top + PrefixH
                VisCount = Math.Min(owner._items.Count, owner.最大下拉项数)
                Dim hlLeft As Integer = Inset - owner.下拉高亮左侧偏移
                Dim hlRight As Integer = Inset + RightCorr - owner.下拉高亮右侧偏移
                If owner.下拉高亮兼容内边距 Then
                    hlLeft += Pad.Left
                    hlRight += Pad.Right
                End If
                HlL = hlLeft
                HlR = hlRight
            End Sub

            Public Function ClipRect(w As Integer, h As Integer, Optional includePrefix As Boolean = False) As RectangleF
                Dim top As Integer = If(PrefixH = 0 OrElse includePrefix, Inset, Math.Max(Inset, FirstItemY))
                Return New RectangleF(Inset, top,
                    Math.Max(0, w - Inset * 2 - RightCorr - ScrollW),
                    Math.Max(0, h - Inset - top))
            End Function

            Public Function ItemRect(w As Integer, visualIndex As Single) As RectangleF
                Return RowRect(w, CInt(Math.Round(FirstItemY + visualIndex * ItemH)))
            End Function

            Public Function PrefixTextRect(w As Integer) As RectangleF
                Return TextRect(RowRect(w, Bw + Pad.Top))
            End Function

            Private Function RowRect(w As Integer, y As Integer) As RectangleF
                Return New RectangleF(HlL, y, Math.Max(0, w - HlL - HlR - ScrollW), ItemH)
            End Function

            Public Function TextRect(itemRect As RectangleF) As RectangleF
                Return New RectangleF(itemRect.X + Pad.Left + 4, itemRect.Y,
                    Math.Max(0, itemRect.Width - Pad.Left - Pad.Right - 8), itemRect.Height)
            End Function
        End Structure

        Private Const WM_LBUTTONDOWN As Integer = &H201
        Private Const WM_RBUTTONDOWN As Integer = &H204
        Private Const WM_MBUTTONDOWN As Integer = &H207
        Private Const WM_NCLBUTTONDOWN As Integer = &HA1
        Private Const WM_ACTIVATEAPP As Integer = &H1C

        Public Sub New(owner As ModernComboBox)
            _owner = owner
            Me.DoubleBuffered = True
            SetStyle(ControlStyles.AllPaintingInWmPaint Or ControlStyles.UserPaint Or ControlStyles.OptimizedDoubleBuffer, True)
            ApplyPopupWindowState()
            UpdateStyles()
            Me.AutoScaleMode = AutoScaleMode.Dpi

            展开关闭计时器 = CreateFrameTimer(owner.动画帧率)
            悬停计时器 = CreateFrameTimer(owner.动画帧率)
            _scrollAnimationHelper.FPS = owner.动画帧率

            _overlayMode = (owner.下拉显示模式 = DropDownDisplayMode.Overlay)
            _hasPrefixRow = _overlayMode AndAlso Not String.IsNullOrEmpty(owner.前置文本)
            Dim layout As New DropDownLayout(Me, owner.DeviceLayout.Width)
            Dim visCount As Integer = layout.VisCount
            _finalHeight = layout.FirstItemY + visCount * layout.ItemH + layout.Pad.Bottom + layout.Bw
            Dim scr As Screen = Screen.FromControl(owner)

            If _overlayMode Then
                Dim alignIndex As Integer = If(owner._selectedIndex >= 0, owner._selectedIndex, 0)
                If alignIndex >= owner._items.Count Then alignIndex = 0

                _scrollOffset = CalculateCenteredScrollOffset(owner._items.Count, visCount, alignIndex)

                Dim alignItemDropdownY As Integer = layout.FirstItemY + (alignIndex - _scrollOffset) * layout.ItemH

                Dim comboScreenPt As Point = owner.PointToScreen(New Point(0, 0))
                ' 选中项顶部与控件顶部对齐；动画以控件顶部到底部的完整区域为收缩范围。
                _originPt = New Point(comboScreenPt.X, comboScreenPt.Y - alignItemDropdownY)

                If _originPt.Y < scr.WorkingArea.Top Then
                    _originPt.Y = scr.WorkingArea.Top
                End If
                If _originPt.Y + _finalHeight > scr.WorkingArea.Bottom Then
                    _originPt.Y = scr.WorkingArea.Bottom - _finalHeight
                End If

                _overlayControlTop = comboScreenPt.Y - _originPt.Y
                _overlayControlBottom = _overlayControlTop + owner.DeviceLayout.Height
            Else
                _originPt = owner.PointToScreen(New Point(0, owner.DeviceLayout.Height + CInt(owner.下拉间距 * owner.DpiScale())))
                If _originPt.Y + _finalHeight > scr.WorkingArea.Bottom Then
                    _originPt = owner.PointToScreen(New Point(0, -_finalHeight - CInt(owner.下拉间距 * owner.DpiScale())))
                End If
            End If

            Me.Location = _originPt
            Me.Size = New Size(owner.DeviceLayout.Width, _finalHeight)

            _scrollBarVisible = owner._items.Count > owner.最大下拉项数
            If Not _overlayMode AndAlso owner._selectedIndex >= 0 Then
                _scrollOffset = CalculateCenteredScrollOffset(owner._items.Count, visCount, owner._selectedIndex)
            End If
            _scrollPosition = _scrollOffset
            _scrollTarget = _scrollPosition
        End Sub

        Protected Overrides Sub OnHandleCreated(e As EventArgs)
            MyBase.OnHandleCreated(e)
            If DwmWindowStyle.IsCornerModeSupported Then
                DwmWindowStyle.SetCornerMode(Handle, DwmWindowStyle.CornerMode.Square)
            End If
        End Sub

        Protected Overrides Sub OnPaintBackground(e As PaintEventArgs)
            ' GPU-only: pixels are emitted by RenderGpu.
        End Sub

        Private Function CreateFrameTimer(fps As Integer) As D3D_AnimationHelper
            Return New D3D_AnimationHelper(Me) With {.FPS = fps, .FrameLoopRequestsInvalidate = False}
        End Function

        Friend Sub UpdateAnimationFPS(fps As Integer)
            展开关闭计时器.FPS = fps
            悬停计时器.FPS = fps
            _scrollAnimationHelper.FPS = fps
            If _scrollAnimationRunning Then 重启平滑滚动帧循环()
        End Sub

        Private Shared Function CalculateCenteredScrollOffset(itemCount As Integer, visibleCount As Integer, targetIndex As Integer) As Integer
            If itemCount <= 0 OrElse visibleCount <= 0 OrElse targetIndex < 0 Then Return 0
            Dim maxOffset As Integer = Math.Max(0, itemCount - visibleCount)
            Dim offset As Integer = Math.Max(0, Math.Min(maxOffset, targetIndex - visibleCount \ 2))
            If targetIndex < offset Then offset = targetIndex
            If targetIndex >= offset + visibleCount Then offset = targetIndex - visibleCount + 1
            Return Math.Max(0, Math.Min(maxOffset, offset))
        End Function

        Private Shared Function ToOpaqueColor(color As Color) As Color
            Return Color.FromArgb(255, color.R, color.G, color.B)
        End Function

        Private Function HasBackdropFrame() As Boolean
            Return _backdrop IsNot Nothing AndAlso _backdrop.HasFrame
        End Function

        Private Function DropDownFillColor() As Color
            Return ToOpaqueColor(_owner.下拉背景颜色)
        End Function

        Private Sub ApplyPopupWindowState()
            TransparencyKey = Color.Empty
            Opacity = 1.0R
            BackColor = ToOpaqueColor(_owner.下拉背景颜色)
        End Sub

        Private Sub 准备毛玻璃背景()
            If _backdrop Is Nothing Then _backdrop = New D3D_PopupBackdropRenderer(Me)
            _backdrop.TransientExcludeOnCapture = False
            _backdrop.Configure(_owner.下拉毛玻璃模式,
                                _owner.下拉毛玻璃图片,
                                _owner.下拉毛玻璃Tint颜色,
                                _owner.下拉毛玻璃模糊半径,
                                _owner.下拉毛玻璃模糊次数,
                                _owner.下拉毛玻璃下采样,
                                _owner.下拉毛玻璃噪点不透明度,
                                _owner.下拉毛玻璃噪点缩放)
            _backdrop.Prepare(Me.Bounds, True)
        End Sub

        Protected Overrides Sub WndProc(ByRef m As Message)
            MyBase.WndProc(m)
            If m.Msg = WM_ACTIVATEAPP AndAlso m.WParam = IntPtr.Zero Then
                If Not 正在关闭动画 Then BeginInvoke(Sub() _owner.CloseDropDown())
            End If
        End Sub

        Friend Sub ShowDropDown()
            ApplyPopupWindowState()
            准备毛玻璃背景()
            Application.AddMessageFilter(Me)
            If _owner.下拉展开关闭动画时长 > 0 Then
                SetBoundsAndRender(_originPt, New Size(Me.Width, _finalHeight), True, True)
                If _overlayMode Then
                    SetAnimationClip(GetOverlayControlClip())
                Else
                    SetAnimationClip(New Rectangle(0, 0, Me.Width, 1))
                End If
                Me.Show()
                UpdateShadowForCurrentClip(_animationClipRect)
                请求重绘(True)
                展开关闭动画中 = True
                正在关闭动画 = False
                展开关闭秒表.Restart()
                启动展开关闭驱动()
            Else
                Me.Show()
                请求重绘(True)
                UpdateShadowForCurrentClip()
            End If
        End Sub

        Friend Sub RefreshFontResources()
            关闭工具提示()
            请求重绘()
        End Sub

        Friend Sub 开始关闭动画()
            If 正在关闭动画 Then Return
            _closingStartClip = If(_animationClipRect.IsEmpty, ClientRectangle, _animationClipRect)
            正在关闭动画 = True
            展开关闭动画中 = True
            展开关闭秒表.Restart()
            启动展开关闭驱动()
        End Sub

        Private Sub 启动展开关闭驱动()
            If Not 展开关闭计时器.IsFrameLoopRunning Then 展开关闭计时器.StartFrameLoop(AddressOf 展开关闭帧更新)
        End Sub

        Private Sub 停止展开关闭驱动()
            展开关闭计时器.StopFrameLoop()
        End Sub

        Private Sub 启动悬停驱动()
            If Not 悬停计时器.IsFrameLoopRunning Then 悬停计时器.StartFrameLoop(AddressOf 悬停帧更新)
        End Sub

        Private Sub 停止悬停驱动()
            悬停计时器.StopFrameLoop()
        End Sub

        Private Sub SetBoundsAndRender(location As Point, size As Size, Optional forceRender As Boolean = False, Optional immediate As Boolean = False)
            If size.Width <= 0 OrElse size.Height <= 0 Then Return
            Dim boundsChanged As Boolean = Me.Location <> location OrElse Me.Size <> size
            _suppressBoundsRender = True
            Try
                If boundsChanged Then
                    SetBounds(location.X, location.Y, size.Width, size.Height)
                End If
            Finally
                _suppressBoundsRender = False
            End Try
            If boundsChanged OrElse forceRender Then 请求重绘(immediate)
        End Sub

        Friend Sub 关闭并释放()
            If Not IsDisposed Then
                ' 先隐藏窗口，后续清理 Region/背景资源时不会把完整下拉层呈现出来。
                Hide()
            End If
            关闭工具提示()
            停止悬停动画()
            停止展开关闭驱动()
            If 展开关闭计时器 IsNot Nothing Then 展开关闭计时器.Dispose()
            If 悬停计时器 IsNot Nothing Then 悬停计时器.Dispose()
            停止平滑滚动()
            _scrollAnimationHelper.Dispose()
            _thumbFrameHelper.StopFrameLoop()
            _thumbFrameHelper.Dispose()
            If _backdrop IsNot Nothing Then
                _backdrop.Dispose()
                _backdrop = Nothing
            End If
            If _shadow IsNot Nothing Then
                _shadow.SetDesktopAwareVisible(False)
                _shadow.Dispose()
                _shadow = Nothing
            End If
            Application.RemoveMessageFilter(Me)
            If Not IsDisposed Then
                ClearAnimationClip()
                Close()
            End If
        End Sub

        Private Sub 展开关闭帧更新(sender As Object, e As EventArgs)
            Dim duration As Integer = _owner.下拉展开关闭动画时长
            If duration <= 0 Then
                停止展开关闭驱动()
                展开关闭动画中 = False
                If 正在关闭动画 Then
                    完成关闭()
                Else
                    ClearAnimationClip()
                    SetBoundsAndRender(_originPt, New Size(Me.Width, _finalHeight), True, True)
                End If
                Return
            End If

            Dim elapsed As Double = 展开关闭秒表.Elapsed.TotalMilliseconds
            Dim t As Single = CSng(Math.Min(elapsed / duration, 1.0))
            Dim eased As Single = 1.0F - CSng(Math.Pow(1.0 - t, 3))
            If t < 1.0F Then
                Dim collapsed = If(_overlayMode, GetOverlayControlClip(), New Rectangle(0, 0, Width, 1))
                Dim full As New Rectangle(0, 0, Width, _finalHeight)
                Dim from = If(正在关闭动画, _closingStartClip, collapsed)
                Dim target = If(正在关闭动画, collapsed, full)
                Dim top = CInt(from.Top + (target.Top - from.Top) * eased)
                Dim bottom = CInt(from.Bottom + (target.Bottom - from.Bottom) * eased)
                ' 尺寸与内容保持不变，只在整数裁剪边界变化时更新 HWND。
                SetAnimationClip(New Rectangle(0, top, Width, Math.Max(1, bottom - top)))
            Else
                停止展开关闭驱动()
                展开关闭动画中 = False
                If 正在关闭动画 Then
                    完成关闭()
                Else
                    Dim finalSize As New Size(Me.Width, _finalHeight)
                    ClearAnimationClip()
                    If Me.Location <> _originPt OrElse Me.Size <> finalSize Then SetBoundsAndRender(_originPt, finalSize, True, True)
                End If
            End If
        End Sub

        Private Function GetOverlayControlClip() As Rectangle
            Dim top As Integer = Math.Max(0, Math.Min(_finalHeight - 1, _overlayControlTop))
            Dim bottom As Integer = Math.Max(top + 1, Math.Min(_finalHeight, _overlayControlBottom))
            Return New Rectangle(0, top, Me.Width, bottom - top)
        End Function

        Private Sub SetAnimationClip(rect As Rectangle)
            If IsDisposed OrElse Width <= 0 OrElse Height <= 0 Then Return
            Dim bounds = New Rectangle(0, 0, Width, Height)
            rect = Rectangle.Intersect(bounds, rect)
            If rect.Width <= 0 OrElse rect.Height <= 0 Then rect = New Rectangle(0, 0, Width, 1)
            If rect = bounds AndAlso Not 正在关闭动画 Then
                ClearAnimationClip()
                Return
            End If
            If _animationClipRect = rect AndAlso _animationClipRegion IsNot Nothing Then Return

            ' 保持 HWND / swap chain 尺寸稳定，只裁剪可见区域，避免文字在动画中重新栅格化。
            Dim newRegion As New Region(rect)
            Dim oldRegion = _animationClipRegion
            _animationClipRegion = newRegion
            _animationClipRect = rect
            Me.Region = newRegion
            If oldRegion IsNot Nothing Then oldRegion.Dispose()
            UpdateShadowForCurrentClip(rect)
        End Sub

        Private Sub ClearAnimationClip()
            Dim oldRegion = _animationClipRegion
            If oldRegion Is Nothing Then Return
            _animationClipRegion = Nothing
            _animationClipRect = Rectangle.Empty
            Try
                If Not IsDisposed Then Me.Region = Nothing
            Catch
            End Try
            If oldRegion IsNot Nothing Then oldRegion.Dispose()
            UpdateShadowForCurrentClip()
        End Sub

        Friend Sub RefreshShadowSettings()
            If IsDisposed Then Return
            _shadow?.ForceReset()
            UpdateShadowForCurrentClip()
        End Sub

        Private Sub UpdateShadowForCurrentClip(Optional clipRect As Nullable(Of Rectangle) = Nothing)
            If IsDisposed OrElse Not IsHandleCreated Then Return
            If Not _owner.下拉阴影启用 OrElse _owner.下拉阴影深度 <= 0 OrElse Not Visible Then
                If _shadow IsNot Nothing Then _shadow.SetDesktopAwareVisible(False)
                Return
            End If

            Dim visibleRect As Rectangle = If(clipRect.HasValue, clipRect.Value, New Rectangle(0, 0, Width, Height))
            If visibleRect.IsEmpty Then visibleRect = New Rectangle(0, 0, Width, Height)
            visibleRect = Rectangle.Intersect(New Rectangle(0, 0, Width, Height), visibleRect)
            If visibleRect.Width <= 0 OrElse visibleRect.Height <= 0 Then
                If _shadow IsNot Nothing Then _shadow.SetDesktopAwareVisible(False)
                Return
            End If

            If _shadow Is Nothing OrElse _shadow.IsDisposed Then
                _shadow = New ShadowWindow()
                _shadow.HostHandle = Handle
                _shadow.ResizeWidth = 0
                _shadow.ResizeFullArea = False
            End If

            Dim screenBounds As New Rectangle(Left + visibleRect.X, Top + visibleRect.Y,
                                              visibleRect.Width, visibleRect.Height)
            Dim depth As Integer = Math.Max(0, CInt(Math.Round(_owner.下拉阴影深度 * _owner.DpiScale())))
            Dim radius As Integer = CInt(Math.Round(获取下拉窗口圆角半径(visibleRect.Width, visibleRect.Height)))
            _shadow.ShadowDepth = depth
            _shadow.UpdateShadow(screenBounds, depth, _owner.下拉阴影颜色, _owner.下拉阴影不透明度, radius)
            _shadow.SyncVirtualDesktopWithHost()
            _shadow.PlaceBehind(Handle)
            _shadow.SetDesktopAwareVisible(True)
        End Sub

        Private Sub 完成关闭()
            正在关闭动画 = False
            展开关闭动画中 = False
            关闭并释放()
            _owner.OnDropDownClosed()
        End Sub

        Public Function PreFilterMessage(ByRef m As Message) As Boolean Implements IMessageFilter.PreFilterMessage
            Select Case m.Msg
                Case WM_LBUTTONDOWN, WM_RBUTTONDOWN, WM_MBUTTONDOWN, WM_NCLBUTTONDOWN
                    Dim screenPos As Point = Control.MousePosition
                    If Not Bounds.Contains(screenPos) Then
                        Dim ownerScreen As Rectangle = _owner.RectangleToScreen(_owner.ClientRectangle)
                        If (_tipForm Is Nothing OrElse _tipForm.IsDisposed OrElse Not _tipForm.ContainsScreenPoint(screenPos)) AndAlso
                           Not ownerScreen.Contains(screenPos) Then
                            BeginInvoke(Sub() _owner.CloseDropDown())
                        End If
                    End If
            End Select
            Return False
        End Function

        Protected Overrides Sub OnPaint(e As PaintEventArgs)
            If Not D3D_PaintBridge.PaintRenderable(e, Me, Me) Then MyBase.OnPaint(e)
        End Sub

        Public Sub RenderGpu(context As D3D_PaintContext) Implements D3D_IGpuRenderable.RenderGpu
            RenderDropDown_GPU(context)
        End Sub

        Public Function GetRenderBounds() As Rectangle Implements D3D_IGpuInvalidationSource.GetRenderBounds
            Return New Rectangle(Point.Empty, Me.Size)
        End Function

        Protected Overrides Sub OnSizeChanged(e As EventArgs)
            MyBase.OnSizeChanged(e)
            UpdateShadowForCurrentClip()
            If Not _suppressBoundsRender Then 请求重绘()
        End Sub

        Protected Overrides Sub OnLocationChanged(e As EventArgs)
            MyBase.OnLocationChanged(e)
            UpdateShadowForCurrentClip()
            If Not _suppressBoundsRender Then 请求重绘()
        End Sub

        Private Sub 请求重绘(Optional immediate As Boolean = False)
            If IsDisposed OrElse Disposing Then Return
            请求GPU渲染(immediate)
        End Sub

        Private Sub 请求GPU渲染(Optional immediate As Boolean = False)
            请求GPU渲染(New Rectangle(Point.Empty, Me.Size), immediate)
        End Sub

        Private Sub 请求GPU渲染(dirtyRect As Rectangle, Optional immediate As Boolean = False)
            If IsDisposed OrElse Disposing Then Return
            D3D_InvalidationRouter.RequestRender(Me, dirtyRect)
        End Sub

        Private Sub RenderDropDown_GPU(context As D3D_PaintContext)
            Dim w As Integer = ClientSize.Width
            Dim h As Integer = ClientSize.Height
            If w <= 0 OrElse h <= 0 Then Return

            UpdateScrollBarLayout(w, h)
            Dim layout As New DropDownLayout(Me, w)
            Dim hasBackdrop = DrawDropDownBackdrop_GPU(context, w, h)
            DrawDropDownBackground_GPU(context, DropDownFillColor(), layout.Bw, w, h, Not hasBackdrop)
            DrawDropDownItems_GPU(context, w, h, layout)
            DrawDropDownScrollBar_GPU(context)
        End Sub

        Private Function 当前视觉滚动偏移() As Single
            Return If(_scrollAnimationRunning OrElse _owner.AllowSmoothScroll, _scrollPosition, CSng(_scrollOffset))
        End Function

        Friend Sub SetSmoothScroll(enabled As Boolean)
            If Not enabled Then
                停止平滑滚动()
                _scrollOffset = CInt(Math.Round(_scrollPosition))
                _scrollPosition = _scrollOffset
                _scrollTarget = _scrollPosition
                请求重绘()
            Else
                _scrollPosition = _scrollOffset
                _scrollTarget = _scrollPosition
            End If
        End Sub

        Private Sub 停止平滑滚动()
            _scrollAnimationRunning = False
            _scrollAnimationHelper.StopFrameLoop()
            _scrollFrameClock.Reset()
            _scrollAnimationLastTicks = 0
            _scrollVelocity = 0.0R
        End Sub

        Private Sub 设置即时滚动偏移(value As Integer)
            停止平滑滚动()
            Dim maxOffset = Math.Max(0, _owner._items.Count - Math.Min(_owner._items.Count, _owner.最大下拉项数))
            _scrollOffset = Math.Max(0, Math.Min(maxOffset, value))
            _scrollPosition = _scrollOffset
            _scrollTarget = _scrollPosition
        End Sub

        Private Sub 设置平滑滚动目标(value As Single)
            Dim maxOffset = Math.Max(0, _owner._items.Count - Math.Min(_owner._items.Count, _owner.最大下拉项数))
            value = Math.Max(0.0F, Math.Min(maxOffset, value))
            If Not IsHandleCreated OrElse _scrollAnimationHelper.Duration <= 0 Then
                设置即时滚动偏移(CInt(Math.Round(value)))
                Return
            End If
            Dim now = Stopwatch.GetTimestamp()
            If _scrollAnimationRunning Then AdvanceSmoothScrollForRetarget(now)
            If Not _scrollAnimationRunning Then
                _scrollPosition = CSng(_scrollOffset)
                D3D_SmoothScrollAnimator.SetInitialVelocity(_scrollVelocity, _scrollPosition, value,
                                                            _scrollAnimationHelper.Duration)
            End If
            _scrollTarget = value
            _scrollAnimationRunning = True
            _scrollAnimationLastTicks = now
            Dim due = _scrollFrameClock.NextDeadline(Me, now, _scrollAnimationHelper.FPS)
            平滑滚动步进(now, _scrollFrameClock.StartupLeadSeconds())
            If _scrollAnimationRunning Then
                _scrollAnimationHelper.SetFrameLoopNotBefore(due)
                _scrollAnimationHelper.StartFrameLoop(AddressOf 平滑滚动帧)
            End If
        End Sub

        Private Sub AdvanceSmoothScrollForRetarget(now As Long)
            Dim elapsed = now - _scrollAnimationLastTicks
            If elapsed <= 0 Then Return
            Dim stepTicks = _scrollFrameClock.ScrollStepTicks(elapsed, _scrollAnimationHelper.FPS)
            Dim position As Double = _scrollPosition
            Dim settled = D3D_SmoothScrollAnimator.IntegrateSpringPosition(
                position, _scrollVelocity, _scrollTarget, stepTicks / CDbl(Stopwatch.Frequency),
                _scrollAnimationHelper.Duration, positionThreshold:=0.01)
            _scrollPosition = CSng(If(settled, _scrollTarget, position))
            _scrollOffset = CInt(Math.Floor(_scrollPosition))
            _scrollAnimationLastTicks = now
            If settled Then 停止平滑滚动()
        End Sub

        Private Sub 平滑滚动帧(sender As Object, e As EventArgs)
            If Not _scrollAnimationRunning Then Return
            Dim now = Stopwatch.GetTimestamp()
            Dim stepTicks = _scrollFrameClock.ScrollStepTicks(now - _scrollAnimationLastTicks, _scrollAnimationHelper.FPS)
            平滑滚动步进(now, CSng(stepTicks / CDbl(Stopwatch.Frequency)))
            If _scrollAnimationRunning Then
                _scrollAnimationHelper.SetFrameLoopNotBefore(_scrollFrameClock.NextDeadline(Me, now, _scrollAnimationHelper.FPS))
            End If
        End Sub

        Private Sub 平滑滚动步进(now As Long, dt As Single)
            If Not _scrollAnimationRunning Then Return
            If dt < 0.001F Then dt = 0.001F
            _scrollAnimationLastTicks = now
            Dim position As Double = _scrollPosition
            Dim settled = D3D_SmoothScrollAnimator.IntegrateSpringPosition(
                position, _scrollVelocity, _scrollTarget, dt, _scrollAnimationHelper.Duration,
                positionThreshold:=0.01)
            If settled Then
                _scrollPosition = _scrollTarget
                _scrollOffset = CInt(Math.Floor(_scrollPosition))
                停止平滑滚动()
            Else
                _scrollPosition = CSng(position)
                _scrollOffset = CInt(Math.Floor(_scrollPosition))
            End If
            Dim pointer = PointToClient(Control.MousePosition)
            Dim hitIndex = GetItemIndexAtY(pointer.Y)
            If hitIndex <> _hoverIndex Then
                _hoverIndex = hitIndex
                更新悬停动画()
            End If
            请求重绘()
        End Sub

        Private Sub 重启平滑滚动帧循环()
            If Not _scrollAnimationRunning Then Return
            _scrollAnimationHelper.StopFrameLoop()
            _scrollFrameClock.Reset()
            Dim now = Stopwatch.GetTimestamp()
            _scrollAnimationLastTicks = now
            _scrollAnimationHelper.SetFrameLoopNotBefore(_scrollFrameClock.NextDeadline(Me, now, _scrollAnimationHelper.FPS))
            _scrollAnimationHelper.StartFrameLoop(AddressOf 平滑滚动帧)
        End Sub

        Private Sub UpdateThumbDrag(y As Integer)
            _thumbTargetOffset = _scrollBar.DragMove(y, _owner._items.Count, Math.Min(_owner._items.Count, _owner.最大下拉项数))
            If _thumbTargetOffset = CInt(Math.Round(_scrollPosition)) OrElse _thumbFrameHelper.IsFrameLoopRunning Then Return
            Dim now = Stopwatch.GetTimestamp()
            If now >= _thumbFrameDeadline Then
                ApplyThumbOffset()
                _thumbFrameDeadline = _thumbFrameClock.NextDeadline(Me, now, 0)
            Else
                _thumbFrameHelper.SetFrameLoopNotBefore(_thumbFrameDeadline)
                _thumbFrameHelper.StartFrameLoop(AddressOf ThumbFrameTick)
            End If
        End Sub

        Private Sub ThumbFrameTick(sender As Object, e As EventArgs)
            _thumbFrameHelper.StopFrameLoop()
            If Not _scrollBar.IsDragging Then Return
            ApplyThumbOffset()
            _thumbFrameDeadline = _thumbFrameClock.NextDeadline(Me, Stopwatch.GetTimestamp(), 0)
        End Sub

        Private Sub ApplyThumbOffset()
            If _thumbTargetOffset = CInt(Math.Round(_scrollPosition)) Then Return
            设置即时滚动偏移(_thumbTargetOffset)
            请求重绘()
        End Sub

        Private Sub EndThumbDrag()
            _thumbFrameHelper.StopFrameLoop()
            ApplyThumbOffset()
            _scrollBar.EndDrag()
            If Capture Then Capture = False
            请求GPU渲染(_scrollBar.TrackRect)
        End Sub

        Private Sub UpdateScrollBarLayout(w As Integer, h As Integer)
            If Not _scrollBarVisible Then Return
            Dim s As Single = _owner.DpiScale()
            Dim bw As Integer = CInt(_owner.下拉边框宽度 * s)
            Dim prefixH As Integer = If(_hasPrefixRow, CInt(_owner.下拉项高度 * s), 0)
            _scrollBar.ComputeLayout(w, h, bw, 0,
                _owner.下拉内边距.Top + prefixH, _owner.下拉内边距.Bottom,
                _owner.下拉滚动条宽度,
                _owner._items.Count, Math.Min(_owner._items.Count, _owner.最大下拉项数), 当前视觉滚动偏移())
        End Sub

        Private Function DrawDropDownBackdrop_GPU(context As D3D_PaintContext, w As Integer, h As Integer) As Boolean
            If Not HasBackdropFrame() OrElse w <= 0 OrElse h <= 0 Then Return False
            Return _backdrop.Draw(context, New RectangleF(0, 0, w, h))
        End Function

        Private Function 获取下拉窗口圆角半径(w As Integer, h As Integer) As Single
            Dim radius = _owner.下拉圆角半径 * _owner.DpiScale()
            Return Math.Max(0.0F, Math.Min(radius, Math.Min(w, h) / 2.0F))
        End Function

        Private Sub DrawDropDownBackground_GPU(context As D3D_PaintContext, backColor As Color, bw As Integer, w As Integer, h As Integer, fillBackground As Boolean)
            Dim bounds As New RectangleF(0, 0, w, h)
            Dim radius = 获取下拉窗口圆角半径(w, h)
            If fillBackground Then MessageDialogRendering.FillRoundedRectangle(context, bounds, backColor, radius)
            If bw > 0 AndAlso _owner.下拉边框颜色.A > 0 Then DrawDropDownBorder_GPU(context, w, h, bw, radius)
        End Sub

        Private Sub DrawDropDownBorder_GPU(context As D3D_PaintContext, w As Integer, h As Integer, bw As Integer, radius As Single)
            Dim border As Integer = Math.Min(bw, Math.Min(w, h))
            If border <= 0 Then Return
            MessageDialogRendering.DrawRoundedRectangle(context,
                New RectangleF(0, 0, w, h), _owner.下拉边框颜色, CSng(border), radius)
        End Sub

        Private Function 获取悬停焦点颜色() As Color
            If _pressedIndex >= 0 AndAlso _hoverIndex >= 0 Then Return _owner.下拉按下颜色
            Return _owner.下拉悬停颜色
        End Function

        Private Function 获取悬停焦点矩形(w As Integer, layout As DropDownLayout) As RectangleF
            If _hoverIndex < 0 Then Return RectangleF.Empty
            If 悬停动画显示 Then
                Return New RectangleF(layout.HlL, 悬停动画当前Y,
                                      Math.Max(0, w - layout.HlL - layout.HlR - layout.ScrollW),
                                      悬停动画当前高度)
            End If

            Dim visualIndex As Single = _hoverIndex - 当前视觉滚动偏移()
            If visualIndex < 0 OrElse visualIndex >= layout.VisCount Then Return RectangleF.Empty
            Return layout.ItemRect(w, visualIndex)
        End Function

        Private Function 获取悬停焦点圆角(rect As RectangleF) As Single
            If rect.Width <= 0 OrElse rect.Height <= 0 Then Return 0.0F
            Return Math.Min(_owner.下拉悬停圆角半径 * _owner.DpiScale(), rect.Height / 2.0F)
        End Function

        Private Sub 绘制悬停焦点_GPU(context As D3D_PaintContext, w As Integer, layout As DropDownLayout)
            Dim highlightColor As Color = 获取悬停焦点颜色()
            If highlightColor.A = 0 Then Return

            Dim highlightRect As RectangleF = 获取悬停焦点矩形(w, layout)
            If highlightRect.Width <= 0 OrElse highlightRect.Height <= 0 Then Return

            _owner.填充圆角矩形_GPU(context, highlightRect, 获取悬停焦点圆角(highlightRect), highlightColor)
        End Sub

        Private Sub DrawDropDownItems_GPU(context As D3D_PaintContext, w As Integer, h As Integer, layout As DropDownLayout)
            If layout.PrefixH > 0 Then
                Using context.PushClip(layout.ClipRect(w, h, includePrefix:=True))
                    context.DrawText(_owner.前置文本, _owner.Font, _owner.前置文本颜色, layout.PrefixTextRect(w),
                                     Vortice.DirectWrite.TextAlignment.Leading,
                                     Vortice.DirectWrite.ParagraphAlignment.Center)
                End Using
            End If

            Dim clipRect As RectangleF = layout.ClipRect(w, h)
            If clipRect.Width <= 0 OrElse clipRect.Height <= 0 Then Return
            Using context.PushClip(clipRect)
                Dim visualOffset As Single = 当前视觉滚动偏移()
                Dim firstIndex As Integer = CInt(Math.Floor(visualOffset))
                Dim fraction As Single = visualOffset - firstIndex
                For i As Integer = 0 To layout.VisCount
                    Dim idx As Integer = i + firstIndex
                    If idx >= _owner._items.Count Then Exit For
                    Dim itemRect As RectangleF = layout.ItemRect(w, i - fraction)

                    If idx = _owner._selectedIndex AndAlso _owner.下拉选中颜色.A > 0 Then
                        context.FillRectangle(itemRect, _owner.下拉选中颜色)
                    End If
                Next

                绘制悬停焦点_GPU(context, w, layout)

                For i As Integer = 0 To layout.VisCount
                    Dim idx As Integer = i + firstIndex
                    If idx >= _owner._items.Count Then Exit For
                    Dim itemRect As RectangleF = layout.ItemRect(w, i - fraction)
                    Dim textColor As Color = If(idx = _owner._selectedIndex AndAlso _owner.下拉选中文字颜色 <> Color.Empty,
                        _owner.下拉选中文字颜色,
                        _owner.ForeColor)
                    If Not _owner.RenderCustomDropDownItemGpu(context, idx, itemRect, textColor) Then
                        context.DrawText(_owner._items(idx), _owner.Font, textColor, layout.TextRect(itemRect),
                                         Vortice.DirectWrite.TextAlignment.Leading,
                                         Vortice.DirectWrite.ParagraphAlignment.Center)
                    End If
                Next
            End Using
        End Sub

        Private Sub DrawDropDownScrollBar_GPU(context As D3D_PaintContext)
            If Not _scrollBarVisible OrElse _scrollBar.TrackRect.IsEmpty Then Return
            Dim width As Single = Math.Max(1.0F, _owner.下拉滚动条宽度)
            Dim trackArea As New RectangleF(_scrollBar.VisualLeft, _scrollBar.TrackRect.Y, width, _scrollBar.TrackRect.Height)
            Dim thumbArea As New RectangleF(_scrollBar.VisualLeft, _scrollBar.ThumbRect.Y, width, _scrollBar.ThumbRect.Height)
            _owner.填充圆角矩形_GPU(context, trackArea, Math.Min(width / 2.0F, trackArea.Height / 2.0F), _owner.下拉滚动条轨道颜色)
            Dim thumbColor = If(_scrollBar.IsDragging OrElse _scrollBar.IsHover, _owner.下拉滚动条悬停颜色, _owner.下拉滚动条颜色)
            _owner.填充圆角矩形_GPU(context, thumbArea, Math.Min(width / 2.0F, thumbArea.Height / 2.0F), thumbColor)
        End Sub


        Private Function GetItemIndexAtY(y As Integer) As Integer
            Dim layout As New DropDownLayout(Me, ClientRectangle.Width)
            Dim localY As Integer = y - layout.FirstItemY
            If localY < 0 OrElse layout.ItemH <= 0 Then Return -1

            If localY >= layout.VisCount * layout.ItemH Then Return -1
            Dim idx As Integer = CInt(Math.Floor(localY / CDbl(layout.ItemH) + 当前视觉滚动偏移()))
            If idx < 0 OrElse idx >= _owner._items.Count Then Return -1
            Return idx
        End Function

        Private Function GetItemRect(index As Integer) As RectangleF
            Dim layout As New DropDownLayout(Me, ClientRectangle.Width)
            Return New RectangleF(0, layout.FirstItemY + (index - 当前视觉滚动偏移()) * layout.ItemH,
                ClientRectangle.Width, layout.ItemH)
        End Function

        Private Sub 更新悬停动画()
            If _hoverIndex >= 0 AndAlso _hoverIndex < _owner._items.Count Then
                Dim rect = GetItemRect(_hoverIndex)
                Dim targetY As Single = rect.Y
                Dim targetH As Single = rect.Height

                If _owner.下拉悬停动画时长 <= 0 OrElse Not 悬停动画显示 Then
                    悬停动画起始Y = targetY
                    悬停动画目标Y = targetY
                    悬停动画当前Y = targetY
                    悬停动画起始高度 = targetH
                    悬停动画目标高度 = targetH
                    悬停动画当前高度 = targetH
                    悬停动画显示 = True
                    停止悬停动画()
                    Return
                End If

                悬停动画起始Y = 悬停动画当前Y
                悬停动画目标Y = targetY
                悬停动画起始高度 = 悬停动画当前高度
                悬停动画目标高度 = targetH
                悬停动画显示 = True
                悬停秒表.Restart()
                If Not 悬停动画中 Then
                    悬停动画中 = True
                    启动悬停驱动()
                End If
            Else
                悬停动画显示 = False
                停止悬停动画()
            End If
        End Sub

        Private Sub 悬停帧更新(sender As Object, e As EventArgs)
            Dim duration = _owner.下拉悬停动画时长
            If duration <= 0 Then
                悬停动画当前Y = 悬停动画目标Y
                悬停动画当前高度 = 悬停动画目标高度
                停止悬停动画()
                请求重绘()
                Return
            End If

            Dim elapsed As Double = 悬停秒表.Elapsed.TotalMilliseconds
            Dim t As Single = CSng(Math.Min(elapsed / duration, 1.0))
            Dim eased As Single = 1.0F - CSng(Math.Pow(1.0 - t, 3))
            悬停动画当前Y = 悬停动画起始Y + (悬停动画目标Y - 悬停动画起始Y) * eased
            悬停动画当前高度 = 悬停动画起始高度 + (悬停动画目标高度 - 悬停动画起始高度) * eased

            If t >= 1.0F Then
                悬停动画当前Y = 悬停动画目标Y
                悬停动画当前高度 = 悬停动画目标高度
                停止悬停动画()
            End If
            请求重绘()
        End Sub

        Private Sub 停止悬停动画()
            If 悬停动画中 Then
                悬停动画中 = False
                停止悬停驱动()
                悬停秒表.Stop()
            End If
        End Sub

        Protected Overrides Sub OnMouseMove(e As MouseEventArgs)
            MyBase.OnMouseMove(e)
            If _scrollBar.IsDragging Then
                UpdateThumbDrag(e.Y)
                请求重绘()
                Return
            End If
            If _scrollBarVisible Then
                If _scrollBar.UpdateHover(e.Location) Then 请求重绘()
            End If
            Dim idx As Integer = GetItemIndexAtY(e.Y)
            If idx <> _hoverIndex Then
                _hoverIndex = idx
                更新悬停动画()
                If idx >= 0 Then
                    更新工具提示()
                Else
                    延迟关闭工具提示()
                End If
                请求重绘()
            End If
        End Sub

        Protected Overrides Sub OnMouseDown(e As MouseEventArgs)
            MyBase.OnMouseDown(e)
            If _scrollBarVisible Then
                If _scrollBar.BeginDrag(e.Location, CInt(Math.Round(_scrollPosition))) Then
                    停止平滑滚动()
                    _thumbTargetOffset = CInt(Math.Round(_scrollPosition))
                    _thumbFrameClock.Reset()
                    _thumbFrameDeadline = 0
                    Capture = True
                    Return
                End If
                Dim total As Integer = _owner._items.Count
                Dim vis As Integer = Math.Min(total, _owner.最大下拉项数)
                Dim newOff As Integer = _scrollBar.TrackClick(e.Location, _scrollOffset, total, vis)
                If newOff <> _scrollOffset Then
                    If _owner.AllowSmoothScroll Then
                        设置平滑滚动目标(newOff)
                    Else
                        设置即时滚动偏移(newOff)
                    End If
                    请求重绘()
                    Return
                End If
            End If
            _pressedIndex = GetItemIndexAtY(e.Y)
            If _pressedIndex >= 0 Then 请求重绘()
        End Sub

        Protected Overrides Sub OnMouseUp(e As MouseEventArgs)
            MyBase.OnMouseUp(e)
            If _scrollBar.IsDragging Then
                EndThumbDrag()
                Return
            End If
            _scrollBar.EndDrag()
            Dim idx As Integer = GetItemIndexAtY(e.Y)
            Dim pressedIndex As Integer = _pressedIndex
            _pressedIndex = -1
            If pressedIndex >= 0 AndAlso idx = pressedIndex Then
                请求重绘()
                _owner.OnDropDownItemClicked(idx)
            ElseIf pressedIndex >= 0 Then
                请求重绘()
            End If
        End Sub

        Protected Overrides Sub OnMouseCaptureChanged(e As EventArgs)
            MyBase.OnMouseCaptureChanged(e)
            If Not Capture AndAlso _scrollBar IsNot Nothing AndAlso _scrollBar.IsDragging Then EndThumbDrag()
        End Sub

        Protected Overrides Sub OnMouseLeave(e As EventArgs)
            MyBase.OnMouseLeave(e)
            Dim hadPressed As Boolean = _pressedIndex >= 0
            _pressedIndex = -1
            If _hoverIndex <> -1 Then
                _hoverIndex = -1
                更新悬停动画()
                延迟关闭工具提示()
                请求重绘()
            End If
            If hadPressed Then 请求重绘()
            If _scrollBar.ResetHover() Then 请求重绘()
        End Sub

        Protected Overrides Sub OnMouseWheel(e As MouseEventArgs)
            MyBase.OnMouseWheel(e)
            If Not _scrollBarVisible OrElse e.Delta = 0 Then Return
            Dim total As Integer = _owner._items.Count
            Dim vis As Integer = Math.Min(total, _owner.最大下拉项数)
            Dim wheelLines As Integer = SystemInformation.MouseWheelScrollLines
            If wheelLines = 0 Then Return
            Dim stepRows As Integer = If(wheelLines < 0, vis, wheelLines)
            If _owner.AllowSmoothScroll Then
                Dim baseOffset As Single = If(_scrollAnimationRunning, _scrollTarget, CSng(_scrollOffset))
                Dim target = Math.Max(0.0F, Math.Min(Math.Max(0, total - vis), baseOffset - CSng(e.Delta) / 120.0F * stepRows))
                If target <> baseOffset Then
                    设置平滑滚动目标(target)
                    更新悬停动画()
                End If
            Else
                Dim nextOffset = D3D_ScrollBarRenderer.HandleWheel(e.Delta, _scrollOffset, total, vis, stepRows)
                If nextOffset <> _scrollOffset Then 设置即时滚动偏移(nextOffset)
            End If
            关闭工具提示()
            请求重绘()
        End Sub

        Private _tipForm As FloatingToolTipForm = Nothing
        Private Sub 更新工具提示()
            If _hoverIndex >= 0 AndAlso _hoverIndex < _owner._items.Count Then
                Dim itemText As String = _owner._items(_hoverIndex)
                Dim tipText As String = Nothing
                If _owner._itemToolTips.TryGetToolTip(itemText, tipText) AndAlso Not String.IsNullOrEmpty(tipText) Then
                    If _tipForm Is Nothing OrElse _tipForm.IsDisposed Then
                        _tipForm = New FloatingToolTipForm(_owner)
                    End If
                    Dim itemRect = GetItemRect(_hoverIndex)
                    Dim gap As Integer = _owner.ScaledToolTipGap()
                    Dim screenPt As Point = Me.PointToScreen(New Point(Me.Width + gap, CInt(itemRect.Y)))
                    Dim preferredSide As FloatingToolTipSide = If(_owner.提示默认侧 = ToolTipSideEnum.Left,
                                                                  FloatingToolTipSide.Left,
                                                                  FloatingToolTipSide.Right)
                    _tipForm.ShowTip(tipText, screenPt, _owner.CreateToolTipStyle(),
                                     Math.Max(0, _owner.DeviceLayout.Width + gap * 2),
                                     preferredSide)
                    Return
                End If
            End If
            关闭工具提示()
        End Sub

        Private Sub 延迟关闭工具提示()
            If _tipForm Is Nothing OrElse _tipForm.IsDisposed Then Return
            Dim ownerScreen As Rectangle = _owner.RectangleToScreen(_owner.ClientRectangle)
            _tipForm.ScheduleCloseIfPointerOutside(180, Bounds, ownerScreen)
        End Sub

        Private Sub 关闭工具提示()
            If _tipForm IsNot Nothing AndAlso Not _tipForm.IsDisposed Then
                _tipForm.Close()
                _tipForm.Dispose()
            End If
            _tipForm = Nothing
        End Sub
    End Class

#End Region

#Region "输入法 IME"
    Private Sub UpdateImeWindow()
        If Not IsHandleCreated OrElse Not 启用编辑 Then Return
        SyncTextRenderer()
        Dim point As Point = _textRenderer.GetCaretImeLocation()
        ImeHelper.SetCompositionPosition(Handle, point.X, point.Y)
    End Sub
#End Region

#Region "辅助"
    Private Sub SyncTextRenderer()
        _textRenderer.Editable = 启用编辑
        _textRenderer.ForeColor = ForeColor
        _textRenderer.LineHeight = 行高
        _textRenderer.CaretWidth = 光标线宽
        _textRenderer.CaretColor = 光标颜色
        _textRenderer.SelectionColor = 选区背景色
        _textRenderer.WaterText = 水印文本
        _textRenderer.WaterTextForeColor = 水印颜色
        _textRenderer.TextAlign = CType(文本对齐, SingleLineTextBoxRenderer.TextAlignMode)
        _textRenderer.BorderSize = 边框宽度
        _textRenderer.EnsureCaretVisible()
    End Sub

    Private Sub SetDisplayedText(value As String)
        SyncTextRenderer()
        _textRenderer.SetText(If(value, String.Empty), 0, True, False)
    End Sub

    Private Function 获取未偏移文本区域() As RectangleF
        Dim bi As Integer = CInt(边框宽度 * DpiScale())
        Dim textLeft As Integer = Math.Max(DeviceLayout.Padding.Left, bi)
        Dim textTop As Integer = Math.Max(DeviceLayout.Padding.Top, bi)
        Dim textRight As Integer = Math.Max(DeviceLayout.Padding.Right, bi)
        Dim textBottom As Integer = Math.Max(DeviceLayout.Padding.Bottom, bi)
        ' 没有分隔线时，文本只需避开箭头图形；编辑模式保留整个箭头点击区域。
        Dim rightEdge As Single = If(启用编辑 OrElse 显示分隔线,
                                     ClientRectangle.Width - ArrowAreaWidth,
                                     ClientRectangle.Width - ArrowAreaWidth / 2.0F - 箭头大小 * DpiScale() / 2.0F - textRight)
        rightEdge = Math.Min(rightEdge, ClientRectangle.Width - textRight)
        Return New RectangleF(
            textLeft,
            textTop,
            Math.Max(0, rightEdge - textLeft),
            Math.Max(0, ClientRectangle.Height - textTop - textBottom))
    End Function

    Private Function 获取前置文本宽度() As Integer
        If String.IsNullOrEmpty(前置文本) Then Return 0
        Return D3D_TextInterop.MeasureWidth(前置文本, Font, DpiScale())
    End Function

    Private Function 获取文本区域() As RectangleF
        Dim area As RectangleF = 获取未偏移文本区域()
        Dim prefixOffset As Single = If(String.IsNullOrEmpty(前置文本), 0.0F,
                                        Math.Min(area.Width, 获取前置文本宽度() + 前置文本间距 * DpiScale()))
        Return New RectangleF(area.X + prefixOffset, area.Y,
                              Math.Max(0, area.Width - prefixOffset), area.Height)
    End Function

    Private Sub 绘制前置文本_GPU(context As D3D_PaintContext)
        If context Is Nothing OrElse String.IsNullOrEmpty(前置文本) OrElse 前置文本颜色.A = 0 Then Return
        Dim area As RectangleF = 获取未偏移文本区域()
        If area.Width <= 0 OrElse area.Height <= 0 Then Return
        Using context.PushClip(area)
            context.DrawText(前置文本, Font, 前置文本颜色, area,
                             Vortice.DirectWrite.TextAlignment.Leading,
                             Vortice.DirectWrite.ParagraphAlignment.Center)
        End Using
    End Sub

    Private ReadOnly Property ArrowAreaWidth As Integer
        Get
            Return Me.DeviceLayout.Height
        End Get
    End Property

    Private Function DpiScale() As Single
        Return D3D_DpiContext.FromControl(Me).Scale
    End Function

    Private Function ScaledToolTipGap() As Integer
        Return CInt(Math.Round(提示间距 * DpiScale(), MidpointRounding.AwayFromZero))
    End Function

    Private Sub BeginInternalUpdate()
        _updateCount += 1
    End Sub

    Private Sub EndInternalUpdate(Optional invalidateAfter As Boolean = True)
        _updateCount -= 1
        If _updateCount > 0 Then Return
        _updateCount = 0
        If invalidateAfter Then 请求GPU渲染()
    End Sub

    Private Function CreateToolTipStyle() As FloatingToolTipStyle
        Return New FloatingToolTipStyle With {
            .Font = Me.Font,
            .BackColor = 提示背景颜色,
            .ForeColor = 提示文本颜色,
            .BorderColor = 提示边框颜色,
            .BorderSize = Math.Max(0, 提示边框宽度),
            .BorderRadius = Math.Max(0, 提示圆角半径),
            .Padding = 提示内边距,
            .MaxWidth = Math.Max(50, 提示最大宽度)
        }
    End Function

    Private Sub NotifyTextChanged()
        Dim matchIndex As Integer = FindItemIndexExact(_text)
        Dim selectedIndexChanged As Boolean = _selectedIndex <> matchIndex
        If selectedIndexChanged Then _selectedIndex = matchIndex
        EnsureCaretVisible()
        请求GPU渲染()
        RaiseEvent TextChanged(Me, EventArgs.Empty)
        If selectedIndexChanged Then RaiseEvent selectedIndexChanged(Me, EventArgs.Empty)
    End Sub

    Private Sub SetSelectedIndexFromUser(value As Integer)
        SetSelectedIndexCore(value, _droppedDown)
    End Sub

    Private Sub SetSelectedIndexCore(value As Integer, deferSelectedIndexChanged As Boolean)
        If value < -1 OrElse value >= _items.Count Then value = -1
        Dim newText As String = If(value >= 0, _items(value), String.Empty)
        Dim selectedIndexChanged As Boolean = _selectedIndex <> value
        Dim textChanged As Boolean = _text <> newText
        If Not selectedIndexChanged AndAlso Not textChanged Then Return

        _selectedIndex = value
        SetDisplayedText(newText)
        请求GPU渲染()
        If textChanged Then RaiseEvent textChanged(Me, EventArgs.Empty)
        If selectedIndexChanged Then RaiseSelectedIndexChanged(deferSelectedIndexChanged)
    End Sub

    Private Sub RaiseSelectedIndexChanged(deferSelectedIndexChanged As Boolean)
        If deferSelectedIndexChanged Then
            _pendingSelectedIndexChanged = True
            Return
        End If
        _pendingSelectedIndexChanged = False
        RaiseEvent SelectedIndexChanged(Me, EventArgs.Empty)
    End Sub

    Private Sub RaisePendingSelectedIndexChanged()
        If Not _pendingSelectedIndexChanged Then Return
        _pendingSelectedIndexChanged = False
        RaiseEvent SelectedIndexChanged(Me, EventArgs.Empty)
    End Sub

    Friend Sub OnItemsTextChanged()
        If _updateCount <= 0 Then 请求GPU渲染()
        RaiseEvent TextChanged(Me, EventArgs.Empty)
    End Sub

    Friend Sub OnSelectedIndexChangedExternal()
        RaiseEvent SelectedIndexChanged(Me, EventArgs.Empty)
    End Sub

    Private Function 获取箭头区域() As Rectangle
        Return New Rectangle(ClientRectangle.Width - ArrowAreaWidth, 0, ArrowAreaWidth, ClientRectangle.Height)
    End Function

    Private Sub EnsureCaretVisible()
        SyncTextRenderer()
    End Sub

    Private Sub SetValue(Of T)(ByRef field As T, value As T)
        If Not EqualityComparer(Of T).Default.Equals(field, value) Then
            field = value
            If _updateCount <= 0 Then 请求GPU渲染()
        End If
    End Sub
#End Region

#Region "事件"
    Protected Overrides Sub OnGotFocus(e As EventArgs)
        MyBase.OnGotFocus(e)
        If IsHandleCreated AndAlso 启用编辑 Then
            ImeHelper.AssociateDefault(Handle)
            UpdateImeWindow()
        End If
        _textRenderer.StartCaretBlink()
    End Sub

    Protected Overrides Sub OnLostFocus(e As EventArgs)
        MyBase.OnLostFocus(e)
        _textRenderer.StopCaretBlink()
    End Sub

    Protected Overrides Sub OnSizeChanged(e As EventArgs)
        MyBase.OnSizeChanged(e)
        EnsureCaretVisible()
        请求GPU渲染()
    End Sub

    Protected Overrides Sub OnPaddingChanged(e As EventArgs)
        MyBase.OnPaddingChanged(e)
        EnsureCaretVisible()
        请求GPU渲染()
    End Sub

    Protected Overrides Sub OnFontChanged(e As EventArgs)
        If _dropDownForm IsNot Nothing AndAlso Not _dropDownForm.IsDisposed Then
            _dropDownForm.RefreshFontResources()
        End If
        MyBase.OnFontChanged(e)
        EnsureCaretVisible()
        请求GPU渲染()
    End Sub

    Protected Overrides Sub OnMouseWheel(e As MouseEventArgs)
        MyBase.OnMouseWheel(e)
        If _droppedDown Then Return
        If _items.Count = 0 Then Return
        If e.Delta > 0 Then
            If _selectedIndex > 0 Then SelectedIndex = _selectedIndex - 1
        ElseIf e.Delta < 0 Then
            If _selectedIndex < _items.Count - 1 Then SelectedIndex = _selectedIndex + 1
        End If
    End Sub

    Protected Overrides Sub OnEnabledChanged(e As EventArgs)
        MyBase.OnEnabledChanged(e)
        If Not Enabled Then
            If _droppedDown Then CloseDropDown()
            _textRenderer.StopCaretBlink()
            鼠标状态 = MouseStateEnum.Normal
        End If
        请求GPU渲染()
    End Sub

    Protected Overrides Sub OnUIScaleChanged()
        If _droppedDown Then CloseDropDown()
        EnsureCaretVisible()
        请求GPU渲染()
    End Sub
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
