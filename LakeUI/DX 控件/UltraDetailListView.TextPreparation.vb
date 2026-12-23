Imports System.Threading.Tasks
Imports Vortice.DirectWrite

Partial Public Class UltraDetailListView
    Private Const PrefetchRows As Integer = 4
    Private Const PrefetchTexts As Integer = 16
    Private Const MaxPreparedTexts As Integer = 384
    Private Const ClipMeasureFlags As TextFormatFlags = TextFormatFlags.Left Or TextFormatFlags.Top Or TextFormatFlags.NoPadding Or TextFormatFlags.SingleLine
    Private Shared ReadOnly measureOnOwner As Func(Of String, (Owner As UltraDetailListView, Face As Font), Integer) =
        Function(text, state) state.Owner.测量文本宽度(text, state.Face, ClipMeasureFlags)
    Private preparedClipText As Dictionary(Of (String, Integer), String)
    Private clipWork As Task(Of String())
    Private clipRequests As (Text As String, Width As Integer)()
    Private clipFirstRow As Integer = -1
    Private clipDirection As Integer = 1
    Private clipViewport As Size
    Private clipRowWidth As Integer
    Private clipEpoch As Integer
    Private clipWorkEpoch As Integer
    Friend PreparedClipTextHits As Integer
    Friend SyncClipTextCalls As Integer

    Private Sub ClearClipTextPreparation()
        preparedClipText?.Clear()
        clipRequests = Nothing
        clipEpoch += 1
        clipFirstRow = -1
        clipDirection = 1
    End Sub

    Private Sub PrepareClipTextForViewport(content As Rectangle, rowWidth As Integer)
        If GlobalOptions.CpuCacheBudgetBytes = 0 OrElse Not IsHandleCreated OrElse Not Visible Then Return
        If clipWork IsNot Nothing Then
            If Not clipWork.IsCompleted Then Return
            If clipWorkEpoch = clipEpoch AndAlso clipWork.IsCompletedSuccessfully AndAlso clipRequests IsNot Nothing Then
                If preparedClipText Is Nothing Then preparedClipText = New Dictionary(Of (String, Integer), String)()
                If preparedClipText.Count + clipRequests.Length > MaxPreparedTexts Then preparedClipText.Clear()
                For i = 0 To clipRequests.Length - 1
                    preparedClipText(clipRequests(i)) = clipWork.Result(i)
                Next
            ElseIf clipWork.IsFaulted Then
                Trace.TraceWarning("List text prefetch failed: {0}", clipWork.Exception.GetBaseException().Message)
            End If
            clipWork = Nothing
            clipRequests = Nothing
        End If
        If clipFirstRow = _scrollOffset AndAlso clipViewport = content.Size AndAlso clipRowWidth = rowWidth Then Return
        If clipFirstRow >= 0 AndAlso clipFirstRow <> _scrollOffset Then clipDirection = Math.Sign(_scrollOffset - clipFirstRow)
        clipFirstRow = _scrollOffset
        clipViewport = content.Size
        clipRowWidth = rowWidth
        If 自动换行 AndAlso Not _columns.Any(Function(column) column.WordWrapHeightFixed) Then Return
        Dim first = If(clipDirection > 0, _scrollOffset + 估算可见行数(), _scrollOffset - 1)
        Dim requests As New List(Of (Text As String, Width As Integer))(PrefetchTexts)
        Dim baseFont = Font
        Dim pad = Dpi(项内边距).Horizontal
        Dim check = 获取复选框区域宽度()
        For i = first To first + clipDirection * (PrefetchRows - 1) Step clipDirection
            If i < 0 OrElse i >= _displayRows.Count OrElse requests.Count >= PrefetchTexts Then Exit For
            Dim row = _displayRows(i)
            If row.Type <> DisplayRowType.Item Then Continue For
            Dim item = row.Item
            Dim columns = If(_columns.Count > 0, Math.Min(item.SubItems.Count, _columns.Count), Math.Min(1, item.SubItems.Count))
            For col = 0 To columns - 1
                If requests.Count >= PrefetchTexts Then Exit For
                If 自动换行 AndAlso (_columns.Count = 0 OrElse Not _columns(col).WordWrapHeightFixed) Then Continue For
                Dim w = If(_columns.Count > 0, _columns(col).Width, rowWidth) - pad
                If col = 0 Then w -= check + 获取图标区域宽度(item)
                Dim cell = item.SubItems(col)
                ConsiderClipText(requests, cell.Text, cell.Font, baseFont, w)
                For Each line In cell.ExtraLines
                    If requests.Count >= PrefetchTexts Then Exit For
                    ConsiderClipText(requests, line.Text, line.Font, baseFont, w)
                Next
            Next
            If Not 自动换行 Then
                Dim w = If(_columns.Count > 0, 获取总列宽(), rowWidth) - pad
                For Each line In item.BottomLines
                    If requests.Count >= PrefetchTexts Then Exit For
                    ConsiderClipText(requests, line.Text, line.Font, baseFont, w)
                Next
            End If
        Next
        If requests.Count = 0 Then Return
        Dim snapshot As New D3D_TextSupport.FontSnapshot(baseFont, DpiScale(), True)
        Dim data = requests.ToArray()
        clipWork = D3D_BackgroundWork.TryRun(Function() PrepareClipText(data, snapshot))
        If clipWork IsNot Nothing Then
            clipRequests = data
            clipWorkEpoch = clipEpoch
        End If
    End Sub

    Private Sub ConsiderClipText(requests As List(Of (String, Integer)), text As String, font As Font, baseFont As Font, width As Integer)
        If width <= 0 OrElse String.IsNullOrEmpty(text) OrElse text.Length < 8 OrElse text.Length > 512 OrElse
           (font IsNot Nothing AndAlso Not Object.ReferenceEquals(font, baseFont)) Then Return
        Dim key = (text, width)
        If If(preparedClipText?.ContainsKey(key), False) OrElse requests.Contains(key) Then Return
        requests.Add(key)
    End Sub

    Friend Shared Function PrepareClipText(requests As (Text As String, Width As Integer)(), snapshot As D3D_TextSupport.FontSnapshot) As String()
        Dim result(requests.Length - 1) As String
        Using format = D3D_D2DInterop.CreateTextFormat(snapshot.Face, snapshot.Pixels)
            format.TextAlignment = TextAlignment.Leading
            format.ParagraphAlignment = ParagraphAlignment.Near
            format.WordWrapping = WordWrapping.NoWrap
            format.SetLineSpacing(LineSpacingMethod.Uniform, snapshot.Spacing.Height, snapshot.Spacing.Baseline)
            Dim factory = D3D_D2DInterop.GetDWriteFactory()
            Dim measure As Func(Of String, (Factory As IDWriteFactory, Format As IDWriteTextFormat), Integer) =
                Function(text, state)
                    Using layout = state.Factory.CreateTextLayout(text, state.Format, 100000.0F, 100000.0F)
                        Return CInt(Math.Ceiling(Math.Max(0.0F, layout.Metrics.WidthIncludingTrailingWhitespace)))
                    End Using
                End Function
            For i = 0 To requests.Length - 1
                result(i) = FitClipText(requests(i).Text, requests(i).Width, (factory, format), measure)
            Next
        End Using
        Return result
    End Function

    Private Shared Function FitClipText(Of T)(text As String, width As Integer, state As T, measure As Func(Of String, T, Integer)) As String
        If String.IsNullOrEmpty(text) Then Return ""
        If width <= 0 Then Return TruncationSuffix.TrimStart()
        If measure(text, state) <= width Then Return text
        Dim suffixW = measure(TruncationSuffix, state)
        If suffixW >= width Then Return TruncationSuffix.TrimStart()
        Dim lo As Integer = 0
        Dim hi As Integer = text.Length
        While lo < hi
            Dim mid = (lo + hi + 1) \ 2
            If measure(text.Substring(0, mid), state) + suffixW <= width Then
                lo = mid
            Else
                hi = mid - 1
            End If
        End While
        Return text.Substring(0, lo) & TruncationSuffix
    End Function
End Class
