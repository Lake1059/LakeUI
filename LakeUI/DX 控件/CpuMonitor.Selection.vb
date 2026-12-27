Imports System.ComponentModel

Partial Public Class CpuMonitor
    Public Event SelectedCoresChanged As EventHandler
    Private ReadOnly 已选核心 As New HashSet(Of Integer)
    Private ReadOnly 长按计时器 As New System.Windows.Forms.Timer With {.Interval = 3000}
    Private 拖动按键 As MouseButtons
    Private 起点原选中 As Boolean
    Private 起点核心 As Integer
    Private 正在连续选择 As Boolean
    Private 长按已达标 As Boolean
    Private 长按起点 As Point
    Private 允许选择 As Boolean = False
    Private 联动核心 As Integer()()

    <Category("核心选择"), Description("启用鼠标点击、拖动选择和长按全选或清空。关闭时仅显示性能监控。"), DefaultValue(False)>
    Public Property SelectionEnabled As Boolean
        Get
            Return 允许选择
        End Get
        Set(value As Boolean)
            If Not value Then 结束拖动()
            SetValue(允许选择, value)
        End Set
    End Property

    ''' <summary>按全局逻辑处理器顺序指定分组，同组的格子联动选择。传入 Nothing 恢复单格选择。</summary>
    Public Sub SetSelectionGroups(groupIds As Integer())
        结束拖动()
        If groupIds Is Nothing Then
            联动核心 = Nothing
            Return
        End If
        If groupIds.Length <> 逻辑核心数 Then Throw New ArgumentException("分组数量必须与逻辑处理器数量一致。", NameOf(groupIds))
        Dim groups = Enumerable.Range(0, groupIds.Length).GroupBy(Function(i) groupIds(i)).ToDictionary(Function(g) g.Key, Function(g) g.ToArray())
        联动核心 = groupIds.Select(Function(id) groups(id)).ToArray()
        SelectedCores = SelectedCores
    End Sub

    <Browsable(False), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)>
    Public Property SelectedCores As Integer()
        Get
            Return 已选核心.OrderBy(Function(i) i).ToArray()
        End Get
        Set(value As Integer())
            Dim count = 逻辑核心数
            Dim indices = If(value, Array.Empty(Of Integer)()).Where(Function(i) i >= 0 AndAlso i < count).ToArray()
            If 联动核心 IsNot Nothing Then indices = indices.SelectMany(Function(i) 联动核心(i)).Distinct().ToArray()
            If 已选核心.SetEquals(indices) Then Return
            已选核心.Clear()
            已选核心.UnionWith(indices)
            通知选择变化()
        End Set
    End Property

    Private Function 命中核心(p As Point) As Integer
        Dim layout = 获取绘制布局()
        If layout IsNot Nothing Then
            For Each item In layout.Items
                If item.CellRect.Contains(p.X, p.Y) Then Return item.GlobalIndex
            Next
        End If
        Return -1
    End Function

    Private Sub 通知选择变化()
        清除布局缓存()
        请求GPU渲染()
        RaiseEvent SelectedCoresChanged(Me, EventArgs.Empty)
    End Sub

    Protected Overrides Sub OnMouseDown(e As MouseEventArgs)
        MyBase.OnMouseDown(e)
        If Not 允许选择 OrElse 拖动按键 <> MouseButtons.None OrElse
           (e.Button <> MouseButtons.Left AndAlso e.Button <> MouseButtons.Right) Then Return
        起点核心 = 命中核心(e.Location)
        If 起点核心 < 0 Then Return

        Capture = True
        拖动按键 = e.Button
        起点原选中 = 已选核心.Contains(起点核心)
        长按起点 = e.Location
        长按计时器.Start()
    End Sub

    Protected Overrides Sub OnMouseMove(e As MouseEventArgs)
        MyBase.OnMouseMove(e)
        If 拖动按键 = MouseButtons.None OrElse 长按已达标 Then Return
        If e.Location <> 长按起点 Then 长按计时器.Stop()
        Dim index = 命中核心(e.Location)
        If index < 0 OrElse index = 起点核心 Then Return
        ' 即使目标状态相同，也已经是拖动，回到起点松键时不能当成单击。
        正在连续选择 = True
        设置单格(index, 起点原选中)
    End Sub

    Private Sub 长按到期(sender As Object, e As EventArgs)
        长按计时器.Stop()
        长按已达标 = (Control.MouseButtons And 拖动按键) <> MouseButtons.None AndAlso
                     PointToClient(Control.MousePosition) = 长按起点
    End Sub

    Private Sub 设置单格(index As Integer, 选中 As Boolean)
        If 已选核心.Contains(index) = 选中 Then Return
        If 联动核心 Is Nothing Then
            If 选中 Then 已选核心.Add(index) Else 已选核心.Remove(index)
        ElseIf 选中 Then
            已选核心.UnionWith(联动核心(index))
        Else
            已选核心.ExceptWith(联动核心(index))
        End If
        通知选择变化()
    End Sub

    Private Sub 结束拖动()
        If 拖动按键 = MouseButtons.None Then Return
        拖动按键 = MouseButtons.None
        长按计时器.Stop()
        长按已达标 = False
        正在连续选择 = False
        If Capture Then Capture = False
    End Sub

    Protected Overrides Sub OnMouseUp(e As MouseEventArgs)
        If e.Button = 拖动按键 AndAlso 拖动按键 <> MouseButtons.None Then
            Try
                If 长按已达标 Then
                    SelectedCores = If(拖动按键 = MouseButtons.Left, Enumerable.Range(0, 逻辑核心数).ToArray(), Array.Empty(Of Integer)())
                Else
                    Dim 终点 = 命中核心(e.Location)
                    If 正在连续选择 Then
                        If 终点 >= 0 AndAlso 终点 <> 起点核心 Then 设置单格(终点, 起点原选中)
                    ElseIf 终点 = 起点核心 Then
                        设置单格(起点核心, e.Button = MouseButtons.Left AndAlso Not 起点原选中)
                    End If
                End If
            Finally
                结束拖动()
            End Try
        End If
        MyBase.OnMouseUp(e)
    End Sub

    Protected Overrides Sub OnMouseCaptureChanged(e As EventArgs)
        If Not Capture Then 结束拖动()
        MyBase.OnMouseCaptureChanged(e)
    End Sub

    Private _selectedBorderThicknessValue As Single = 2F
    <Category("核心选择"), DefaultValue(2F)>
    Public Property SelectedCellBorderThickness As Single
        Get
            Return _selectedBorderThicknessValue
        End Get
        Set(value As Single)
            SetValue(_selectedBorderThicknessValue, Math.Max(0F, value))
        End Set
    End Property

    Private _selectedBorderColorValue As Color = Color.FromArgb(24, 117, 68)
    <Category("核心选择"), DefaultValue(GetType(Color), "24, 117, 68")>
    Public Property SelectedCellBorderColor As Color
        Get
            Return _selectedBorderColorValue
        End Get
        Set(value As Color)
            SetValue(_selectedBorderColorValue, value)
        End Set
    End Property

    Private _selectedBackColorValue As Color = Color.FromArgb(72, 40, 180, 95)
    <Category("核心选择"), DefaultValue(GetType(Color), "72, 40, 180, 95")>
    Public Property SelectedCellBackColor As Color
        Get
            Return _selectedBackColorValue
        End Get
        Set(value As Color)
            SetValue(_selectedBackColorValue, value)
        End Set
    End Property

    Private _selectedForeColorValue As Color = Color.White
    <Category("核心选择"), DefaultValue(GetType(Color), "White")>
    Public Property SelectedCellForeColor As Color
        Get
            Return _selectedForeColorValue
        End Get
        Set(value As Color)
            SetValue(_selectedForeColorValue, value)
        End Set
    End Property
End Class
