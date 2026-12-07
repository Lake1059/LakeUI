Imports Vortice.Direct3D12
Imports Vortice.DXGI

' Each glyph page retains a default-heap atlas and SRV. Uploads are owned by the recording frame.
Friend NotInheritable Class D3D12_GlyphPage
    Implements IDisposable
    ' These pages are shared by both frame slots of each control. Keep the common text atlas compact;
    ' wide or tall glyphs spill into additional pages only when the text actually needs them.
    Friend Const GrayWidth As Integer = 512
    Friend Const MaxWidth As Integer = 2048
    Friend ReadOnly Format As Format
    Friend ReadOnly Width As Integer
    Friend Const InitialHeight As Integer = 64
    Friend Const MaxHeight As Integer = 512
    Friend ReadOnly Height As Integer
    Friend Const SubpixelWidth As Integer = 256
    Private ReadOnly bytesPerPixel As Integer
    Private texture As ID3D12Resource
    Friend ReadOnly Heap As ID3D12DescriptorHeap
    Friend ReadOnly CacheBytes As Long
    Private x, y, row As Integer

    Friend Sub New(device As ID3D12Device, format As Format, pageWidth As Integer, pageHeight As Integer)
        Me.Height = pageHeight
        Me.Width = pageWidth
        Me.Format = format
        bytesPerPixel = If(format = Vortice.DXGI.Format.R8_UNorm, 1, 4)
        Try
            Dim desc = ResourceDescription.Texture2D(format, CUInt(pageWidth), CUInt(Height), 1, 1)
            texture = device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.PixelShaderResource)
            CacheBytes = CLng(device.GetResourceAllocationInfo(0UI, desc).SizeInBytes) + 65536L
            Heap = device.CreateDescriptorHeap(New DescriptorHeapDescription(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, 1, DescriptorHeapFlags.ShaderVisible))
            device.CreateShaderResourceView(texture, Nothing, Heap.GetCPUDescriptorHandleForHeapStart())
        Catch
            Dispose()
            Throw
        End Try
    End Sub

    Friend Function Pack(device As ID3D12Device, list As ID3D12GraphicsCommandList, width As Integer, height As Integer,
                         pixels As Byte(), arena As D3D12_UploadArena, uploads As List(Of IDisposable), ByRef uv As Drawing.RectangleF) As Boolean
        If width > Me.Width OrElse height > Me.Height Then Return False
        Dim wrapped = x + width > Me.Width
        Dim targetX = If(wrapped, 0, x)
        Dim targetY = If(wrapped, y + row, y)
        If targetY + height > Me.Height Then Return False
        Dim sourcePitch = width * bytesPerPixel
        Dim rowPitch = (sourcePitch + 255) And Not 255
        Dim upload = arena.Allocate(device, rowPitch * height, 512, uploads)
        Dim mapped = upload.Resource.Map(Of Byte)(0, upload.Offset + rowPitch * height)
        Try
            For j = 0 To height - 1
                pixels.AsSpan(j * sourcePitch, sourcePitch).CopyTo(mapped.Slice(upload.Offset + j * rowPitch, sourcePitch))
            Next
        Finally
            upload.Resource.Unmap(0)
        End Try
        Dim footprint As New PlacedSubresourceFootPrint With {
            .Offset = CULng(upload.Offset),
            .Footprint = New SubresourceFootPrint With {.Format = format, .Width = CUInt(width), .Height = CUInt(height), .Depth = 1, .RowPitch = CUInt(rowPitch)}
        }
        list.ResourceBarrierTransition(texture, ResourceStates.PixelShaderResource, ResourceStates.CopyDest)
        list.CopyTextureRegion(New TextureCopyLocation(texture, 0UI), CUInt(targetX), CUInt(targetY), 0, New TextureCopyLocation(upload.Resource, footprint))
        list.ResourceBarrierTransition(texture, ResourceStates.CopyDest, ResourceStates.PixelShaderResource)
        uv = New Drawing.RectangleF(targetX / CSng(Me.Width), targetY / CSng(Me.Height), width / CSng(Me.Width), height / CSng(Me.Height))
        x = targetX + width
        y = targetY
        row = If(wrapped, height, Math.Max(row, height))
        Return True
    End Function

    Public Sub Dispose() Implements IDisposable.Dispose
        Heap?.Dispose()
        texture?.Dispose()
    End Sub
End Class
