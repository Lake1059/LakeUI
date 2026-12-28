Imports System.Drawing.Imaging

' 仅 UI 线程交换前后台缓冲区；工作线程独占 Image 副本，不访问控件或 GPU。
Friend NotInheritable Class D3D_AnimationFrameDecoder
    Implements IDisposable

    Private ReadOnly _source As Image
    Private ReadOnly _dimension As FrameDimension
    Private ReadOnly _identity As New Object()
    Private _pending As Task(Of Byte())
    Private _pendingIndex As Integer
    Private _pendingRevision As Integer
    Private _spare As Byte()
    Private _disposed As Boolean

    Friend ReadOnly StreamFrames As Boolean
    Friend ReadOnly Width As Integer
    Friend ReadOnly Height As Integer
    Friend Pixels As Byte()
    Friend FrameIndex As Integer
    Friend CacheKey As Object

    Friend Sub New(source As Image, dimension As FrameDimension)
        _source = source
        _dimension = dimension
        Width = source.Width
        Height = source.Height
        ' Keep short loops cacheable; stream clips whose minimum DX12 footprint exceeds 4 MiB.
        Dim frameBytes = Math.Max(65536L, CLng(Width) * Height * 4)
        StreamFrames = Width <= 256 AndAlso Height <= 256 AndAlso source.GetFrameCount(dimension) > (4L * 1024 * 1024) \ frameBytes
    End Sub

    Friend Sub Prefetch(index As Integer)
        If _disposed OrElse _pending IsNot Nothing Then Return
        _pendingIndex = index
        _pendingRevision = D3D_HdrOutput.ImageRevision
        Dim buffer = _spare
        _spare = Nothing
        _pending = Task.Run(Function()
                                _source.SelectActiveFrame(_dimension, index)
                                ' 多页图片各页尺寸可能不同，上传缓冲区始终使用面板的原始画布大小。
                                Return D3D_BitmapStorage.DecodeImage(_source, buffer, New Size(Width, Height))
                            End Function)
    End Sub

    Friend Function TryPresent() As Boolean
        If _disposed OrElse _pending Is Nothing OrElse Not _pending.IsCompleted Then Return False
        Dim ready = _pending
        _pending = Nothing
        Dim decoded = ready.GetAwaiter().GetResult()
        If _pendingRevision <> D3D_HdrOutput.ImageRevision Then
            _spare = decoded
            Prefetch(_pendingIndex)
            Return False
        End If
        _spare = Pixels
        Pixels = decoded
        FrameIndex = _pendingIndex
        ' GPU 缓存只持有轻量标识，不持有解码器或可复用的像素数组。
        CacheKey = (_identity, FrameIndex, _pendingRevision)
        Return True
    End Function

    Public Sub Dispose() Implements IDisposable.Dispose
        If _disposed Then Return
        _disposed = True
        If _pending Is Nothing Then
            _source.Dispose()
        Else
            Dim source = _source
            _pending.ContinueWith(Sub(completed)
                                      If completed.IsFaulted Then Debug.WriteLine(completed.Exception)
                                      source.Dispose()
                                  End Sub, TaskScheduler.Default)
        End If
    End Sub
End Class
