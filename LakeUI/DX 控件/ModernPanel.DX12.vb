Partial Public Class ModernPanel
    Implements ID3D12Renderable, ID3D12ParentView

    ' Only the built-in, decoration-free panel can be represented by a parent crop.
    ' Derived renderers, scrollbars and explicit background mappings keep their own surface.
    Private ReadOnly Property CanShareParent As Boolean Implements ID3D12ParentView.CanShareParent
        Get
            Return GetType(ModernPanel) Is Me.GetType() AndAlso Not UseNativeTransparentPresentation AndAlso
                _backgroundSource Is Nothing AndAlso MyBase.BackColor.A = 0 AndAlso 背景颜色.A = 0 AndAlso
                边框宽度 = 0 AndAlso _image Is Nothing AndAlso 滚动模式 = ScrollMode.None AndAlso
                Not _showVScroll AndAlso Not _showHScroll AndAlso 遮罩颜色.A < 255 AndAlso Not GlobalOptions.HDR.Enabled
        End Get
    End Property

    Friend Function GetViewOverlay() As D3D12_PanelOverlay
        If 遮罩颜色.A = 0 Then Return Nothing
        Dim radius = Math.Clamp(边框圆角半径 * D3D_DpiContext.FromControl(Me).Scale, 0.0F, Math.Min(ClientSize.Width, ClientSize.Height) / 2.0F)
        Dim mask = If(圆角位置.TopLeft, 1, 0) Or If(圆角位置.TopRight, 2, 0) Or
                   If(圆角位置.BottomLeft, 4, 0) Or If(圆角位置.BottomRight, 8, 0)
        Return New D3D12_PanelOverlay With {.Ink = D3D_HdrOutput.MapColor4(遮罩颜色), .Radius = radius, .Corners = If(radius > 0, mask, 0)}
    End Function

    Public Sub RenderGpu12(context As D3D12_PaintContext) Implements ID3D12Renderable.RenderGpu12
        If UseNativeTransparentPresentation OrElse DeviceLayout.Width < 1 OrElse DeviceLayout.Height < 1 Then Return
        更新滚动区域()
        Dim scale = D3D_DpiContext.FromControl(Me).Scale
        Dim stroke = 边框宽度 * scale
        Dim area As New RectangleF(0, 0, DeviceLayout.Width, DeviceLayout.Height)
        area.Inflate(-stroke / 2, -stroke / 2)
        If area.Width <= 0 OrElse area.Height <= 0 Then Return
        Dim radius = Math.Clamp(边框圆角半径 * scale, 0, Math.Min(area.Width, area.Height) / 2)
        Dim corners = If(圆角位置.TopLeft, 1, 0) Or If(圆角位置.TopRight, 2, 0) Or
                      If(圆角位置.BottomLeft, 4, 0) Or If(圆角位置.BottomRight, 8, 0)
        If radius <= 0 Then corners = 0
        If _backgroundSource IsNot Nothing Then context.DrawBackgroundSource(_backgroundSource, Rectangle.Round(area))
        context.DrawPanelShape(area, radius, 0, corners, MyBase.BackColor)
        context.DrawPanelShape(area, radius, 0, corners, 背景颜色)
        If _image IsNot Nothing Then
            Dim dest = 计算背景图片目标矩形(area, _image.Width, _image.Height, _imageFillMode)
            Dim visibleDest = RectangleF.Intersect(dest, area)
            If visibleDest.Width > 0 AndAlso visibleDest.Height > 0 Then
                Dim source = 计算可见源矩形(dest, visibleDest, dest.Width / _image.Width, _image.Width, _image.Height)
                If Not source.IsEmpty Then
                    Using context.PushClip(area)
                        If _animationDecoder?.Pixels IsNot Nothing Then
                            context.DrawAnimationFrame(_animationDecoder, visibleDest, area, radius, corners, source)
                        Else
                            context.DrawMaskedImage(_image, visibleDest, area, radius, corners, source)
                        End If
                    End Using
                End If
            End If
        End If
        context.DrawPanelShape(area, radius, 0, corners, 遮罩颜色)
        If stroke > 0 Then context.DrawPanelShape(area, radius, stroke, corners, 边框颜色)
        绘制垂直滚动条_DX12(context)
        绘制水平滚动条_DX12(context)
    End Sub
    Private Sub 绘制垂直滚动条_DX12(context As D3D12_PaintContext)
        If _vScrollBar.TrackRect.IsEmpty Then Return
        Dim scale As Single = Math.Max(0.01F, D3D_DpiContext.FromControl(Me).Scale)
        Dim scrollBarWidth As Single = Math.Max(1.0F, 滚动条宽度 * scale)
        Dim trackArea As New RectangleF(_vScrollBar.VisualLeft, _vScrollBar.TrackRect.Y, scrollBarWidth, _vScrollBar.TrackRect.Height)
        Dim thumbArea As New RectangleF(_vScrollBar.VisualLeft, _vScrollBar.ThumbRect.Y, scrollBarWidth, _vScrollBar.ThumbRect.Height)

        If 滚动条轨道颜色.A > 0 Then
            context.FillRoundedRectangle(trackArea, Math.Min(scrollBarWidth / 2.0F, trackArea.Height / 2.0F), 滚动条轨道颜色)
        End If

        Dim thumbColor = If(_vScrollBar.IsDragging OrElse _vScrollBar.IsHover, 滚动条悬停颜色, 滚动条滑块颜色)
        context.FillRoundedRectangle(thumbArea, Math.Min(scrollBarWidth / 2.0F, thumbArea.Height / 2.0F), thumbColor)
    End Sub

    Private Sub 绘制水平滚动条_DX12(context As D3D12_PaintContext)
        If _hScrollBar.TrackRect.IsEmpty Then Return
        Dim scale As Single = Math.Max(0.01F, D3D_DpiContext.FromControl(Me).Scale)
        Dim scrollBarHeight As Single = Math.Max(1.0F, 滚动条宽度 * scale)
        Dim trackArea As New RectangleF(_hScrollBar.TrackRect.X, _hScrollBar.VisualTop, _hScrollBar.TrackRect.Width, scrollBarHeight)
        Dim thumbArea As New RectangleF(_hScrollBar.ThumbRect.X, _hScrollBar.VisualTop, _hScrollBar.ThumbRect.Width, scrollBarHeight)

        If 滚动条轨道颜色.A > 0 Then
            context.FillRoundedRectangle(trackArea, Math.Min(scrollBarHeight / 2.0F, trackArea.Width / 2.0F), 滚动条轨道颜色)
        End If

        Dim thumbColor = If(_hScrollBar.IsDragging OrElse _hScrollBar.IsHover, 滚动条悬停颜色, 滚动条滑块颜色)
        context.FillRoundedRectangle(thumbArea, Math.Min(scrollBarHeight / 2.0F, thumbArea.Width / 2.0F), thumbColor)
    End Sub

End Class
