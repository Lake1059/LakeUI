Imports System.ComponentModel
Imports System.Drawing.Drawing2D
Imports System.Numerics
Imports System.Text.RegularExpressions
Imports Vortice.Direct2D1

''' <summary>
''' 单会话 Agent 消息控件：支持用户消息、无气泡助手正文、可折叠轮次过程和工具调用。
''' 数据通过 Items 集合或 AddXxx/Clear 方法操作；不内置会话管理、输入框、按钮或线程切换。
''' </summary>
<DefaultEvent("LinkClicked")>
Public Class AgentRoom
    Inherits Control
    Implements IUIScaleAware
    Implements D3D_IGpuRenderable, D3D_IGpuInvalidationSource, D3D_ISuperSamplingSource, D3D_IBackgroundSourceProvider, V5_IGpuPresentationSource

#Region "枚举与项类型"
    Public Enum ChatItemKind
        UserMessage = 0
        AssistantMessage = 1
        Card = 2
        TurnHeader = 3
        AssistantActivity = 4
        ToolCall = 5
    End Enum

    Public Enum BubbleWidthMode
        Auto = 0
        FillAvailable = 1
        Fixed = 2
    End Enum

    ''' <summary>聊天条目（用简单字段类型，便于在属性窗口直接编辑）。</summary>
    <TypeConverter(GetType(ExpandableObjectConverter))>
    Public Class ChatItem
        Friend OwnerRoom As AgentRoom
        Friend CachedIndex As Integer = -1
        Friend NeedsRelayout As Boolean = True
        Friend CachedRect As Rectangle
        Friend ReadOnly LineRanges As New List(Of LineRange)
        Friend ReadOnly LinkSpans As New List(Of LinkSpan)
        Friend BubbleRect As Rectangle
        Friend HeaderRect As Rectangle
        Friend DetailViewportRect As Rectangle
        Friend FooterRect As Rectangle
        Friend HeaderCopyButtonRect As Rectangle
        Friend HeaderToggleButtonRect As Rectangle
        Friend FooterCopyButtonRect As Rectangle
        Friend FooterToggleButtonRect As Rectangle
        Friend ReadOnly DetailScrollBar As New D3D_ScrollBarRenderer()
        Friend DetailContentHeight As Integer
        Friend DetailScrollOffset As Integer
        Friend DetailScrollBarVisible As Boolean
        Friend TextOriginX As Integer
        Friend TextOriginY As Integer
        Friend MarkdownRenderer As MarkdownViewerCore
        Friend MarkdownRendererText As String = Nothing
        Friend MarkdownRendererWidth As Integer = -1
        Friend MarkdownRendererSubmittedTextVersion As Integer = -1
        Friend MarkdownRendererAppliedTextVersion As Integer = -1
        Friend TextVersion As Integer = 0
        Friend LinkSpansVersion As Integer = -1
        Friend ReadOnly ThinkingTextParser As New AgentThinkingTextParser()

        Private _kind As ChatItemKind = ChatItemKind.AssistantMessage
        Private _text As String = ""
        Private _key As String = ""
        Private _title As String = ""
        Private _parentTurnId As String = ""
        Private _isExpanded As Boolean
        Private _isVisible As Boolean = True
        Private _isRunning As Boolean
        Private _isError As Boolean
        Private _textBuilder As System.Text.StringBuilder = Nothing
        Private _textSnapshotDirty As Boolean = False
        Private _pendingMarkdownRendererAppend As System.Text.StringBuilder = Nothing

        Public Sub New()
        End Sub

        Public Sub New(kind As ChatItemKind, text As String, Optional scanLinks As Boolean = True)
            _kind = kind
            _text = If(text, "")
            BumpTextVersion()
            If scanLinks Then
                RescanLinksInternal()
            Else
                LinkSpans.Clear()
                LinkSpansVersion = -1
            End If
        End Sub

        <Category("行为"), Description("条目类型"), DefaultValue(ChatItemKind.AssistantMessage)>
        Public Property Kind As ChatItemKind
            Get
                Return _kind
            End Get
            Set(value As ChatItemKind)
                If _kind <> value Then
                    _kind = value
                    NeedsRelayout = True
                    OwnerRoom?.NotifyItemChanged(Me)
                End If
            End Set
        End Property

        <Category("行为"), Description("供宿主定位条目的稳定标识"), DefaultValue("")>
        Public Property Key As String
            Get
                Return _key
            End Get
            Set(value As String)
                _key = If(value, "")
            End Set
        End Property

        <Category("行为"), Description("折叠行显示的标题"), DefaultValue("")>
        Public Property Title As String
            Get
                Return _title
            End Get
            Set(value As String)
                Dim normalized = If(value, "")
                If _title = normalized Then Return
                _title = normalized
                If _kind = ChatItemKind.TurnHeader OrElse _kind = ChatItemKind.ToolCall Then
                    OwnerRoom?.RequestViewportRefresh()
                    Return
                End If
                NeedsRelayout = True
                OwnerRoom?.NotifyItemChanged(Me)
            End Set
        End Property

        <Category("行为"), Description("所属轮次标识；为空表示不受轮次折叠影响"), DefaultValue("")>
        Public Property ParentTurnId As String
            Get
                Return _parentTurnId
            End Get
            Set(value As String)
                Dim normalized = If(value, "")
                If _parentTurnId = normalized Then Return
                _parentTurnId = normalized
                OwnerRoom?.SynchronizeItemVisibility(Me)
            End Set
        End Property

        <Category("行为"), Description("轮次或工具详情是否展开"), DefaultValue(False)>
        Public Property IsExpanded As Boolean
            Get
                Return _isExpanded
            End Get
            Set(value As Boolean)
                If _isExpanded = value Then Return
                _isExpanded = value
                NeedsRelayout = True
                OwnerRoom?.OnItemExpansionChanged(Me)
            End Set
        End Property

        <Category("行为"), Description("条目是否处于运行状态"), DefaultValue(False)>
        Public Property IsRunning As Boolean
            Get
                Return _isRunning
            End Get
            Set(value As Boolean)
                If _isRunning = value Then Return
                _isRunning = value
                OwnerRoom?.RequestViewportRefresh()
            End Set
        End Property

        <Category("行为"), Description("条目是否表示错误"), DefaultValue(False)>
        Public Property IsError As Boolean
            Get
                Return _isError
            End Get
            Set(value As Boolean)
                If _isError = value Then Return
                _isError = value
                OwnerRoom?.RequestViewportRefresh()
            End Set
        End Property

        <Browsable(False)>
        Public ReadOnly Property IsVisible As Boolean
            Get
                Return _isVisible
            End Get
        End Property

        <Browsable(False)>
        Public ReadOnly Property IsToolDetailScrollable As Boolean
            Get
                Return _kind = ChatItemKind.ToolCall AndAlso DetailScrollBarVisible
            End Get
        End Property

        <Browsable(False)>
        Public ReadOnly Property ToolDetailScrollOffset As Integer
            Get
                Return DetailScrollOffset
            End Get
        End Property

        <Browsable(False)>
        Public ReadOnly Property ToolDetailViewportHeight As Integer
            Get
                Return DetailViewportRect.Height
            End Get
        End Property

        Friend Sub SetVisibleInternal(value As Boolean)
            If _isVisible = value Then Return
            _isVisible = value
            NeedsRelayout = True
        End Sub

        <Category("文本"), Description("文本内容"), DefaultValue("")>
        <Editor("System.ComponentModel.Design.MultilineStringEditor, System.Design", GetType(System.Drawing.Design.UITypeEditor))>
        Public Property Text As String
            Get
                If _textSnapshotDirty AndAlso _textBuilder IsNot Nothing Then
                    _text = _textBuilder.ToString()
                    _textSnapshotDirty = False
                End If
                Return _text
            End Get
            Set(value As String)
                Dim v = If(value, "")
                If Text <> v Then
                    _text = v
                    ThinkingTextParser.Reset()
                    _textBuilder = Nothing
                    _textSnapshotDirty = False
                    BumpTextVersion()
                    RescanLinksInternal()
                    NeedsRelayout = True
                    OwnerRoom?.NotifyItemChanged(Me)
                End If
            End Set
        End Property

        Friend Sub AppendTextInternal(more As String,
                                      Optional rescanLinks As Boolean = False,
                                      Optional markRelayout As Boolean = True)
            If String.IsNullOrEmpty(more) Then Return
            If _textBuilder Is Nothing Then _textBuilder = New System.Text.StringBuilder(_text)
            _textBuilder.Append(more)
            _textSnapshotDirty = True
            BumpTextVersion()
            If rescanLinks Then
                RescanLinksInternal()
            Else
                LinkSpansVersion = -1
            End If
            If markRelayout Then NeedsRelayout = True
        End Sub

        Friend Sub QueueMarkdownRendererAppend(more As String)
            If String.IsNullOrEmpty(more) Then Return
            If _pendingMarkdownRendererAppend Is Nothing Then _pendingMarkdownRendererAppend = New System.Text.StringBuilder()
            _pendingMarkdownRendererAppend.Append(more)
        End Sub

        Friend Function TakeMarkdownRendererAppend() As String
            If _pendingMarkdownRendererAppend Is Nothing OrElse _pendingMarkdownRendererAppend.Length = 0 Then Return ""
            Dim value = _pendingMarkdownRendererAppend.ToString()
            _pendingMarkdownRendererAppend.Clear()
            Return value
        End Function

        Friend Sub ClearMarkdownRendererAppend()
            _pendingMarkdownRendererAppend?.Clear()
        End Sub

        Friend ReadOnly Property HasMarkdownRendererAppend As Boolean
            Get
                Return _pendingMarkdownRendererAppend IsNot Nothing AndAlso _pendingMarkdownRendererAppend.Length > 0
            End Get
        End Property

        Friend Sub EnsureLinksCurrent()
            If LinkSpansVersion <> TextVersion Then RescanLinksInternal()
        End Sub

        Private Sub RescanLinksInternal()
            ChatTextHelper.RescanLinks(Text, LinkSpans)
            LinkSpansVersion = TextVersion
        End Sub

        Private Sub BumpTextVersion()
            If TextVersion = Integer.MaxValue Then
                TextVersion = 0
            Else
                TextVersion += 1
            End If
        End Sub

        Public Overrides Function ToString() As String
            Dim p = If(Text, "")
            If p.Length > 24 Then p = String.Concat(p.AsSpan(0, 24), "…")
            Return $"[{_kind}] {p}"
        End Function
    End Class

    Public Class ChatItemCollection
        Inherits ObjectModel.Collection(Of ChatItem)

        Private ReadOnly _owner As AgentRoom

        Friend Sub New(owner As AgentRoom)
            _owner = owner
        End Sub

        Private Sub RefreshCachedIndexes(startIndex As Integer)
            Dim first As Integer = Math.Max(0, startIndex)
            For i As Integer = first To Count - 1
                Dim it = Me(i)
                If it Is Nothing Then Continue For
                it.OwnerRoom = _owner
                it.CachedIndex = i
            Next
        End Sub

        Friend Sub MovePreservingRenderer(item As ChatItem, targetIndex As Integer)
            If item Is Nothing Then Return
            Dim oldIndex = IndexOf(item)
            If oldIndex < 0 Then Return
            targetIndex = Math.Max(0, Math.Min(targetIndex, Count - 1))
            If oldIndex = targetIndex Then Return

            MyBase.RemoveItem(oldIndex)
            targetIndex = Math.Max(0, Math.Min(targetIndex, Count))
            MyBase.InsertItem(targetIndex, item)
            RefreshCachedIndexes(Math.Min(oldIndex, targetIndex))
            _owner?.OnItemsChanged(Math.Min(oldIndex, targetIndex), False)
        End Sub

        Protected Overrides Sub InsertItem(index As Integer, item As ChatItem)
            If item Is Nothing Then Return
            MyBase.InsertItem(index, item)
            item.OwnerRoom = _owner
            RefreshCachedIndexes(index)
            item.NeedsRelayout = True
            _owner?.OnItemsChanged(index, True)
        End Sub

        Protected Overrides Sub RemoveItem(index As Integer)
            Dim it = Me(index)
            _owner?.ReleaseMarkdownRenderer(it)
            it.OwnerRoom = Nothing
            it.CachedIndex = -1
            MyBase.RemoveItem(index)
            RefreshCachedIndexes(index)
            _owner?.OnItemsChanged(index, False)
        End Sub

        Protected Overrides Sub ClearItems()
            For Each it In Me
                _owner?.ReleaseMarkdownRenderer(it)
                it.OwnerRoom = Nothing
                it.CachedIndex = -1
            Next
            MyBase.ClearItems()
            _owner?.OnItemsChanged(0, False)
        End Sub

        Protected Overrides Sub SetItem(index As Integer, item As ChatItem)
            If item Is Nothing Then Return
            Dim old = Me(index)
            If old IsNot Nothing Then
                _owner?.ReleaseMarkdownRenderer(old)
                old.OwnerRoom = Nothing
                old.CachedIndex = -1
            End If
            MyBase.SetItem(index, item)
            item.OwnerRoom = _owner
            item.CachedIndex = index
            item.NeedsRelayout = True
            _owner?.OnItemsChanged(index, False)
        End Sub
    End Class

    Public Class LinkClickedEventArgs
        Inherits EventArgs
        Public Property Url As String
        Public Property ItemIndex As Integer
    End Class
#End Region
#Region "字段"
    Private Structure TextWidthKey
        Implements IEquatable(Of TextWidthKey)

        Public Text As String
        Public FontHash As Integer
        Public LineHeight As Integer
        Public Version As Integer

        Public Overloads Function Equals(other As TextWidthKey) As Boolean Implements IEquatable(Of TextWidthKey).Equals
            Return FontHash = other.FontHash AndAlso
                   LineHeight = other.LineHeight AndAlso
                   Version = other.Version AndAlso
                   String.Equals(Text, other.Text, StringComparison.Ordinal)
        End Function

        Public Overrides Function Equals(obj As Object) As Boolean
            Return TypeOf obj Is TextWidthKey AndAlso Equals(DirectCast(obj, TextWidthKey))
        End Function

        Public Overrides Function GetHashCode() As Integer
            Return System.HashCode.Combine(Text, FontHash, LineHeight, Version)
        End Function
    End Structure

    Friend ReadOnly _items As New ChatItemCollection(Me)
    Friend ReadOnly _scrollBar As New D3D_ScrollBarRenderer()
    Friend _滚动偏移 As Integer = 0
    Private ReadOnly _smoothScrollAnimator As New D3D_SmoothScrollAnimator(Me)
    Private _allowSmoothScroll As Boolean
    Friend _contentHeight As Integer = 0
    Friend _contentHeightDirty As Boolean = True
    Friend _scrollBarVisible As Boolean = False
    Friend _pinnedToBottom As Boolean = True
    Private _layoutScale As Single
    Private _layoutAreaWidth As Integer = -1
    Private _layoutDirtyFromIndex As Integer = 0
    Private ReadOnly _itemLayoutTops As New List(Of Integer)()
    Private _measureVersion As Integer
    Private ReadOnly _textWidthCache As New Dictionary(Of TextWidthKey, Integer)(512)
    Private ReadOnly _textFormatCache As New D3D_D2DInterop.TextFormatCache()
    Private _cachedLineHeight As Integer = -1
    Private _cachedLineHeightFontHash As Integer = Integer.MinValue
    Private _cachedLineHeightDpiScale As Single = -1.0F
    Private Const MaxTextWidthCacheEntries As Integer = 4096
    Private ReadOnly _streamLayoutTimer As New Timer() With {.Interval = 50}
    Private _followLatestPending As Boolean
    Private Const StreamIdleSettleMilliseconds As Integer = 1000
    Private ReadOnly _streamIdleTimer As New Timer() With {.Interval = StreamIdleSettleMilliseconds}
    Private ReadOnly _dirtyStreamItems As New HashSet(Of ChatItem)()
    Private ReadOnly _activeStreamItems As New HashSet(Of ChatItem)()
    Private _lastStreamAppendTick As Long
    Private _suppressMarkdownRendererAppliedEvents As Integer
    Private _lastRenderMilliseconds As Double
    Private _maxRenderMilliseconds As Double
    Private _maxLayoutMilliseconds As Double
    Private _maxShapeDrawMilliseconds As Double
    Private _maxMarkdownDrawMilliseconds As Double

    Friend _hoverLinkUrl As String = Nothing

    ' 选区
    Friend Structure TextPos
        Public ItemIndex As Integer
        Public CharIndex As Integer
        Public Sub New(ei As Integer, ci As Integer)
            ItemIndex = ei : CharIndex = ci
        End Sub
        Public Shared Operator =(a As TextPos, b As TextPos) As Boolean
            Return a.ItemIndex = b.ItemIndex AndAlso a.CharIndex = b.CharIndex
        End Operator
        Public Shared Operator <>(a As TextPos, b As TextPos) As Boolean
            Return Not (a = b)
        End Operator
        Public Overrides Function Equals(obj As Object) As Boolean
            If TypeOf obj Is TextPos Then Return Me = DirectCast(obj, TextPos)
            Return False
        End Function
        Public Overrides Function GetHashCode() As Integer
            Return System.HashCode.Combine(ItemIndex, CharIndex)
        End Function
    End Structure

    Private Structure MarkdownHitInfo
        Public Renderer As MarkdownViewerCore
        Public LocalPoint As Point
        Public ItemIndex As Integer

        Public ReadOnly Property HasValue As Boolean
            Get
                Return Renderer IsNot Nothing
            End Get
        End Property
    End Structure

    Private Enum ToolActionKind
        None = 0
        Copy = 1
        Toggle = 2
    End Enum

    Private Structure ToolActionHitInfo
        Public Item As ChatItem
        Public Action As ToolActionKind
        Public IsFooter As Boolean

        Public ReadOnly Property HasValue As Boolean
            Get
                Return Item IsNot Nothing AndAlso Action <> ToolActionKind.None
            End Get
        End Property
    End Structure

    Private Structure LinkHitInfo
        Public Url As String
        Public ItemIndex As Integer

        Public ReadOnly Property HasValue As Boolean
            Get
                Return Not String.IsNullOrEmpty(Url)
            End Get
        End Property
    End Structure

    Friend _selAnchor As New TextPos(-1, 0)
    Friend _selCaret As New TextPos(-1, 0)
    Friend _hasSelection As Boolean = False
    Friend _mouseSelecting As Boolean = False
    Friend _mouseSelectingMarkdown As Boolean = False
    Friend _activeMarkdownRenderer As MarkdownViewerCore = Nothing
    Friend _activeMarkdownItemIndex As Integer = -1
    Friend _mouseDownLinkUrl As String = Nothing
    Friend _mouseDownLinkItemIndex As Integer = -1
    Private _activeToolScrollItem As ChatItem = Nothing
    Private _hoverToolScrollItem As ChatItem = Nothing
    Private _hoverToolCopyItem As ChatItem = Nothing
    Private _hoverToolCopyIsFooter As Boolean

    Friend _enableMarkdownForAssistant As Boolean = True
    Private _markdownParser As MarkdownViewerCore.MarkdownParser = Nothing
    Private _markdownCodeSyntaxHighlighter As ICodeSyntaxHighlighter = Nothing
    Private _markdownTextBoxSyntaxHighlighter As ModernTextBox.ISyntaxHighlighter = Nothing
    Private _markdownBasePath As String = Nothing
#End Region

#Region "构造"
    Public Sub New()
        D3D_UIScale.Register(Me)
        SetStyle(ControlStyles.AllPaintingInWmPaint Or
                     ControlStyles.OptimizedDoubleBuffer Or
                     ControlStyles.UserPaint Or
                     ControlStyles.ResizeRedraw Or
                     ControlStyles.Selectable Or
                     ControlStyles.SupportsTransparentBackColor, True)
        DoubleBuffered = True
        Me.Size = New Size(420, 560)
        Me.BackColor = Color.Transparent

        AddHandler _streamLayoutTimer.Tick, AddressOf StreamLayoutTimerTick
        AddHandler _streamIdleTimer.Tick, AddressOf StreamIdleTimerTick
    End Sub

    Protected Overrides Sub OnHandleDestroyed(e As EventArgs)
        _smoothScrollAnimator.StopAnimation()
        MyBase.OnHandleDestroyed(e)
    End Sub

    Protected Overrides Sub Dispose(disposing As Boolean)
        If disposing Then
            Try
                RemoveHandler _streamLayoutTimer.Tick, AddressOf StreamLayoutTimerTick
                RemoveHandler _streamIdleTimer.Tick, AddressOf StreamIdleTimerTick
                _streamLayoutTimer.Stop()
                _streamIdleTimer.Stop()
                _smoothScrollAnimator.Dispose()
                _streamLayoutTimer.Dispose()
                _streamIdleTimer.Dispose()
            Catch
            End Try

            For Each it In _items
                ReleaseMarkdownRenderer(it)
            Next

            _textFormatCache.Dispose()

        End If
        MyBase.Dispose(disposing)
    End Sub
#End Region
#Region "属性"
    Friend _superSamplingScale As GlobalOptions.SuperSamplingScaleEnum = GlobalOptions.SuperSamplingScaleEnum.OFF
    <Category("渲染"), Description(GlobalOptions.超采样抗锯齿描述词), DefaultValue(GetType(GlobalOptions.SuperSamplingScaleEnum), "OFF")>
    Public Property SuperSamplingScale As GlobalOptions.SuperSamplingScaleEnum Implements D3D_ISuperSamplingSource.SuperSamplingScale
        Get
            Return _superSamplingScale
        End Get
        Set(value As GlobalOptions.SuperSamplingScaleEnum)
            SetValue(_superSamplingScale, value)
        End Set
    End Property

    Private _backgroundSource As Control = Nothing
    <Category("渲染"),
     Description("背景采样源（GPU 背景图）。设置后将跨越任意层级直接采样此控件的绘制内容作为透明背景；为空时按 BackColor 协议处理。"),
     DefaultValue(GetType(Control), Nothing), Browsable(True)>
    Public Property BackgroundSource As Control
        Get
            Return _backgroundSource
        End Get
        Set(value As Control)
            If _backgroundSource IsNot value Then
                _backgroundSource = D3D_BackgroundPenetration.SetBackgroundSource(Me, _backgroundSource, value)
                RequestGpuRender()
            End If
        End Set
    End Property

    Public Function TryGetBackgroundSource(ByRef source As Control) As Boolean Implements D3D_IBackgroundSourceProvider.TryGetBackgroundSource
        source = _backgroundSource
        Return source IsNot Nothing
    End Function

    Friend _backColor1 As Color = Color.FromArgb(30, 30, 30)
    <Category("外观"), Description("主体背景颜色"), DefaultValue(GetType(Color), "30, 30, 30"), Browsable(True)>
    Public Property BackColor1 As Color
        Get
            Return _backColor1
        End Get
        Set(value As Color)
            SetValue(_backColor1, value)
        End Set
    End Property

    Friend _borderRadius As Integer = 0
    <Category("布局"), Description("控件外框圆角半径"), DefaultValue(0)>
    Public Property BorderRadius As Integer
        Get
            Return _borderRadius
        End Get
        Set(value As Integer)
            SetValue(_borderRadius, Math.Max(0, value))
        End Set
    End Property

    Friend _borderColor As Color = Color.FromArgb(63, 63, 70)
    <Category("外观"), Description("控件外框边框颜色"), DefaultValue(GetType(Color), "63, 63, 70")>
    Public Property BorderColor As Color
        Get
            Return _borderColor
        End Get
        Set(value As Color)
            SetValue(_borderColor, value)
        End Set
    End Property

    Friend _borderSize As Integer = 0
    <Category("布局"), Description("控件外框边框宽度"), DefaultValue(0)>
    Public Property BorderSize As Integer
        Get
            Return _borderSize
        End Get
        Set(value As Integer)
            SetValue(_borderSize, Math.Max(0, value))
        End Set
    End Property

    <Category("数据"), Description("聊天条目集合"),
     DesignerSerializationVisibility(DesignerSerializationVisibility.Content)>
    Public ReadOnly Property Items As ChatItemCollection
        Get
            Return _items
        End Get
    End Property

    Friend _itemSpacing As Integer = 10
    <Category("布局"), Description("两条消息之间的垂直间距"), DefaultValue(10)>
    Public Property ItemSpacing As Integer
        Get
            Return _itemSpacing
        End Get
        Set(value As Integer)
            value = Math.Max(0, value)
            If _itemSpacing <> value Then
                _itemSpacing = value
                MarkContentLayoutDirty(0)
                RequestGpuRender()
            End If
        End Set
    End Property

    Friend _bubblePadding As New Padding(10, 6, 10, 6)
    <Category("布局"), Description("气泡内边距"), DefaultValue(GetType(Padding), "10, 6, 10, 6")>
    Public Property BubblePadding As Padding
        Get
            Return _bubblePadding
        End Get
        Set(value As Padding)
            If _bubblePadding <> value Then
                _bubblePadding = value
                InvalidateAllItemsLayout() : RequestGpuRender()
            End If
        End Set
    End Property

    Friend _bubbleRadius As Integer = 8
    <Category("布局"), Description("气泡圆角半径"), DefaultValue(8)>
    Public Property BubbleRadius As Integer
        Get
            Return _bubbleRadius
        End Get
        Set(value As Integer)
            SetValue(_bubbleRadius, Math.Max(0, value))
        End Set
    End Property

    Friend _bubbleWidthMode As BubbleWidthMode = BubbleWidthMode.Auto
    <Category("布局"), Description("气泡宽度模式"), DefaultValue(BubbleWidthMode.Auto)>
    Public Property BubbleWidth As BubbleWidthMode
        Get
            Return _bubbleWidthMode
        End Get
        Set(value As BubbleWidthMode)
            If _bubbleWidthMode <> value Then
                _bubbleWidthMode = value
                InvalidateAllItemsLayout() : RequestGpuRender()
            End If
        End Set
    End Property

    Friend _bubbleMaxWidthRatio As Single = 0.7F
    <Category("布局"), Description("气泡最大宽度占可用宽度的比例（Auto 模式生效）"), DefaultValue(0.7F)>
    Public Property BubbleMaxWidthRatio As Single
        Get
            Return _bubbleMaxWidthRatio
        End Get
        Set(value As Single)
            value = Math.Max(0.1F, Math.Min(1.0F, value))
            If _bubbleMaxWidthRatio <> value Then
                _bubbleMaxWidthRatio = value
                InvalidateAllItemsLayout() : RequestGpuRender()
            End If
        End Set
    End Property

    Friend _bubbleFixedWidth As Integer = 240
    <Category("布局"), Description("Fixed 模式下的固定气泡宽度"), DefaultValue(240)>
    Public Property BubbleFixedWidth As Integer
        Get
            Return _bubbleFixedWidth
        End Get
        Set(value As Integer)
            value = Math.Max(40, value)
            If _bubbleFixedWidth <> value Then
                _bubbleFixedWidth = value
                InvalidateAllItemsLayout() : RequestGpuRender()
            End If
        End Set
    End Property

    Friend _assistantBubbleBackColor As Color = Color.FromArgb(51, 51, 55)
    <Category("外观"), Description("助手气泡背景色"), DefaultValue(GetType(Color), "51, 51, 55")>
    Public Property AssistantBubbleBackColor As Color
        Get
            Return _assistantBubbleBackColor
        End Get
        Set(value As Color)
            SetValue(_assistantBubbleBackColor, value)
        End Set
    End Property

    Friend _assistantBubbleForeColor As Color = Color.FromArgb(220, 220, 220)
    <Category("外观"), Description("助手气泡文字颜色"), DefaultValue(GetType(Color), "220, 220, 220")>
    Public Property AssistantBubbleForeColor As Color
        Get
            Return _assistantBubbleForeColor
        End Get
        Set(value As Color)
            SetValue(_assistantBubbleForeColor, value)
        End Set
    End Property

    Friend _userBubbleBackColor As Color = Color.FromArgb(14, 99, 156)
    <Category("外观"), Description("用户气泡背景色"), DefaultValue(GetType(Color), "14, 99, 156")>
    Public Property UserBubbleBackColor As Color
        Get
            Return _userBubbleBackColor
        End Get
        Set(value As Color)
            SetValue(_userBubbleBackColor, value)
        End Set
    End Property

    Friend _userBubbleForeColor As Color = Color.White
    <Category("外观"), Description("用户气泡文字颜色"), DefaultValue(GetType(Color), "White")>
    Public Property UserBubbleForeColor As Color
        Get
            Return _userBubbleForeColor
        End Get
        Set(value As Color)
            SetValue(_userBubbleForeColor, value)
        End Set
    End Property

    Friend _linkColor As Color = MarkdownViewerCore.DefaultMarkdownLinkColor
    <Category("外观"), Description("链接颜色"), DefaultValue(GetType(Color), "86, 156, 214")>
    Public Property LinkColor As Color
        Get
            Return _linkColor
        End Get
        Set(value As Color)
            SetValue(_linkColor, value)
        End Set
    End Property

    Friend _linkHoverColor As Color = Color.FromArgb(120, 180, 230)
    <Category("外观"), Description("链接悬停颜色"), DefaultValue(GetType(Color), "120, 180, 230")>
    Public Property LinkHoverColor As Color
        Get
            Return _linkHoverColor
        End Get
        Set(value As Color)
            SetValue(_linkHoverColor, value)
        End Set
    End Property

    Friend _linkUnderline As Boolean = True
    <Category("交互"), Description("链接是否绘制下划线"), DefaultValue(True)>
    Public Property LinkUnderline As Boolean
        Get
            Return _linkUnderline
        End Get
        Set(value As Boolean)
            SetValue(_linkUnderline, value)
        End Set
    End Property

    Friend _linkUnderlineThickness As Integer = MarkdownViewerCore.DefaultMarkdownLinkUnderlineThickness
    <Category("布局"), Description("链接下划线粗细"), DefaultValue(1)>
    Public Property LinkUnderlineThickness As Integer
        Get
            Return _linkUnderlineThickness
        End Get
        Set(value As Integer)
            SetValue(_linkUnderlineThickness, Math.Max(1, value))
        End Set
    End Property

    Friend _linkUnderlineOffset As Integer = MarkdownViewerCore.DefaultMarkdownLinkUnderlineOffset
    <Category("布局"), Description("链接下划线距离文本行底部的偏移"), DefaultValue(3)>
    Public Property LinkUnderlineOffset As Integer
        Get
            Return _linkUnderlineOffset
        End Get
        Set(value As Integer)
            SetValue(_linkUnderlineOffset, Math.Max(0, value))
        End Set
    End Property

    Friend _cardBackColor As Color = Color.FromArgb(40, 40, 43)
    <Category("外观"), Description("卡片背景色"), DefaultValue(GetType(Color), "40, 40, 43")>
    Public Property CardBackColor As Color
        Get
            Return _cardBackColor
        End Get
        Set(value As Color)
            SetValue(_cardBackColor, value)
        End Set
    End Property

    Friend _cardForeColor As Color = Color.FromArgb(220, 220, 220)
    <Category("外观"), Description("卡片文字颜色"), DefaultValue(GetType(Color), "220, 220, 220")>
    Public Property CardForeColor As Color
        Get
            Return _cardForeColor
        End Get
        Set(value As Color)
            SetValue(_cardForeColor, value)
        End Set
    End Property

    Friend _cardBorderColor As Color = Color.FromArgb(63, 63, 70)
    <Category("外观"), Description("卡片边框颜色"), DefaultValue(GetType(Color), "63, 63, 70")>
    Public Property CardBorderColor As Color
        Get
            Return _cardBorderColor
        End Get
        Set(value As Color)
            SetValue(_cardBorderColor, value)
        End Set
    End Property

    Friend _cardBorderSize As Integer = 1
    <Category("布局"), Description("卡片边框宽度"), DefaultValue(1)>
    Public Property CardBorderSize As Integer
        Get
            Return _cardBorderSize
        End Get
        Set(value As Integer)
            SetValue(_cardBorderSize, Math.Max(0, value))
        End Set
    End Property

    Friend _cardRadius As Integer = 6
    <Category("布局"), Description("卡片圆角半径"), DefaultValue(6)>
    Public Property CardRadius As Integer
        Get
            Return _cardRadius
        End Get
        Set(value As Integer)
            SetValue(_cardRadius, Math.Max(0, value))
        End Set
    End Property

    Friend _cardPadding As New Padding(8, 6, 8, 6)
    <Category("布局"), Description("卡片内边距"), DefaultValue(GetType(Padding), "8, 6, 8, 6")>
    Public Property CardPadding As Padding
        Get
            Return _cardPadding
        End Get
        Set(value As Padding)
            If _cardPadding <> value Then
                _cardPadding = value
                InvalidateAllItemsLayout() : RequestGpuRender()
            End If
        End Set
    End Property

    Friend _cardMaxWidthRatio As Single = 0.92F
    <Category("布局"), Description("卡片最大宽度占可用宽度的比例"), DefaultValue(0.92F)>
    Public Property CardMaxWidthRatio As Single
        Get
            Return _cardMaxWidthRatio
        End Get
        Set(value As Single)
            value = Math.Max(0.2F, Math.Min(1.0F, value))
            If _cardMaxWidthRatio <> value Then
                _cardMaxWidthRatio = value
                InvalidateAllItemsLayout() : RequestGpuRender()
            End If
        End Set
    End Property

    Friend _scrollBarWidth As Integer = 6
    <Category("滚动"), Description("启用滚轮平滑滚动。默认关闭。"), DefaultValue(False), Browsable(True)>
    Public Property AllowSmoothScroll As Boolean
        Get
            Return _allowSmoothScroll
        End Get
        Set(value As Boolean)
            If _allowSmoothScroll = value Then Return
            _allowSmoothScroll = value
            If Not value Then _smoothScrollAnimator.StopAnimation()
        End Set
    End Property

    <Category("动画"), Description("平滑滚动动画时长（毫秒）。"), DefaultValue(260), Browsable(True)>
    Public Property AnimationDuration As Integer
        Get
            Return _smoothScrollAnimator.Duration
        End Get
        Set(value As Integer)
            _smoothScrollAnimator.Duration = value
        End Set
    End Property

    <Category("动画"), Description("平滑滚动动画帧率上限；0 表示跟随合成刷新率。"), DefaultValue(0), Browsable(True)>
    Public Property AnimationFPS As Integer
        Get
            Return _smoothScrollAnimator.FPS
        End Get
        Set(value As Integer)
            _smoothScrollAnimator.FPS = value
        End Set
    End Property

    <Category("滚动"), Description("滚动条宽度"), DefaultValue(6)>
    Public Property ScrollBarWidth As Integer
        Get
            Return _scrollBarWidth
        End Get
        Set(value As Integer)
            SetValue(_scrollBarWidth, Math.Max(0, value))
        End Set
    End Property

    Friend Shared ReadOnly 默认ScrollBarTrackColor As Color = Color.Transparent
    Friend _scrollBarTrackColor As Color = 默认ScrollBarTrackColor
    <Category("滚动"), Description("滚动条轨道颜色")>
    Public Property ScrollBarTrackColor As Color
        Get
            Return _scrollBarTrackColor
        End Get
        Set(value As Color)
            SetValue(_scrollBarTrackColor, value)
        End Set
    End Property

    Private Function ShouldSerializeScrollBarTrackColor() As Boolean
        Return _scrollBarTrackColor <> 默认ScrollBarTrackColor
    End Function

    Private Sub ResetScrollBarTrackColor()
        ScrollBarTrackColor = 默认ScrollBarTrackColor
    End Sub

    Friend Shared ReadOnly 默认ScrollBarThumbColor As Color = Color.FromArgb(80, 80, 84)
    Friend _scrollBarThumbColor As Color = 默认ScrollBarThumbColor
    <Category("滚动"), Description("滚动条滑块颜色")>
    Public Property ScrollBarThumbColor As Color
        Get
            Return _scrollBarThumbColor
        End Get
        Set(value As Color)
            SetValue(_scrollBarThumbColor, value)
        End Set
    End Property

    Private Function ShouldSerializeScrollBarThumbColor() As Boolean
        Return _scrollBarThumbColor <> 默认ScrollBarThumbColor
    End Function

    Private Sub ResetScrollBarThumbColor()
        ScrollBarThumbColor = 默认ScrollBarThumbColor
    End Sub

    Friend Shared ReadOnly 默认ScrollBarThumbHoverColor As Color = Color.FromArgb(120, 120, 124)
    Friend _scrollBarThumbHoverColor As Color = 默认ScrollBarThumbHoverColor
    <Category("滚动"), Description("滚动条滑块悬停颜色")>
    Public Property ScrollBarThumbHoverColor As Color
        Get
            Return _scrollBarThumbHoverColor
        End Get
        Set(value As Color)
            SetValue(_scrollBarThumbHoverColor, value)
        End Set
    End Property

    Private Function ShouldSerializeScrollBarThumbHoverColor() As Boolean
        Return _scrollBarThumbHoverColor <> 默认ScrollBarThumbHoverColor
    End Function

    Private Sub ResetScrollBarThumbHoverColor()
        ScrollBarThumbHoverColor = 默认ScrollBarThumbHoverColor
    End Sub

    Friend _autoScrollToBottom As Boolean = True
    <Category("滚动"), Description("新消息时是否自动贴底"), DefaultValue(True)>
    Public Property AutoScrollToBottom As Boolean
        Get
            Return _autoScrollToBottom
        End Get
        Set(value As Boolean)
            _autoScrollToBottom = value
        End Set
    End Property

    Private _wheelStep As Integer
    Private _wheelRemainder As Double
    <Category("滚动"), Description("鼠标滚轮单步逻辑像素。0 表示按系统滚动行数和当前字体行高滚动。"), DefaultValue(0)>
    Public Property WheelStep As Integer
        Get
            Return _wheelStep
        End Get
        Set(value As Integer)
            _wheelStep = Math.Max(0, value)
            _wheelRemainder = 0
        End Set
    End Property

    Friend _selectionBackColor As Color = Color.FromArgb(120, 38, 79, 120)
    <Category("选择"), Description("选中背景色"), DefaultValue(GetType(Color), "120, 38, 79, 120")>
    Public Property SelectionBackColor As Color
        Get
            Return _selectionBackColor
        End Get
        Set(value As Color)
            SetValue(_selectionBackColor, value)
        End Set
    End Property

    Friend _selectableText As Boolean = True
    <Category("选择"), Description("是否允许选中消息文字"), DefaultValue(True)>
    Public Property SelectableText As Boolean
        Get
            Return _selectableText
        End Get
        Set(value As Boolean)
            _selectableText = value
            If Not value Then ClearSelection()
        End Set
    End Property

    <Category("渲染"), Description("助手消息是否按 Markdown 渲染"), DefaultValue(True)>
    Public Property EnableMarkdownForAssistant As Boolean
        Get
            Return _enableMarkdownForAssistant
        End Get
        Set(value As Boolean)
            If _enableMarkdownForAssistant <> value Then
                _enableMarkdownForAssistant = value
                InvalidateMarkdownRenderers()
            End If
        End Set
    End Property

    <Category("渲染"), Description("卡片消息固定按普通文本渲染"), DefaultValue(False)>
    <Browsable(False), EditorBrowsable(EditorBrowsableState.Never)>
    Public Property EnableMarkdownForCard As Boolean
        Get
            Return False
        End Get
        Set(value As Boolean)
        End Set
    End Property

    <Category("渲染"), Description("用户消息固定按普通文本渲染"), DefaultValue(False)>
    <Browsable(False), EditorBrowsable(EditorBrowsableState.Never)>
    Public Property EnableMarkdownForUser As Boolean
        Get
            Return False
        End Get
        Set(value As Boolean)
        End Set
    End Property

    <Category("数据"), Description("AgentRoom 内部 Markdown 解析器"), Browsable(False),
     DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Property MarkdownParser As MarkdownViewerCore.MarkdownParser
        Get
            Return _markdownParser
        End Get
        Set(value As MarkdownViewerCore.MarkdownParser)
            If Not Object.ReferenceEquals(_markdownParser, value) Then
                _markdownParser = value
                InvalidateMarkdownRenderers()
            End If
        End Set
    End Property

    <Category("行为"), Description("Markdown 图片相对路径的基准目录"), DefaultValue(GetType(String), "")>
    Public Property MarkdownBasePath As String
        Get
            Return _markdownBasePath
        End Get
        Set(value As String)
            If _markdownBasePath <> value Then
                _markdownBasePath = value
                InvalidateMarkdownRenderers()
            End If
        End Set
    End Property

    Friend _markdownHeadingColor As Color = MarkdownViewerCore.DefaultMarkdownHeadingColor
    <Category("外观"), Description("Markdown 标题颜色"), DefaultValue(GetType(Color), "Silver")>
    Public Property HeadingColor As Color
        Get
            Return _markdownHeadingColor
        End Get
        Set(value As Color)
            SetMarkdownStyleValue(_markdownHeadingColor, value)
        End Set
    End Property

    Friend _markdownHeadingSeparatorColor As Color = MarkdownViewerCore.DefaultMarkdownHeadingSeparatorColor
    <Category("外观"), Description("Markdown H1/H2 标题下方分隔线颜色"), DefaultValue(GetType(Color), "80, 220, 220, 220")>
    Public Property HeadingSeparatorColor As Color
        Get
            Return _markdownHeadingSeparatorColor
        End Get
        Set(value As Color)
            SetMarkdownStyleValue(_markdownHeadingSeparatorColor, value)
        End Set
    End Property

    Friend _markdownHeadingSeparatorThickness As Integer = MarkdownViewerCore.DefaultMarkdownHeadingSeparatorThickness
    <Category("布局"), Description("Markdown H1/H2 标题下方分隔线粗细"), DefaultValue(2)>
    Public Property HeadingSeparatorThickness As Integer
        Get
            Return _markdownHeadingSeparatorThickness
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownHeadingSeparatorThickness, Math.Max(0, value))
        End Set
    End Property

    Friend _markdownHeadingSeparatorGap As Integer = MarkdownViewerCore.DefaultMarkdownHeadingSeparatorGap
    <Category("布局"), Description("Markdown H1/H2 标题文字与分隔线之间的间距"), DefaultValue(4)>
    Public Property HeadingSeparatorGap As Integer
        Get
            Return _markdownHeadingSeparatorGap
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownHeadingSeparatorGap, Math.Max(0, value))
        End Set
    End Property

    Friend _markdownBoldColor As Color = MarkdownViewerCore.DefaultMarkdownBoldColor
    <Category("外观"), Description("Markdown 粗体颜色。Empty 时跟随当前文本颜色"), DefaultValue(GetType(Color), "")>
    Public Property BoldColor As Color
        Get
            Return _markdownBoldColor
        End Get
        Set(value As Color)
            SetMarkdownStyleValue(_markdownBoldColor, value)
        End Set
    End Property

    Friend _markdownItalicColor As Color = MarkdownViewerCore.DefaultMarkdownItalicColor
    <Category("外观"), Description("Markdown 斜体颜色。Empty 时跟随当前文本颜色"), DefaultValue(GetType(Color), "")>
    Public Property ItalicColor As Color
        Get
            Return _markdownItalicColor
        End Get
        Set(value As Color)
            SetMarkdownStyleValue(_markdownItalicColor, value)
        End Set
    End Property

    Friend _markdownInlineCodeColor As Color = MarkdownViewerCore.DefaultMarkdownInlineCodeColor
    <Category("外观"), Description("Markdown 行内代码文字颜色"), DefaultValue(GetType(Color), "206, 145, 120")>
    Public Property InlineCodeColor As Color
        Get
            Return _markdownInlineCodeColor
        End Get
        Set(value As Color)
            SetMarkdownStyleValue(_markdownInlineCodeColor, value)
        End Set
    End Property

    Friend _markdownInlineCodeBackColor As Color = MarkdownViewerCore.DefaultMarkdownCodeBackColor
    Friend _markdownCodeBlockBackColor As Color = MarkdownViewerCore.DefaultMarkdownCodeBackColor
    <Category("外观"), Description("Markdown 行内代码 / 代码块背景颜色。Empty 时自动跟随当前气泡/卡片背景"), DefaultValue(GetType(Color), "120, 0, 0, 0")>
    Public Property CodeBackColor As Color
        Get
            Return _markdownCodeBlockBackColor
        End Get
        Set(value As Color)
            If _markdownInlineCodeBackColor <> value OrElse _markdownCodeBlockBackColor <> value Then
                _markdownInlineCodeBackColor = value
                _markdownCodeBlockBackColor = value
                InvalidateMarkdownRenderers()
            End If
        End Set
    End Property

    <Category("外观"), Description("Markdown 行内代码背景颜色。Empty 时自动跟随当前气泡/卡片背景"), DefaultValue(GetType(Color), "120, 0, 0, 0")>
    Public Property InlineCodeBackColor As Color
        Get
            Return _markdownInlineCodeBackColor
        End Get
        Set(value As Color)
            SetMarkdownStyleValue(_markdownInlineCodeBackColor, value)
        End Set
    End Property

    <Category("外观"), Description("Markdown 代码块背景颜色。Empty 时自动跟随当前气泡/卡片背景"), DefaultValue(GetType(Color), "120, 0, 0, 0")>
    Public Property CodeBlockBackColor As Color
        Get
            Return _markdownCodeBlockBackColor
        End Get
        Set(value As Color)
            SetMarkdownStyleValue(_markdownCodeBlockBackColor, value)
        End Set
    End Property

    Friend _markdownCodeBlockForeColor As Color = MarkdownViewerCore.DefaultMarkdownCodeBlockForeColor
    <Category("外观"), Description("Markdown 代码块文字颜色"), DefaultValue(GetType(Color), "Silver")>
    Public Property CodeBlockForeColor As Color
        Get
            Return _markdownCodeBlockForeColor
        End Get
        Set(value As Color)
            SetMarkdownStyleValue(_markdownCodeBlockForeColor, value)
        End Set
    End Property

    Friend _markdownInlineCodePadding As Padding = MarkdownViewerCore.DefaultMarkdownInlineCodePadding
    <Category("布局"), Description("Markdown 行内代码内边距"), DefaultValue(GetType(Padding), "5, 3, 5, 3")>
    Public Property InlineCodePadding As Padding
        Get
            Return _markdownInlineCodePadding
        End Get
        Set(value As Padding)
            SetMarkdownStyleValue(_markdownInlineCodePadding, value)
        End Set
    End Property

    Friend _markdownInlineCodeRadius As Integer = MarkdownViewerCore.DefaultMarkdownInlineCodeRadius
    <Category("布局"), Description("Markdown 行内代码圆角半径"), DefaultValue(3)>
    Public Property InlineCodeRadius As Integer
        Get
            Return _markdownInlineCodeRadius
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownInlineCodeRadius, Math.Max(0, value))
        End Set
    End Property

    Friend _markdownCodeBlockPadding As Padding = MarkdownViewerCore.DefaultMarkdownCodeBlockPadding
    <Category("布局"), Description("Markdown 代码块内边距"), DefaultValue(GetType(Padding), "7, 5, 7, 5")>
    Public Property CodeBlockPadding As Padding
        Get
            Return _markdownCodeBlockPadding
        End Get
        Set(value As Padding)
            SetMarkdownStyleValue(_markdownCodeBlockPadding, value)
        End Set
    End Property

    Friend _markdownCodeFont As Font = Nothing
    <Category("文本"), Description("Markdown 代码字体；Nothing 时代码块使用 Consolas，行内代码继承当前文本字体"), Browsable(True),
     DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Property CodeFont As Font
        Get
            Return _markdownCodeFont
        End Get
        Set(value As Font)
            SetMarkdownStyleValue(_markdownCodeFont, value)
        End Set
    End Property

    Friend _markdownBlockSpacing As Integer = MarkdownViewerCore.DefaultMarkdownBlockSpacing
    <Category("布局"), Description("Markdown 段落间距"), DefaultValue(20)>
    Public Property BlockSpacing As Integer
        Get
            Return _markdownBlockSpacing
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownBlockSpacing, Math.Max(0, value))
        End Set
    End Property

    Friend _markdownInlineLineSpacing As Integer = MarkdownViewerCore.DefaultMarkdownInlineLineSpacing
    <Category("布局"), Description("Markdown 自动换行后的行内行距"), DefaultValue(4)>
    Public Property InlineLineSpacing As Integer
        Get
            Return _markdownInlineLineSpacing
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownInlineLineSpacing, Math.Max(0, value))
        End Set
    End Property

    Friend _markdownTableCellPadding As Integer = MarkdownViewerCore.DefaultMarkdownTableCellPadding
    <Category("布局"), Description("Markdown 表格单元格内边距"), DefaultValue(7)>
    Public Property TableCellPadding As Integer
        Get
            Return _markdownTableCellPadding
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownTableCellPadding, Math.Max(0, value))
        End Set
    End Property

    Friend _markdownTableBorderThickness As Integer = MarkdownViewerCore.DefaultMarkdownTableBorderThickness
    <Category("布局"), Description("Markdown 表格边框粗细"), DefaultValue(1)>
    Public Property TableBorderThickness As Integer
        Get
            Return _markdownTableBorderThickness
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownTableBorderThickness, Math.Max(1, value))
        End Set
    End Property

    Friend _markdownTableBorderColor As Color = MarkdownViewerCore.DefaultMarkdownTableBorderColor
    <Category("外观"), Description("Markdown 表格边框颜色。Empty 时自动跟随当前气泡/卡片背景"), DefaultValue(GetType(Color), "80, 220, 220, 220")>
    Public Property TableBorderColor As Color
        Get
            Return _markdownTableBorderColor
        End Get
        Set(value As Color)
            SetMarkdownStyleValue(_markdownTableBorderColor, value)
        End Set
    End Property

    Friend _markdownTableHeaderBackColor As Color = MarkdownViewerCore.DefaultMarkdownTableHeaderBackColor
    <Category("外观"), Description("Markdown 表头背景颜色。Empty 时自动跟随当前气泡/卡片背景"), DefaultValue(GetType(Color), "40, 220, 220, 220")>
    Public Property TableHeaderBackColor As Color
        Get
            Return _markdownTableHeaderBackColor
        End Get
        Set(value As Color)
            SetMarkdownStyleValue(_markdownTableHeaderBackColor, value)
        End Set
    End Property

    Friend _markdownBlockQuoteBarColor As Color = MarkdownViewerCore.DefaultMarkdownBlockQuoteBarColor
    <Category("外观"), Description("Markdown 引用块竖条颜色"), DefaultValue(GetType(Color), "80, 220, 220, 220")>
    Public Property BlockQuoteBarColor As Color
        Get
            Return _markdownBlockQuoteBarColor
        End Get
        Set(value As Color)
            SetMarkdownStyleValue(_markdownBlockQuoteBarColor, value)
        End Set
    End Property

    Friend _markdownBlockQuoteForeColor As Color = MarkdownViewerCore.DefaultMarkdownBlockQuoteForeColor
    <Category("外观"), Description("Markdown 引用块文字颜色"), DefaultValue(GetType(Color), "100, 255, 255, 255")>
    Public Property BlockQuoteForeColor As Color
        Get
            Return _markdownBlockQuoteForeColor
        End Get
        Set(value As Color)
            SetMarkdownStyleValue(_markdownBlockQuoteForeColor, value)
        End Set
    End Property

    Friend _markdownBlockQuoteIndent As Integer = MarkdownViewerCore.DefaultMarkdownBlockQuoteIndent
    <Category("布局"), Description("Markdown 引用块文字缩进"), DefaultValue(16)>
    Public Property BlockQuoteIndent As Integer
        Get
            Return _markdownBlockQuoteIndent
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownBlockQuoteIndent, Math.Max(0, value))
        End Set
    End Property

    Friend _markdownBlockQuoteBarOffset As Integer = MarkdownViewerCore.DefaultMarkdownBlockQuoteBarOffset
    <Category("布局"), Description("Markdown 引用块竖条偏移"), DefaultValue(4)>
    Public Property BlockQuoteBarOffset As Integer
        Get
            Return _markdownBlockQuoteBarOffset
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownBlockQuoteBarOffset, Math.Max(0, value))
        End Set
    End Property

    Friend _markdownBlockQuoteBarWidth As Integer = MarkdownViewerCore.DefaultMarkdownBlockQuoteBarWidth
    <Category("布局"), Description("Markdown 引用块竖条宽度"), DefaultValue(3)>
    Public Property BlockQuoteBarWidth As Integer
        Get
            Return _markdownBlockQuoteBarWidth
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownBlockQuoteBarWidth, Math.Max(1, value))
        End Set
    End Property

    Friend _markdownUnorderedListIndent As Integer = MarkdownViewerCore.DefaultMarkdownUnorderedListIndent
    <Category("布局"), Description("Markdown 无序列表文字缩进"), DefaultValue(20)>
    Public Property UnorderedListIndent As Integer
        Get
            Return _markdownUnorderedListIndent
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownUnorderedListIndent, Math.Max(0, value))
        End Set
    End Property

    Friend _markdownOrderedListIndent As Integer = MarkdownViewerCore.DefaultMarkdownOrderedListIndent
    <Category("布局"), Description("Markdown 有序列表文字缩进"), DefaultValue(24)>
    Public Property OrderedListIndent As Integer
        Get
            Return _markdownOrderedListIndent
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownOrderedListIndent, Math.Max(0, value))
        End Set
    End Property

    Friend _markdownBulletRadius As Integer = MarkdownViewerCore.DefaultMarkdownBulletRadius
    <Category("布局"), Description("Markdown 无序列表圆点半径"), DefaultValue(3)>
    Public Property BulletRadius As Integer
        Get
            Return _markdownBulletRadius
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownBulletRadius, Math.Max(1, value))
        End Set
    End Property

    Friend _markdownBulletOffsetX As Integer = MarkdownViewerCore.DefaultMarkdownBulletOffsetX
    <Category("布局"), Description("Markdown 无序列表圆点 X 偏移"), DefaultValue(6)>
    Public Property BulletOffsetX As Integer
        Get
            Return _markdownBulletOffsetX
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownBulletOffsetX, Math.Max(0, value))
        End Set
    End Property

    Friend _markdownBulletOffsetY As Integer = MarkdownViewerCore.DefaultMarkdownBulletOffsetY
    <Category("布局"), Description("Markdown 无序列表圆点 Y 偏移"), DefaultValue(-2)>
    Public Property BulletOffsetY As Integer
        Get
            Return _markdownBulletOffsetY
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownBulletOffsetY, value)
        End Set
    End Property

    Friend _markdownOrderedListMarkerWidth As Integer = MarkdownViewerCore.DefaultMarkdownOrderedListMarkerWidth
    <Category("布局"), Description("Markdown 有序列表序号标记宽度"), DefaultValue(22)>
    Public Property OrderedListMarkerWidth As Integer
        Get
            Return _markdownOrderedListMarkerWidth
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownOrderedListMarkerWidth, Math.Max(1, value))
        End Set
    End Property

    Friend _markdownAlertNoteColor As Color = MarkdownViewerCore.DefaultMarkdownAlertNoteColor
    <Category("外观"), Description("Markdown [!NOTE] 提示块颜色"), DefaultValue(GetType(Color), "83, 155, 245")>
    Public Property AlertNoteColor As Color
        Get
            Return _markdownAlertNoteColor
        End Get
        Set(value As Color)
            SetMarkdownStyleValue(_markdownAlertNoteColor, value)
        End Set
    End Property

    Friend _markdownAlertTipColor As Color = MarkdownViewerCore.DefaultMarkdownAlertTipColor
    <Category("外观"), Description("Markdown [!TIP] 提示块颜色"), DefaultValue(GetType(Color), "87, 171, 90")>
    Public Property AlertTipColor As Color
        Get
            Return _markdownAlertTipColor
        End Get
        Set(value As Color)
            SetMarkdownStyleValue(_markdownAlertTipColor, value)
        End Set
    End Property

    Friend _markdownAlertImportantColor As Color = MarkdownViewerCore.DefaultMarkdownAlertImportantColor
    <Category("外观"), Description("Markdown [!IMPORTANT] 提示块颜色"), DefaultValue(GetType(Color), "152, 110, 226")>
    Public Property AlertImportantColor As Color
        Get
            Return _markdownAlertImportantColor
        End Get
        Set(value As Color)
            SetMarkdownStyleValue(_markdownAlertImportantColor, value)
        End Set
    End Property

    Friend _markdownAlertWarningColor As Color = MarkdownViewerCore.DefaultMarkdownAlertWarningColor
    <Category("外观"), Description("Markdown [!WARNING] 提示块颜色"), DefaultValue(GetType(Color), "198, 144, 38")>
    Public Property AlertWarningColor As Color
        Get
            Return _markdownAlertWarningColor
        End Get
        Set(value As Color)
            SetMarkdownStyleValue(_markdownAlertWarningColor, value)
        End Set
    End Property

    Friend _markdownAlertCautionColor As Color = MarkdownViewerCore.DefaultMarkdownAlertCautionColor
    <Category("外观"), Description("Markdown [!CAUTION] 提示块颜色"), DefaultValue(GetType(Color), "229, 83, 75")>
    Public Property AlertCautionColor As Color
        Get
            Return _markdownAlertCautionColor
        End Get
        Set(value As Color)
            SetMarkdownStyleValue(_markdownAlertCautionColor, value)
        End Set
    End Property

    Friend _markdownHorizontalRuleColor As Color = MarkdownViewerCore.DefaultMarkdownHorizontalRuleColor
    <Category("外观"), Description("Markdown 分隔线颜色"), DefaultValue(GetType(Color), "60, 60, 60")>
    Public Property HorizontalRuleColor As Color
        Get
            Return _markdownHorizontalRuleColor
        End Get
        Set(value As Color)
            SetMarkdownStyleValue(_markdownHorizontalRuleColor, value)
        End Set
    End Property

    Friend _markdownHorizontalRuleThickness As Integer = MarkdownViewerCore.DefaultMarkdownHorizontalRuleThickness
    <Category("布局"), Description("Markdown 分隔线粗细"), DefaultValue(1)>
    Public Property HorizontalRuleThickness As Integer
        Get
            Return _markdownHorizontalRuleThickness
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownHorizontalRuleThickness, Math.Max(1, value))
        End Set
    End Property

    Friend _markdownHorizontalRulePadding As Integer = MarkdownViewerCore.DefaultMarkdownHorizontalRulePadding
    <Category("布局"), Description("Markdown 分隔线上下内边距"), DefaultValue(4)>
    Public Property HorizontalRulePadding As Integer
        Get
            Return _markdownHorizontalRulePadding
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownHorizontalRulePadding, Math.Max(0, value))
        End Set
    End Property

    Friend _markdownHorizontalRuleInset As Integer = MarkdownViewerCore.DefaultMarkdownHorizontalRuleInset
    <Category("布局"), Description("Markdown 分隔线水平缩进"), DefaultValue(4)>
    Public Property HorizontalRuleInset As Integer
        Get
            Return _markdownHorizontalRuleInset
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownHorizontalRuleInset, Math.Max(0, value))
        End Set
    End Property

    Friend _markdownImagePlaceholderBorderColor As Color = MarkdownViewerCore.DefaultMarkdownImagePlaceholderBorderColor
    <Category("外观"), Description("Markdown 图片占位边框颜色"), DefaultValue(GetType(Color), "40, 220, 220, 220")>
    Public Property ImagePlaceholderBorderColor As Color
        Get
            Return _markdownImagePlaceholderBorderColor
        End Get
        Set(value As Color)
            SetMarkdownStyleValue(_markdownImagePlaceholderBorderColor, value)
        End Set
    End Property

    Friend _markdownImagePlaceholderTextColor As Color = MarkdownViewerCore.DefaultMarkdownImagePlaceholderTextColor
    <Category("外观"), Description("Markdown 图片占位文字颜色"), DefaultValue(GetType(Color), "80, 220, 220, 220")>
    Public Property ImagePlaceholderTextColor As Color
        Get
            Return _markdownImagePlaceholderTextColor
        End Get
        Set(value As Color)
            SetMarkdownStyleValue(_markdownImagePlaceholderTextColor, value)
        End Set
    End Property

    Friend _markdownImagePlaceholderWidth As Integer = MarkdownViewerCore.DefaultMarkdownImagePlaceholderWidth
    <Category("布局"), Description("Markdown 图片占位宽度"), DefaultValue(300)>
    Public Property ImagePlaceholderWidth As Integer
        Get
            Return _markdownImagePlaceholderWidth
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownImagePlaceholderWidth, Math.Max(1, value))
        End Set
    End Property

    Friend _markdownImagePlaceholderHeightLines As Integer = MarkdownViewerCore.DefaultMarkdownImagePlaceholderHeightLines
    <Category("布局"), Description("Markdown 图片占位高度行数"), DefaultValue(2)>
    Public Property ImagePlaceholderHeightLines As Integer
        Get
            Return _markdownImagePlaceholderHeightLines
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownImagePlaceholderHeightLines, Math.Max(1, value))
        End Set
    End Property

    Friend _markdownStrikethroughColor As Color = MarkdownViewerCore.DefaultMarkdownStrikethroughColor
    <Category("外观"), Description("Markdown 删除线颜色"), DefaultValue(GetType(Color), "Gray")>
    Public Property StrikethroughColor As Color
        Get
            Return _markdownStrikethroughColor
        End Get
        Set(value As Color)
            SetMarkdownStyleValue(_markdownStrikethroughColor, value)
        End Set
    End Property

    Friend _markdownStrikethroughThickness As Integer = MarkdownViewerCore.DefaultMarkdownStrikethroughThickness
    <Category("布局"), Description("Markdown 删除线粗细"), DefaultValue(1)>
    Public Property StrikethroughThickness As Integer
        Get
            Return _markdownStrikethroughThickness
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownStrikethroughThickness, Math.Max(1, value))
        End Set
    End Property

    Public Event LinkClicked As EventHandler(Of LinkClickedEventArgs)

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public ReadOnly Property LastRenderMilliseconds As Double
        Get
            Return _lastRenderMilliseconds
        End Get
    End Property

    Friend _markdownCodeIndentSize As Integer = MarkdownViewerCore.DefaultMarkdownCodeIndentSize
    <Category("布局"), Description("启用代码语法高亮时每个语法缩进层级使用的空格数"), DefaultValue(4)>
    Public Property CodeIndentSize As Integer
        Get
            Return _markdownCodeIndentSize
        End Get
        Set(value As Integer)
            SetMarkdownStyleValue(_markdownCodeIndentSize, Math.Max(0, value))
        End Set
    End Property

    <Category("行为"), Description("Markdown 代码块自定义语法高亮器。Nothing 时按围栏语言使用内置高亮器"), Browsable(False),
     DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Property CodeSyntaxHighlighter As ICodeSyntaxHighlighter
        Get
            Return _markdownCodeSyntaxHighlighter
        End Get
        Set(value As ICodeSyntaxHighlighter)
            If Not Object.ReferenceEquals(_markdownCodeSyntaxHighlighter, value) Then
                _markdownCodeSyntaxHighlighter = value
                InvalidateMarkdownRenderers()
            End If
        End Set
    End Property

    <Category("文本"), Description("沿用 ModernTextBox 的自定义语法高亮器接口"), Browsable(False),
     DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Property TextBoxSyntaxHighlighter As ModernTextBox.ISyntaxHighlighter
        Get
            Return _markdownTextBoxSyntaxHighlighter
        End Get
        Set(value As ModernTextBox.ISyntaxHighlighter)
            If Not Object.ReferenceEquals(_markdownTextBoxSyntaxHighlighter, value) Then
                _markdownTextBoxSyntaxHighlighter = value
                InvalidateMarkdownRenderers()
            End If
        End Set
    End Property

    Friend _assistantPadding As New Padding(0, 4, 0, 4)
    <Category("布局"), Description("无气泡助手正文内边距"), DefaultValue(GetType(Padding), "0, 4, 0, 4")>
    Public Property AssistantPadding As Padding
        Get
            Return _assistantPadding
        End Get
        Set(value As Padding)
            If _assistantPadding = value Then Return
            _assistantPadding = value
            InvalidateAllItemsLayout()
            RequestGpuRender()
        End Set
    End Property

    Friend _activityHorizontalMargin As Integer = 20
    <Category("布局"), Description("轮次过程内容两侧的额外边距（逻辑像素，会自动适配 DPI）"), DefaultValue(20)>
    Public Property ActivityHorizontalMargin As Integer
        Get
            Return _activityHorizontalMargin
        End Get
        Set(value As Integer)
            SetValue(_activityHorizontalMargin, Math.Max(0, value))
        End Set
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden), EditorBrowsable(EditorBrowsableState.Never), Obsolete("请使用 ActivityHorizontalMargin。")>
    Public Property ActivityIndent As Integer
        Get
            Return ActivityHorizontalMargin
        End Get
        Set(value As Integer)
            ActivityHorizontalMargin = value
        End Set
    End Property

    Friend _turnHeaderHeight As Integer = 30
    <Category("布局"), Description("轮次折叠标题高度"), DefaultValue(30)>
    Public Property TurnHeaderHeight As Integer
        Get
            Return _turnHeaderHeight
        End Get
        Set(value As Integer)
            SetValue(_turnHeaderHeight, Math.Max(22, value))
        End Set
    End Property

    Friend _toolHeaderHeight As Integer = 34
    <Category("布局"), Description("工具调用折叠标题高度"), DefaultValue(34)>
    Public Property ToolHeaderHeight As Integer
        Get
            Return _toolHeaderHeight
        End Get
        Set(value As Integer)
            SetValue(_toolHeaderHeight, Math.Max(24, value))
        End Set
    End Property

    Friend _toolCallExpandedMaxHeight As Integer = 500
    <Category("布局"), Description("工具调用展开后的最大总高度；0 表示不限制（逻辑像素，会自动适配 DPI）"), DefaultValue(500)>
    Public Property ToolCallExpandedMaxHeight As Integer
        Get
            Return _toolCallExpandedMaxHeight
        End Get
        Set(value As Integer)
            SetValue(_toolCallExpandedMaxHeight, Math.Max(0, value))
        End Set
    End Property

    Friend _toolCallCopyText As String = "Copy"
    <Category("文本"), Description("工具调用复制按钮显示的文本"), DefaultValue("Copy")>
    Public Property ToolCallCopyText As String
        Get
            Return _toolCallCopyText
        End Get
        Set(value As String)
            SetValue(_toolCallCopyText, If(value, ""))
        End Set
    End Property

    Friend _toolCallCopyHoverBackColor As Color = Color.FromArgb(40, 255, 255, 255)
    <Category("外观"), Description("工具调用复制按钮的鼠标悬停填充色"), DefaultValue(GetType(Color), "40, 255, 255, 255")>
    Public Property ToolCallCopyHoverBackColor As Color
        Get
            Return _toolCallCopyHoverBackColor
        End Get
        Set(value As Color)
            SetValue(_toolCallCopyHoverBackColor, value)
        End Set
    End Property

    Friend _toolCallCopyCornerRadius As Integer = 4
    <Category("布局"), Description("工具调用复制按钮悬停背景的圆角半径（逻辑像素，会自动适配 DPI）"), DefaultValue(4)>
    Public Property ToolCallCopyCornerRadius As Integer
        Get
            Return _toolCallCopyCornerRadius
        End Get
        Set(value As Integer)
            SetValue(_toolCallCopyCornerRadius, Math.Max(0, value))
        End Set
    End Property

    Friend _toolCallCopyPadding As New Padding(8, 4, 8, 4)
    <Category("布局"), Description("工具调用复制按钮文本的内部留白（逻辑像素，会自动适配 DPI）"), DefaultValue(GetType(Padding), "8, 4, 8, 4")>
    Public Property ToolCallCopyPadding As Padding
        Get
            Return _toolCallCopyPadding
        End Get
        Set(value As Padding)
            Dim normalized As New Padding(Math.Max(0, value.Left),
                                          Math.Max(0, value.Top),
                                          Math.Max(0, value.Right),
                                          Math.Max(0, value.Bottom))
            SetValue(_toolCallCopyPadding, normalized)
        End Set
    End Property

    Friend _turnHeaderForeColor As Color = Color.FromArgb(170, 190, 190, 190)
    <Category("外观"), Description("轮次折叠标题颜色"), DefaultValue(GetType(Color), "170, 190, 190, 190")>
    Public Property TurnHeaderForeColor As Color
        Get
            Return _turnHeaderForeColor
        End Get
        Set(value As Color)
            SetValue(_turnHeaderForeColor, value)
        End Set
    End Property

    Friend _activityForeColor As Color = Color.FromArgb(205, 205, 205)
    <Category("外观"), Description("轮次过程段落颜色"), DefaultValue(GetType(Color), "205, 205, 205")>
    Public Property ActivityForeColor As Color
        Get
            Return _activityForeColor
        End Get
        Set(value As Color)
            SetValue(_activityForeColor, value)
        End Set
    End Property

    Friend _activityGuideColor As Color = Color.Transparent
    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden), EditorBrowsable(EditorBrowsableState.Never), Obsolete("轮次过程引导线已移除。")>
    Public Property ActivityGuideColor As Color
        Get
            Return _activityGuideColor
        End Get
        Set(value As Color)
            SetValue(_activityGuideColor, value)
        End Set
    End Property

    Friend _toolCallBackColor As Color = Color.FromArgb(30, 220, 220, 220)
    <Category("外观"), Description("工具调用折叠块背景颜色"), DefaultValue(GetType(Color), "30, 220, 220, 220")>
    Public Property ToolCallBackColor As Color
        Get
            Return _toolCallBackColor
        End Get
        Set(value As Color)
            SetValue(_toolCallBackColor, value)
        End Set
    End Property

    Friend _toolCallBorderColor As Color = Color.FromArgb(64, 220, 220, 220)
    <Category("外观"), Description("工具调用折叠块边框颜色"), DefaultValue(GetType(Color), "64, 220, 220, 220")>
    Public Property ToolCallBorderColor As Color
        Get
            Return _toolCallBorderColor
        End Get
        Set(value As Color)
            SetValue(_toolCallBorderColor, value)
        End Set
    End Property

    Friend _toolCallForeColor As Color = Color.FromArgb(220, 220, 220)
    <Category("外观"), Description("工具调用标题颜色"), DefaultValue(GetType(Color), "220, 220, 220")>
    Public Property ToolCallForeColor As Color
        Get
            Return _toolCallForeColor
        End Get
        Set(value As Color)
            SetValue(_toolCallForeColor, value)
        End Set
    End Property

    Friend _toolCallDetailForeColor As Color = Color.FromArgb(180, 190, 190, 190)
    <Category("外观"), Description("工具调用详情颜色"), DefaultValue(GetType(Color), "180, 190, 190, 190")>
    Public Property ToolCallDetailForeColor As Color
        Get
            Return _toolCallDetailForeColor
        End Get
        Set(value As Color)
            SetValue(_toolCallDetailForeColor, value)
        End Set
    End Property

    Friend _agentErrorColor As Color = Color.FromArgb(235, 110, 100)
    <Category("外观"), Description("工具或轮次错误状态颜色"), DefaultValue(GetType(Color), "235, 110, 100")>
    Public Property AgentErrorColor As Color
        Get
            Return _agentErrorColor
        End Get
        Set(value As Color)
            SetValue(_agentErrorColor, value)
        End Set
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public ReadOnly Property MaxRenderMilliseconds As Double
        Get
            Return _maxRenderMilliseconds
        End Get
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public ReadOnly Property MaxLayoutMilliseconds As Double
        Get
            Return _maxLayoutMilliseconds
        End Get
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public ReadOnly Property MaxShapeDrawMilliseconds As Double
        Get
            Return _maxShapeDrawMilliseconds
        End Get
    End Property

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public ReadOnly Property MaxMarkdownDrawMilliseconds As Double
        Get
            Return _maxMarkdownDrawMilliseconds
        End Get
    End Property
#End Region
#Region "公共 API"
    ''' <summary>清空所有消息并重置滚动/选区。</summary>
    Public Sub Clear()
        _smoothScrollAnimator.StopAnimation()
        ClearSelection()
        _streamLayoutTimer.Stop()
        _streamIdleTimer.Stop()
        _followLatestPending = False
        _dirtyStreamItems.Clear()
        _activeStreamItems.Clear()
        _items.Clear()
        _滚动偏移 = 0
        _pinnedToBottom = True
        _itemLayoutTops.Clear()
        _layoutAreaWidth = -1
        MarkContentLayoutDirty(0)
        RequestGpuRender()
    End Sub

    ''' <summary>添加一条用户消息。</summary>
    Public Function AddUserMessage(text As String) As ChatItem
        Return AddItem(ChatItemKind.UserMessage, text)
    End Function

    ''' <summary>添加一条助手消息。</summary>
    Public Function AddAssistantMessage(text As String) As ChatItem
        Return AddItem(ChatItemKind.AssistantMessage, text)
    End Function

    ''' <summary>添加一轮可折叠的 Agent 工作记录标题。</summary>
    Public Function AddTurnHeader(turnId As String, title As String, Optional expanded As Boolean = False) As ChatItem
        Dim it = AddItem(ChatItemKind.TurnHeader, "")
        it.Key = If(turnId, "")
        it.Title = If(title, "")
        it.IsExpanded = expanded
        SynchronizeTurnVisibility(it.Key, expanded)
        Return it
    End Function

    ''' <summary>添加一段属于指定轮次的过程说明。</summary>
    Public Function AddAssistantActivity(turnId As String, text As String, Optional key As String = "") As ChatItem
        Dim it = AddItem(ChatItemKind.AssistantActivity, text)
        it.Key = If(key, "")
        it.ParentTurnId = If(turnId, "")
        SynchronizeItemVisibility(it)
        Return it
    End Function

    ''' <summary>添加一项可独立展开的工具调用。text 用于承载参数与结果详情。</summary>
    Public Function AddToolCall(turnId As String,
                                title As String,
                                text As String,
                                Optional key As String = "",
                                Optional expanded As Boolean = False,
                                Optional running As Boolean = False,
                                Optional isError As Boolean = False) As ChatItem
        Dim it = AddItem(ChatItemKind.ToolCall, text)
        it.Key = If(key, "")
        it.Title = If(title, "")
        it.ParentTurnId = If(turnId, "")
        it.IsExpanded = expanded
        it.IsRunning = running
        it.IsError = isError
        SynchronizeItemVisibility(it)
        Return it
    End Function

    ''' <summary>添加一张卡片消息（占满气泡区，无气泡尾）。</summary>
    Public Function AddCard(text As String) As ChatItem
        Return AddItem(ChatItemKind.Card, text)
    End Function

    ''' <summary>移动现有消息且保留其布局、Markdown 渲染器和流式解析状态。</summary>
    Public Sub MoveItem(item As ChatItem, targetIndex As Integer)
        If item Is Nothing OrElse item.OwnerRoom IsNot Me Then Return
        _items.MovePreservingRenderer(item, targetIndex)
    End Sub

    Private Function AddItem(kind As ChatItemKind, text As String) As ChatItem
        Dim usesMarkdown = kind = ChatItemKind.AssistantMessage OrElse kind = ChatItemKind.AssistantActivity
        Dim normalizedText = If(text, "")
        If usesMarkdown AndAlso _enableMarkdownForAssistant Then
            normalizedText = StripThinkingMarkup(normalizedText)
        End If
        Dim it As New ChatItem(kind, normalizedText, scanLinks:=Not (usesMarkdown AndAlso _enableMarkdownForAssistant))
        _items.Add(it)
        Return it
    End Function

    ''' <summary>按宿主提供的稳定标识查找条目。</summary>
    Public Function FindItem(key As String) As ChatItem
        If String.IsNullOrEmpty(key) Then Return Nothing
        Return _items.FirstOrDefault(Function(x) x IsNot Nothing AndAlso String.Equals(x.Key, key, StringComparison.Ordinal))
    End Function

    ''' <summary>设置整个轮次过程是否展开；最终助手消息不属于过程，因此始终可见。</summary>
    Public Sub SetTurnExpanded(turnId As String, expanded As Boolean)
        If String.IsNullOrEmpty(turnId) Then Return
        Dim header = FindItem(turnId)
        If header IsNot Nothing AndAlso header.Kind = ChatItemKind.TurnHeader Then
            header.IsExpanded = expanded
        Else
            SynchronizeTurnVisibility(turnId, expanded)
        End If
    End Sub

    ''' <summary>向最后一条消息追加文本（用于流式输出）。若没有任何消息，则新建一条助手消息。</summary>
    Public Sub AppendToLast(more As String)
        If String.IsNullOrEmpty(more) Then Return
        If _items.Count = 0 Then
            Dim unused As ChatItem = AddAssistantMessage(more)
        Else
            AppendToItem(_items(_items.Count - 1), more)
        End If
    End Sub

    ''' <summary>向指定的现有消息追加文本，适用于消息后方还存在状态卡片的流式场景。</summary>
    Public Sub AppendToItem(item As ChatItem, more As String)
        If item Is Nothing OrElse item.OwnerRoom IsNot Me OrElse String.IsNullOrEmpty(more) Then Return
        If ShouldUseMarkdown(item) Then
            Dim chunk = item.ThinkingTextParser.Append(more)
            If String.IsNullOrEmpty(chunk.VisibleText) Then
                QueueStreamItemLayout(item)
                Return
            End If
            item.AppendTextInternal(chunk.VisibleText, rescanLinks:=False, markRelayout:=False)
            item.QueueMarkdownRendererAppend(chunk.VisibleText)
            QueueStreamItemLayout(item)
        Else
            item.AppendTextInternal(more, rescanLinks:=True)
            NotifyItemChanged(item)
        End If
    End Sub

    ''' <summary>滚动到底部。</summary>
    Public Sub ScrollToBottom()
        _smoothScrollAnimator.StopAnimation()
        _pinnedToBottom = True
        EnsureLayout()
        Dim viewH As Integer = ContentViewportHeight()
        _滚动偏移 = Math.Max(0, _contentHeight - viewH)
        RequestViewportRefresh()
    End Sub

    ''' <summary>当前是否位于底部。宿主可据此决定是否跟随增量输出。</summary>
    <Browsable(False)>
    Public ReadOnly Property IsPinnedToBottom As Boolean
        Get
            EnsureLayout()
            Return _pinnedToBottom
        End Get
    End Property

    ''' <summary>仅在用户原本位于底部时跟随最新内容，不会打断向上浏览。</summary>
    Public Sub FollowLatestIfPinned()
        If Not _autoScrollToBottom OrElse Not _pinnedToBottom Then
            _followLatestPending = False
            Return
        End If
        If _dirtyStreamItems.Count > 0 Then
            QueueFollowLatestIfPinned()
            Return
        End If
        _followLatestPending = False
        EnsureLayout()
        Dim viewH As Integer = ContentViewportHeight()
        SetScrollOffset(Math.Max(0, _contentHeight - viewH), animate:=_allowSmoothScroll)
    End Sub

    ''' <summary>将跟随底部请求合并到流式布局批处理，避免每个增量都同步重建布局。</summary>
    Public Sub QueueFollowLatestIfPinned()
        If Not _autoScrollToBottom OrElse Not _pinnedToBottom Then Return
        _followLatestPending = True
        If Not _streamLayoutTimer.Enabled Then _streamLayoutTimer.Start()
    End Sub

    ''' <summary>立即提交并最终化最后一条流式 Markdown 消息。</summary>
    Public Sub CompleteLastStreamingMessage()
        If _items.Count = 0 Then Return
        CompleteStreamingMessage(_items(_items.Count - 1))
    End Sub

    ''' <summary>立即提交并最终化指定的流式 Markdown 消息。</summary>
    Public Sub CompleteStreamingMessage(item As ChatItem)
        If item Is Nothing OrElse item.OwnerRoom IsNot Me Then Return
        _streamLayoutTimer.Stop()
        FlushPendingStreamItems()
        _activeStreamItems.Remove(item)
        If _activeStreamItems.Count = 0 Then _streamIdleTimer.Stop()
        CompleteStreamingItem(item)
        If _followLatestPending Then FollowLatestIfPinned()
    End Sub
#End Region

#Region "内部状态变更通知"
    Friend Sub NotifyItemChanged(item As ChatItem)
        If item Is Nothing Then Return
        item.NeedsRelayout = True
        MarkContentLayoutDirty(GetItemIndex(item))
        RequestViewportRefresh()
    End Sub

    Friend Sub SynchronizeItemVisibility(item As ChatItem)
        If item Is Nothing Then Return
        If String.IsNullOrEmpty(item.ParentTurnId) Then
            item.SetVisibleInternal(True)
        Else
            Dim header = _items.FirstOrDefault(
                Function(x) x IsNot Nothing AndAlso
                    x.Kind = ChatItemKind.TurnHeader AndAlso
                    String.Equals(x.Key, item.ParentTurnId, StringComparison.Ordinal))
            item.SetVisibleInternal(header Is Nothing OrElse header.IsExpanded)
        End If
        MarkContentLayoutDirty(Math.Max(0, GetItemIndex(item)))
        RequestViewportRefresh()
    End Sub

    Friend Sub OnItemExpansionChanged(item As ChatItem)
        If item Is Nothing Then Return
        If item.Kind = ChatItemKind.TurnHeader Then
            SynchronizeTurnVisibility(item.Key, item.IsExpanded)
        Else
            NotifyItemChanged(item)
        End If
    End Sub

    Private Sub SynchronizeTurnVisibility(turnId As String, expanded As Boolean)
        If String.IsNullOrEmpty(turnId) Then Return
        Dim firstChanged As Integer = Integer.MaxValue
        For i = 0 To _items.Count - 1
            Dim child = _items(i)
            If child Is Nothing OrElse Not String.Equals(child.ParentTurnId, turnId, StringComparison.Ordinal) Then Continue For
            If child.IsVisible <> expanded Then
                child.SetVisibleInternal(expanded)
                firstChanged = Math.Min(firstChanged, i)
            End If
        Next
        Dim headerIndex = _items.ToList().FindIndex(
            Function(x) x IsNot Nothing AndAlso x.Kind = ChatItemKind.TurnHeader AndAlso String.Equals(x.Key, turnId, StringComparison.Ordinal))
        If headerIndex >= 0 Then firstChanged = Math.Min(firstChanged, headerIndex)
        If firstChanged = Integer.MaxValue Then Return
        MarkContentLayoutDirty(firstChanged)
        RequestViewportRefresh()
    End Sub

    Private Sub QueueStreamItemLayout(item As ChatItem)
        If item Is Nothing OrElse item.OwnerRoom IsNot Me Then Return
        _dirtyStreamItems.Add(item)
        _activeStreamItems.Add(item)
        _lastStreamAppendTick = Environment.TickCount64
        Dim renderer = item.MarkdownRenderer
        _streamLayoutTimer.Interval = If(renderer IsNot Nothing AndAlso Not renderer.IsDisposed,
                                         renderer.RecommendedStreamBatchInterval,
                                         50)
        If _autoScrollToBottom AndAlso _pinnedToBottom Then _followLatestPending = True
        If Not _streamLayoutTimer.Enabled Then _streamLayoutTimer.Start()
        _streamIdleTimer.Stop()
        _streamIdleTimer.Start()
    End Sub

    Private Sub StreamLayoutTimerTick(sender As Object, e As EventArgs)
        _streamLayoutTimer.Stop()
        FlushPendingStreamItems()
        If _followLatestPending Then FollowLatestIfPinned()
    End Sub

    Private Sub FlushPendingStreamItems()
        If _dirtyStreamItems.Count = 0 Then Return

        Dim snapshot = _dirtyStreamItems.ToArray()
        _dirtyStreamItems.Clear()
        Dim needOuterRefresh As Boolean = False
        For Each it In snapshot
            If it Is Nothing OrElse it.OwnerRoom IsNot Me Then Continue For
            If ShouldUseMarkdown(it) AndAlso CanSubmitMarkdownRendererAppend(it) Then
                SubmitPendingMarkdownRendererAppend(it)
            Else
                it.NeedsRelayout = True
                MarkContentLayoutDirty(GetItemIndex(it))
                needOuterRefresh = True
            End If
        Next
        If needOuterRefresh Then RequestViewportRefresh()
    End Sub

    Private Sub StreamIdleTimerTick(sender As Object, e As EventArgs)
        _streamIdleTimer.Stop()
        Dim idleMilliseconds = Environment.TickCount64 - _lastStreamAppendTick
        If idleMilliseconds < StreamIdleSettleMilliseconds Then
            _streamIdleTimer.Interval = Math.Max(1, CInt(StreamIdleSettleMilliseconds - idleMilliseconds))
            _streamIdleTimer.Start()
            Return
        End If
        _streamIdleTimer.Interval = StreamIdleSettleMilliseconds
        FlushPendingStreamItems()
        If _activeStreamItems.Count = 0 Then Return

        Dim snapshot = _activeStreamItems.ToArray()
        _activeStreamItems.Clear()
        For Each it In snapshot
            CompleteStreamingItem(it)
        Next
    End Sub

    Private Sub CompleteStreamingItem(it As ChatItem)
        If it Is Nothing OrElse it.OwnerRoom IsNot Me OrElse Not ShouldUseMarkdown(it) Then Return
        Dim thinkingTail = it.ThinkingTextParser.Complete()
        If Not String.IsNullOrEmpty(thinkingTail.VisibleText) Then
            it.AppendTextInternal(thinkingTail.VisibleText, rescanLinks:=False, markRelayout:=False)
            it.QueueMarkdownRendererAppend(thinkingTail.VisibleText)
        End If
        SubmitPendingMarkdownRendererAppend(it)
        Dim renderer = it.MarkdownRenderer
        If renderer Is Nothing OrElse renderer.IsDisposed Then
            it.NeedsRelayout = True
            MarkContentLayoutDirty(GetItemIndex(it))
            RequestViewportRefresh()
            Return
        End If
        renderer.CompleteStreaming()
    End Sub

    Private Function CanSubmitMarkdownRendererAppend(it As ChatItem) As Boolean
        Return it IsNot Nothing AndAlso
               it.MarkdownRenderer IsNot Nothing AndAlso
               Not it.MarkdownRenderer.IsDisposed AndAlso
               it.MarkdownRendererWidth > 0
    End Function

    Private Function SubmitPendingMarkdownRendererAppend(it As ChatItem) As Boolean
        If Not CanSubmitMarkdownRendererAppend(it) Then Return False
        Dim appended = it.TakeMarkdownRendererAppend()
        If String.IsNullOrEmpty(appended) Then Return True
        it.MarkdownRenderer.AppendMarkdown(appended)
        it.MarkdownRendererSubmittedTextVersion = it.TextVersion
        Return True
    End Function

    Friend Sub OnItemsChanged(index As Integer, isInsert As Boolean)
        MarkContentLayoutDirty(index)
        If isInsert AndAlso _autoScrollToBottom AndAlso _pinnedToBottom Then
            ' 在贴底状态下插入，应保持贴底
        End If
        RequestViewportRefresh()
    End Sub

    Private Sub InvalidateAllItemsLayout()
        InvalidateMeasureCache()
        For Each it In _items
            it.NeedsRelayout = True
        Next
        MarkContentLayoutDirty(0)
    End Sub

    Private Sub MarkContentLayoutDirty(firstIndex As Integer)
        Dim normalized As Integer = Math.Max(0, firstIndex)
        If Not _contentHeightDirty Then
            _layoutDirtyFromIndex = normalized
        Else
            _layoutDirtyFromIndex = Math.Min(_layoutDirtyFromIndex, normalized)
        End If
        _contentHeightDirty = True
    End Sub

    Private Function GetItemIndex(item As ChatItem) As Integer
        If item Is Nothing Then Return -1
        If item.CachedIndex >= 0 AndAlso item.CachedIndex < _items.Count AndAlso Object.ReferenceEquals(_items(item.CachedIndex), item) Then
            Return item.CachedIndex
        End If
        Return _items.IndexOf(item)
    End Function

    Private Sub RequestViewportRefresh()
        Dim dirty As Rectangle = GetContentArea()
        If Not _scrollBar.TrackRect.IsEmpty Then dirty = Rectangle.Union(dirty, _scrollBar.TrackRect)
        If _scrollBarWidth > 0 Then
            Dim borderSize As Integer = Dpi(_borderSize)
            Dim borderRadius As Integer = Dpi(_borderRadius)
            Dim inset As Integer = Math.Max(borderSize, If(borderRadius > 0, borderRadius \ 2, 0))
            Dim bandWidth As Integer = Dpi(_scrollBarWidth) + D3D_ScrollBarRenderer.Margin * 4 + inset
            Dim bandLeft As Integer = Math.Max(0, DeviceLayout.Width - bandWidth)
            dirty = Rectangle.Union(dirty, New Rectangle(bandLeft, 0, DeviceLayout.Width - bandLeft, DeviceLayout.Height))
        End If
        dirty = Rectangle.Intersect(ClientRectangle, dirty)
        If dirty.Width > 0 AndAlso dirty.Height > 0 Then
            RequestGpuRender(dirty)
        Else
            RequestGpuRender()
        End If
    End Sub

    Private Sub RequestItemRefresh(ParamArray items As ChatItem())
        If items Is Nothing OrElse items.Length = 0 Then Return
        EnsureLayout()
        Dim area = GetContentArea()
        Dim dirty As Rectangle = Rectangle.Empty
        For Each item In items
            If item Is Nothing OrElse item.OwnerRoom IsNot Me Then Continue For
            Dim index = GetItemIndex(item)
            If index < 0 Then Continue For
            Dim itemRect = Rectangle.Intersect(area, GetItemViewportRect(index, area))
            If itemRect.Width <= 0 OrElse itemRect.Height <= 0 Then Continue For
            dirty = If(dirty.IsEmpty, itemRect, Rectangle.Union(dirty, itemRect))
        Next
        If Not dirty.IsEmpty Then RequestGpuRender(dirty)
    End Sub

    Private Sub InvalidateMeasureCache()
        _measureVersion += 1
        _textWidthCache.Clear()
    End Sub

    Private Function GetFontMeasureHash(font As Font) As Integer
        If font Is Nothing Then Return 0
        Return System.HashCode.Combine(font.FontFamily.Name, font.Style, font.SizeInPoints, font.Unit)
    End Function

    Private Function MeasureTextWidthCached(text As String, font As Font, lineHeight As Integer) As Integer
        If String.IsNullOrEmpty(text) Then Return 0
        Dim key As New TextWidthKey With {
            .Text = text,
            .FontHash = GetFontMeasureHash(font),
            .LineHeight = lineHeight,
            .Version = _measureVersion
        }
        Dim cached As Integer = 0
        If _textWidthCache.TryGetValue(key, cached) Then Return cached
        cached = CInt(Math.Ceiling(D3D_TextMeasureHelper.MeasureTextWidth_D2D(text, font, DpiScale(), GetTextFormatCacheForMeasure())))
        If _textWidthCache.Count >= MaxTextWidthCacheEntries Then _textWidthCache.Clear()
        _textWidthCache(key) = cached
        Return cached
    End Function

    Private Function GetTextFormatCacheForMeasure() As D3D_D2DInterop.TextFormatCache
        Return _textFormatCache
    End Function

    Private Sub SetValue(Of T)(ByRef field As T, value As T)
        If Not EqualityComparer(Of T).Default.Equals(field, value) Then
            field = value
            InvalidateAllItemsLayout()
            RequestGpuRender()
        End If
    End Sub

    Private Sub SetMarkdownStyleValue(Of T)(ByRef field As T, value As T)
        If Not EqualityComparer(Of T).Default.Equals(field, value) Then
            field = value
            InvalidateMarkdownRenderers()
        End If
    End Sub

    Private Function DpiScale() As Single
        Return D3D_DpiContext.FromControl(Me).Scale
    End Function

    Private Function Dpi(value As Integer) As Integer
        Return CInt(Math.Round(value * DpiScale()))
    End Function

    Private Function Dpi(value As Single) As Single
        Return value * DpiScale()
    End Function

    Private Function Dpi(value As Padding) As Padding
        Dim s As Single = DpiScale()
        Return New Padding(
            CInt(Math.Round(value.Left * s)),
            CInt(Math.Round(value.Top * s)),
            CInt(Math.Round(value.Right * s)),
            CInt(Math.Round(value.Bottom * s)))
    End Function

    Private Function GetLineHeight(font As Font) As Integer
        If font Is Nothing Then Return Dpi(18)
        Dim scale = DpiScale()
        Dim fontHash = GetFontMeasureHash(font)
        If _cachedLineHeight >= 0 AndAlso
           _cachedLineHeightFontHash = fontHash AndAlso
           _cachedLineHeightDpiScale = scale Then
            Return _cachedLineHeight
        End If

        _cachedLineHeight = D3D_TextMeasureHelper.GetLineHeightPx(font, scale)
        _cachedLineHeightFontHash = fontHash
        _cachedLineHeightDpiScale = scale
        Return _cachedLineHeight
    End Function

    Private Sub InvalidateMarkdownRenderers()
        For Each it In _items
            ReleaseMarkdownRenderer(it)
            it.NeedsRelayout = True
        Next
        MarkContentLayoutDirty(0)
        RequestGpuRender()
    End Sub

    Friend Sub ReleaseMarkdownRenderer(it As ChatItem)
        If it Is Nothing Then Return
        _dirtyStreamItems.Remove(it)
        _activeStreamItems.Remove(it)
        If it.MarkdownRenderer Is Nothing Then Return
        Dim renderer = it.MarkdownRenderer
        it.MarkdownRenderer = Nothing
        it.MarkdownRendererText = Nothing
        it.MarkdownRendererWidth = -1
        it.MarkdownRendererSubmittedTextVersion = -1
        it.MarkdownRendererAppliedTextVersion = -1
        it.ClearMarkdownRendererAppend()
        Try
            Controls.Remove(renderer)
            renderer.BackgroundSource = Nothing
            renderer.Dispose()
        Catch
        End Try
    End Sub

    Private Function ShouldUseMarkdown(it As ChatItem) As Boolean
        If it Is Nothing Then Return False
        Return (it.Kind = ChatItemKind.AssistantMessage OrElse it.Kind = ChatItemKind.AssistantActivity) AndAlso
               _enableMarkdownForAssistant
    End Function

    Private Shared Function StripThinkingMarkup(text As String) As String
        Dim parser As New AgentThinkingTextParser()
        Dim chunk = parser.Append(text)
        Dim tail = parser.Complete()
        Return chunk.VisibleText & tail.VisibleText
    End Function

    Private Function GetItemForeColor(it As ChatItem) As Color
        If it.Kind = ChatItemKind.Card Then Return _cardForeColor
        If it.Kind = ChatItemKind.UserMessage Then Return _userBubbleForeColor
        If it.Kind = ChatItemKind.AssistantActivity Then Return _activityForeColor
        If it.Kind = ChatItemKind.ToolCall Then Return _toolCallDetailForeColor
        If it.Kind = ChatItemKind.TurnHeader Then Return _turnHeaderForeColor
        Return _assistantBubbleForeColor
    End Function

    Private Function GetItemBackColor(it As ChatItem) As Color
        If it.Kind = ChatItemKind.Card Then Return _cardBackColor
        If it.Kind = ChatItemKind.UserMessage Then Return _userBubbleBackColor
        If it.Kind = ChatItemKind.ToolCall Then Return _toolCallBackColor
        If it.Kind = ChatItemKind.AssistantMessage OrElse it.Kind = ChatItemKind.AssistantActivity Then Return _backColor1
        Return _assistantBubbleBackColor
    End Function

    Private Function EnsureMarkdownRenderer(it As ChatItem, contentWidth As Integer) As MarkdownViewerCore
        Dim createdRenderer As Boolean = False
        If it.MarkdownRenderer Is Nothing OrElse it.MarkdownRenderer.IsDisposed Then
            Dim renderer As New MarkdownViewerCore With {
                .EmbeddedContentMode = True,
                .BackColor = Color.Transparent,
                .BackColor1 = Color.Transparent,
                .BorderSize = 0,
                .BorderRadius = 0,
                .Padding = Padding.Empty,
                .TabStop = False
            }
            AddHandler renderer.EmbeddedMouseWheel,
                Sub(sender, e)
                    ScrollByWheel(e.Delta)
                End Sub
            AddHandler renderer.LinkClicked,
                Sub(sender, e)
                    ActivateLink(e.LinkText, GetItemIndex(it))
                End Sub
            AddHandler renderer.ContentHeightChanged,
                Sub(sender, e)
                    If Not Object.ReferenceEquals(it.MarkdownRenderer, sender) Then Return
                    CommitMarkdownRendererLayout(it, requestRefresh:=True)
                End Sub
            AddHandler renderer.EmbeddedContentApplied,
                Sub(sender, e)
                    If Not Object.ReferenceEquals(it.MarkdownRenderer, sender) Then Return
                    If _suppressMarkdownRendererAppliedEvents > 0 Then Return
                    it.MarkdownRendererAppliedTextVersion = it.MarkdownRendererSubmittedTextVersion
                    CommitMarkdownRendererLayout(it, requestRefresh:=True)
                End Sub
            it.MarkdownRenderer = renderer
            createdRenderer = True
        End If

        If createdRenderer Then ConfigureMarkdownRenderer(it.MarkdownRenderer, it)
        Dim safeWidth As Integer = Math.Max(1, contentWidth)
        it.MarkdownRenderer.PrepareEmbeddedContent(safeWidth, D3D_D2DInterop.GetCurrentDpi(Me), Me)
        If it.MarkdownRendererSubmittedTextVersion <> it.TextVersion OrElse it.MarkdownRendererWidth <> safeWidth Then
            If it.MarkdownRendererWidth = safeWidth AndAlso it.MarkdownRendererSubmittedTextVersion >= 0 Then
                If Not it.HasMarkdownRendererAppend Then
                    SetMarkdownRendererImmediate(it)
                End If
            Else
                it.ClearMarkdownRendererAppend()
                SetMarkdownRendererImmediate(it)
            End If
            it.MarkdownRendererText = Nothing
            it.MarkdownRendererWidth = safeWidth
        End If
        Return it.MarkdownRenderer
    End Function

    Private Sub SetMarkdownRendererImmediate(it As ChatItem)
        If it Is Nothing OrElse it.MarkdownRenderer Is Nothing OrElse it.MarkdownRenderer.IsDisposed Then Return
        _suppressMarkdownRendererAppliedEvents += 1
        Try
            it.MarkdownRenderer.SetMarkdownImmediate(it.Text, resetScroll:=True, clearSelectionOnApply:=True)
        Finally
            _suppressMarkdownRendererAppliedEvents -= 1
        End Try
        it.MarkdownRendererSubmittedTextVersion = it.TextVersion
        it.MarkdownRendererAppliedTextVersion = it.TextVersion
    End Sub

    Private Sub CommitMarkdownRendererLayout(it As ChatItem, Optional requestRefresh As Boolean = True)
        If it Is Nothing OrElse it.OwnerRoom IsNot Me Then Return
        it.NeedsRelayout = True
        MarkContentLayoutDirty(GetItemIndex(it))
        If requestRefresh Then RequestViewportRefresh()
        If _autoScrollToBottom AndAlso _pinnedToBottom Then QueueFollowLatestIfPinned()
    End Sub

    Private Sub ConfigureMarkdownRenderer(renderer As MarkdownViewerCore, it As ChatItem)
        Dim fore As Color = GetItemForeColor(it)
        If renderer.BackgroundSource IsNot Nothing Then renderer.BackgroundSource = Nothing
        renderer.Font = Me.Font
        renderer.DeviceLayout.Padding = Padding.Empty
        renderer.ForeColor = fore
        renderer.HeadingColor = _markdownHeadingColor
        renderer.HeadingSeparatorColor = _markdownHeadingSeparatorColor
        renderer.HeadingSeparatorThickness = _markdownHeadingSeparatorThickness
        renderer.HeadingSeparatorGap = _markdownHeadingSeparatorGap
        renderer.BoldColor = _markdownBoldColor
        renderer.ItalicColor = _markdownItalicColor
        renderer.LinkColor = _linkColor
        renderer.LinkUnderlineThickness = _linkUnderlineThickness
        renderer.LinkUnderlineOffset = _linkUnderlineOffset
        renderer.SelectionColor = _selectionBackColor
        renderer.BackColor1 = Color.Transparent
        renderer.InlineCodeColor = _markdownInlineCodeColor
        renderer.CodeBlockForeColor = _markdownCodeBlockForeColor
        renderer.InlineCodeBackColor = If(_markdownInlineCodeBackColor = Color.Empty, Color.FromArgb(If(it.Kind = ChatItemKind.UserMessage, 52, 56), GetItemBackColor(it)), _markdownInlineCodeBackColor)
        renderer.CodeBlockBackColor = If(_markdownCodeBlockBackColor = Color.Empty, Color.FromArgb(If(it.Kind = ChatItemKind.UserMessage, 44, 48), GetItemBackColor(it)), _markdownCodeBlockBackColor)
        renderer.InlineCodePadding = _markdownInlineCodePadding
        renderer.InlineCodeRadius = _markdownInlineCodeRadius
        renderer.CodeBlockPadding = _markdownCodeBlockPadding
        renderer.CodeFont = _markdownCodeFont
        renderer.CodeIndentSize = _markdownCodeIndentSize
        renderer.CodeSyntaxHighlighter = _markdownCodeSyntaxHighlighter
        renderer.TextBoxSyntaxHighlighter = _markdownTextBoxSyntaxHighlighter
        renderer.BlockSpacing = _markdownBlockSpacing
        renderer.InlineLineSpacing = _markdownInlineLineSpacing
        renderer.TableCellPadding = _markdownTableCellPadding
        renderer.TableBorderThickness = _markdownTableBorderThickness
        renderer.TableBorderColor = If(_markdownTableBorderColor = Color.Empty, ControlPaint.Light(GetItemBackColor(it), 0.25F), _markdownTableBorderColor)
        renderer.TableHeaderBackColor = If(_markdownTableHeaderBackColor = Color.Empty, ControlPaint.Light(GetItemBackColor(it), 0.12F), _markdownTableHeaderBackColor)
        renderer.BlockQuoteBarColor = If(_markdownBlockQuoteBarColor = Color.Empty, ControlPaint.Light(fore, 0.2F), _markdownBlockQuoteBarColor)
        renderer.BlockQuoteForeColor = If(_markdownBlockQuoteForeColor = Color.Empty, ControlPaint.Light(fore, 0.15F), _markdownBlockQuoteForeColor)
        renderer.BlockQuoteIndent = _markdownBlockQuoteIndent
        renderer.BlockQuoteBarOffset = _markdownBlockQuoteBarOffset
        renderer.BlockQuoteBarWidth = _markdownBlockQuoteBarWidth
        renderer.UnorderedListIndent = _markdownUnorderedListIndent
        renderer.OrderedListIndent = _markdownOrderedListIndent
        renderer.BulletRadius = _markdownBulletRadius
        renderer.BulletOffsetX = _markdownBulletOffsetX
        renderer.BulletOffsetY = _markdownBulletOffsetY
        renderer.OrderedListMarkerWidth = _markdownOrderedListMarkerWidth
        renderer.AlertNoteColor = _markdownAlertNoteColor
        renderer.AlertTipColor = _markdownAlertTipColor
        renderer.AlertImportantColor = _markdownAlertImportantColor
        renderer.AlertWarningColor = _markdownAlertWarningColor
        renderer.AlertCautionColor = _markdownAlertCautionColor
        renderer.HorizontalRuleColor = _markdownHorizontalRuleColor
        renderer.HorizontalRuleThickness = _markdownHorizontalRuleThickness
        renderer.HorizontalRulePadding = _markdownHorizontalRulePadding
        renderer.HorizontalRuleInset = _markdownHorizontalRuleInset
        renderer.ImagePlaceholderBorderColor = _markdownImagePlaceholderBorderColor
        renderer.ImagePlaceholderTextColor = _markdownImagePlaceholderTextColor
        renderer.ImagePlaceholderWidth = _markdownImagePlaceholderWidth
        renderer.ImagePlaceholderHeightLines = _markdownImagePlaceholderHeightLines
        renderer.StrikethroughColor = _markdownStrikethroughColor
        renderer.StrikethroughThickness = _markdownStrikethroughThickness
        renderer.BasePath = _markdownBasePath
        If _markdownParser IsNot Nothing AndAlso Not Object.ReferenceEquals(renderer.Parser, _markdownParser) Then
            renderer.Parser = _markdownParser
        End If
    End Sub

    Private Sub ScrollByPixels(delta As Integer, Optional animate As Boolean = False)
        Dim baseOffset = If(animate AndAlso _smoothScrollAnimator.IsRunning, _smoothScrollAnimator.TargetValue, _滚动偏移)
        If animate AndAlso (CLng(baseOffset) - _滚动偏移) * delta < 0 Then baseOffset = _滚动偏移
        SetScrollOffset(baseOffset + delta, animate)
    End Sub

    Private Function GetMaxScrollOffset() As Integer
        Return Math.Max(0, _contentHeight - ContentViewportHeight())
    End Function

    Private Sub SetScrollOffset(value As Integer, Optional animate As Boolean = False)
        EnsureLayout()
        Dim maxOff = GetMaxScrollOffset()
        Dim clamped = Math.Max(0, Math.Min(maxOff, value))
        If animate AndAlso _allowSmoothScroll AndAlso IsHandleCreated Then
            ' 按目标位置决定是否跟随，动画途中追加内容也能及时更新终点。
            _pinnedToBottom = (clamped = maxOff)
            If D3D_FrameTimeline.Log.IsEnabled() Then D3D_FrameTimeline.Log.ScrollAnimationRequested(Handle.ToInt64(), clamped - _滚动偏移, Stopwatch.GetTimestamp())
            _smoothScrollAnimator.Start(_滚动偏移, clamped, AddressOf ApplyAnimatedScrollOffset)
            Return
        End If
        _smoothScrollAnimator.StopAnimation()
        If _滚动偏移 = clamped AndAlso _pinnedToBottom = (_滚动偏移 >= maxOff) Then Return

        _滚动偏移 = clamped
        _pinnedToBottom = (_滚动偏移 >= maxOff)
        RequestViewportRefresh()
    End Sub

    Private Sub ApplyAnimatedScrollOffset(value As Integer)
        Dim maxOff = GetMaxScrollOffset()
        Dim clamped = Math.Clamp(value, 0, maxOff)
        If _滚动偏移 = clamped Then Return
        _滚动偏移 = clamped
        If D3D_FrameTimeline.Log.IsEnabled() AndAlso IsHandleCreated Then
            D3D_FrameTimeline.Log.ScrollSample(Handle.ToInt64(), CLng(_滚动偏移) * 1024L, Stopwatch.GetTimestamp())
        End If
        RequestViewportRefresh()
    End Sub

    Private Sub AutoScrollSelectionAtEdge(mouseY As Integer)
        Dim area = GetContentArea()
        If mouseY < area.Top Then
            ScrollByPixels(-Dpi(8))
        ElseIf mouseY > area.Bottom Then
            ScrollByPixels(Dpi(8))
        End If
    End Sub
#End Region
#Region "布局与测量"
    Private Function GetContentArea() As Rectangle
        Dim borderSize As Integer = Dpi(_borderSize)
        Dim borderRadius As Integer = Dpi(_borderRadius)
        Dim inset As Integer = Math.Max(borderSize, If(borderRadius > 0, borderRadius \ 2, 0))
        Dim pad As Padding = Me.DeviceLayout.Padding
        Dim x As Integer = inset + pad.Left
        Dim y As Integer = inset + pad.Top
        Dim right As Integer = DeviceLayout.Width - inset - pad.Right
        If _scrollBarVisible AndAlso _scrollBarWidth > 0 Then
            Dim scrollVisualLeft As Integer = DeviceLayout.Width - Dpi(_scrollBarWidth) - inset - D3D_ScrollBarRenderer.Margin
            right = scrollVisualLeft - pad.Right
        End If
        Dim w As Integer = Math.Max(0, right - x)
        Dim h As Integer = Math.Max(0, DeviceLayout.Height - inset * 2 - pad.Vertical)
        Return New Rectangle(x, y, w, h)
    End Function

    Private Function ContentViewportHeight() As Integer
        Return GetContentArea().Height
    End Function

    Private Sub EnsureLayout()
        Dim scale = DpiScale()
        If scale <> _layoutScale Then
            _layoutScale = scale
            InvalidateAllItemsLayout()
        End If

        Dim area As Rectangle = Rectangle.Empty
        For pass As Integer = 0 To 2
            area = GetContentArea()
            If area.Width <= 0 Then
                _contentHeight = 0
                _contentHeightDirty = False
                _layoutAreaWidth = -1
                _layoutDirtyFromIndex = Integer.MaxValue
                _itemLayoutTops.Clear()
                _scrollBarVisible = False
                _scrollBar.TrackRect = Rectangle.Empty
                _scrollBar.ThumbRect = Rectangle.Empty
                Return
            End If

            If _contentHeightDirty OrElse
               _layoutAreaWidth <> area.Width OrElse
               _itemLayoutTops.Count <> _items.Count Then
                RebuildItemLayout(area.Width)
            End If

            Dim shouldShowScrollBar As Boolean = _scrollBarWidth > 0 AndAlso _contentHeight > area.Height
            If _scrollBarVisible = shouldShowScrollBar Then Exit For

            _scrollBarVisible = shouldShowScrollBar
            _layoutAreaWidth = -1
        Next

        If Not _scrollBarVisible Then
            _scrollBar.TrackRect = Rectangle.Empty
            _scrollBar.ThumbRect = Rectangle.Empty
        End If
        ClampScrollOffset(area.Height)
    End Sub

    Private Sub RebuildItemLayout(areaWidth As Integer)
        Dim itemSpacing As Integer = Dpi(_itemSpacing)
        Dim count As Integer = _items.Count
        Dim rebuildFrom As Integer = 0
        If areaWidth = _layoutAreaWidth AndAlso
           _layoutDirtyFromIndex > 0 AndAlso
           _layoutDirtyFromIndex <> Integer.MaxValue AndAlso
           _itemLayoutTops.Count >= Math.Min(_layoutDirtyFromIndex, count) Then
            rebuildFrom = Math.Min(_layoutDirtyFromIndex, count)
        End If

        If _itemLayoutTops.Capacity < count Then _itemLayoutTops.Capacity = count

        Dim totalHeight As Integer = 0
        Dim hasVisibleItem As Boolean = False
        If rebuildFrom > 0 Then
            Dim previousIndex = rebuildFrom - 1
            totalHeight = _itemLayoutTops(previousIndex)
            Dim previousItem = _items(previousIndex)
            If previousItem.IsVisible AndAlso previousItem.CachedRect.Height > 0 Then
                totalHeight += previousItem.CachedRect.Height
            End If
            hasVisibleItem = totalHeight > 0
        End If

        If _itemLayoutTops.Count > rebuildFrom Then
            _itemLayoutTops.RemoveRange(rebuildFrom, _itemLayoutTops.Count - rebuildFrom)
        End If

        For i = rebuildFrom To count - 1
            Dim it = _items(i)
            If it.NeedsRelayout OrElse it.CachedRect.Width <> areaWidth Then LayoutItem(it, areaWidth)

            If it.IsVisible AndAlso it.CachedRect.Height > 0 Then
                If hasVisibleItem Then totalHeight += itemSpacing
                _itemLayoutTops.Add(totalHeight)
                totalHeight += it.CachedRect.Height
                hasVisibleItem = True
            Else
                _itemLayoutTops.Add(totalHeight)
            End If
        Next
        _contentHeight = totalHeight

        _layoutAreaWidth = areaWidth
        _contentHeightDirty = False
        _layoutDirtyFromIndex = Integer.MaxValue
    End Sub

    Private Sub ClampScrollOffset(viewHeight As Integer)
        Dim maxOff As Integer = Math.Max(0, _contentHeight - viewHeight)
        If _滚动偏移 > maxOff Then _滚动偏移 = maxOff
        If _滚动偏移 < 0 Then _滚动偏移 = 0
        If _autoScrollToBottom AndAlso _pinnedToBottom AndAlso Not _allowSmoothScroll Then
            _滚动偏移 = maxOff
        End If
    End Sub

    Private Function GetItemViewportRect(index As Integer, contentArea As Rectangle) As Rectangle
        If index < 0 OrElse index >= _items.Count Then Return Rectangle.Empty
        Dim top As Integer = If(index < _itemLayoutTops.Count, _itemLayoutTops(index), 0)
        Dim it = _items(index)
        Return New Rectangle(contentArea.X, contentArea.Y + top - _滚动偏移, contentArea.Width, it.CachedRect.Height)
    End Function

    Private Function FindFirstItemWithBottomAtOrAfter(contentY As Integer) As Integer
        If _items.Count = 0 OrElse _itemLayoutTops.Count <> _items.Count Then Return _items.Count

        Dim lo As Integer = 0
        Dim hi As Integer = _items.Count - 1
        Dim best As Integer = _items.Count

        While lo <= hi
            Dim mid As Integer = (lo + hi) \ 2
            Dim bottom As Integer = _itemLayoutTops(mid) + _items(mid).CachedRect.Height
            If bottom >= contentY Then
                best = mid
                hi = mid - 1
            Else
                lo = mid + 1
            End If
        End While

        Return best
    End Function

    Private Function FindLastItemWithTopAtOrBefore(contentY As Integer) As Integer
        If _items.Count = 0 OrElse _itemLayoutTops.Count <> _items.Count Then Return -1

        Dim lo As Integer = 0
        Dim hi As Integer = _itemLayoutTops.Count - 1
        Dim best As Integer = -1

        While lo <= hi
            Dim mid As Integer = (lo + hi) \ 2
            If _itemLayoutTops(mid) <= contentY Then
                best = mid
                lo = mid + 1
            Else
                hi = mid - 1
            End If
        End While

        Return best
    End Function

    Private Sub GetVisibleItemRange(contentArea As Rectangle, ByRef first As Integer, ByRef last As Integer)
        first = 0
        last = -1
        If _items.Count = 0 OrElse _itemLayoutTops.Count <> _items.Count OrElse contentArea.Height <= 0 Then Return

        Dim contentTop As Integer = _滚动偏移
        Dim contentBottom As Integer = _滚动偏移 + contentArea.Height
        first = FindFirstItemWithBottomAtOrAfter(contentTop)
        last = FindLastItemWithTopAtOrBefore(contentBottom)
        If first >= _items.Count OrElse last < first Then
            first = 0
            last = -1
        End If
    End Sub

    Private Sub LayoutItem(it As ChatItem, areaWidth As Integer)
        it.LineRanges.Clear()
        it.HeaderRect = Rectangle.Empty
        ResetToolLayoutState(it)
        If Not it.IsVisible Then
            it.BubbleRect = Rectangle.Empty
            it.CachedRect = New Rectangle(0, 0, areaWidth, 0)
            it.NeedsRelayout = False
            Return
        End If

        Dim font As Font = Me.Font
        Dim lineHeight As Integer = GetLineHeight(font)

        If it.Kind = ChatItemKind.TurnHeader Then
            Dim height = Dpi(_turnHeaderHeight)
            it.HeaderRect = New Rectangle(0, 0, areaWidth, height)
            it.BubbleRect = it.HeaderRect
            it.CachedRect = New Rectangle(0, 0, areaWidth, height)
            it.NeedsRelayout = False
            Return
        End If

        If it.Kind = ChatItemKind.ToolCall Then
            LayoutToolCallItem(it, areaWidth, font, lineHeight)
            Return
        End If

        Dim isCard As Boolean = (it.Kind = ChatItemKind.Card)
        Dim isAssistantText = it.Kind = ChatItemKind.AssistantMessage OrElse it.Kind = ChatItemKind.AssistantActivity
        Dim pad As Padding = If(isCard, Dpi(_cardPadding), If(isAssistantText, Dpi(_assistantPadding), Dpi(_bubblePadding)))
        Dim activityMargin As Integer = If(it.Kind = ChatItemKind.AssistantActivity, Dpi(_activityHorizontalMargin), 0)
        Dim availableWidth = Math.Max(40, areaWidth - activityMargin * 2)
        Dim maxBubbleW As Integer
        If isCard Then
            maxBubbleW = Math.Max(40, CInt(areaWidth * _cardMaxWidthRatio))
        ElseIf isAssistantText Then
            maxBubbleW = availableWidth
        Else
            Select Case _bubbleWidthMode
                Case BubbleWidthMode.FillAvailable
                    maxBubbleW = areaWidth
                Case BubbleWidthMode.Fixed
                    maxBubbleW = Math.Min(areaWidth, Dpi(_bubbleFixedWidth))
                Case Else
                    maxBubbleW = Math.Max(40, CInt(areaWidth * _bubbleMaxWidthRatio))
            End Select
        End If

        Dim borderInset As Integer = If(isCard, Dpi(_cardBorderSize), 0)
        Dim borderExtra As Integer = borderInset * 2
        Dim contentMaxW As Integer = Math.Max(10, maxBubbleW - pad.Horizontal - borderExtra)

        If ShouldUseMarkdown(it) Then
            Dim renderer = EnsureMarkdownRenderer(it, contentMaxW)
            Dim markdownBubbleW As Integer = maxBubbleW
            Dim markdownBubbleH As Integer = Math.Max(lineHeight, renderer.ContentHeight) + pad.Vertical + borderExtra

            Dim markdownBubbleX As Integer
            If isCard Then
                markdownBubbleX = 0
            ElseIf it.Kind = ChatItemKind.UserMessage Then
                markdownBubbleX = areaWidth - markdownBubbleW
            Else
                markdownBubbleX = activityMargin
            End If

            it.BubbleRect = New Rectangle(markdownBubbleX, 0, markdownBubbleW, markdownBubbleH)
            it.TextOriginX = markdownBubbleX + pad.Left + borderInset
            it.TextOriginY = pad.Top + borderInset
            it.CachedRect = New Rectangle(0, 0, areaWidth, markdownBubbleH)
            it.NeedsRelayout = False
            Return
        End If

        ReleaseMarkdownRenderer(it)
        it.EnsureLinksCurrent()

        ' 折行
        ChatTextHelper.WrapLines(it.Text, font, lineHeight, contentMaxW, it.LineRanges, AddressOf MeasureTextWidthCached)

        ' 计算实际气泡宽度（取最长行）
        Dim usedTextW As Integer = 0
        For Each lr In it.LineRanges
            Dim s As String = it.Text.Substring(lr.Start, lr.Length)
            Dim w As Integer = MeasureTextWidthCached(s, font, lineHeight)
            If w > usedTextW Then usedTextW = w
        Next

        Dim textBlockH As Integer = Math.Max(lineHeight, it.LineRanges.Count * lineHeight)

        Dim autoWrappedUserMessage = it.Kind = ChatItemKind.UserMessage AndAlso
                                     HasAutoWrappedLine(it.Text, font, lineHeight, contentMaxW)
        Dim bubbleW, bubbleH As Integer
        If isAssistantText OrElse autoWrappedUserMessage OrElse
           _bubbleWidthMode = BubbleWidthMode.FillAvailable OrElse
           (Not isCard AndAlso _bubbleWidthMode = BubbleWidthMode.Fixed) Then
            bubbleW = maxBubbleW
        Else
            bubbleW = Math.Min(maxBubbleW, usedTextW + pad.Horizontal + borderExtra)
        End If
        bubbleH = textBlockH + pad.Vertical + borderExtra

        ' 定位
        Dim bubbleX As Integer
        If isCard Then
            bubbleX = 0
        ElseIf it.Kind = ChatItemKind.UserMessage Then
            bubbleX = areaWidth - bubbleW
        Else
            bubbleX = activityMargin
        End If

        it.BubbleRect = New Rectangle(bubbleX, 0, bubbleW, bubbleH)
        it.TextOriginX = bubbleX + pad.Left + borderInset
        it.TextOriginY = pad.Top + borderInset
        it.CachedRect = New Rectangle(0, 0, areaWidth, bubbleH)
        it.NeedsRelayout = False
    End Sub

    Private Function HasAutoWrappedLine(text As String,
                                        font As Font,
                                        lineHeight As Integer,
                                        contentMaxWidth As Integer) As Boolean
        If String.IsNullOrEmpty(text) OrElse contentMaxWidth <= 0 Then Return False
        Dim start As Integer = 0
        For i = 0 To text.Length
            Dim atEnd = i = text.Length
            If Not atEnd AndAlso text(i) <> ControlChars.Cr AndAlso text(i) <> ControlChars.Lf Then Continue For
            If i > start Then
                Dim segment = text.Substring(start, i - start)
                If MeasureTextWidthCached(segment, font, lineHeight) > contentMaxWidth Then Return True
            End If
            If atEnd Then Exit For
            If text(i) = ControlChars.Cr AndAlso i + 1 < text.Length AndAlso text(i + 1) = ControlChars.Lf Then
                i += 1
            End If
            start = i + 1
        Next
        Return False
    End Function

    Private Sub LayoutToolCallItem(it As ChatItem, areaWidth As Integer, font As Font, lineHeight As Integer)
        Dim margin = Dpi(_activityHorizontalMargin)
        Dim blockWidth = Math.Max(40, areaWidth - margin * 2)
        Dim headerHeight = Dpi(_toolHeaderHeight)
        Dim detailPadding As New Padding(Dpi(12), Dpi(8), Dpi(12), Dpi(10))
        Dim detailViewportHeight As Integer = 0
        Dim footerHeight As Integer = 0

        If it.IsExpanded AndAlso Not String.IsNullOrWhiteSpace(it.Text) Then
            Dim contentWidth = Math.Max(10, blockWidth - detailPadding.Horizontal)
            it.EnsureLinksCurrent()
            ChatTextHelper.WrapLines(it.Text, font, lineHeight, contentWidth, it.LineRanges, AddressOf MeasureTextWidthCached)
            it.DetailContentHeight = Math.Max(lineHeight, it.LineRanges.Count * lineHeight) + detailPadding.Vertical
            footerHeight = Dpi(30)

            detailViewportHeight = it.DetailContentHeight
            If _toolCallExpandedMaxHeight > 0 Then
                Dim maxDetailHeight = Math.Max(0, Dpi(_toolCallExpandedMaxHeight) - headerHeight - footerHeight)
                detailViewportHeight = Math.Min(detailViewportHeight, maxDetailHeight)
            End If

            it.DetailScrollBarVisible = _scrollBarWidth > 0 AndAlso detailViewportHeight > 0 AndAlso it.DetailContentHeight > detailViewportHeight
            If it.DetailScrollBarVisible Then
                Dim scrollReserve = Dpi(_scrollBarWidth) + D3D_ScrollBarRenderer.Margin * 2 + Dpi(4)
                contentWidth = Math.Max(10, blockWidth - detailPadding.Horizontal - scrollReserve)
                ChatTextHelper.WrapLines(it.Text, font, lineHeight, contentWidth, it.LineRanges, AddressOf MeasureTextWidthCached)
                it.DetailContentHeight = Math.Max(lineHeight, it.LineRanges.Count * lineHeight) + detailPadding.Vertical
                detailViewportHeight = Math.Min(detailViewportHeight, it.DetailContentHeight)
            End If
        Else
            it.LineRanges.Clear()
            it.DetailContentHeight = 0
            it.DetailScrollOffset = 0
            it.DetailScrollBarVisible = False
        End If

        Dim totalHeight = headerHeight + detailViewportHeight + footerHeight
        it.HeaderRect = New Rectangle(margin, 0, blockWidth, headerHeight)
        it.DetailViewportRect = New Rectangle(margin, headerHeight, blockWidth, detailViewportHeight)
        it.FooterRect = New Rectangle(margin, headerHeight + detailViewportHeight, blockWidth, footerHeight)
        it.BubbleRect = New Rectangle(margin, 0, blockWidth, totalHeight)
        it.TextOriginX = margin + detailPadding.Left
        it.TextOriginY = headerHeight + detailPadding.Top

        Dim copyPadding = Dpi(_toolCallCopyPadding)
        Dim copyText = If(_toolCallCopyText, "")
        Dim copyTextWidth = If(copyText.Length = 0, 0, MeasureTextWidthCached(copyText, font, lineHeight))
        Dim requestedCopyWidth = If(copyText.Length = 0, 0, copyTextWidth + copyPadding.Horizontal)
        Dim requestedCopyHeight = If(copyText.Length = 0, 0, lineHeight + copyPadding.Vertical)

        Dim headerButtonSize = headerHeight
        it.HeaderToggleButtonRect = New Rectangle(it.HeaderRect.Right - headerButtonSize, 0, headerButtonSize, headerHeight)
        Dim headerCopyWidth = Math.Min(requestedCopyWidth, Math.Max(0, blockWidth - headerButtonSize))
        Dim headerCopyHeight = Math.Min(requestedCopyHeight, headerHeight)
        If headerCopyWidth > 0 AndAlso headerCopyHeight > 0 Then
            it.HeaderCopyButtonRect = New Rectangle(it.HeaderToggleButtonRect.Left - headerCopyWidth,
                                                    (headerHeight - headerCopyHeight) \ 2,
                                                    headerCopyWidth,
                                                    headerCopyHeight)
        Else
            it.HeaderCopyButtonRect = Rectangle.Empty
        End If
        If footerHeight > 0 Then
            Dim footerButtonSize = footerHeight
            it.FooterToggleButtonRect = New Rectangle(it.FooterRect.Right - footerButtonSize, it.FooterRect.Top, footerButtonSize, footerHeight)
            Dim footerCopyWidth = Math.Min(requestedCopyWidth, Math.Max(0, blockWidth - footerButtonSize))
            Dim footerCopyHeight = Math.Min(requestedCopyHeight, footerHeight)
            If footerCopyWidth > 0 AndAlso footerCopyHeight > 0 Then
                it.FooterCopyButtonRect = New Rectangle(it.FooterToggleButtonRect.Left - footerCopyWidth,
                                                        it.FooterRect.Top + (footerHeight - footerCopyHeight) \ 2,
                                                        footerCopyWidth,
                                                        footerCopyHeight)
            Else
                it.FooterCopyButtonRect = Rectangle.Empty
            End If
        End If

        If it.DetailScrollBarVisible Then
            Dim maxOffset = Math.Max(0, it.DetailContentHeight - detailViewportHeight)
            it.DetailScrollOffset = Math.Max(0, Math.Min(maxOffset, it.DetailScrollOffset))
            UpdateToolDetailScrollBarLayout(it)
        Else
            it.DetailScrollOffset = 0
            it.DetailScrollBar.TrackRect = Rectangle.Empty
            it.DetailScrollBar.ThumbRect = Rectangle.Empty
        End If
        it.CachedRect = New Rectangle(0, 0, areaWidth, totalHeight)
        it.NeedsRelayout = False
    End Sub

    Private Sub UpdateToolDetailScrollBarLayout(it As ChatItem)
        If it Is Nothing OrElse Not it.DetailScrollBarVisible OrElse it.DetailViewportRect.IsEmpty Then Return
        Dim detailPadding As New Padding(Dpi(12), Dpi(8), Dpi(12), Dpi(10))
        Dim blockWidth = it.DetailViewportRect.Width
        Dim detailHeight = it.DetailViewportRect.Height
        it.DetailScrollBar.ComputeLayout(blockWidth, detailHeight, 0, 0,
                                         detailPadding.Top, detailPadding.Bottom,
                                         Dpi(_scrollBarWidth),
                                         it.DetailContentHeight, detailHeight, it.DetailScrollOffset)
        it.DetailScrollBar.VisualLeft += it.DetailViewportRect.Left
        it.DetailScrollBar.TrackRect.Offset(it.DetailViewportRect.Left, it.DetailViewportRect.Top)
        it.DetailScrollBar.ThumbRect.Offset(it.DetailViewportRect.Left, it.DetailViewportRect.Top)
    End Sub

    Private Shared Sub ResetToolLayoutState(it As ChatItem)
        it.DetailViewportRect = Rectangle.Empty
        it.FooterRect = Rectangle.Empty
        it.HeaderCopyButtonRect = Rectangle.Empty
        it.HeaderToggleButtonRect = Rectangle.Empty
        it.FooterCopyButtonRect = Rectangle.Empty
        it.FooterToggleButtonRect = Rectangle.Empty
        If it.Kind <> ChatItemKind.ToolCall Then
            it.DetailContentHeight = 0
            it.DetailScrollOffset = 0
            it.DetailScrollBarVisible = False
            it.DetailScrollBar.TrackRect = Rectangle.Empty
            it.DetailScrollBar.ThumbRect = Rectangle.Empty
        End If
    End Sub
#End Region
#Region "绘制"
    Private Shared Function GetCenteredStrokeRect(bounds As RectangleF, strokeWidth As Single) As RectangleF
        If strokeWidth <= 0 Then Return bounds

        Dim half As Single = strokeWidth / 2.0F
        Return New RectangleF(
            bounds.X + half,
            bounds.Y + half,
            Math.Max(0.0F, bounds.Width - strokeWidth),
            Math.Max(0.0F, bounds.Height - strokeWidth))
    End Function

    Protected Overrides Sub OnPaintBackground(e As PaintEventArgs)
        If _backgroundSource IsNot Nothing Then Return
        MyBase.OnPaintBackground(e)
    End Sub

    Protected Overrides Sub OnPaint(e As PaintEventArgs)
        If Not D3D_PaintBridge.PaintRenderable(e, Me, Me) Then MyBase.OnPaint(e)
    End Sub

    Public Sub RenderGpu(context As D3D_PaintContext) Implements D3D_IGpuRenderable.RenderGpu
        Dim renderStarted = Diagnostics.Stopwatch.GetTimestamp()
        Dim layoutStarted = Diagnostics.Stopwatch.GetTimestamp()
        EnsureLayout()
        _maxLayoutMilliseconds = Math.Max(_maxLayoutMilliseconds, ElapsedMilliseconds(layoutStarted))
        If Me.DeviceLayout.Width < 1 OrElse Me.DeviceLayout.Height < 1 Then Return

        Dim borderSize As Integer = Dpi(_borderSize)
        Dim borderRadius As Integer = Dpi(_borderRadius)
        Dim scrollBarWidth As Integer = Dpi(_scrollBarWidth)
        Dim scaledPadding As Padding = Me.DeviceLayout.Padding
        Dim bgRect As RectangleF = GetCenteredStrokeRect(New RectangleF(0, 0, DeviceLayout.Width, DeviceLayout.Height), borderSize)

        If _backgroundSource IsNot Nothing Then
            context.DrawBackgroundSource(Me, _backgroundSource, New RectangleF(0, 0, DeviceLayout.Width, DeviceLayout.Height))
        End If

        Dim backColorMask As Color = MyBase.BackColor
        If _backgroundSource Is Nothing AndAlso backColorMask.A > 0 AndAlso backColorMask.A < 255 Then
            FillRoundedRect_GPU(context, bgRect, borderRadius, backColorMask)
        End If
        If _backColor1.A > 0 Then FillRoundedRect_GPU(context, bgRect, borderRadius, _backColor1)

        Dim area As Rectangle = GetContentArea()
        Dim font As Font = Me.Font
        Dim lineHeight As Integer = GetLineHeight(font)
        Dim firstVisible As Integer
        Dim lastVisible As Integer
        GetVisibleItemRange(area, firstVisible, lastVisible)

        Using context.PushClip(New RectangleF(area.Left, area.Top, area.Width, area.Height))
            For i As Integer = firstVisible To lastVisible
                Dim it = _items(i)
                If Not it.IsVisible OrElse it.CachedRect.Height <= 0 Then Continue For
                Dim r As Rectangle = GetItemViewportRect(i, area)
                If Not context.IntersectsDirty(r) Then Continue For
                Dim shapeStarted = Diagnostics.Stopwatch.GetTimestamp()
                DrawItemShapes_GPU(context, it, r, font, lineHeight, i)
                _maxShapeDrawMilliseconds = Math.Max(_maxShapeDrawMilliseconds, ElapsedMilliseconds(shapeStarted))
                If ShouldUseMarkdown(it) Then
                    Dim markdownStarted = Diagnostics.Stopwatch.GetTimestamp()
                    DrawMarkdownItem_GPU(context, it, r, area)
                    _maxMarkdownDrawMilliseconds = Math.Max(_maxMarkdownDrawMilliseconds, ElapsedMilliseconds(markdownStarted))
                End If
                DrawItemText_GPU(context, it, r, font, lineHeight)
            Next
        End Using

        Dim viewH As Integer = area.Height
        Dim totalH As Integer = Math.Max(viewH, _contentHeight)
        If _scrollBarVisible AndAlso scrollBarWidth > 0 Then
            _scrollBar.ComputeLayout(DeviceLayout.Width, DeviceLayout.Height, borderSize, borderRadius,
                                     scaledPadding.Top, scaledPadding.Bottom,
                                     scrollBarWidth, totalH, viewH, _滚动偏移)
            DrawScrollBar_GPU(context, scrollBarWidth)
        Else
            _scrollBar.TrackRect = Rectangle.Empty
            _scrollBar.ThumbRect = Rectangle.Empty
        End If

        If borderSize > 0 Then DrawRoundedBorder_GPU(context, bgRect, borderRadius, _borderColor, borderSize)
        _lastRenderMilliseconds = ElapsedMilliseconds(renderStarted)
        _maxRenderMilliseconds = Math.Max(_maxRenderMilliseconds, _lastRenderMilliseconds)
    End Sub

    Private Shared Function ElapsedMilliseconds(startTimestamp As Long) As Double
        Return Diagnostics.Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds
    End Function

    Public Function GetRenderBounds() As Rectangle Implements D3D_IGpuInvalidationSource.GetRenderBounds
        Return New Rectangle(Point.Empty, Me.DeviceLayout.Size)
    End Function

    Private Sub RequestGpuRender(Optional immediate As Boolean = False)
        RequestGpuRender(New Rectangle(Point.Empty, Me.DeviceLayout.Size), immediate)
    End Sub

    Private Sub RequestGpuRender(dirtyRect As Rectangle, Optional immediate As Boolean = False)
        If Me.IsDisposed Then Return
        D3D_InvalidationRouter.RequestRender(Me, dirtyRect)
    End Sub

    Private Sub InvalidateGpuTextResources()
        D3D_RenderCore.InvalidateExistingTextResources(Me)
    End Sub

    Private Sub DrawItemShapes_GPU(context As D3D_PaintContext,
                                   it As ChatItem,
                                   areaItemRect As Rectangle,
                                   font As Font,
                                   lineHeight As Integer,
                                   itemIndex As Integer)
        If Not it.IsVisible Then Return
        If it.Kind = ChatItemKind.TurnHeader Then
            DrawDisclosureGlyph_GPU(context, areaItemRect, it.HeaderRect, it.IsExpanded, If(it.IsError, _agentErrorColor, _turnHeaderForeColor))
            Return
        End If

        If it.Kind = ChatItemKind.ToolCall Then
            Dim blockAbs As New RectangleF(areaItemRect.X + it.BubbleRect.X,
                                           areaItemRect.Y + it.BubbleRect.Y,
                                           it.BubbleRect.Width,
                                           it.BubbleRect.Height)
            FillRoundedRect_GPU(context, blockAbs, Dpi(6), _toolCallBackColor)
            DrawRoundedBorder_GPU(context, GetCenteredStrokeRect(blockAbs, 1.0F), Dpi(6), If(it.IsError, _agentErrorColor, _toolCallBorderColor), 1.0F)
            If it.IsExpanded AndAlso Not String.IsNullOrWhiteSpace(it.Text) Then
                Dim separatorY = areaItemRect.Y + it.HeaderRect.Bottom
                Dim brush = context.Compositor.BrushCache.GetSolidBrush(context.DeviceContext, _toolCallBorderColor, context.DeviceGeneration)
                context.DeviceContext.DrawLine(New Vector2(areaItemRect.X + it.BubbleRect.Left + Dpi(10), separatorY),
                                               New Vector2(areaItemRect.X + it.BubbleRect.Right - Dpi(10), separatorY),
                                               brush, 1.0F)
                If it.FooterRect.Height > 0 Then
                    Dim footerSeparatorY = areaItemRect.Y + it.FooterRect.Top
                    context.DeviceContext.DrawLine(New Vector2(areaItemRect.X + it.BubbleRect.Left + Dpi(10), footerSeparatorY),
                                                   New Vector2(areaItemRect.X + it.BubbleRect.Right - Dpi(10), footerSeparatorY),
                                                   brush, 1.0F)
                End If
            End If
            DrawDisclosureGlyph_GPU(context, areaItemRect, it.HeaderRect, it.IsExpanded, If(it.IsError, _agentErrorColor, _toolCallForeColor))
            DrawSelectionForItem_GPU(context, it, itemIndex, areaItemRect, font, lineHeight)
            DrawToolActionButtons_GPU(context, it, areaItemRect, font)
            If it.DetailScrollBarVisible Then DrawItemScrollBar_GPU(context, it, areaItemRect)
            Return
        End If

        Dim isCard As Boolean = (it.Kind = ChatItemKind.Card)
        Dim bubbleAbs As New Rectangle(areaItemRect.X + it.BubbleRect.X,
                                        areaItemRect.Y + it.BubbleRect.Y,
                                        it.BubbleRect.Width, it.BubbleRect.Height)
        Dim backColor As Color
        If isCard Then
            backColor = _cardBackColor
        ElseIf it.Kind = ChatItemKind.UserMessage Then
            backColor = _userBubbleBackColor
        Else
            backColor = _assistantBubbleBackColor
        End If
        Dim radius As Integer = If(isCard, Dpi(_cardRadius), Dpi(_bubbleRadius))
        Dim borderSize As Integer = If(isCard, Dpi(_cardBorderSize), 0)
        Dim rectF As RectangleF = GetCenteredStrokeRect(
            New RectangleF(bubbleAbs.X, bubbleAbs.Y, bubbleAbs.Width, bubbleAbs.Height),
            If(isCard, CSng(borderSize), 0.0F))

        If it.Kind = ChatItemKind.UserMessage OrElse isCard Then FillRoundedRect_GPU(context, rectF, radius, backColor)
        If isCard AndAlso borderSize > 0 Then DrawRoundedBorder_GPU(context, rectF, radius, _cardBorderColor, borderSize)
        DrawSelectionForItem_GPU(context, it, itemIndex, areaItemRect, font, lineHeight)
    End Sub

    Private Sub DrawDisclosureGlyph_GPU(context As D3D_PaintContext,
                                        areaItemRect As Rectangle,
                                        localHeaderRect As Rectangle,
                                        expanded As Boolean,
                                        color As Color)
        Dim cx = areaItemRect.X + localHeaderRect.Left + localHeaderRect.Height \ 2
        Dim cy = areaItemRect.Y + localHeaderRect.Top + localHeaderRect.Height \ 2
        Dim size = Math.Max(3, Dpi(5))
        Dim brush = context.Compositor.BrushCache.GetSolidBrush(context.DeviceContext, color, context.DeviceGeneration)
        Dim strokeWidth = Math.Max(1.0F, Dpi(2.0F))
        DrawChevronLines_GPU(context, cx, cy, size, expanded, brush, color, strokeWidth)
    End Sub

    Private Sub DrawToolActionButtons_GPU(context As D3D_PaintContext,
                                          it As ChatItem,
                                          areaItemRect As Rectangle,
                                          font As Font)
        Dim color = If(it.IsError, _agentErrorColor, _toolCallForeColor)
        DrawCopyTextButton_GPU(context,
                               OffsetRectangle(it.HeaderCopyButtonRect, areaItemRect.Location),
                               color,
                               Object.ReferenceEquals(_hoverToolCopyItem, it) AndAlso Not _hoverToolCopyIsFooter,
                               font)
        DrawToggleGlyph_GPU(context, OffsetRectangle(it.HeaderToggleButtonRect, areaItemRect.Location), it.IsExpanded, color)
        If it.IsExpanded Then
            DrawCopyTextButton_GPU(context,
                                   OffsetRectangle(it.FooterCopyButtonRect, areaItemRect.Location),
                                   color,
                                   Object.ReferenceEquals(_hoverToolCopyItem, it) AndAlso _hoverToolCopyIsFooter,
                                   font)
            DrawToggleGlyph_GPU(context, OffsetRectangle(it.FooterToggleButtonRect, areaItemRect.Location), True, color)
        End If
    End Sub

    Private Sub DrawCopyTextButton_GPU(context As D3D_PaintContext,
                                       bounds As Rectangle,
                                       color As Color,
                                       isHovered As Boolean,
                                       font As Font)
        If bounds.IsEmpty Then Return
        If isHovered AndAlso _toolCallCopyHoverBackColor.A > 0 Then
            Dim radius = Math.Min(Dpi(_toolCallCopyCornerRadius), Math.Min(bounds.Width, bounds.Height) \ 2)
            FillRoundedRect_GPU(context, New RectangleF(bounds.X, bounds.Y, bounds.Width, bounds.Height), radius, _toolCallCopyHoverBackColor)
        End If

        Dim padding = Dpi(_toolCallCopyPadding)
        Dim textRect As New RectangleF(bounds.X + padding.Left,
                                       bounds.Y + padding.Top,
                                       Math.Max(0, bounds.Width - padding.Horizontal),
                                       Math.Max(0, bounds.Height - padding.Vertical))
        context.DrawText(If(_toolCallCopyText, ""), font, color, textRect,
                         Vortice.DirectWrite.TextAlignment.Trailing,
                         Vortice.DirectWrite.ParagraphAlignment.Center)
    End Sub

    Private Sub DrawToggleGlyph_GPU(context As D3D_PaintContext, bounds As Rectangle, expanded As Boolean, color As Color)
        If bounds.IsEmpty Then Return
        Dim cx = bounds.Left + bounds.Width \ 2
        Dim cy = bounds.Top + bounds.Height \ 2
        Dim size = Math.Max(3, Dpi(5))
        Dim stroke = Math.Max(1.0F, Dpi(2.0F))
        Dim brush = context.Compositor.BrushCache.GetSolidBrush(context.DeviceContext, color, context.DeviceGeneration)
        DrawChevronLines_GPU(context, cx, cy, size, expanded, brush, color, stroke)
    End Sub

    Private Shared Sub DrawChevronLines_GPU(context As D3D_PaintContext,
                                            cx As Integer,
                                            cy As Integer,
                                            size As Integer,
                                            expanded As Boolean,
                                            brush As ID2D1SolidColorBrush,
                                            color As Color,
                                            strokeWidth As Single)
        Dim firstPoint As Vector2
        Dim vertex As Vector2
        Dim lastPoint As Vector2
        If expanded Then
            firstPoint = New Vector2(cx - size, cy - size \ 2)
            vertex = New Vector2(cx, cy + size \ 2)
            lastPoint = New Vector2(cx + size, cy - size \ 2)
        Else
            firstPoint = New Vector2(cx - size \ 2, cy - size)
            vertex = New Vector2(cx + size \ 2, cy)
            lastPoint = New Vector2(cx - size \ 2, cy + size)
        End If

        context.DeviceContext.DrawLine(firstPoint, vertex, brush, strokeWidth)
        context.DeviceContext.DrawLine(vertex, lastPoint, brush, strokeWidth)

        ' Direct2D 分别栅格化两条线时，公共端点可能留下一个缺口；用方形连接点补齐直角。
        Dim jointSize = Math.Max(1.0F, strokeWidth)
        context.FillRectangle(New RectangleF(vertex.X - jointSize / 2.0F,
                                             vertex.Y - jointSize / 2.0F,
                                             jointSize,
                                             jointSize), color)
    End Sub

    Private Shared Function OffsetRectangle(value As Rectangle, offset As Point) As Rectangle
        If value.IsEmpty Then Return Rectangle.Empty
        value.Offset(offset)
        Return value
    End Function

    Private Sub DrawSelectionForItem_GPU(context As D3D_PaintContext,
                                         it As ChatItem,
                                         itemIndex As Integer,
                                         areaItemRect As Rectangle,
                                         font As Font,
                                         lineHeight As Integer)
        If ShouldUseMarkdown(it) OrElse Not _hasSelection Then Return
        Dim rangeStart, rangeEnd As TextPos
        GetNormalizedSelection(rangeStart, rangeEnd)
        If itemIndex < rangeStart.ItemIndex OrElse itemIndex > rangeEnd.ItemIndex Then Return
        Dim selStart As Integer = If(itemIndex = rangeStart.ItemIndex, rangeStart.CharIndex, 0)
        Dim selEnd As Integer = If(itemIndex = rangeEnd.ItemIndex, rangeEnd.CharIndex, it.Text.Length)
        If selEnd <= selStart Then Return

        Dim textX As Integer = areaItemRect.X + it.TextOriginX
        Dim textY As Integer = areaItemRect.Y + it.TextOriginY - If(it.Kind = ChatItemKind.ToolCall, it.DetailScrollOffset, 0)
        If context.DirtyRectangle.Width > 0 AndAlso context.DirtyRectangle.Height > 0 Then
            Dim textWidth As Integer = Math.Max(1, it.BubbleRect.Right - (it.TextOriginX - it.BubbleRect.Left))
            Dim textHeight As Integer = Math.Max(lineHeight, it.LineRanges.Count * lineHeight)
            If Not context.IntersectsDirty(New Rectangle(textX, textY, textWidth, textHeight)) Then Return
        End If
        If it.Kind = ChatItemKind.ToolCall Then
            Dim clipRect = OffsetRectangle(it.DetailViewportRect, areaItemRect.Location)
            If clipRect.IsEmpty Then Return
            Using context.PushClip(New RectangleF(clipRect.X, clipRect.Y, clipRect.Width, clipRect.Height))
                DrawSelectionLines_GPU(context, it, font, lineHeight, textX, textY, selStart, selEnd, clipRect)
            End Using
            Return
        End If
        DrawSelectionLines_GPU(context, it, font, lineHeight, textX, textY, selStart, selEnd, Rectangle.Empty)
    End Sub

    Private Sub DrawSelectionLines_GPU(context As D3D_PaintContext,
                                       it As ChatItem,
                                       font As Font,
                                       lineHeight As Integer,
                                       textX As Integer,
                                       textY As Integer,
                                       selStart As Integer,
                                       selEnd As Integer,
                                       clipRect As Rectangle)
        For li = 0 To it.LineRanges.Count - 1
            Dim lineY = textY + li * lineHeight
            If Not clipRect.IsEmpty AndAlso (lineY + lineHeight < clipRect.Top OrElse lineY > clipRect.Bottom) Then Continue For
            If context.DirtyRectangle.Width > 0 AndAlso context.DirtyRectangle.Height > 0 AndAlso
               (lineY + lineHeight < context.DirtyRectangle.Top OrElse lineY > context.DirtyRectangle.Bottom) Then Continue For
            Dim lr = it.LineRanges(li)
            Dim lineS As Integer = lr.Start, lineE As Integer = lr.Start + lr.Length
            Dim a As Integer = Math.Max(selStart, lineS)
            Dim b As Integer = Math.Min(selEnd, lineE)
            If b <= a Then Continue For
            Dim line As String = it.Text.Substring(lr.Start, lr.Length)
            Dim preW As Integer = MeasureTextWidthCached(line.Substring(0, a - lineS), font, lineHeight)
            Dim segW As Integer = MeasureTextWidthCached(line.Substring(a - lineS, b - a), font, lineHeight)
            context.FillRectangle(New RectangleF(textX + preW, lineY, segW, lineHeight), _selectionBackColor)
        Next
    End Sub

    Private Sub DrawItemText_GPU(context As D3D_PaintContext,
                                 it As ChatItem,
                                 areaItemRect As Rectangle,
                                 font As Font,
                                 lineHeight As Integer)
        If Not it.IsVisible Then Return
        If it.Kind = ChatItemKind.TurnHeader OrElse it.Kind = ChatItemKind.ToolCall Then
            Dim header = it.HeaderRect
            Dim titleColor = If(it.IsError, _agentErrorColor, If(it.Kind = ChatItemKind.TurnHeader, _turnHeaderForeColor, _toolCallForeColor))
            Dim titleLeft = header.Left + header.Height
            Dim toolActionLeft = If(it.HeaderCopyButtonRect.IsEmpty,
                                    it.HeaderToggleButtonRect.Left,
                                    it.HeaderCopyButtonRect.Left)
            Dim rightReserve = If(it.Kind = ChatItemKind.ToolCall,
                                  header.Right - toolActionLeft + Dpi(4),
                                  Dpi(8))
            Dim titleRect As New RectangleF(areaItemRect.X + titleLeft,
                                            areaItemRect.Y + header.Top,
                                            Math.Max(0, header.Right - titleLeft - rightReserve),
                                            header.Height)
            context.DrawText(If(it.Title, ""), font, titleColor, titleRect,
                             Vortice.DirectWrite.TextAlignment.Leading,
                             Vortice.DirectWrite.ParagraphAlignment.Center)
            If it.Kind = ChatItemKind.TurnHeader OrElse Not it.IsExpanded Then Return
        End If
        If ShouldUseMarkdown(it) Then Return
        Dim isCard As Boolean = (it.Kind = ChatItemKind.Card)
        Dim foreColor As Color
        If isCard Then
            foreColor = _cardForeColor
        ElseIf it.Kind = ChatItemKind.UserMessage Then
            foreColor = _userBubbleForeColor
        ElseIf it.Kind = ChatItemKind.AssistantActivity Then
            foreColor = _activityForeColor
        ElseIf it.Kind = ChatItemKind.ToolCall Then
            foreColor = _toolCallDetailForeColor
        Else
            foreColor = _assistantBubbleForeColor
        End If
        Dim textX As Integer = areaItemRect.X + it.TextOriginX
        Dim textY As Integer = areaItemRect.Y + it.TextOriginY - If(it.Kind = ChatItemKind.ToolCall, it.DetailScrollOffset, 0)
        If it.Kind = ChatItemKind.ToolCall Then
            Dim clipRect = OffsetRectangle(it.DetailViewportRect, areaItemRect.Location)
            If clipRect.IsEmpty Then Return
            Using context.PushClip(New RectangleF(clipRect.X, clipRect.Y, clipRect.Width, clipRect.Height))
                DrawPlainTextLines_GPU(context, it, textX, textY, font, lineHeight, foreColor, clipRect)
            End Using
            Return
        End If
        DrawPlainTextLines_GPU(context, it, textX, textY, font, lineHeight, foreColor, Rectangle.Empty)
    End Sub

    Private Sub DrawPlainTextLines_GPU(context As D3D_PaintContext,
                                       it As ChatItem,
                                       textX As Integer,
                                       textY As Integer,
                                       font As Font,
                                       lineHeight As Integer,
                                       foreColor As Color,
                                       clipRect As Rectangle)
        Dim dirty = context.DirtyRectangle
        Dim textWidth As Integer = Math.Max(1, it.BubbleRect.Right - (it.TextOriginX - it.BubbleRect.Left))
        Dim textHeight As Integer = Math.Max(lineHeight, it.LineRanges.Count * lineHeight)
        If dirty.Width > 0 AndAlso dirty.Height > 0 AndAlso
           Not context.IntersectsDirty(New Rectangle(textX, textY, textWidth, textHeight)) Then Return

        For li = 0 To it.LineRanges.Count - 1
            Dim lineY = textY + li * lineHeight
            If Not clipRect.IsEmpty AndAlso (lineY + lineHeight < clipRect.Top OrElse lineY > clipRect.Bottom) Then Continue For
            If dirty.Width > 0 AndAlso dirty.Height > 0 AndAlso
               (lineY + lineHeight < dirty.Top OrElse lineY > dirty.Bottom) Then Continue For
            Dim lr = it.LineRanges(li)
            Dim line As String = it.Text.Substring(lr.Start, lr.Length)
            DrawLineWithLinks_GPU(context, it, line, lr.Start, textX, lineY, font, lineHeight, foreColor)
        Next
    End Sub

    Private Sub DrawMarkdownItem_GPU(context As D3D_PaintContext,
                                     it As ChatItem,
                                     areaItemRect As Rectangle,
                                     viewportRect As Rectangle)
        Dim renderer = it.MarkdownRenderer
        If renderer Is Nothing OrElse renderer.IsDisposed Then Return

        Dim origin As New Point(areaItemRect.X + it.TextOriginX, areaItemRect.Y + it.TextOriginY)
        Dim visibleLocalTop As Integer = Math.Max(0, viewportRect.Top - origin.Y)
        Dim visibleLocalBottom As Integer = Math.Min(renderer.ContentHeight, viewportRect.Bottom - origin.Y)
        If visibleLocalBottom <= visibleLocalTop Then Return

        Dim contentRect As New Rectangle(origin.X, origin.Y, Math.Max(1, renderer.DeviceLayout.Width), Math.Max(1, renderer.ContentHeight))
        If Not context.IntersectsDirty(contentRect) Then Return

        If context.DirtyRectangle.Width > 0 AndAlso context.DirtyRectangle.Height > 0 Then
            visibleLocalTop = Math.Max(visibleLocalTop, context.DirtyRectangle.Top - origin.Y)
            visibleLocalBottom = Math.Min(visibleLocalBottom, context.DirtyRectangle.Bottom - origin.Y)
            If visibleLocalBottom <= visibleLocalTop Then Return
        End If

        Dim clipSize As New Size(Math.Max(1, renderer.DeviceLayout.Width), Math.Max(1, renderer.ContentHeight))
        renderer.DrawEmbeddedContent_GPU(context, origin, clipSize, drawBackground:=False,
                                         visibleLocalTop:=visibleLocalTop,
                                         visibleLocalBottom:=visibleLocalBottom)
    End Sub

    Private Sub DrawLineWithLinks_GPU(context As D3D_PaintContext,
                                      it As ChatItem,
                                      line As String,
                                      lineStartCharIndex As Integer,
                                      x As Integer,
                                      y As Integer,
                                      font As Font,
                                      lineHeight As Integer,
                                      normalColor As Color)
        If String.IsNullOrEmpty(line) Then Return
        Dim curX As Integer = x
        Dim lineEnd As Integer = lineStartCharIndex + line.Length
        Dim p As Integer = lineStartCharIndex
        While p < lineEnd
            Dim link = FindLinkAt(it, p)
            If link.HasValue AndAlso link.Value.Start < lineEnd Then
                If link.Value.Start > p Then
                    DrawTextSegment_GPU(context, line, p - lineStartCharIndex, link.Value.Start - p,
                                        Nothing, curX, y, font, lineHeight, normalColor)
                End If
                Dim segE As Integer = Math.Min(lineEnd, link.Value.Start + link.Value.Length)
                Dim segStart As Integer = Math.Max(p, link.Value.Start)
                DrawTextSegment_GPU(context, line, segStart - lineStartCharIndex, segE - segStart,
                                    link.Value.Url, curX, y, font, lineHeight, normalColor)
                p = segE
            Else
                DrawTextSegment_GPU(context, line, p - lineStartCharIndex, lineEnd - p,
                                    Nothing, curX, y, font, lineHeight, normalColor)
                p = lineEnd
            End If
        End While
    End Sub

    Private Sub DrawTextSegment_GPU(context As D3D_PaintContext,
                                    line As String,
                                    startIndex As Integer,
                                    length As Integer,
                                    url As String,
                                    ByRef curX As Integer,
                                    y As Integer,
                                    font As Font,
                                    lineHeight As Integer,
                                    normalColor As Color)
        If length <= 0 Then Return
        Dim part As String = line.Substring(startIndex, length)
        Dim w As Integer = MeasureTextWidthCached(part, font, lineHeight)
        If url IsNot Nothing Then
            Dim col As Color = If(url = _hoverLinkUrl, _linkHoverColor, _linkColor)
            context.DrawText(part, font, col, New RectangleF(curX, y, w, lineHeight), Vortice.DirectWrite.TextAlignment.Leading, Vortice.DirectWrite.ParagraphAlignment.Center)
            If _linkUnderline Then
                Dim br = context.Compositor.BrushCache.GetSolidBrush(context.DeviceContext, col, context.DeviceGeneration)
                Dim underlineY As Integer = y + lineHeight - Dpi(_linkUnderlineOffset)
                context.DeviceContext.DrawLine(New Vector2(curX, underlineY),
                                               New Vector2(curX + w, underlineY),
                                               br,
                                               Math.Max(1.0F, Dpi(_linkUnderlineThickness)))
            End If
        Else
            context.DrawText(part, font, normalColor, New RectangleF(curX, y, w, lineHeight), Vortice.DirectWrite.TextAlignment.Leading, Vortice.DirectWrite.ParagraphAlignment.Center)
        End If
        curX += w
    End Sub

    Private Sub DrawScrollBar_GPU(context As D3D_PaintContext, scrollBarWidth As Integer)
        DrawScrollBarRenderer_GPU(context, _scrollBar, scrollBarWidth, Point.Empty)
    End Sub

    Private Sub DrawItemScrollBar_GPU(context As D3D_PaintContext, it As ChatItem, areaItemRect As Rectangle)
        DrawScrollBarRenderer_GPU(context, it.DetailScrollBar, Dpi(_scrollBarWidth), areaItemRect.Location)
    End Sub

    Private Sub DrawScrollBarRenderer_GPU(context As D3D_PaintContext,
                                          renderer As D3D_ScrollBarRenderer,
                                          scrollBarWidth As Integer,
                                          offset As Point)
        If renderer Is Nothing OrElse renderer.TrackRect.IsEmpty Then Return
        Dim width As Single = Math.Max(1.0F, scrollBarWidth)
        Dim trackArea As New RectangleF(offset.X + renderer.VisualLeft, offset.Y + renderer.TrackRect.Y, width, renderer.TrackRect.Height)
        Dim thumbArea As New RectangleF(offset.X + renderer.VisualLeft, offset.Y + renderer.ThumbRect.Y, width, renderer.ThumbRect.Height)
        FillRoundedRect_GPU(context, trackArea, Math.Min(width / 2.0F, trackArea.Height / 2.0F), _scrollBarTrackColor)
        Dim thumbColor = If(renderer.IsDragging OrElse renderer.IsHover, _scrollBarThumbHoverColor, _scrollBarThumbColor)
        FillRoundedRect_GPU(context, thumbArea, Math.Min(width / 2.0F, thumbArea.Height / 2.0F), thumbColor)
    End Sub

    Private Sub FillRoundedRect_GPU(context As D3D_PaintContext, rect As RectangleF, radius As Single, color As Color)
        If color.A = 0 OrElse rect.Width <= 0 OrElse rect.Height <= 0 Then Return
        Dim brush = context.Compositor.BrushCache.GetSolidBrush(context.DeviceContext, color, context.DeviceGeneration)
        If radius <= 0 Then
            context.DeviceContext.FillRectangle(D3D_PaintContext.ToRawRect(rect), brush)
            Return
        End If
        context.FillRoundedRectangle(rect, radius, brush)
    End Sub

    Private Sub DrawRoundedBorder_GPU(context As D3D_PaintContext, rect As RectangleF, radius As Single, color As Color, strokeWidth As Single)
        If color.A = 0 OrElse strokeWidth <= 0 OrElse rect.Width <= 0 OrElse rect.Height <= 0 Then Return
        Dim brush = context.Compositor.BrushCache.GetSolidBrush(context.DeviceContext, color, context.DeviceGeneration)
        If radius <= 0 Then
            context.DeviceContext.DrawRectangle(D3D_PaintContext.ToRawRect(rect), brush, strokeWidth)
            Return
        End If
        context.DrawRoundedRectangle(rect, radius, brush, strokeWidth)
    End Sub

    Private Function FindLinkAt(it As ChatItem, charIndex As Integer) As LinkSpan?
        it?.EnsureLinksCurrent()
        Dim nearest As LinkSpan? = Nothing
        For Each ls In it.LinkSpans
            If charIndex >= ls.Start AndAlso charIndex < ls.Start + ls.Length Then
                Return ls
            End If
            If ls.Start > charIndex Then
                If Not nearest.HasValue OrElse ls.Start < nearest.Value.Start Then
                    nearest = ls
                End If
            End If
        Next
        Return nearest
    End Function
#End Region
#Region "选区与点击"
    Private Sub GetNormalizedSelection(ByRef a As TextPos, ByRef b As TextPos)
        a = _selAnchor : b = _selCaret
        If a.ItemIndex > b.ItemIndex OrElse (a.ItemIndex = b.ItemIndex AndAlso a.CharIndex > b.CharIndex) Then
            Dim t = a : a = b : b = t
        End If
    End Sub

    Public Sub ClearSelection()
        Dim hadSelection As Boolean = _hasSelection OrElse HasAnyMarkdownSelection()
        _hasSelection = False
        _mouseSelecting = False
        _mouseSelectingMarkdown = False
        _selAnchor = New TextPos(-1, 0)
        _selCaret = New TextPos(-1, 0)
        ClearAllMarkdownSelections()
        If hadSelection Then RequestViewportRefresh()
    End Sub

    Public Sub SelectAllText()
        If _activeMarkdownRenderer IsNot Nothing AndAlso Not _activeMarkdownRenderer.IsDisposed Then
            _hasSelection = False
            _mouseSelecting = False
            ClearOtherMarkdownSelections(_activeMarkdownRenderer)
            _activeMarkdownRenderer.SelectAllEmbeddedText()
            Return
        End If

        If _items.Count = 0 Then Return
        ClearAllMarkdownSelections()
        _selAnchor = New TextPos(0, 0)
        Dim last = _items(_items.Count - 1)
        _selCaret = New TextPos(_items.Count - 1, last.Text.Length)
        _hasSelection = True
        RequestViewportRefresh()
    End Sub

    Public Function GetSelectedText() As String
        Dim markdownSelection = GetSelectedMarkdownRenderer()
        If markdownSelection IsNot Nothing Then Return markdownSelection.GetSelectedText()

        If Not _hasSelection Then Return ""
        Dim a, b As TextPos
        GetNormalizedSelection(a, b)
        If a.ItemIndex = b.ItemIndex Then
            Dim it = _items(a.ItemIndex)
            Return it.Text.Substring(a.CharIndex, Math.Max(0, b.CharIndex - a.CharIndex))
        End If
        Dim sb As New System.Text.StringBuilder()
        For i = a.ItemIndex To b.ItemIndex
            Dim it = _items(i)
            Dim s As Integer = If(i = a.ItemIndex, a.CharIndex, 0)
            Dim e As Integer = If(i = b.ItemIndex, b.CharIndex, it.Text.Length)
            sb.Append(it.Text.AsSpan(s, Math.Max(0, e - s)))
            If i < b.ItemIndex Then sb.AppendLine()
        Next
        Return sb.ToString()
    End Function

    Public Sub CopySelectionToClipboard()
        Dim s As String = GetSelectedText()
        If Not String.IsNullOrEmpty(s) Then
            Try
                Clipboard.SetText(s)
            Catch
            End Try
        End If
    End Sub

    Private Function HitTestMarkdown(pt As Point) As MarkdownHitInfo
        EnsureLayout()
        Dim area As Rectangle = GetContentArea()
        Dim firstVisible As Integer
        Dim lastVisible As Integer
        GetVisibleItemRange(area, firstVisible, lastVisible)

        For i = firstVisible To lastVisible
            Dim it = _items(i)
            If Not ShouldUseMarkdown(it) Then Continue For
            Dim md = it.MarkdownRenderer
            If md Is Nothing OrElse md.IsDisposed Then Continue For

            Dim r = GetItemViewportRect(i, area)
            If pt.Y < r.Top OrElse pt.Y > r.Bottom Then Continue For

            Dim textX As Integer = r.X + it.TextOriginX
            Dim textY As Integer = r.Y + it.TextOriginY
            Dim localX As Integer = pt.X - textX
            Dim localY As Integer = pt.Y - textY
            If localX < 0 OrElse localY < 0 OrElse localX >= md.DeviceLayout.Width OrElse localY >= md.ContentHeight Then Continue For

            Return New MarkdownHitInfo With {
                .Renderer = md,
                .LocalPoint = New Point(localX, localY),
                .ItemIndex = i
            }
        Next

        Return New MarkdownHitInfo()
    End Function

    Private Function TryGetMarkdownLocalPoint(renderer As MarkdownViewerCore,
                                             pt As Point,
                                             ByRef localPoint As Point) As Boolean
        localPoint = Point.Empty
        If renderer Is Nothing OrElse renderer.IsDisposed Then Return False

        EnsureLayout()
        Dim area As Rectangle = GetContentArea()
        If _activeMarkdownItemIndex >= 0 AndAlso _activeMarkdownItemIndex < _items.Count Then
            Dim activeItem = _items(_activeMarkdownItemIndex)
            If Object.ReferenceEquals(activeItem.MarkdownRenderer, renderer) Then
                Dim activeRect = GetItemViewportRect(_activeMarkdownItemIndex, area)
                localPoint = New Point(pt.X - (activeRect.X + activeItem.TextOriginX), pt.Y - (activeRect.Y + activeItem.TextOriginY))
                Return True
            End If
        End If

        For Each it In _items
            If Not Object.ReferenceEquals(it.MarkdownRenderer, renderer) Then Continue For
            Dim itemIndex As Integer = GetItemIndex(it)
            If itemIndex < 0 Then Return False
            Dim r = GetItemViewportRect(itemIndex, area)
            localPoint = New Point(pt.X - (r.X + it.TextOriginX), pt.Y - (r.Y + it.TextOriginY))
            Return True
        Next

        Return False
    End Function

    Private Sub ClearAllMarkdownSelections()
        For Each it In _items
            Dim renderer = it.MarkdownRenderer
            If renderer IsNot Nothing AndAlso Not renderer.IsDisposed Then renderer.ClearEmbeddedSelection()
        Next
        _activeMarkdownRenderer = Nothing
        _activeMarkdownItemIndex = -1
        _mouseSelectingMarkdown = False
    End Sub

    Private Sub ClearOtherMarkdownSelections(activeRenderer As MarkdownViewerCore)
        For Each it In _items
            Dim renderer = it.MarkdownRenderer
            If renderer Is Nothing OrElse renderer.IsDisposed Then Continue For
            If Not Object.ReferenceEquals(renderer, activeRenderer) Then renderer.ClearEmbeddedSelection()
        Next
    End Sub

    Private Function HasAnyMarkdownSelection() As Boolean
        Return GetSelectedMarkdownRenderer() IsNot Nothing
    End Function

    Private Function GetSelectedMarkdownRenderer() As MarkdownViewerCore
        If _activeMarkdownRenderer IsNot Nothing AndAlso
           Not _activeMarkdownRenderer.IsDisposed AndAlso
           _activeMarkdownRenderer.HasEmbeddedSelection Then
            Return _activeMarkdownRenderer
        End If

        For i As Integer = 0 To _items.Count - 1
            Dim it = _items(i)
            Dim renderer = it.MarkdownRenderer
            If renderer IsNot Nothing AndAlso
               Not renderer.IsDisposed AndAlso
               renderer.HasEmbeddedSelection Then
                _activeMarkdownRenderer = renderer
                _activeMarkdownItemIndex = i
                Return renderer
            End If
        Next

        _activeMarkdownItemIndex = -1
        Return Nothing
    End Function

    Private Sub ActivateLink(url As String, itemIndex As Integer)
        If String.IsNullOrEmpty(url) Then Return
        RaiseEvent LinkClicked(Me, New LinkClickedEventArgs With {.Url = url, .ItemIndex = itemIndex})
    End Sub

    Private Sub StoreMouseDownLink(link As LinkHitInfo)
        _mouseDownLinkUrl = link.Url
        _mouseDownLinkItemIndex = If(link.HasValue, link.ItemIndex, -1)
    End Sub

    Private Sub ClearMouseDownLink()
        _mouseDownLinkUrl = Nothing
        _mouseDownLinkItemIndex = -1
    End Sub

    Private Sub BeginMarkdownSelection(hit As MarkdownHitInfo)
        _hasSelection = False
        _mouseSelecting = False
        _selAnchor = New TextPos(-1, 0)
        _selCaret = New TextPos(-1, 0)
        ClearOtherMarkdownSelections(hit.Renderer)
        _activeMarkdownRenderer = hit.Renderer
        _activeMarkdownItemIndex = hit.ItemIndex
        _mouseSelectingMarkdown = True
        hit.Renderer.BeginEmbeddedSelection(hit.LocalPoint.X, hit.LocalPoint.Y)
        Capture = True
        RequestViewportRefresh()
    End Sub

    Private Sub BeginPlainTextSelection(pos As TextPos)
        ClearAllMarkdownSelections()
        _selAnchor = pos
        _selCaret = pos
        _hasSelection = False
        _mouseSelecting = True
        Capture = True
        RequestViewportRefresh()
    End Sub

    Private Sub UpdateMarkdownSelection(pt As Point)
        Dim local As Point = Point.Empty
        If TryGetMarkdownLocalPoint(_activeMarkdownRenderer, pt, local) Then
            _activeMarkdownRenderer.UpdateEmbeddedSelection(local.X, local.Y)
        End If
    End Sub

    Private Function EndMarkdownSelection() As Boolean
        Dim selectedMarkdown = _activeMarkdownRenderer
        Dim hadSelection As Boolean = selectedMarkdown IsNot Nothing AndAlso
                                      Not selectedMarkdown.IsDisposed AndAlso
                                      selectedMarkdown.HasEmbeddedSelection
        If selectedMarkdown IsNot Nothing AndAlso Not selectedMarkdown.IsDisposed Then selectedMarkdown.EndEmbeddedSelection()
        _mouseSelectingMarkdown = False
        Capture = False
        Return hadSelection
    End Function

    Private Sub ActivateMouseDownLinkIfClick(pt As Point, hadSelection As Boolean)
        If hadSelection OrElse String.IsNullOrEmpty(_mouseDownLinkUrl) Then
            ClearMouseDownLink()
            Return
        End If

        Dim link = HitTestLink(pt)
        If link.HasValue AndAlso
           link.ItemIndex = _mouseDownLinkItemIndex AndAlso
           String.Equals(link.Url, _mouseDownLinkUrl, StringComparison.Ordinal) Then
            ActivateLink(_mouseDownLinkUrl, _mouseDownLinkItemIndex)
        End If
        ClearMouseDownLink()
    End Sub

    Private Function HitTestText(pt As Point, ByRef result As TextPos, Optional snap As Boolean = True) As Boolean
        result = New TextPos(-1, 0)
        EnsureLayout()
        If _items.Count = 0 Then Return False

        Dim area As Rectangle = GetContentArea()
        Dim font As Font = Me.Font
        Dim lineHeight As Integer = GetLineHeight(font)
        Dim firstIndex As Integer
        Dim lastIndex As Integer

        If snap Then
            Dim contentY As Integer = pt.Y - area.Y + _滚动偏移
            firstIndex = FindFirstItemWithBottomAtOrAfter(contentY)
            If firstIndex >= _items.Count Then
                Dim last = _items(_items.Count - 1)
                result = New TextPos(_items.Count - 1, last.Text.Length)
                Return True
            End If
            lastIndex = _items.Count - 1
        Else
            GetVisibleItemRange(area, firstIndex, lastIndex)
        End If

        For i = firstIndex To lastIndex
            Dim it = _items(i)
            If ShouldUseMarkdown(it) Then Continue For
            Dim r = GetItemViewportRect(i, area)
            If pt.Y < r.Top Then
                If snap Then
                    result = New TextPos(i, 0) : Return True
                End If
                Continue For
            End If
            If pt.Y > r.Bottom Then Continue For
            ' 在该项垂直范围内
            Dim textX As Integer = r.X + it.TextOriginX
            Dim textY As Integer = r.Y + it.TextOriginY - If(it.Kind = ChatItemKind.ToolCall, it.DetailScrollOffset, 0)
            If it.Kind = ChatItemKind.ToolCall Then
                Dim detailRect = OffsetRectangle(it.DetailViewportRect, r.Location)
                If Not detailRect.Contains(pt) Then Continue For
            End If
            Dim relY As Integer = pt.Y - textY
            If it.LineRanges.Count = 0 Then
                result = New TextPos(i, 0) : Return True
            End If
            Dim li As Integer = Math.Max(0, Math.Min(it.LineRanges.Count - 1, relY \ Math.Max(1, lineHeight)))
            Dim lr = it.LineRanges(li)
            Dim line As String = it.Text.Substring(lr.Start, lr.Length)
            Dim col As Integer = D3D_TextMeasureHelper.FindColFromX_D2D(line, pt.X - textX, font, DpiScale(), GetTextFormatCacheForMeasure())
            result = New TextPos(i, lr.Start + col)
            Return True
        Next
        If snap AndAlso _items.Count > 0 Then
            Dim last = _items(_items.Count - 1)
            result = New TextPos(_items.Count - 1, last.Text.Length)
            Return True
        End If
        Return False
    End Function

    Private Function HitTestLink(pt As Point) As LinkHitInfo
        EnsureLayout()
        Dim area As Rectangle = GetContentArea()
        Dim firstVisible As Integer
        Dim lastVisible As Integer
        GetVisibleItemRange(area, firstVisible, lastVisible)

        Dim font As Font = Me.Font
        Dim lineHeight As Integer = GetLineHeight(font)
        For i = firstVisible To lastVisible
            Dim it = _items(i)
            Dim r = GetItemViewportRect(i, area)
            If pt.Y < r.Top OrElse pt.Y > r.Bottom Then Continue For
            Dim textX As Integer = r.X + it.TextOriginX
            Dim textY As Integer = r.Y + it.TextOriginY - If(it.Kind = ChatItemKind.ToolCall, it.DetailScrollOffset, 0)
            If it.Kind = ChatItemKind.ToolCall Then
                Dim detailRect = OffsetRectangle(it.DetailViewportRect, r.Location)
                If Not detailRect.Contains(pt) Then Continue For
            End If
            If ShouldUseMarkdown(it) Then
                Dim renderer = it.MarkdownRenderer
                If renderer Is Nothing OrElse renderer.IsDisposed Then Continue For
                Dim localX As Integer = pt.X - textX
                Dim localY As Integer = pt.Y - textY
                If localX < 0 OrElse localY < 0 OrElse localX >= renderer.DeviceLayout.Width OrElse localY >= renderer.ContentHeight Then Continue For
                Dim markdownUrl = renderer.HitTestEmbeddedLink(localX, localY)
                If markdownUrl IsNot Nothing Then Return New LinkHitInfo With {.Url = markdownUrl, .ItemIndex = i}
                Continue For
            End If
            Dim relY As Integer = pt.Y - textY
            If relY < 0 Then Continue For
            Dim li As Integer = relY \ Math.Max(1, lineHeight)
            If li < 0 OrElse li >= it.LineRanges.Count Then Continue For
            Dim lr = it.LineRanges(li)
            Dim line As String = it.Text.Substring(lr.Start, lr.Length)
            Dim col As Integer = D3D_TextMeasureHelper.FindColFromX_D2D(line, pt.X - textX, font, DpiScale(), GetTextFormatCacheForMeasure())
            Dim absCharIndex As Integer = lr.Start + col
            it.EnsureLinksCurrent()
            For Each ls In it.LinkSpans
                If absCharIndex >= ls.Start AndAlso absCharIndex < ls.Start + ls.Length Then
                    Return New LinkHitInfo With {.Url = ls.Url, .ItemIndex = i}
                End If
            Next
        Next
        Return New LinkHitInfo()
    End Function

    Private Function HitTestExpandableItem(pt As Point) As ChatItem
        EnsureLayout()
        Dim area = GetContentArea()
        If Not area.Contains(pt) Then Return Nothing
        Dim firstVisible As Integer
        Dim lastVisible As Integer
        GetVisibleItemRange(area, firstVisible, lastVisible)
        For i = firstVisible To lastVisible
            Dim it = _items(i)
            If it Is Nothing OrElse Not it.IsVisible OrElse
               (it.Kind <> ChatItemKind.TurnHeader AndAlso it.Kind <> ChatItemKind.ToolCall) Then Continue For
            Dim itemRect = GetItemViewportRect(i, area)
            Dim headerRect As New Rectangle(itemRect.X + it.HeaderRect.X,
                                            itemRect.Y + it.HeaderRect.Y,
                                            it.HeaderRect.Width,
                                            it.HeaderRect.Height)
            If headerRect.Contains(pt) Then Return it
        Next
        Return Nothing
    End Function

    Private Function HitTestToolAction(pt As Point) As ToolActionHitInfo
        EnsureLayout()
        Dim area = GetContentArea()
        If Not area.Contains(pt) Then Return New ToolActionHitInfo()
        Dim firstVisible As Integer
        Dim lastVisible As Integer
        GetVisibleItemRange(area, firstVisible, lastVisible)
        For i = firstVisible To lastVisible
            Dim it = _items(i)
            If it Is Nothing OrElse Not it.IsVisible OrElse it.Kind <> ChatItemKind.ToolCall Then Continue For
            Dim itemRect = GetItemViewportRect(i, area)
            Dim localPoint As New Point(pt.X - itemRect.X, pt.Y - itemRect.Y)
            If it.HeaderCopyButtonRect.Contains(localPoint) OrElse it.FooterCopyButtonRect.Contains(localPoint) Then
                Return New ToolActionHitInfo With {
                    .Item = it,
                    .Action = ToolActionKind.Copy,
                    .IsFooter = it.FooterCopyButtonRect.Contains(localPoint)
                }
            End If
            If it.HeaderToggleButtonRect.Contains(localPoint) OrElse
               (it.IsExpanded AndAlso it.FooterRect.Contains(localPoint)) Then
                Return New ToolActionHitInfo With {.Item = it, .Action = ToolActionKind.Toggle}
            End If
        Next
        Return New ToolActionHitInfo()
    End Function

    Private Function HitTestScrollableTool(pt As Point, ByRef localPoint As Point) As ChatItem
        localPoint = Point.Empty
        EnsureLayout()
        Dim area = GetContentArea()
        If Not area.Contains(pt) Then Return Nothing
        Dim firstVisible As Integer
        Dim lastVisible As Integer
        GetVisibleItemRange(area, firstVisible, lastVisible)
        For i = firstVisible To lastVisible
            Dim it = _items(i)
            If it Is Nothing OrElse Not it.IsVisible OrElse Not it.DetailScrollBarVisible Then Continue For
            Dim itemRect = GetItemViewportRect(i, area)
            Dim candidate As New Point(pt.X - itemRect.X, pt.Y - itemRect.Y)
            If it.DetailViewportRect.Contains(candidate) OrElse it.DetailScrollBar.TrackRect.Contains(candidate) Then
                localPoint = candidate
                Return it
            End If
        Next
        Return Nothing
    End Function

    Private Sub CopyToolDetails(item As ChatItem)
        If item Is Nothing Then Return
        Try
            Clipboard.SetText(If(item.Text, ""))
        Catch
        End Try
    End Sub

    Private Sub SetToolDetailScrollOffset(item As ChatItem, value As Integer)
        If item Is Nothing OrElse Not item.DetailScrollBarVisible Then Return
        Dim maxOffset = Math.Max(0, item.DetailContentHeight - item.DetailViewportRect.Height)
        Dim clamped = Math.Max(0, Math.Min(maxOffset, value))
        If item.DetailScrollOffset = clamped Then Return
        item.DetailScrollOffset = clamped
        UpdateToolDetailScrollBarLayout(item)
        RequestItemRefresh(item)
    End Sub

    Private Function GetToolLocalPoint(item As ChatItem, clientPoint As Point) As Point
        If item Is Nothing OrElse item.CachedIndex < 0 Then Return clientPoint
        Dim itemRect = GetItemViewportRect(item.CachedIndex, GetContentArea())
        Return New Point(clientPoint.X - itemRect.X, clientPoint.Y - itemRect.Y)
    End Function

    Private Function UpdateToolScrollHover(clientPoint As Point) As Boolean
        Dim localPoint As Point
        Dim nextItem = HitTestScrollableTool(clientPoint, localPoint)
        Dim previousItem = _hoverToolScrollItem
        Dim changed As Boolean = False
        If Not Object.ReferenceEquals(previousItem, nextItem) Then
            If previousItem IsNot Nothing AndAlso previousItem.DetailScrollBar.ResetHover() Then changed = True
            _hoverToolScrollItem = nextItem
            changed = True
        End If
        If nextItem IsNot Nothing AndAlso nextItem.DetailScrollBar.UpdateHover(localPoint) Then changed = True
        If changed Then RequestItemRefresh(previousItem, nextItem)
        Return changed
    End Function

    Private Function UpdateToolCopyHover(toolAction As ToolActionHitInfo) As Boolean
        Dim nextItem = If(toolAction.Action = ToolActionKind.Copy, toolAction.Item, Nothing)
        Dim nextIsFooter = nextItem IsNot Nothing AndAlso toolAction.IsFooter
        If Object.ReferenceEquals(_hoverToolCopyItem, nextItem) AndAlso
           _hoverToolCopyIsFooter = nextIsFooter Then Return False
        Dim previousItem = _hoverToolCopyItem
        _hoverToolCopyItem = nextItem
        _hoverToolCopyIsFooter = nextIsFooter
        RequestItemRefresh(previousItem, nextItem)
        Return True
    End Function
#End Region
#Region "鼠标与键盘"
    Protected Overrides Sub OnMouseDown(e As MouseEventArgs)
        MyBase.OnMouseDown(e)
        Me.Focus()
        EnsureLayout()

        If e.Button = MouseButtons.Left Then
            ' 滚动条优先
            If _scrollBarVisible AndAlso _scrollBar.BeginDrag(e.Location, _滚动偏移) Then
                _smoothScrollAnimator.StopAnimation()
                Capture = True
                RequestViewportRefresh()
                Return
            End If
            If _scrollBarVisible AndAlso _scrollBar.TrackRect.Contains(e.Location) Then
                Dim viewH = ContentViewportHeight()
                Dim totalH = Math.Max(viewH, _contentHeight)
                SetScrollOffset(_scrollBar.TrackClick(e.Location, _滚动偏移, totalH, viewH))
                Return
            End If

            Dim toolAction = HitTestToolAction(e.Location)
            If toolAction.HasValue Then
                If toolAction.Action = ToolActionKind.Copy Then
                    CopyToolDetails(toolAction.Item)
                Else
                    toolAction.Item.IsExpanded = Not toolAction.Item.IsExpanded
                End If
                ClearSelection()
                Return
            End If

            Dim toolLocalPoint As Point
            Dim scrollableTool = HitTestScrollableTool(e.Location, toolLocalPoint)
            If scrollableTool IsNot Nothing Then
                If scrollableTool.DetailScrollBar.BeginDrag(toolLocalPoint, scrollableTool.DetailScrollOffset) Then
                    _activeToolScrollItem = scrollableTool
                    Capture = True
                    RequestItemRefresh(scrollableTool)
                    Return
                End If
                If scrollableTool.DetailScrollBar.TrackRect.Contains(toolLocalPoint) Then
                    SetToolDetailScrollOffset(scrollableTool,
                        scrollableTool.DetailScrollBar.TrackClick(toolLocalPoint,
                                                                  scrollableTool.DetailScrollOffset,
                                                                  scrollableTool.DetailContentHeight,
                                                                  scrollableTool.DetailViewportRect.Height))
                    Return
                End If
            End If

            Dim expandableItem = HitTestExpandableItem(e.Location)
            If expandableItem IsNot Nothing Then
                expandableItem.IsExpanded = Not expandableItem.IsExpanded
                ClearSelection()
                Return
            End If

            ' 链接点击
            StoreMouseDownLink(HitTestLink(e.Location))

            If _selectableText Then
                Dim mdHit = HitTestMarkdown(e.Location)
                If mdHit.HasValue Then
                    BeginMarkdownSelection(mdHit)
                    Return
                End If

                Dim pos As TextPos
                If HitTestText(e.Location, pos, snap:=True) Then
                    BeginPlainTextSelection(pos)
                    Return
                End If
            End If

            If Not String.IsNullOrEmpty(_mouseDownLinkUrl) Then
                ActivateLink(_mouseDownLinkUrl, _mouseDownLinkItemIndex)
                ClearMouseDownLink()
                Return
            End If
        End If
    End Sub

    Protected Overrides Sub OnMouseMove(e As MouseEventArgs)
        MyBase.OnMouseMove(e)
        If _activeToolScrollItem IsNot Nothing AndAlso _activeToolScrollItem.DetailScrollBar.IsDragging Then
            Dim localPoint = GetToolLocalPoint(_activeToolScrollItem, e.Location)
            SetToolDetailScrollOffset(_activeToolScrollItem,
                _activeToolScrollItem.DetailScrollBar.DragMove(localPoint.Y,
                                                                _activeToolScrollItem.DetailContentHeight,
                                                                _activeToolScrollItem.DetailViewportRect.Height))
            Return
        End If
        If _scrollBar.IsDragging Then
            Dim viewH = ContentViewportHeight()
            Dim totalH = Math.Max(viewH, _contentHeight)
            SetScrollOffset(_scrollBar.DragMove(e.Y, totalH, viewH))
            Return
        End If

        If _mouseSelectingMarkdown Then
            UpdateMarkdownSelection(e.Location)
            AutoScrollSelectionAtEdge(e.Y)
            Return
        End If

        If _mouseSelecting Then
            Dim pos As TextPos
            If HitTestText(e.Location, pos, snap:=True) Then
                If pos <> _selCaret Then
                    _selCaret = pos
                    _hasSelection = (_selAnchor <> _selCaret)
                    RequestViewportRefresh()
                End If
            End If
            ' 边缘自动滚动
            AutoScrollSelectionAtEdge(e.Y)
            Return
        End If

        ' 悬停光标
        Dim toolAction = HitTestToolAction(e.Location)
        UpdateToolCopyHover(toolAction)
        Dim expandableItem = HitTestExpandableItem(e.Location)
        Dim link = HitTestLink(e.Location)
        If Not String.Equals(link.Url, _hoverLinkUrl, StringComparison.Ordinal) Then
            _hoverLinkUrl = link.Url
            RequestViewportRefresh()
        End If
        Dim desiredCursor As Cursor
        If toolAction.HasValue OrElse expandableItem IsNot Nothing OrElse link.HasValue Then
            desiredCursor = Cursors.Hand
        ElseIf _selectableText AndAlso GetContentArea().Contains(e.Location) Then
            desiredCursor = Cursors.IBeam
        Else
            desiredCursor = Cursors.Default
        End If
        If Cursor IsNot desiredCursor Then Cursor = desiredCursor

        If _scrollBarVisible Then
            If _scrollBar.UpdateHover(e.Location) Then RequestViewportRefresh()
        ElseIf _scrollBar.ResetHover() Then
            RequestViewportRefresh()
        End If
        UpdateToolScrollHover(e.Location)
    End Sub

    Protected Overrides Sub OnMouseUp(e As MouseEventArgs)
        MyBase.OnMouseUp(e)
        If _activeToolScrollItem IsNot Nothing Then
            Dim activeItem = _activeToolScrollItem
            _activeToolScrollItem.DetailScrollBar.EndDrag()
            _activeToolScrollItem = Nothing
            Capture = False
            RequestItemRefresh(activeItem)
        End If
        If _scrollBar.IsDragging Then
            _scrollBar.EndDrag()
            Capture = False
            RequestViewportRefresh()
        End If
        If _mouseSelectingMarkdown Then
            Dim hadSelection As Boolean = EndMarkdownSelection()
            If e.Button = MouseButtons.Left Then ActivateMouseDownLinkIfClick(e.Location, hadSelection)
            Return
        End If

        If _mouseSelecting Then
            Dim hadSelection As Boolean = _hasSelection
            _mouseSelecting = False
            Capture = False

            If e.Button = MouseButtons.Left Then ActivateMouseDownLinkIfClick(e.Location, hadSelection)
        End If

    End Sub

    Protected Overrides Sub OnMouseLeave(e As EventArgs)
        MyBase.OnMouseLeave(e)
        If _hoverLinkUrl IsNot Nothing Then
            _hoverLinkUrl = Nothing
            RequestViewportRefresh()
        End If
        UpdateToolCopyHover(New ToolActionHitInfo())
        If _scrollBar.ResetHover() Then RequestViewportRefresh()
        UpdateToolScrollHover(New Point(Integer.MinValue, Integer.MinValue))
        Cursor = Cursors.Default
    End Sub

    Private Function WheelPixels(delta As Integer, pageHeight As Integer) As Integer
        Dim stepPixels As Integer
        If _wheelStep > 0 Then
            stepPixels = Dpi(_wheelStep)
        Else
            Dim lines = SystemInformation.MouseWheelScrollLines
            If lines = 0 Then Return 0
            stepPixels = If(lines < 0, pageHeight, GetLineHeight(Font) * lines)
        End If

        ' 高精度滚轮可能分多次发送一格，保留不足一像素的余量。
        Dim distance = _wheelRemainder - CDbl(delta) * stepPixels / SystemInformation.MouseWheelScrollDelta
        Dim pixels = CInt(Math.Round(distance))
        _wheelRemainder = distance - pixels
        Return pixels
    End Function

    Private Sub ScrollByWheel(delta As Integer)
        Dim pixels = WheelPixels(delta, ContentViewportHeight())
        If pixels <> 0 Then ScrollByPixels(pixels, animate:=True)
    End Sub

    Protected Overrides Sub OnMouseWheel(e As MouseEventArgs)
        If D3D_FrameTimeline.Log.IsEnabled() AndAlso IsHandleCreated Then
            D3D_FrameTimeline.Log.ScrollInput(Handle.ToInt64(), e.Delta, Stopwatch.GetTimestamp())
        End If
        MyBase.OnMouseWheel(e)
        Dim localPoint As Point
        Dim scrollableTool = HitTestScrollableTool(e.Location, localPoint)
        If scrollableTool IsNot Nothing Then
            Dim pixels = WheelPixels(e.Delta, scrollableTool.DetailViewportRect.Height)
            If pixels <> 0 Then SetToolDetailScrollOffset(scrollableTool, scrollableTool.DetailScrollOffset + pixels)
            Return
        End If
        If D3D_FrameTimeline.Log.IsEnabled() AndAlso IsHandleCreated Then
            EnsureLayout()
            D3D_FrameTimeline.Log.ScrollRangeSample(Handle.ToInt64(), GetMaxScrollOffset(), Stopwatch.GetTimestamp())
        End If
        ScrollByWheel(e.Delta)
    End Sub

    Protected Overrides Sub OnSizeChanged(e As EventArgs)
        MyBase.OnSizeChanged(e)
        RequestGpuRender()
    End Sub

    Protected Overrides Sub OnFontChanged(e As EventArgs)
        MyBase.OnFontChanged(e)
        InvalidateAllItemsLayout()
        InvalidateMarkdownRenderers()
        InvalidateGpuTextResources()
        RequestGpuRender()
    End Sub

    Protected Overrides Sub OnDpiChangedAfterParent(e As EventArgs)
        MyBase.OnDpiChangedAfterParent(e)
        If Not D3D_UIScale.Layout(Me).PendingDpi Then OnUIScaleChanged()
    End Sub

    Private Sub OnUIScaleChanged() Implements IUIScaleAware.OnUIScaleChanged
        InvalidateMeasureCache()
        InvalidateMarkdownRenderers()
        InvalidateAllItemsLayout()
        InvalidateGpuTextResources()
        RequestGpuRender()
    End Sub

    Protected Overrides Function IsInputKey(keyData As Keys) As Boolean
        Select Case keyData
            Case Keys.Up, Keys.Down, Keys.PageUp, Keys.PageDown, Keys.Home, Keys.End
                Return True
        End Select
        Return MyBase.IsInputKey(keyData)
    End Function

    Protected Overrides Sub OnKeyDown(e As KeyEventArgs)
        MyBase.OnKeyDown(e)
        If e.Control AndAlso e.KeyCode = Keys.C Then
            CopySelectionToClipboard() : e.Handled = True : Return
        End If
        If e.Control AndAlso e.KeyCode = Keys.A Then
            SelectAllText() : e.Handled = True : Return
        End If
        Dim wheelStep As Integer = Dpi(If(_wheelStep > 0, _wheelStep, 40))
        Select Case e.KeyCode
            Case Keys.Up
                SetScrollOffset(_滚动偏移 - wheelStep)
            Case Keys.Down
                SetScrollOffset(_滚动偏移 + wheelStep)
            Case Keys.PageUp
                SetScrollOffset(_滚动偏移 - ContentViewportHeight())
            Case Keys.PageDown
                SetScrollOffset(_滚动偏移 + ContentViewportHeight())
            Case Keys.Home
                SetScrollOffset(0)
            Case Keys.End
                EnsureLayout()
                SetScrollOffset(GetMaxScrollOffset())
        End Select
    End Sub
#End Region
    '__APPEND_POINT__
End Class

Friend Structure LineRange
    Public Start As Integer
    Public Length As Integer
    Public Sub New(s As Integer, l As Integer)
        Start = s : Length = l
    End Sub
End Structure

Friend Structure LinkSpan
    Public Start As Integer
    Public Length As Integer
    Public Url As String
    Public Sub New(s As Integer, l As Integer, u As String)
        Start = s : Length = l : Url = u
    End Sub
End Structure

Friend Module ChatTextHelper
    Private ReadOnly _linkRegex As New Regex("https?://[^\s\u4e00-\u9fff]+|www\.[^\s\u4e00-\u9fff]+",
                                              RegexOptions.IgnoreCase Or RegexOptions.Compiled)

    Public Sub RescanLinks(text As String, target As List(Of LinkSpan))
        target.Clear()
        If String.IsNullOrEmpty(text) Then Return
        For Each m As Match In _linkRegex.Matches(text)
            Dim url As String = m.Value
            If url.StartsWith("www.", StringComparison.OrdinalIgnoreCase) Then url = "http://" & url
            target.Add(New LinkSpan(m.Index, m.Length, url))
        Next
    End Sub

    ''' <summary>把文本按 maxWidth 折行（按字符），兼容 CRLF/LF/CR 换行。</summary>
    Public Sub WrapLines(text As String, font As Font, lineHeight As Integer, maxWidth As Integer,
                         output As List(Of LineRange),
                         Optional measureWidth As Func(Of String, Font, Integer, Integer) = Nothing)
        output.Clear()
        If text Is Nothing Then text = ""
        Dim n As Integer = text.Length
        If n = 0 Then
            output.Add(New LineRange(0, 0))
            Return
        End If

        Dim i As Integer = 0
        While i < n
            ' 找到下一个换行，行内容不包含 CR/LF 控制字符。
            Dim eol As Integer = FindNextLineBreak(text, i, n)
            Dim segEnd As Integer = If(eol < 0, n, eol)
            ' 在 [i, segEnd) 内按宽度分段
            Dim p As Integer = i
            While p < segEnd
                Dim fitLen As Integer = FitLength(text, p, segEnd, font, lineHeight, maxWidth, measureWidth)
                If fitLen <= 0 Then fitLen = 1
                output.Add(New LineRange(p, fitLen))
                p += fitLen
            End While
            If segEnd = i Then
                output.Add(New LineRange(i, 0))
            End If
            If eol < 0 Then
                i = n
            Else
                i = eol + 1
                If text(eol) = ControlChars.Cr AndAlso i < n AndAlso text(i) = ControlChars.Lf Then i += 1
                If i = n Then output.Add(New LineRange(n, 0))
            End If
        End While

        If output.Count = 0 Then output.Add(New LineRange(0, 0))
    End Sub

    Private Function FindNextLineBreak(text As String, start As Integer, [end] As Integer) As Integer
        For i As Integer = start To [end] - 1
            Dim ch As Char = text(i)
            If ch = ControlChars.Cr OrElse ch = ControlChars.Lf Then Return i
        Next
        Return -1
    End Function

    Private Function FitLength(text As String, start As Integer, [end] As Integer,
                               font As Font, lineHeight As Integer, maxWidth As Integer,
                               measureWidth As Func(Of String, Font, Integer, Integer)) As Integer
        Dim total As Integer = [end] - start
        If total <= 0 Then Return 0
        Dim full As String = If(start = 0 AndAlso total = text.Length, text, text.Substring(start, total))
        If InvokeMeasureWidth(full, font, lineHeight, measureWidth) <= maxWidth Then Return total
        Dim lo As Integer = 1, hi As Integer = total
        While lo < hi
            Dim mid As Integer = (lo + hi + 1) \ 2
            If InvokeMeasureWidth(text.Substring(start, mid), font, lineHeight, measureWidth) <= maxWidth Then
                lo = mid
            Else
                hi = mid - 1
            End If
        End While
        Return lo
    End Function

    Private Function InvokeMeasureWidth(text As String, font As Font, lineHeight As Integer,
                                        measureWidth As Func(Of String, Font, Integer, Integer)) As Integer
        If measureWidth IsNot Nothing Then Return measureWidth(text, font, lineHeight)
        Return D3D_TextMeasureHelper.MeasureTextWidth(text, font, lineHeight)
    End Function
End Module
