Imports System.Buffers
Imports Vortice.Mathematics
Imports Vortice.DirectWrite
Imports Vortice.DCommon
Imports SharpGen.Runtime

' DirectWrite selects and rasterizes glyphs. The resulting coverage is blended by the DX12 image PSO.
Friend NotInheritable Class D3D12_GlyphRenderer
    Inherits TextRendererBase

    Private ReadOnly target As D3D12_PaintContext
    Private ReadOnly foreground As Color4
    Private Shared ReadOnly analysisFactory As New Lazy(Of IDWriteFactory2)(
        Function() D3D_D2DInterop.GetDWriteFactory().QueryInterface(Of IDWriteFactory2)())
    Private ReadOnly transform As System.Numerics.Matrix3x2?
    Private ReadOnly scale As Integer
    Private ReadOnly subpixel As Boolean
    Private ReadOnly shiftY As Single?

    Friend Sub New(target As D3D12_PaintContext, color As Color4, transform As System.Numerics.Matrix3x2?, scale As Integer, Optional subpixel As Boolean = False, Optional shiftY As Single? = Nothing)
        Me.target = target
        foreground = color
        Me.scale = scale
        Me.subpixel = subpixel
        Me.shiftY = shiftY
        If scale > 1 Then
            Me.transform = If(transform, System.Numerics.Matrix3x2.Identity) * System.Numerics.Matrix3x2.CreateScale(scale)
        Else
            Me.transform = transform
        End If
    End Sub

    Public Overrides Sub DrawGlyphRun(context As IntPtr, baselineX As Single, baselineY As Single, measuring As MeasuringMode,
                                      run As GlyphRun, description As GlyphRunDescription, effect As IUnknown)
        ' GlyphRun.__MarshalFrom takes a reference to the font face for this callback.
        Using run
            DrawRun(baselineX, baselineY, measuring, run)
        End Using
    End Sub

    Private Sub DrawRun(baselineX As Single, baselineY As Single, measuring As MeasuringMode, run As GlyphRun)
        Dim quality = D3D_TextSupport.Quality()
        Dim mode = quality.Item1
        If mode = GlobalOptions.TextQualityMode.Outline AndAlso quality.Item2 = RenderingMode.Outline Then
            Dim bounds As Rectangle
            Dim coverage = D3D12_OutlineCoverage.Rasterize(run, baselineX, baselineY, transform, bounds)
            If coverage IsNot Nothing Then DrawCoverage(coverage, bounds)
            Return
        End If
        Dim rasterMode = If(mode = GlobalOptions.TextQualityMode.Aliased, RenderingMode.Aliased, RenderingMode.NaturalSymmetric)
        Dim gridFit = GridFitMode.Default
        If mode = GlobalOptions.TextQualityMode.Outline Then
            rasterMode = quality.Item2
            gridFit = quality.Item3
        End If
        Using analysis = analysisFactory.Value.CreateGlyphRunAnalysis(run, transform, rasterMode, measuring,
                                                        gridFit, If(subpixel, TextAntialiasMode.ClearType, TextAntialiasMode.Grayscale), baselineX, baselineY)
            Dim texture = If(subpixel, TextureType.Cleartype3x1, TextureType.Aliased1x1)
            Dim box = analysis.GetAlphaTextureBounds(texture)
            Dim width = box.Right - box.Left
            Dim height = box.Bottom - box.Top
            If width <= 0 OrElse height <= 0 Then Return
            Dim pixelCount = width * height
            Dim coverageLength = pixelCount * If(subpixel, 3, 1)
            Dim coverage = ArrayPool(Of Byte).Shared.Rent(coverageLength)
            Try
                analysis.CreateAlphaTexture(texture, box, coverage, CUInt(coverageLength))
                If subpixel Then
                    ' The upload copies only the populated prefix before the buffers return to the pool.
                    Dim bgra = ArrayPool(Of Byte).Shared.Rent(pixelCount * 4)
                    Try
                        For pixel = 0 To pixelCount - 1
                            Dim src = pixel * 3
                            Dim dst = pixel * 4
                            bgra(dst) = coverage(src + 2)
                            bgra(dst + 1) = coverage(src + 1)
                            bgra(dst + 2) = coverage(src)
                            bgra(dst + 3) = 0
                        Next
                        DrawCoverage(bgra, New Rectangle(box.Left, box.Top, width, height))
                    Finally
                        ArrayPool(Of Byte).Shared.Return(bgra)
                    End Try
                Else
                    DrawCoverage(coverage, New Rectangle(box.Left, box.Top, width, height))
                End If
            Finally
                ArrayPool(Of Byte).Shared.Return(coverage)
            End Try
        End Using
    End Sub

    Private Sub DrawCoverage(coverage As Byte(), bounds As Rectangle)
        Dim dest As New RectangleF(bounds.Left / CSng(scale), bounds.Top / CSng(scale), bounds.Width / CSng(scale), bounds.Height / CSng(scale))
        If Not shiftY.HasValue Then
            target.DrawGlyphCoverage(bounds.Width, bounds.Height, coverage, dest, foreground, subpixel)
            Return
        End If

        ' Include transparent rows so fractional sampling fades the top and bottom edges to zero.
        Dim pitch = bounds.Width * If(subpixel, 4, 1)
        Dim padded = ArrayPool(Of Byte).Shared.Rent(pitch * (bounds.Height + 2))
        Try
            padded.AsSpan(0, pitch).Clear()
            coverage.AsSpan(0, pitch * bounds.Height).CopyTo(padded.AsSpan(pitch))
            padded.AsSpan(pitch * (bounds.Height + 1), pitch).Clear()
            dest.Inflate(0, 1.0F / scale)
            dest.Offset(0, shiftY.Value)
            target.DrawGlyphCoverage(bounds.Width, bounds.Height + 2, padded, dest, foreground, subpixel)
        Finally
            ArrayPool(Of Byte).Shared.Return(padded)
        End Try
    End Sub
End Class
