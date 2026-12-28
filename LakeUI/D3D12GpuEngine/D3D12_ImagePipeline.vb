Imports Vortice.Direct3D12
Imports Vortice.DXGI
Imports Vortice.Mathematics

Friend NotInheritable Class D3D12_ImagePipeline
    Implements IDisposable

    Private ReadOnly device As ID3D12Device
    Private ReadOnly linearTarget As Boolean
    Private ReadOnly targetFormat As Format
    Private signature As ID3D12RootSignature
    Private state As ID3D12PipelineState
    Private subpixelState As ID3D12PipelineState
    Private solidHeap As ID3D12DescriptorHeap

    Friend Sub New(device As ID3D12Device, Optional targetFormat As Format = Format.B8G8R8A8_UNorm)
        Me.device = device
        Me.targetFormat = targetFormat
        linearTarget = targetFormat = Format.R16G16B16A16_Float
        Dim sampler As New StaticSamplerDescription(ShaderVisibility.Pixel, 0, 0) With {
            .Filter = Filter.MinMagMipLinear, .AddressU = TextureAddressMode.Clamp,
            .AddressV = TextureAddressMode.Clamp, .AddressW = TextureAddressMode.Clamp}
        Dim repeat As New StaticSamplerDescription(ShaderVisibility.Pixel, 1, 0) With {
            .Filter = Filter.MinMagMipLinear, .AddressU = TextureAddressMode.Wrap, .AddressV = TextureAddressMode.Wrap, .AddressW = TextureAddressMode.Wrap}
        Dim description As New RootSignatureDescription(RootSignatureFlags.None, {
            New RootParameter(New RootConstants(0, 0, 32), ShaderVisibility.All),
            New RootParameter(New RootDescriptorTable(New DescriptorRange(DescriptorRangeType.ShaderResourceView, 1, 0)), ShaderVisibility.Pixel)
        }, {sampler, repeat})
        Try
            signature = device.CreateRootSignature(description, RootSignatureVersion.Version1)
            state = CreatePipelineState(targetFormat, subpixel:=False)
        Catch
            Dispose()
            Throw
        End Try
    End Sub

    Private Function CreatePipelineState(targetFormat As Format, subpixel As Boolean) As ID3D12PipelineState
        ' RGB coverage uses dual-source blending and preserves the opaque destination alpha.
        Dim pipeline As New GraphicsPipelineStateDescription With {
            .RootSignature = signature, .VertexShader = D3D12ShaderCompiler.Load("Image.vs"),
            .PixelShader = D3D12ShaderCompiler.Load(If(subpixel, "ImageSubpixel.ps", "Image.ps")),
            .BlendState = If(subpixel, New BlendDescription(Blend.One, Blend.InverseSource1Color, Blend.Zero, Blend.One), BlendDescription.AlphaBlend),
            .SampleMask = UInteger.MaxValue, .RasterizerState = RasterizerDescription.CullNone,
            .DepthStencilState = DepthStencilDescription.None, .PrimitiveTopologyType = PrimitiveTopologyType.Triangle,
            .RenderTargetFormats = {targetFormat}, .SampleDescription = New SampleDescription(1, 0)}
        Return device.CreateGraphicsPipelineState(pipeline)
    End Function

    Friend Sub Draw(list As ID3D12GraphicsCommandList, resources As List(Of IDisposable), rtv As CpuDescriptorHandle,
                    width As Integer, height As Integer, pixels As Byte(), dest As Drawing.RectangleF, surface As Size, opacity As Single, clip As Drawing.Rectangle,
                    Optional retained As GlyphBatch = Nothing, Optional maskBounds As Drawing.RectangleF = Nothing,
                    Optional radius As Single = 0, Optional corners As Integer = 0, Optional tile As Single = 0, Optional scale As Integer = 1, Optional uploadFormat As Format = Format.B8G8R8A8_UNorm,
                    Optional sourceUV As Drawing.RectangleF = Nothing, Optional pointSample As Boolean = False, Optional glyphInk As Color4? = Nothing, Optional subpixel As Boolean = False,
                    Optional uploadArena As D3D12_UploadArena = Nothing, Optional descriptorArena As D3D12_DescriptorArena = Nothing,
                    Optional imageStorage As Boolean = False, Optional cubicSampling As Boolean = False)
        Dim texture = UploadTexture(list, resources, If(retained?.Resources, resources), width, height, pixels, uploadFormat, uploadArena, imageStorage:=imageStorage)
        DrawTexture(list, resources, rtv, texture, dest, surface, opacity, clip, retained, maskBounds, radius, corners, If(tile > 0, -1, 0), tile, tile, scale:=scale, uv:=sourceUV, pointSample:=pointSample, glyphInk:=glyphInk, subpixel:=subpixel, descriptorArena:=descriptorArena, cubicSampling:=cubicSampling)
    End Sub

    Friend Function UploadTexture(list As ID3D12GraphicsCommandList, resources As List(Of IDisposable), owners As List(Of IDisposable),
                                  width As Integer, height As Integer, pixels As Byte(), uploadFormat As Format, Optional arena As D3D12_UploadArena = Nothing,
                                  Optional packGray As Boolean = False, Optional imageStorage As Boolean = False, Optional streaming As Boolean = False) As ID3D12Resource
        Dim format = uploadFormat
        Dim grayFormat = Format.Unknown
        If (imageStorage OrElse packGray) AndAlso uploadFormat = Format.B8G8R8A8_UNorm Then
            Dim properties = D3D_BitmapStorage.Analyze(pixels, width * height * 4)
            If imageStorage Then format = D3D_BitmapStorage.ColorFormat(properties.Opaque)
            If packGray AndAlso properties.Gray Then grayFormat = If(properties.Opaque, Format.R8_UNorm, Format.R8G8_UNorm)
        End If
        Dim desc = ResourceDescription.Texture2D(format, CUInt(width), CUInt(height), 1, 1)
        If grayFormat <> Format.Unknown Then
            Dim compact = ResourceDescription.Texture2D(grayFormat, CUInt(width), CUInt(height), 1, 1)
            If device.GetResourceAllocationInfo(0, compact).SizeInBytes < device.GetResourceAllocationInfo(0, desc).SizeInBytes Then desc = compact
        End If
        Dim stride = D3D_BitmapStorage.PixelBytes(desc.Format)
        Dim rowBytes = width * stride
        Dim pack = desc.Format <> uploadFormat
        Dim texture As ID3D12Resource = Nothing
        If streaming AndAlso arena IsNot Nothing Then texture = arena.AcquireStreamTexture(device, desc)
        If texture Is Nothing Then
            texture = device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.CopyDest)
        Else
            list.ResourceBarrierTransition(texture, ResourceStates.PixelShaderResource, ResourceStates.CopyDest)
        End If
        owners.Add(texture)
        Dim layout(0) As PlacedSubresourceFootPrint
        Dim rows(0) As UInteger
        Dim sizes(0) As ULong
        Dim total As ULong
        device.GetCopyableFootprints(desc, 0, 1, 0, layout, rows, sizes, total)
        Dim upload As ID3D12Resource
        Dim baseOffset As Integer
        If arena IsNot Nothing Then
            Dim allocation = arena.Allocate(device, CInt(total), 512, resources, streaming)
            upload = allocation.Resource
            baseOffset = allocation.Offset
        Else
            upload = device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(total), ResourceStates.GenericRead)
            resources.Add(upload)
        End If
        layout(0).Offset = CULng(baseOffset)
        Dim mapped = upload.Map(Of Byte)(0, baseOffset + CInt(total))
        Dim converted As Byte() = Nothing
        Try
            If pack Then converted = Buffers.ArrayPool(Of Byte).Shared.Rent(rowBytes)
            For y = 0 To height - 1
                Dim rowOffset = baseOffset + y * CInt(layout(0).Footprint.RowPitch)
                If pack Then
                    D3D_BitmapStorage.PackRow(pixels, y * width * 4, converted, 0, width, desc.Format)
                    converted.AsSpan(0, rowBytes).CopyTo(mapped.Slice(rowOffset, rowBytes))
                Else
                    pixels.AsSpan(y * rowBytes, rowBytes).CopyTo(mapped.Slice(rowOffset, rowBytes))
                End If
            Next
        Finally
            If converted IsNot Nothing Then Buffers.ArrayPool(Of Byte).Shared.Return(converted)
            upload.Unmap(0, New Range(CUInt(baseOffset), CUInt(baseOffset + CInt(total))))
        End Try
        list.CopyTextureRegion(New TextureCopyLocation(texture, 0UI), 0, 0, 0, New TextureCopyLocation(upload, layout(0)), Nothing)
        list.ResourceBarrierTransition(texture, ResourceStates.CopyDest, ResourceStates.PixelShaderResource)
        Return texture
    End Function

    Private Shared Function TextureView(format As Format, mapping As UInteger) As ShaderResourceViewDescription
        Return New ShaderResourceViewDescription With {
            .Format = format, .ViewDimension = ShaderResourceViewDimension.Texture2D,
            .Shader4ComponentMapping = mapping, .Texture2D = New Texture2DShaderResourceView With {.MipLevels = 1}
        }
    End Function

    Friend Sub DrawSolid(list As ID3D12GraphicsCommandList, rtv As CpuDescriptorHandle, color As Color4,
                         dest As Drawing.RectangleF, surface As Size, opacity As Single, clip As Drawing.Rectangle,
                         maskBounds As Drawing.RectangleF, radius As Single, corners As Integer, scale As Integer)
        If solidHeap Is Nothing Then
            solidHeap = device.CreateDescriptorHeap(New DescriptorHeapDescription(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, 1, DescriptorHeapFlags.ShaderVisible))
            device.CreateShaderResourceView(Nothing, TextureView(Format.B8G8R8A8_UNorm, ShaderComponentMapping.Default), solidHeap.GetCPUDescriptorHandleForHeapStart())
        End If
        DrawDescriptor(list, rtv, solidHeap, dest, surface, opacity, clip, maskBounds, radius, corners, scale:=scale, solidColor:=color)
    End Sub

    Friend Sub DrawTexture(list As ID3D12GraphicsCommandList, resources As List(Of IDisposable), rtv As CpuDescriptorHandle,
                           texture As ID3D12Resource, dest As Drawing.RectangleF, surface As Size, opacity As Single, clip As Drawing.Rectangle,
                           Optional retained As GlyphBatch = Nothing, Optional maskBounds As Drawing.RectangleF = Nothing,
                    Optional radius As Single = 0, Optional corners As Integer = 0, Optional sigma As Single = 0,
                    Optional stepX As Single = 0, Optional stepY As Single = 0, Optional scale As Integer = 1, Optional resolve As Integer = 0, Optional encode As Boolean = False,
                           Optional uv As Drawing.RectangleF = Nothing, Optional pointSample As Boolean = False, Optional glyphInk As Color4? = Nothing,
                           Optional subpixel As Boolean = False, Optional descriptorArena As D3D12_DescriptorArena = Nothing,
                           Optional cubicSampling As Boolean = False)
        Dim heap As ID3D12DescriptorHeap
        Dim gpu As GpuDescriptorHandle
        Dim format = texture.Description.Format
        Dim view As ShaderResourceViewDescription? = Nothing
        ' Expand the original color and alpha before hardware filtering. R8 glyph
        ' coverage keeps its existing shader path and does not use the image swizzle.
        If Not glyphInk.HasValue AndAlso (format = Format.R8_UNorm OrElse format = Format.R8G8_UNorm) Then
            Const gray = ShaderComponentMappingSource.FromMemoryComponent0
            Dim alpha = If(format = Format.R8_UNorm, ShaderComponentMappingSource.ForceValue1, ShaderComponentMappingSource.FromMemoryComponent1)
            view = TextureView(format, ShaderComponentMapping.Encode(gray, gray, gray, alpha))
        End If
        If retained Is Nothing AndAlso descriptorArena IsNot Nothing Then
            heap = descriptorArena.Allocate(device, texture, gpu, view)
        Else
            heap = device.CreateDescriptorHeap(New DescriptorHeapDescription(DescriptorHeapType.ConstantBufferViewShaderResourceViewUnorderedAccessView, 1, DescriptorHeapFlags.ShaderVisible))
            Dim owners = If(retained?.Resources, resources)
            owners.Add(heap)
            device.CreateShaderResourceView(texture, view, heap.GetCPUDescriptorHandleForHeapStart())
            gpu = heap.GetGPUDescriptorHandleForHeapStart()
        End If
        If retained IsNot Nothing Then
            retained.Runs.Add((heap, dest, uv, subpixel, Not glyphInk.HasValue))
            retained.EstimatedBytes += 65536L + ((CLng(texture.Description.Width) * CLng(texture.Description.Height) * If(texture.Description.Format = Format.R8_UNorm, 1, 4) + 65535) \ 65536) * 65536
        End If
        DrawDescriptor(list, rtv, heap, dest, surface, opacity, clip, maskBounds, radius, corners, sigma, stepX, stepY, uv,
                       scale, resolve, encode, pointSample, texture.Description.Format <> Format.R16G16B16A16_Float,
                       glyphInk, subpixel, gpu, cubicSampling)
    End Sub

    Friend NotInheritable Class GlyphBatch
        Implements IDisposable
        Friend ReadOnly Resources As New List(Of IDisposable)()
        Friend ReadOnly Runs As New List(Of (Heap As ID3D12DescriptorHeap, Dest As Drawing.RectangleF, UV As Drawing.RectangleF, Subpixel As Boolean, ColorTile As Boolean))()
        Friend EstimatedBytes As Long
        Friend Placement As Drawing.PointF
        Public Sub Dispose() Implements IDisposable.Dispose
            For Each resource In Resources
                resource.Dispose()
            Next
        End Sub
    End Class

    Friend Sub DrawDescriptor(list As ID3D12GraphicsCommandList, rtv As CpuDescriptorHandle, heap As ID3D12DescriptorHeap,
                              dest As Drawing.RectangleF, surface As Size, opacity As Single, clip As Drawing.Rectangle, Optional maskBounds As Drawing.RectangleF = Nothing,
                              Optional radius As Single = 0, Optional corners As Integer = 0, Optional sigma As Single = 0,
                    Optional stepX As Single = 0, Optional stepY As Single = 0, Optional uv As Drawing.RectangleF = Nothing, Optional scale As Integer = 1, Optional resolve As Integer = 0,
                              Optional encode As Boolean = False, Optional pointSample As Boolean = False, Optional sourceSrgb As Boolean = True, Optional glyphInk As Color4? = Nothing, Optional subpixel As Boolean = False,
                              Optional descriptor As GpuDescriptorHandle = Nothing, Optional cubicSampling As Boolean = False, Optional solidColor As Color4? = Nothing)
        If uv.IsEmpty Then uv = New Drawing.RectangleF(0, 0, 1, 1)
        ' Stop at the transparent row centers to exclude neighboring atlas runs during vertical filtering.
        If glyphInk.HasValue AndAlso dest.Y * scale <> MathF.Floor(dest.Y * scale) Then
            uv.Inflate(0, -0.5F * uv.Height / (dest.Height * scale))
            dest.Inflate(0, -0.5F / scale)
        End If
        Dim ink = If(solidColor, glyphInk.GetValueOrDefault())
        If subpixel AndAlso subpixelState Is Nothing Then
            subpixelState = CreatePipelineState(targetFormat, subpixel:=True)
        End If
        Dim bindings = D3D12_DrawState.ForList(list)
        bindings.Bind(signature, If(subpixel, subpixelState, state), Vortice.Direct3D.PrimitiveTopology.TriangleStrip,
                      surface.Width * scale, surface.Height * scale,
                      New Drawing.Rectangle(clip.X * scale, clip.Y * scale, clip.Width * scale, clip.Height * scale), rtv)
        bindings.BindTexture(heap, If(descriptor.Ptr = 0, heap.GetGPUDescriptorHandleForHeapStart(), descriptor))
        Dim constants = bindings.ImageConstants
        constants(0) = dest.Left
        constants(1) = dest.Top
        constants(2) = dest.Right
        constants(3) = dest.Bottom
        constants(4) = surface.Width
        constants(5) = surface.Height
        constants(6) = opacity
        constants(7) = radius
        constants(8) = maskBounds.Left
        constants(9) = maskBounds.Top
        constants(10) = maskBounds.Right
        constants(11) = maskBounds.Bottom
        constants(12) = corners
        constants(13) = sigma
        constants(14) = stepX
        constants(15) = stepY
        constants(16) = uv.X
        constants(17) = uv.Y
        constants(18) = uv.Width
        constants(19) = uv.Height
        constants(20) = scale
        constants(21) = resolve
        constants(22) = If(encode, 1, 0)
        constants(23) = If(pointSample, 1, 0)
        constants(24) = If(linearTarget AndAlso sourceSrgb, 1, 0)
        constants(25) = If(glyphInk.HasValue, 1, 0)
        constants(26) = If(cubicSampling, 1, 0)
        constants(27) = If(solidColor.HasValue, 1, 0)
        constants(28) = ink.R
        constants(29) = ink.G
        constants(30) = ink.B
        constants(31) = ink.A
        list.SetGraphicsRoot32BitConstants(0, constants, 0)
        list.DrawInstanced(4, 1, 0, 0)
    End Sub

    Public Sub Dispose() Implements IDisposable.Dispose
        solidHeap?.Dispose()
        subpixelState?.Dispose()
        state?.Dispose()
        signature?.Dispose()
    End Sub
End Class
