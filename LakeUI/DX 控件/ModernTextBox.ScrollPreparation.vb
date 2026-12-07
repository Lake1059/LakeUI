Imports System.Threading
Imports System.Threading.Tasks

Partial Public Class ModernTextBox
    Private Const ScrollLookAheadRows As Integer = 16
    Private Const MaxPreparedRows As Integer = 32
    Private Const MaxPreparedLineNumbers As Integer = 8
    Private Const MaxComposedScrollRows As Integer = 4
    Private Const MaxComposedRowBytes As Integer = 256 * 1024
    Private Structure PreparedScrollMask
        Public Tiles As List(Of (Pixels As Byte(), Bounds As Rectangle))
        Public Width As Single
    End Structure

    Private Structure PreparedColorRow
        Public VisualIndex As Integer
        Public Text As String
        Public Runs As List(Of TextRun)
        Public ForeColor As Color
        Public Size As Size
        Public Entry As D3D_ScrollPreparationBudget.Entry(Of Byte())
    End Structure

    Private ReadOnly preparedScrollRows As New Dictionary(Of (Text As String, Padded As Boolean), D3D_ScrollPreparationBudget.Entry(Of PreparedScrollMask))()
    Private ReadOnly preparedColorRows As New Dictionary(Of (Integer, Integer, Integer), PreparedColorRow)()
    Private ReadOnly preparedLineNumbers As New Dictionary(Of String, D3D_ScrollPreparationBudget.Entry(Of PreparedScrollMask))(StringComparer.Ordinal)
    Private scrollPreparationKey As (Font, Font, Single, Integer, RenderBackend, (GlobalOptions.TextQualityMode, Vortice.DirectWrite.RenderingMode, Vortice.DirectWrite.GridFitMode))
    Private scrollFontSnapshot As D3D_MovingText.FontSnapshot?
    Private lineNumberFontSnapshot As D3D_MovingText.FontSnapshot?
    Private lineNumberPrefetchTurn As Boolean
    Private scrollPreparationLifetime As CancellationTokenSource
    Private ReadOnly _prepareScrollAfterFrame As Action(Of Integer) = AddressOf PrepareScrollAfterFrame
    Private _scrollPrefetchSample As Long
    Friend PreparedScrollRowHits As Integer
    Friend PreparedScrollRowsQueued As Integer
    Friend PreparedScrollRowsPendingOnDraw As Integer
    Friend PreparedRichMaskHits As Integer
    Friend PreparedRichWidthHits As Integer
    Friend PreparedColorRowHits As Integer
    Friend PreparedLineNumberHits As Integer
    Friend PreparedLineNumberWidthHits As Integer

    Private Sub UpdateScrollPreparationKey()
        Dim key As (Font, Font, Single, Integer, RenderBackend, (GlobalOptions.TextQualityMode, Vortice.DirectWrite.RenderingMode, Vortice.DirectWrite.GridFitMode)) =
            (Font, If(_lineNumFont, Font), DpiScale(), _scaledLineHeight, RenderBackendStartup.Requested, D3D_MovingText.Quality())
        If scrollPreparationKey.Equals(key) Then Return
        ClearScrollPreparation()
        scrollPreparationKey = key
        scrollFontSnapshot = Nothing
        lineNumberFontSnapshot = Nothing
    End Sub

    Private Sub ClearScrollPreparation()
        ' Workers only poll this token; there are no cancellation callbacks on the UI thread.
        scrollPreparationLifetime?.Cancel()
        scrollPreparationLifetime?.Dispose()
        scrollPreparationLifetime = Nothing
        For Each entry In preparedScrollRows.Values
            entry.Dispose()
        Next
        For Each entry In preparedLineNumbers.Values
            entry.Dispose()
        Next
        For Each row In preparedColorRows.Values
            row.Entry.Dispose()
        Next
        preparedScrollRows.Clear()
        preparedColorRows.Clear()
        preparedLineNumbers.Clear()
        lineNumberPrefetchTurn = False
    End Sub

    Private Sub PrepareScrollAfterFrame(participants As Integer)
        Dim sample = _scrollPrefetchSample
        If Not _scrollAnimationRunning OrElse _scrollAnimationLastTicks <> sample OrElse Not IsHandleCreated Then Return
        Dim backend = RenderBackendStartup.Requested
        If backend = RenderBackend.Direct3D12 Then
            ' The batch has returned, but this slot may still be waiting to record or publish.
            Dim presenter = D3D12StartupDispatch.FindPresenter(Me)
            Dim atlas = presenter?.Atlas
            If atlas Is Nothing OrElse Not presenter.HasPublishedFrame OrElse Not presenter.PendingDamage.IsEmpty OrElse
               atlas.HasPublicationFor(presenter) Then Return
        ElseIf backend = RenderBackend.Direct3D11 AndAlso Not D3D_V5Presentation.HasCommittedCurrentDx11Surface(Me) Then
            Return
        End If
        Dim trace = D3D_FrameTimeline.Log.IsEnabled()
        Dim hwnd = If(trace, Handle.ToInt64(), 0L)
        If trace Then D3D_FrameTimeline.Log.ScrollPrefetchStarted(hwnd, sample, Stopwatch.GetTimestamp())
        Try
            Dim budget = GlobalOptions.RenderWorkerThreadBudget
            ' Keep single-control lookahead unrestricted. A busy group divides new admissions.
            Dim remaining = If(participants > 1, 1 + (budget - 1) \ participants, Integer.MaxValue)
            PrepareUpcomingScrollRows(remaining)
        Finally
            If trace Then D3D_FrameTimeline.Log.ScrollPrefetchFinished(hwnd, sample, Stopwatch.GetTimestamp())
        End Try
    End Sub

    Private Sub PrepareUpcomingScrollRows(remaining As Integer)
        If Not 启用多行 OrElse Not IsHandleCreated OrElse Not Visible OrElse _scaledLineHeight <= 0 OrElse _scaledLineHeight > 128 Then Return
        If GlobalOptions.GpuCacheBudgetBytes = 0 OrElse GlobalOptions.CpuCacheBudgetBytes = 0 Then Return
        Dim distance = _scrollTargetPixelOffset - _scrollPixelOffset
        If Math.Abs(distance) < 0.5F Then Return
        UpdateScrollPreparationKey()
        Dim down = distance > 0
        Dim first = Math.Max(0, CInt(Math.Floor(_scrollPixelOffset / _scaledLineHeight)))
        Dim remainder = _scrollPixelOffset - first * _scaledLineHeight
        Dim viewport = TextViewportHeight()
        Dim count = Math.Max(1, CInt(Math.Ceiling((viewport + remainder) / CDbl(_scaledLineHeight))) + 1)
        Dim stepRow = If(down, 1, -1)
        Dim start = If(down, first + count, first - 1)
        Dim target = ClampScrollOffset(_scrollTargetPixelOffset)
        ' Keep a two-row buffer for repeated wheel input, but don't rasterize all 16 rows for a one-line step.
        Dim lookAhead = Math.Clamp(CInt(Math.Ceiling(Math.Abs(target - _scrollPixelOffset) / CDbl(_scaledLineHeight))) + 2, 2, ScrollLookAheadRows)
        Dim lastCandidate = start + stepRow * (lookAhead - 1)
        PrunePreparedColorRows(Math.Min(first, lastCandidate), Math.Max(first + count - 1, lastCandidate))
        Dim uniform = RenderBackendStartup.Requested = RenderBackend.Direct3D11
        Dim dx12 = If(RenderBackendStartup.Requested = RenderBackend.Direct3D12, D3D12StartupDispatch.FindPresenter(Me), Nothing)
        Dim dx11Generation = If(uniform, D3D_RenderCore.DeviceManager.DeviceGeneration, -1)
        Dim dpi = DpiScale()
        Dim baseFont = Font
        Dim layout As New SizeF(Short.MaxValue, _scaledLineHeight)
        Dim quality = D3D_MovingText.Quality()
        If _showLineNumbers AndAlso _lineNumForeColor.A <> 0 Then
            ' Alternate first access so gutter work cannot monopolize a single worker slot.
            lineNumberPrefetchTurn = Not lineNumberPrefetchTurn
            If lineNumberPrefetchTurn AndAlso Not QueueUpcomingLineNumber(start, lastCandidate, stepRow, layout, dpi, uniform, quality, remaining) Then Return
        End If
        For row = start To lastCandidate Step stepRow
            If row < 0 OrElse row >= _visualLines.Count Then Exit For
            Dim visual = _visualLines(row)
            If visual.Length <= 0 OrElse visual.Length > 384 OrElse
               (visual.LogicalLine < _lineLinks.Count AndAlso If(_lineLinks(visual.LogicalLine)?.Count, 0) > 0) Then Continue For
            Dim line = _lines(visual.LogicalLine)
            Dim runs = _lineRuns(visual.LogicalLine)
            If runs Is Nothing OrElse runs.Count = 0 Then
                Dim text = line.Substring(visual.StartCol, visual.Length)
                If dx12 IsNot Nothing AndAlso dx12.HasCachedMovingText(text, baseFont, dpi, layout, quality) Then Continue For
                If uniform AndAlso _movingTextCache.HasCachedMovingText(text, baseFont, layout, dpi, dx11Generation, quality) Then Continue For
                If Not QueueScrollMask(text, True, layout, baseFont, dpi, uniform, quality, remaining) Then Return
                Continue For
            End If
            If runs.Count < 3 OrElse runs.Count > 32 OrElse runs.Any(Function(run) run.RunFont IsNot Nothing AndAlso Not Equals(run.RunFont, baseFont)) Then Continue For
            Dim key = (visual.LogicalLine, visual.StartCol, visual.Length)
            If preparedColorRows.ContainsKey(key) Then Continue For
            Dim fore = ForeColor
            Dim canCompose = Not D3D_HdrOutput.ShouldMapVectorColors AndAlso
                GlobalOptions.CpuCacheBudgetBytes >= CLng(MaxComposedScrollRows) * MaxComposedRowBytes AndAlso
                preparedColorRows.Count < MaxComposedScrollRows AndAlso
                Not _richRows.ContainsKey(key)
            Dim segments As List(Of (X As Single, Color As Color, Masks As List(Of D3D_RichTextRow.Mask))) = Nothing
            Dim advance As Single = 0
            For Each run In runs
                Dim left = Math.Max(visual.StartCol, run.StartCol)
                Dim right = Math.Min(visual.StartCol + visual.Length, run.StartCol + run.Length)
                Dim color = If(run.ForeColor.IsEmpty, fore, run.ForeColor)
                If right <= left OrElse color.A = 0 Then Continue For
                Dim part = line.Substring(left, right - left)
                Dim masks = _richCoverage.FindMasks(part, baseFont, _scaledLineHeight, dpi, uniform)
                If canCompose Then
                    Dim width As Single
                    Dim measured = _segmentWidthCache.TryGetValue((part, baseFont), width)
                    Dim maskEntry As D3D_ScrollPreparationBudget.Entry(Of PreparedScrollMask) = Nothing
                    If preparedScrollRows.TryGetValue((part, False), maskEntry) AndAlso maskEntry.Work.IsCompletedSuccessfully AndAlso maskEntry.Work.Result.Tiles IsNot Nothing Then
                        Dim result = maskEntry.Work.Result
                        If masks Is Nothing Then
                            masks = result.Tiles.ConvertAll(Function(tile) New D3D_RichTextRow.Mask With {.Bounds = tile.Bounds, .Pixels = tile.Pixels})
                        End If
                        If Not measured Then width = result.Width
                    ElseIf masks Is Nothing OrElse Not measured Then
                        canCompose = False
                    End If
                    If canCompose Then
                        If segments Is Nothing Then segments = New List(Of (Single, Color, List(Of D3D_RichTextRow.Mask)))()
                        segments.Add((advance, color, masks))
                        advance += width
                    End If
                End If
                If masks IsNot Nothing Then Continue For
                If Not QueueScrollMask(part, False, layout, baseFont, dpi, uniform, quality, remaining) Then Return
            Next
            If Not canCompose OrElse segments Is Nothing Then Continue For
            Dim size As New Size(Math.Max(1, CInt(Math.Ceiling(advance)) + _scaledLineHeight) + 2, _scaledLineHeight + 2)
            If size.Width > D3D_RichTextRow.MaxWidth + 2 OrElse size.Width * size.Height * 4 > MaxComposedRowBytes Then Continue For
            If scrollPreparationLifetime Is Nothing Then scrollPreparationLifetime = New CancellationTokenSource()
            Dim token = scrollPreparationLifetime.Token
            ' Coverage-cache eviction removes entries without changing their published masks.
            Dim snapshot = segments
            Dim entry = D3D_ScrollPreparationBudget.TryStart(size.Width * size.Height * 4,
                Function(workToken) D3D_RichTextRow.ComposePrepared(size, snapshot, workToken), Function(pixels) pixels.Length, token)
            If entry Is Nothing Then Return
            preparedColorRows.Add(key, New PreparedColorRow With {.VisualIndex = row, .Text = line, .Runs = runs, .ForeColor = fore, .Size = size, .Entry = entry})
            remaining -= 1
            If remaining <= 0 Then Return
        Next
    End Sub

    Private Function QueueUpcomingLineNumber(first As Integer, last As Integer, direction As Integer, layout As SizeF,
                                             dpi As Single, uniform As Boolean,
                                             quality As (GlobalOptions.TextQualityMode, Vortice.DirectWrite.RenderingMode, Vortice.DirectWrite.GridFitMode),
                                             ByRef remaining As Integer) As Boolean
        Dim lastLogical As Integer = -1
        Dim numberFont = If(_lineNumFont, Font)
        For row = first To last Step direction
            If row < 0 OrElse row >= _visualLines.Count Then Exit For
            Dim logical = _visualLines(row).LogicalLine
            If logical = lastLogical Then Continue For
            lastLogical = logical
            Dim label = (logical + 1).ToString()
            If preparedLineNumbers.ContainsKey(label) OrElse _segmentWidthCache.ContainsKey((label, numberFont)) Then Continue For
            If Not lineNumberFontSnapshot.HasValue Then lineNumberFontSnapshot = New D3D_MovingText.FontSnapshot(numberFont, dpi, uniform)
            If scrollPreparationLifetime Is Nothing Then scrollPreparationLifetime = New CancellationTokenSource()
            If preparedLineNumbers.Count >= MaxPreparedLineNumbers Then RemovePreparedMask(preparedLineNumbers, preparedLineNumbers.Keys.First())
            Dim work = TryPrepareScrollRow(label, layout, lineNumberFontSnapshot.Value, quality, True,
                                           scrollPreparationLifetime.Token, fitToMeasuredWidth:=True)
            If work Is Nothing Then Return False
            preparedLineNumbers.Add(label, work)
            remaining -= 1
            Exit For
        Next
        Return remaining > 0
    End Function

    Private Sub PrunePreparedColorRows(first As Integer, last As Integer)
        Dim stale As List(Of (Integer, Integer, Integer)) = Nothing
        For Each entry In preparedColorRows
            If entry.Value.VisualIndex >= first AndAlso entry.Value.VisualIndex <= last AndAlso
                Not entry.Value.Entry.Work.IsCanceled AndAlso Not entry.Value.Entry.Work.IsFaulted Then Continue For
            If stale Is Nothing Then stale = New List(Of (Integer, Integer, Integer))(MaxComposedScrollRows)
            stale.Add(entry.Key)
        Next
        If stale Is Nothing Then Return
        For Each key In stale
            preparedColorRows(key).Entry.Dispose()
            preparedColorRows.Remove(key)
        Next
    End Sub

    Private Sub UploadRichScrollRow(row As D3D_RichTextRow, line As Integer, start As Integer, length As Integer, text As String,
                                    runs As List(Of TextRun), uniform As Boolean, upload As Action(Of Byte()))
        If preparedColorRows.Count > 0 Then
            UpdateScrollPreparationKey()
            Dim prepared As PreparedColorRow = Nothing
            If preparedColorRows.Remove((line, start, length), prepared) Then
                Using entry = prepared.Entry
                    If prepared.Text Is text AndAlso prepared.Runs Is runs AndAlso prepared.ForeColor = ForeColor AndAlso
                        prepared.Size = row.Size AndAlso Not D3D_HdrOutput.ShouldMapVectorColors AndAlso
                        GlobalOptions.CpuCacheBudgetBytes >= CLng(MaxComposedScrollRows) * MaxComposedRowBytes AndAlso
                        entry.Work.IsCompletedSuccessfully Then
                        upload(entry.Work.Result)
                        PreparedColorRowHits += 1
                        Return
                    End If
                End Using
            End If
        End If
        row.WithPixels(_richCoverage, uniform, _textFormats, upload, AddressOf TakePreparedRichMask)
    End Sub

    Private Function QueueScrollMask(text As String, padded As Boolean, layout As SizeF,
                                     baseFont As Font, dpi As Single, uniform As Boolean,
                                     quality As (GlobalOptions.TextQualityMode, Vortice.DirectWrite.RenderingMode, Vortice.DirectWrite.GridFitMode),
                                     ByRef remaining As Integer) As Boolean
        Dim key = (text, padded)
        If preparedScrollRows.ContainsKey(key) Then Return True
        If Not scrollFontSnapshot.HasValue Then scrollFontSnapshot = New D3D_MovingText.FontSnapshot(baseFont, dpi, uniform)
        If scrollPreparationLifetime Is Nothing Then scrollPreparationLifetime = New CancellationTokenSource()
        If preparedScrollRows.Count >= MaxPreparedRows Then RemovePreparedMask(preparedScrollRows, preparedScrollRows.Keys.First())
        Dim task = TryPrepareScrollRow(text, layout, scrollFontSnapshot.Value, quality, padded, scrollPreparationLifetime.Token)
        If task Is Nothing Then Return False
        preparedScrollRows.Add(key, task)
        PreparedScrollRowsQueued += 1
        remaining -= 1
        Return remaining > 0
    End Function

    Private Shared Function TryPrepareScrollRow(text As String, size As SizeF, font As D3D_MovingText.FontSnapshot,
            quality As (GlobalOptions.TextQualityMode, Vortice.DirectWrite.RenderingMode, Vortice.DirectWrite.GridFitMode),
            padded As Boolean, cancellation As CancellationToken, Optional fitToMeasuredWidth As Boolean = False) As D3D_ScrollPreparationBudget.Entry(Of PreparedScrollMask)
        Return D3D_ScrollPreparationBudget.TryStart(D3D_MovingText.MaxPreparedMaskBytes, Function(workToken)
                                            Try
                                                Dim width As Single
                                                Dim captureWidth As Action(Of Single) = Nothing
                                                If Not padded OrElse fitToMeasuredWidth Then captureWidth = Sub(value) width = value
                                                Dim tiles = D3D_MovingText.Prepare(text, size, font, quality, padded, workToken, captureWidth, fitToMeasuredWidth)
                                                Return New PreparedScrollMask With {.Tiles = tiles, .Width = width}
                                            Catch ex As Runtime.InteropServices.ExternalException
                                                Return New PreparedScrollMask()
                                            End Try
                                        End Function, Function(result) If(result.Tiles Is Nothing, 0, result.Tiles.Sum(Function(tile) tile.Pixels.Length)), cancellation)
    End Function

    Private Shared Sub RemovePreparedMask(Of TKey)(entries As Dictionary(Of TKey, D3D_ScrollPreparationBudget.Entry(Of PreparedScrollMask)), key As TKey)
        Dim entry As D3D_ScrollPreparationBudget.Entry(Of PreparedScrollMask) = Nothing
        If entries.Remove(key, entry) Then entry.Dispose()
    End Sub

    Private Function TryGetPreparedLineNumber(text As String, ByRef mask As PreparedScrollMask) As Boolean
        If preparedLineNumbers.Count = 0 OrElse GlobalOptions.CpuCacheBudgetBytes = 0 Then Return False
        UpdateScrollPreparationKey()
        Dim entry As D3D_ScrollPreparationBudget.Entry(Of PreparedScrollMask) = Nothing
        If Not preparedLineNumbers.TryGetValue(text, entry) OrElse Not entry.Work.IsCompletedSuccessfully Then Return False
        mask = entry.Work.Result
        Return mask.Tiles IsNot Nothing
    End Function

    Private Function TryUploadPreparedLineNumber(text As String, width As Single, upload As Action(Of Byte(), Rectangle)) As Boolean
        Dim mask As PreparedScrollMask = Nothing
        Dim ready = TryGetPreparedLineNumber(text, mask)
        RemovePreparedMask(preparedLineNumbers, text)
        If Not ready Then Return False
        If width <> Math.Max(1.0, Math.Ceiling(mask.Width)) Then Return False
        For Each tile In mask.Tiles
            upload(tile.Pixels, tile.Bounds)
        Next
        PreparedLineNumberHits += 1
        Return True
    End Function

    Private Function TryGetPreparedRichWidth(text As String, font As Font, ByRef width As Single) As Boolean
        If preparedScrollRows.Count = 0 OrElse Not font.Equals(Me.Font) OrElse GlobalOptions.CpuCacheBudgetBytes = 0 Then Return False
        UpdateScrollPreparationKey()
        Dim entry As D3D_ScrollPreparationBudget.Entry(Of PreparedScrollMask) = Nothing
        If Not preparedScrollRows.TryGetValue((text, False), entry) OrElse Not entry.Work.IsCompletedSuccessfully Then Return False
        Dim prepared = entry.Work.Result
        If prepared.Tiles Is Nothing Then Return False
        width = prepared.Width
        PreparedRichWidthHits += 1
        Return True
    End Function

    Private Function TryUploadPreparedScrollRow(text As String, font As Font, size As SizeF,
                                                upload As Action(Of Byte(), Rectangle)) As Boolean
        If size.Width <> Short.MaxValue OrElse size.Height <> _scaledLineHeight Then Return False
        Dim prepared = TakePreparedMask(text, font, True)
        If prepared Is Nothing Then Return False
        For Each tile In prepared
            upload(tile.Pixels, tile.Bounds)
        Next
        PreparedScrollRowHits += 1
        Return True
    End Function

    Private Function TakePreparedRichMask(text As String, font As Font) As List(Of (Pixels As Byte(), Bounds As Rectangle))
        Dim prepared = TakePreparedMask(text, font, False)
        If prepared IsNot Nothing Then PreparedRichMaskHits += 1
        Return prepared
    End Function

    Private Function TakePreparedMask(text As String, font As Font, padded As Boolean) As List(Of (Pixels As Byte(), Bounds As Rectangle))
        If preparedScrollRows.Count = 0 OrElse Not font.Equals(Me.Font) OrElse GlobalOptions.CpuCacheBudgetBytes = 0 Then Return Nothing
        UpdateScrollPreparationKey()
        Dim key = (text, padded)
        Dim entry As D3D_ScrollPreparationBudget.Entry(Of PreparedScrollMask) = Nothing
        If Not preparedScrollRows.TryGetValue(key, entry) Then Return Nothing
        Dim task = entry.Work
        If task.IsFaulted Then
            Trace.TraceWarning("Scroll prefetch fell back to synchronous rasterization: {0}", task.Exception.GetBaseException().Message)
            RemovePreparedMask(preparedScrollRows, key)
            Return Nothing
        End If
        If task.IsCanceled Then
            RemovePreparedMask(preparedScrollRows, key)
            Return Nothing
        End If
        If Not task.IsCompletedSuccessfully Then
            PreparedScrollRowsPendingOnDraw += 1
            RemovePreparedMask(preparedScrollRows, key)
            Return Nothing
        End If
        RemovePreparedMask(preparedScrollRows, key)
        Return task.Result.Tiles
    End Function
End Class
