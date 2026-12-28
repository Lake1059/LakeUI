Imports Vortice.DXGI

''' <summary>Storage for premultiplied SDR images shared by both GPU backends.</summary>
Friend Module D3D_BitmapStorage
    Private ReadOnly Rgb10 As UInteger() = CreateRgb10Table()

    Friend Function DecodeImage(image As Image, Optional destination As Byte() = Nothing, Optional frameSize As Size = Nothing) As Byte()
        SyncLock image
            If frameSize.IsEmpty Then frameSize = image.Size
            Dim source = TryCast(image, Bitmap)
            If source IsNot Nothing AndAlso source.Size = frameSize AndAlso source.PixelFormat = Imaging.PixelFormat.Format32bppPArgb AndAlso Not D3D_HdrOutput.ShouldMapImages Then
                Return ReadPArgb(source, destination)
            End If
            Using bitmap As New Bitmap(frameSize.Width, frameSize.Height, Imaging.PixelFormat.Format32bppPArgb)
                Using graphics = Drawing.Graphics.FromImage(bitmap)
                    graphics.CompositingMode = Drawing2D.CompositingMode.SourceCopy
                    graphics.DrawImage(image, New Rectangle(0, 0, bitmap.Width, bitmap.Height), 0, 0, image.Width, image.Height, GraphicsUnit.Pixel)
                End Using
                D3D_HdrOutput.MapBitmapForImageUpload(bitmap)
                Return ReadPArgb(bitmap, destination)
            End Using
        End SyncLock
    End Function

    ' Only used for one-to-one source crops. Keep GDI+ conversion and premultiplication
    ' identical to DecodeImage without materializing the entire desktop wallpaper.
    Friend Sub DecodeRegion(image As Image, region As Rectangle, destination As Byte())
        SyncLock image
            Using bitmap As New Bitmap(region.Width, region.Height, Imaging.PixelFormat.Format32bppPArgb)
                Using graphics = Drawing.Graphics.FromImage(bitmap)
                    graphics.CompositingMode = Drawing2D.CompositingMode.SourceCopy
                    graphics.DrawImage(image, New Rectangle(Point.Empty, region.Size), region, GraphicsUnit.Pixel)
                End Using
                ReadPArgb(bitmap, destination)
            End Using
        End SyncLock
    End Sub

    Private Function ReadPArgb(bitmap As Bitmap, bytes As Byte()) As Byte()
        Dim width = bitmap.Width
        Dim height = bitmap.Height
        Dim data = bitmap.LockBits(New Rectangle(0, 0, width, height), Imaging.ImageLockMode.ReadOnly, Imaging.PixelFormat.Format32bppPArgb)
        Try
            Dim stride = width * 4
            Dim length = stride * height
            If bytes Is Nothing Then bytes = New Byte(length - 1) {}
            If data.Stride = stride Then
                Runtime.InteropServices.Marshal.Copy(data.Scan0, bytes, 0, length)
            Else
                For y = 0 To height - 1
                    Runtime.InteropServices.Marshal.Copy(data.Scan0 + y * data.Stride, bytes, y * stride, stride)
                Next
            End If
            Return bytes
        Finally
            bitmap.UnlockBits(data)
        End Try
    End Function

    Friend Structure BgraAnalysis
        Public Opaque As Boolean
        Public Gray As Boolean
        Public Solid As Boolean
        Public FirstPixel As UInteger
    End Structure

    Friend Function Analyze(pixels As Byte(), length As Integer, Optional findSolid As Boolean = False) As BgraAnalysis
        Dim first = BitConverter.ToUInt32(pixels, 0)
        Dim result As New BgraAnalysis With {.Opaque = True, .Gray = True, .Solid = findSolid, .FirstPixel = first}
        For index = 0 To length - 1 Step 4
            If result.Opaque AndAlso pixels(index + 3) <> 255 Then result.Opaque = False
            If result.Solid AndAlso BitConverter.ToUInt32(pixels, index) <> first Then result.Solid = False
            If result.Gray Then result.Gray = pixels(index) = pixels(index + 1) AndAlso pixels(index) = pixels(index + 2)
            If Not result.Opaque AndAlso Not result.Gray AndAlso Not result.Solid Then Exit For
        Next
        Return result
    End Function

    Friend Function ColorFormat(opaque As Boolean) As Format
        ' Two alpha bits cannot hold an arbitrary premultiplied image.
        Return If(opaque, Format.R10G10B10A2_UNorm, Format.R16G16B16A16_UNorm)
    End Function

    Friend Function PixelBytes(format As Format) As Integer
        Select Case format
            Case Format.R8_UNorm, Format.A8_UNorm : Return 1
            Case Format.R8G8_UNorm : Return 2
            Case Format.R16G16B16A16_UNorm, Format.R16G16B16A16_Float : Return 8
            Case Else : Return 4
        End Select
    End Function

    Friend Sub PackRow(source As Byte(), sourceOffset As Integer, target As Byte(), targetOffset As Integer,
                       width As Integer, format As Format)
        Select Case format
            Case Format.B8G8R8A8_UNorm
                Buffer.BlockCopy(source, sourceOffset, target, targetOffset, width * 4)
            Case Format.R8_UNorm
                For x = 0 To width - 1
                    target(targetOffset + x) = source(sourceOffset + x * 4)
                Next
            Case Format.R8G8_UNorm
                For x = 0 To width - 1
                    Dim input = sourceOffset + x * 4
                    Dim output = targetOffset + x * 2
                    target(output) = source(input)
                    target(output + 1) = source(input + 3)
                Next
            Case Format.R10G10B10A2_UNorm
                For x = 0 To width - 1
                    Dim input = sourceOffset + x * 4
                    Dim word = Rgb10(source(input + 2)) Or (Rgb10(source(input + 1)) << 10) Or
                               (Rgb10(source(input)) << 20) Or &HC0000000UI
                    BitConverter.TryWriteBytes(target.AsSpan(targetOffset + x * 4, 4), word)
                Next
            Case Format.R16G16B16A16_UNorm
                For x = 0 To width - 1
                    Dim input = sourceOffset + x * 4
                    Dim output = targetOffset + x * 8
                    ' Byte replication gives exact 8-bit UNORM values in 16-bit lanes.
                    target(output) = source(input + 2)
                    target(output + 1) = source(input + 2)
                    target(output + 2) = source(input + 1)
                    target(output + 3) = source(input + 1)
                    target(output + 4) = source(input)
                    target(output + 5) = source(input)
                    target(output + 6) = source(input + 3)
                    target(output + 7) = source(input + 3)
                Next
            Case Else
                Throw New ArgumentOutOfRangeException(NameOf(format))
        End Select
    End Sub

    Private Function CreateRgb10Table() As UInteger()
        Dim values(255) As UInteger
        For i = 0 To values.Length - 1
            values(i) = CUInt((i * 1023 + 127) \ 255)
        Next
        Return values
    End Function
End Module
