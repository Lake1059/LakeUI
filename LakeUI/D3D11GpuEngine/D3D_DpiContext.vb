''' <summary>
''' D3D_DpiContext 是新主版本控件迁移使用的非渲染 DPI 上下文。
''' 它不持有 GPU 对象，不创建 D3D/D2D 资源，也不替代任何 D3D_ 缓存类。
''' </summary>
Friend Structure D3D_DpiContext
    Public Sub New(dpi As Integer)
        Me.DeviceDpi = Math.Max(1, dpi)
        Dim zoom = GlobalOptions.UIScale
        Me.Scale = Me.DeviceDpi / 96.0F * zoom
        Me.Dpi = Math.Max(1, CInt(Me.DeviceDpi * zoom))
    End Sub

    Public ReadOnly Property DeviceDpi As Integer
    ' 兼容使用整数 DPI 的缓存键，布局和绘制使用未取整的 Scale。
    Public ReadOnly Property Dpi As Integer
    Public ReadOnly Property Scale As Single

    Public Shared Function FromControl(control As Control) As D3D_DpiContext
        Return New D3D_DpiContext(D3D_D2DInterop.GetCurrentDpi(control))
    End Function
End Structure
