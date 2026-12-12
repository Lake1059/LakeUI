Imports System.Buffers
Imports System.Drawing.Imaging
Imports System.Runtime.InteropServices

Partial Friend NotInheritable Class D3D_V5Presentation
    ' DirectComposition visuals obscure the designer's adorner DC. Render offscreen and let
    ' WinForms own the last paint, including its native snap lines and toolbox drag rectangle.
    Friend Shared Sub PaintDesigner(e As PaintEventArgs, control As Control, renderable As D3D_IGpuRenderable)
        If control.ClientSize.Width <= 0 OrElse control.ClientSize.Height <= 0 Then Return
        If IsRendering Then
            RequestRenderBatched(control)
            Return
        End If
        移除批次请求(control)
        RenderBackendStartup.TrackThread()
        _renderDepth += 1
        Try
            If RenderBackendStartup.IsDx12Requested Then
                If Not TypeOf control Is ID3D12Renderable Then Return
                D3D12StartupDispatch.Render(control, immediatePresentation:=True)
                Dim presenter = D3D12StartupDispatch.FindPresenter(control)
                If presenter Is Nothing OrElse Not presenter.MatchesOwner() Then Return
                DrawDesignerFrame12(e.Graphics, presenter)
            Else
                D3D_ControlSurfaceRegistry.MarkDirty(control, control.ClientRectangle, requestConsumers:=False)
                Dim surface = D3D_ControlSurfaceRegistry.RenderControl(control, renderable, control.ClientRectangle)
                If surface Is Nothing Then Return
                Dim frame = surface.ReadDesignerFrame()
                Dim mapped = frame.Map(Vortice.Direct2D1.MapOptions.Read)
                Try
                    DrawDesignerPixels(e.Graphics, surface.LogicalSize, CInt(mapped.Pitch), mapped.Bits)
                Finally
                    frame.Unmap()
                End Try
                RenderBackendStartup.PublishedFrame(RenderBackend.Direct3D11)
            End If
        Catch ex As Exception When Not RenderBackendStartup.IsDx12Requested AndAlso D3D_RenderCore.DeviceManager.HandleDeviceLost(ex)
            排队重试(control)
        Finally
            _renderDepth -= 1
        End Try
    End Sub

    Private Shared Sub DrawDesignerFrame12(graphics As Graphics, presenter As D3D12_CompositionPresenter)
        Dim size = presenter.OwnerControl.ClientSize
        Dim pixels = ArrayPool(Of Byte).Shared.Rent(presenter.DesignerPitch * size.Height)
        Try
            If Not presenter.ReadDesignerFrame(pixels) Then Return
            Dim pin = GCHandle.Alloc(pixels, GCHandleType.Pinned)
            Try
                DrawDesignerPixels(graphics, size, presenter.DesignerPitch, pin.AddrOfPinnedObject())
            Finally
                pin.Free()
            End Try
            RenderBackendStartup.PublishedFrame(RenderBackend.Direct3D12)
        Finally
            ArrayPool(Of Byte).Shared.Return(pixels)
        End Try
    End Sub

    Private Shared Sub DrawDesignerPixels(graphics As Graphics, size As Size, stride As Integer, pixels As IntPtr)
        Using frame As New Bitmap(size.Width, size.Height, stride, PixelFormat.Format32bppPArgb, pixels)
            graphics.DrawImageUnscaled(frame, Point.Empty)
        End Using
    End Sub
End Class
