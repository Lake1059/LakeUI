Imports System.Drawing.Drawing2D
Imports System.Drawing.Imaging
Imports System.Numerics
Imports System.Runtime.InteropServices
Imports System.Threading
Imports System.Threading.Tasks
Imports Vortice.Direct2D1

''' <summary>
''' 毛玻璃 / 亚克力效果的核心渲染器。
''' 接收静态图片或 Auto 桌面区域采样源，在 GPU 上执行下采样、GaussianBlur、tint 与噪点合成。
'''
''' === 线程模型 ===
''' • UI 线程：构造、<see cref="ApplyParameters"/>、<see cref="SetSource"/>、<see cref="RequestFrame"/>、
'''   <see cref="Dispose"/>。
''' • 后台预算工作项：每次处理一帧 <see cref="ProcessFrame"/>；最终回 UI 线程靠 <c>_host.BeginInvoke</c>。
''' • 双缓冲交换：UI 读 <c>_currentFrame</c> 源帧，worker 写 <c>_spareFrame</c>，<c>_frameLock</c> 内交换。
''' • Pending 请求：UI 线程在 <c>_pendingLock</c> 内一次性写齐 4 个坐标 + commit 标志；worker
'''   在同一锁内做原子快照，避免坐标分量撕裂；commit 走 sticky 语义（已挂的 true 不会被 false 覆盖）。
''' • 帧版本：每次 worker 交换 _currentFrame 时 <c>Interlocked.Increment(_frameVersion)</c>，
'''   UI 端 D2D 上传缓存据此判断是否要重传。
'''
''' === D2D 合成 ===
''' • blur 走 <c>ID2D1Effect</c> + <c>CLSID_D2D1GaussianBlur</c>，输出直接绘制到 V5 device context。
''' • 噪点通过 D2D bitmap brush 叠加，不创建 GDI 输出目标。
''' • <see cref="ComputeAverage"/>：直接对下采样源帧取平均，避免为了边框/阴影自动色额外回读 GPU。
'''
''' === D2D 资源缓存 ===
''' • <c>_noiseD2DBitmap</c> + <c>_noiseD2DBrush</c>：源噪点 128×128 终身不变，brush 按 RT 缓存；
'''   opacity 与 tile scale 每帧便宜地通过 brush.Opacity / brush.Transform 设置，不会引起重建。
'''
''' === 静态源与背景映射 ===
''' • 静态源图不随桌面变化而变化，RequestFrame 只应在首次启用、图片引用变化或窗口尺寸变化时触发。
'''   SetSource 会复制调用方 Image；后台 worker 只读取 renderer-owned 快照，调用方可在返回后释放原图。
''' • Auto 模式的桌面采样仅用于生成毛玻璃输入帧，不参与控件 HDC 呈现；窗口最终仍由 D2D/GPU 路径合成。
'''   最小化/恢复、标题栏 hover、激活状态切换不应反复重建背景帧。
''' • 背景映射不再直接调用 D3D_BackdropSurfaceRenderer 重组玻璃层；它采样 ThisIsYourWindow 在 Form 上已经绘制完成的
'''   成品背景，避免子页面再次叠加 blur / tint / noise。
''' </summary>
Friend NotInheritable Class D3D_BackdropSurfaceRenderer
    Implements IDisposable

    Private Shared ReadOnly _instancesLock As New Object()
    Private Shared ReadOnly _instances As New List(Of WeakReference(Of D3D_BackdropSurfaceRenderer))()
    Private Shared ReadOnly _cpuBudgetRequestLock As New Object()
    Private Shared _lastCpuBudgetRequestTicks As Long

#Region "字段"

    <DllImport("user32.dll")>
    Private Shared Function GetDC(hWnd As IntPtr) As IntPtr
    End Function

    <DllImport("user32.dll")>
    Private Shared Function ReleaseDC(hWnd As IntPtr, hdc As IntPtr) As Integer
    End Function

    <DllImport("gdi32.dll")>
    Private Shared Function BitBlt(hdcDst As IntPtr, x As Integer, y As Integer,
                                    w As Integer, h As Integer, hdcSrc As IntPtr,
                                    x1 As Integer, y1 As Integer, rop As Integer) As Boolean
    End Function

    <DllImport("user32.dll")>
    Private Shared Function SetWindowDisplayAffinity(hWnd As IntPtr, dwAffinity As Integer) As <MarshalAs(UnmanagedType.Bool)> Boolean
    End Function

    <DllImport("user32.dll")>
    Private Shared Function GetWindowDisplayAffinity(hWnd As IntPtr, ByRef affinity As Integer) As <MarshalAs(UnmanagedType.Bool)> Boolean
    End Function

    <DllImport("dwmapi.dll")>
    Private Shared Function DwmFlush() As Integer
    End Function

    Private Const WDA_EXCLUDEFROMCAPTURE As Integer = &H11
    Private Const SRCCOPY As Integer = &HCC0020

    Private ReadOnly _host As Form
    Private _hostHandle As IntPtr
    ' 在 UI 线程构造时缓存的窗口句柄。后台线程绝不能访问 _host.Handle / IsHandleCreated /
    ' IsDisposed —— 那会触发 WinForms 跨线程检查（InvalidOperationException）。
    Private ReadOnly _workerIdle As New ManualResetEventSlim(True)
    Private ReadOnly _workerLock As New Object()
    Private _disposed As Integer = 0
    Private _workerAdmission As CancellationTokenSource ' Owned under _workerLock.

    ' 0 = Auto 桌面采样；1 = Image 静态源图
    Private _sourceMode As Integer = 0
    Private ReadOnly _sourceLock As New Object()
    Private _sourceIdentity As WeakReference
    Private _sourceImage As Image
    Private ReadOnly _retiredSourceImages As New List(Of Image)()

    ' ── 参数（运行时可被 UI 线程修改，工作线程读取）──
    Private _radius As Integer = 24
    Private _passes As Integer = 3
    Private _downsample As Integer = 4
    Private _noiseScale As Single = 1.0F
    Private _effectSettingsVersion As Integer = 0

    ' ── 待处理请求（最新覆盖最旧，永不堆积）──
    ' 全部字段写读均需在 _pendingLock 内：
    '   • UI 线程一次 RequestFrame 写 4 个坐标 + commit + has 标记。
    '   • Worker 获得预算后一次性快照 + 清零。
    ' 否则可能出现 UI 写到一半 worker 就读 → 边界撕裂（X 是新值，Y 还是旧值）。
    Private ReadOnly _pendingLock As New Object()
    Private _pendingX As Integer
    Private _pendingY As Integer
    Private _pendingW As Integer
    Private _pendingH As Integer
    Private _pendingCommitAverage As Integer   ' sticky：一旦置 1，未消费前不会被覆盖回 0
    Private _hasPending As Integer

    ' ── 当前帧（双缓冲：UI 读 _currentFrame，Worker 写 _spareFrame，结束后在 _frameLock 内交换）──
    Private ReadOnly _frameLock As New Object()
    Private _currentFrame As Bitmap
    Private _currentFrameEpoch As Integer
    Private _dx12WorkerAllowed As Integer
    Private _releaseCpuOnWorkerExit As Boolean
    Private _sourceRevision As Integer
    Private _currentFrameSourceRevision As Integer

    Friend Sub EnableDx12FrameProduction()
        Volatile.Write(_dx12WorkerAllowed, 1)
    End Sub

    Private Function CanProduceFrame() As Boolean
        If RenderBackendSwitching.BackgroundPaused Then Return False
        Return RenderBackendStartup.CanScheduleDx11 OrElse
            (Volatile.Read(_dx12WorkerAllowed) <> 0 AndAlso RenderBackendStartup.Requested = RenderBackend.Direct3D12 AndAlso RenderBackendStartup.Failure Is Nothing)
    End Function

    Friend Function DrawTo12(context As D3D12_PaintContext, target As RectangleF, tint As Color, noise As Byte) As Boolean
        If target.Width <= 0 OrElse target.Height <= 0 Then Return False
        SyncLock _frameLock
            If _currentFrame Is Nothing OrElse _currentFrameEpoch <> RenderBackendStartup.RouteEpoch OrElse
               _currentFrameSourceRevision <> Volatile.Read(_sourceRevision) Then Return False
            ' The worker cannot swap or recycle the bitmap while the GPU upload is being recorded.
            context.DrawBlurredBackdrop(_currentFrame, target, Volatile.Read(_radius), Volatile.Read(_passes), Volatile.Read(_downsample),
                                        sourceVersion:=_frameVersion, sourceIdentity:=_dx12SourceIdentity)
        End SyncLock
        context.FillRectangle(target, tint)
        context.DrawNoise(target, _noiseScale, noise)
        Return True
    End Function
    Private _spareFrame As Bitmap
    ' 每次 worker 在 _frameLock 内交换 _currentFrame 时自增。UI 端 GPU 源缓存据此判断是否要重传。
    Private ReadOnly _dx12SourceIdentity As New Object()
    Private _frameVersion As Integer

    ' ── D2D 1.1 GPU blur 缓存（UI 线程独占；设备丢失或目标尺寸变化时重建）──
    Private _gpuContext As ID2D1DeviceContext
    Private _gpuGeneration As Integer = -1
    Private _gpuTarget As ID2D1Bitmap1
    Private _gpuTargetSize As Size = Size.Empty
    Private _gpuSource As ID2D1Bitmap1
    Private _gpuSourceVersion As Integer = -1
    Private _gpuSourceOwnerContext As WeakReference
    Private _gpuBlurEffect As ID2D1Effect
    Private _mappedStaticFrame As Bitmap
    Private _mappedStaticFrameVersion As Integer = -1
    Private _mappedStaticFrameHdrRevision As Integer = -1

    Private _capturedBitmap As Bitmap
    Private _transientExcludeOnCapture As Integer
    Private ReadOnly _transientExcludeLock As New Object()
    Private _additionalTransientExcludeHandle As IntPtr
    Private _requireTransientExclusion As Boolean
    Private _persistentExcludedHandle As IntPtr
    Private _priorPersistentAffinity As Integer

    Friend Function ConfigurePersistentCaptureExclusion(value As Boolean) As Boolean
        SyncLock _transientExcludeLock
            Dim handle = If(value AndAlso _host IsNot Nothing AndAlso _host.IsHandleCreated, _host.Handle, IntPtr.Zero)
            If _persistentExcludedHandle <> IntPtr.Zero AndAlso _persistentExcludedHandle <> handle Then
                Dim current As Integer
                If GetWindowDisplayAffinity(_persistentExcludedHandle, current) AndAlso current = WDA_EXCLUDEFROMCAPTURE Then
                    SetWindowDisplayAffinity(_persistentExcludedHandle, _priorPersistentAffinity)
                End If
                _persistentExcludedHandle = IntPtr.Zero
            End If
            If handle = IntPtr.Zero Then Return False
            If _persistentExcludedHandle = handle Then Return True
            Dim previous As Integer
            If Not GetWindowDisplayAffinity(handle, previous) Then Return False
            If previous = WDA_EXCLUDEFROMCAPTURE Then Return True
            If Not SetWindowDisplayAffinity(handle, WDA_EXCLUDEFROMCAPTURE) Then Return False
            _persistentExcludedHandle = handle
            _priorPersistentAffinity = previous
            Return True
        End SyncLock
    End Function

    ' ── 平均色 ──
    Private _candidateAverage As Integer
    Private _publishedAverage As Integer = -1

    ' ── 噪点 ──
    ' ── 噪点的 D2D 上传缓存（UI 线程独占；按 RT 失效）──
    ' 纹理失效后由固定种子重建，无需保留 CPU 位图。
    ' brush 的 Wrap 模式 + ScaleTransform(tile) + Opacity 都在 DrawNoise 时按需更新，
    ' 不需要为不同 (opacity, tile) 维持多份 brush。
    Private _noiseD2DBitmap As ID2D1Bitmap
    Private _noiseD2DBrush As ID2D1BitmapBrush
    Private _noiseD2DOwnerRT As WeakReference
    Private _noiseD2DBrushTile As Integer = 0
    Private ReadOnly _cpuOwner As CpuBudgetOwner
    Private ReadOnly _gpuOwner As GpuBudgetOwner
    Private _lastCpuUse As Long
    Private _lastGpuUse As Long
    Private _cpuBudgetTrimScheduled As Integer

    Private Const CpuBudgetTrimRequestIntervalMilliseconds As Long = 500L

#End Region

    ''' <summary>当一帧 commit（覆盖发布平均色）时在 UI 线程触发。用于通知阴影刷新。</summary>
    Public Event AverageCommitted As EventHandler

    Public Sub New(host As Form)
        _host = host
        Try
            If host IsNot Nothing AndAlso host.IsHandleCreated Then _hostHandle = host.Handle
        Catch
            _hostHandle = IntPtr.Zero
        End Try
        _cpuOwner = New CpuBudgetOwner(Me)
        _gpuOwner = New GpuBudgetOwner(Me)
        RegisterInstance(Me)
    End Sub

    Private Function IsHostVisible() As Boolean
        Return _host IsNot Nothing AndAlso Not _host.IsDisposed AndAlso _host.Visible
    End Function

    Private NotInheritable Class CpuBudgetOwner
        Implements D3D_IRenderCacheOwner

        Private ReadOnly _ownerRef As WeakReference(Of D3D_BackdropSurfaceRenderer)

        Public Sub New(owner As D3D_BackdropSurfaceRenderer)
            _ownerRef = New WeakReference(Of D3D_BackdropSurfaceRenderer)(owner)
            D3D_CpuCache.Register(Me)
        End Sub

        Private Function TryGetOwner(ByRef owner As D3D_BackdropSurfaceRenderer) As Boolean
            Return _ownerRef.TryGetTarget(owner) AndAlso owner IsNot Nothing AndAlso Volatile.Read(owner._disposed) = 0
        End Function

        Public ReadOnly Property CacheBytes As Long Implements D3D_IRenderCacheOwner.CacheBytes
            Get
                Dim owner As D3D_BackdropSurfaceRenderer = Nothing
                If Not TryGetOwner(owner) Then Return 0
                Return owner.EstimateCpuCacheBytes()
            End Get
        End Property

        Public ReadOnly Property OldestUseTick As Long Implements D3D_IRenderCacheOwner.OldestUseTick
            Get
                Dim owner As D3D_BackdropSurfaceRenderer = Nothing
                If Not TryGetOwner(owner) Then Return Long.MaxValue
                If owner.IsHostVisible() Then Return Long.MaxValue
                Return owner._lastCpuUse
            End Get
        End Property

        Public Function TrimOldest() As Boolean Implements D3D_IRenderCacheOwner.TrimOldest
            Dim owner As D3D_BackdropSurfaceRenderer = Nothing
            If Not TryGetOwner(owner) Then Return False
            If owner.IsHostVisible() Then Return False
            Return owner.TrimCpuCaches()
        End Function

        Public Sub ReleaseAll() Implements D3D_IRenderCacheOwner.ReleaseAll
            Dim owner As D3D_BackdropSurfaceRenderer = Nothing
            If TryGetOwner(owner) Then owner.ReleaseCpuCaches()
        End Sub
    End Class

    Private NotInheritable Class GpuBudgetOwner
        Implements D3D_IRenderCacheOwner

        Private ReadOnly _ownerRef As WeakReference(Of D3D_BackdropSurfaceRenderer)

        Public Sub New(owner As D3D_BackdropSurfaceRenderer)
            _ownerRef = New WeakReference(Of D3D_BackdropSurfaceRenderer)(owner)
            D3D_GpuCache.Register(Me)
        End Sub

        Private Function TryGetOwner(ByRef owner As D3D_BackdropSurfaceRenderer) As Boolean
            Return _ownerRef.TryGetTarget(owner) AndAlso owner IsNot Nothing AndAlso Volatile.Read(owner._disposed) = 0
        End Function

        Public ReadOnly Property CacheBytes As Long Implements D3D_IRenderCacheOwner.CacheBytes
            Get
                Dim owner As D3D_BackdropSurfaceRenderer = Nothing
                If Not TryGetOwner(owner) Then Return 0
                Return owner.EstimateGpuCacheBytes()
            End Get
        End Property

        Public ReadOnly Property OldestUseTick As Long Implements D3D_IRenderCacheOwner.OldestUseTick
            Get
                Dim owner As D3D_BackdropSurfaceRenderer = Nothing
                If Not TryGetOwner(owner) Then Return Long.MaxValue
                If owner.IsHostVisible() Then Return Long.MaxValue
                Return owner._lastGpuUse
            End Get
        End Property

        Public Function TrimOldest() As Boolean Implements D3D_IRenderCacheOwner.TrimOldest
            Dim owner As D3D_BackdropSurfaceRenderer = Nothing
            If Not TryGetOwner(owner) Then Return False
            If owner.IsHostVisible() Then Return False
            Return owner.TrimGpuCaches()
        End Function

        Public Sub ReleaseAll() Implements D3D_IRenderCacheOwner.ReleaseAll
            Dim owner As D3D_BackdropSurfaceRenderer = Nothing
            If TryGetOwner(owner) Then owner.DisposeGpuResources()
        End Sub
    End Class

    Private Shared Sub RegisterInstance(instance As D3D_BackdropSurfaceRenderer)
        If instance Is Nothing Then Return
        SyncLock _instancesLock
            CompactInstancesNoLock()
            _instances.Add(New WeakReference(Of D3D_BackdropSurfaceRenderer)(instance))
        End SyncLock
    End Sub

    Friend Shared Sub CleanupAllD2DResources(level As D3DCacheCleanupLevel, Optional owner As Form = Nothing)
        SyncLock _instancesLock
            For i As Integer = _instances.Count - 1 To 0 Step -1
                Dim renderer As D3D_BackdropSurfaceRenderer = Nothing
                If Not _instances(i).TryGetTarget(renderer) OrElse renderer Is Nothing Then
                    _instances.RemoveAt(i)
                    Continue For
                End If
                If owner IsNot Nothing AndAlso Not ReferenceEquals(renderer._host, owner) Then Continue For
                renderer.CleanupD2DResources(level)
            Next
        End SyncLock
    End Sub

    Private Shared Sub CompactInstancesNoLock()
        For i As Integer = _instances.Count - 1 To 0 Step -1
            Dim renderer As D3D_BackdropSurfaceRenderer = Nothing
            If Not _instances(i).TryGetTarget(renderer) OrElse renderer Is Nothing Then
                _instances.RemoveAt(i)
            End If
        Next
    End Sub

    Public Sub ApplyParameters(radius As Integer, passes As Integer, downsample As Integer,
                                noiseScale As Single)
        radius = Math.Max(1, radius)
        passes = Math.Max(0, Math.Min(5, passes))
        downsample = Math.Max(1, downsample)
        noiseScale = Math.Max(0.1F, noiseScale)
        Dim 模糊变化 = _radius <> radius OrElse _passes <> passes OrElse _downsample <> downsample
        _noiseScale = noiseScale
        If Not 模糊变化 Then Return
        Volatile.Write(_radius, Math.Max(1, radius))
        Volatile.Write(_passes, Math.Max(0, Math.Min(5, passes)))
        Volatile.Write(_downsample, Math.Max(1, downsample))
        Interlocked.Increment(_effectSettingsVersion)
        InvalidateDerivedFrameCaches()
    End Sub

    ''' <summary>设置渲染来源。False 表示 Auto 桌面采样，True 表示 Image 静态源图（按 cover 撑满窗口）。</summary>
    Public Sub SetSource(useImage As Boolean, image As Image)
        Dim sourceMode As Integer = If(useImage, 1, 0)
        Dim changed As Boolean = (Volatile.Read(_sourceMode) <> sourceMode)
        Dim snapshot As Image = Nothing
        Dim sameImage As Boolean
        If useImage AndAlso image IsNot Nothing Then
            SyncLock _sourceLock
                sameImage = _sourceIdentity IsNot Nothing AndAlso
                            ReferenceEquals(_sourceIdentity.Target, image) AndAlso
                            _sourceImage IsNot Nothing
                If Not sameImage Then
                    snapshot = CreateStableImageSnapshot(image)
                End If
            End SyncLock
        End If
        Volatile.Write(_sourceMode, If(useImage, 1, 0))
        SyncLock _sourceLock
            changed = changed OrElse (useImage AndAlso Not sameImage) OrElse
                      (Not useImage AndAlso _sourceImage IsNot Nothing)
            Dim oldImage = _sourceImage
            _sourceIdentity = If(useImage AndAlso image IsNot Nothing, New WeakReference(image), Nothing)
            If useImage AndAlso image IsNot Nothing Then
                If snapshot IsNot Nothing Then _sourceImage = snapshot
            Else
                _sourceImage = Nothing
            End If
            If oldImage IsNot Nothing AndAlso Not ReferenceEquals(oldImage, _sourceImage) Then QueueOrDisposeSourceImage(oldImage)
        End SyncLock
        If changed Then
            Interlocked.Increment(_sourceRevision)
            ' 切换源后已发布的平均色不再可信
            Volatile.Write(_publishedAverage, -1)
            InvalidateMappedStaticFrameCache()
            InvalidateDerivedFrameCaches()
        End If
    End Sub

    ''' <summary>配置 Auto 背景采样期间是否临时将宿主窗口排除出桌面截图。</summary>
    Public Sub SetTransientExcludeOnCapture(value As Boolean,
                                            Optional additionalWindowHandle As IntPtr = Nothing,
                                            Optional requireExclusion As Boolean = False)
        SyncLock _transientExcludeLock
            Volatile.Write(_transientExcludeOnCapture, If(value, 1, 0))
            _additionalTransientExcludeHandle = additionalWindowHandle
            _requireTransientExclusion = requireExclusion
        End SyncLock
    End Sub

    Private Sub InvalidateDerivedFrameCaches()
        If _gpuBlurEffect IsNot Nothing Then
            Try : _gpuBlurEffect.Dispose() : Catch : End Try
            _gpuBlurEffect = Nothing
        End If
    End Sub

    Friend Sub CleanupD2DResources(level As D3DCacheCleanupLevel)
        If Volatile.Read(_disposed) <> 0 Then Return
        If level = D3DCacheCleanupLevel.TrimToBudget Then
            D3D_CpuCache.TrimToBudget(immediate:=True)
            D3D_GpuCache.TrimToBudget(immediate:=True)
            Return
        End If
        Dim releaseCpuCaches As Boolean = level >= D3DCacheCleanupLevel.ReleaseAllCaches
        If releaseCpuCaches Then
            Try
                releaseCpuCaches = WaitForIdle(500)
            Catch
                releaseCpuCaches = False
            End Try
        End If

        If releaseCpuCaches Then
            SyncLock _frameLock
                If level < D3DCacheCleanupLevel.RecreateDevice Then
                    _currentFrame?.Dispose()
                    _currentFrame = Nothing
                End If
                _spareFrame?.Dispose()
                _spareFrame = Nothing
                DisposeMappedStaticFrameNoLock()
                Interlocked.Increment(_frameVersion)
            End SyncLock
            ReleaseCaptureBitmap()
        End If
        DisposeGpuResources()
        If releaseCpuCaches Then
            Volatile.Write(_publishedAverage, -1)
        End If
        DisposeNoiseD2DResources()
    End Sub

    Private Function EstimateCpuCacheBytes() As Long
        Dim total As Long = 0
        SyncLock _frameLock
            total += EstimateBitmapBytes(_currentFrame)
            total += EstimateBitmapBytes(_spareFrame)
            total += EstimateBitmapBytes(_mappedStaticFrame)
        End SyncLock
        total += EstimateBitmapBytes(_capturedBitmap)
        SyncLock _sourceLock
            total += EstimateImageBytes(_sourceImage)
            For Each retired In _retiredSourceImages
                total += EstimateImageBytes(retired)
            Next
        End SyncLock
        Return total
    End Function

    Private Shared Function EstimateImageBytes(image As Image) As Long
        If image Is Nothing Then Return 0L
        Try
            Return EstimateBitmapBytes(image.Width, image.Height)
        Catch
            Return 0L
        End Try
    End Function

    Private Function EstimateGpuCacheBytes() As Long
        Dim total As Long = 0
        If _gpuSource IsNot Nothing Then
            Dim ps = _gpuSource.PixelSize
            total += CLng(ps.Width) * ps.Height * D3D_BitmapStorage.PixelBytes(_gpuSource.PixelFormat.Format)
        End If
        If _gpuTarget IsNot Nothing Then total += EstimateBitmapBytes(_gpuTargetSize.Width, _gpuTargetSize.Height)
        If _noiseD2DBitmap IsNot Nothing Then total += EstimateBitmapBytes(D3D_NoiseTexture.Edge, D3D_NoiseTexture.Edge)
        Return total
    End Function

    Private Shared Function EstimateBitmapBytes(bmp As Bitmap) As Long
        If bmp Is Nothing Then Return 0
        Return EstimateBitmapBytes(bmp.Width, bmp.Height)
    End Function

    Private Shared Function EstimateBitmapBytes(w As Integer, h As Integer) As Long
        Return CLng(Math.Max(1, w)) * CLng(Math.Max(1, h)) * 4L
    End Function

    Private Function TrimCpuCaches() As Boolean
        If Not WaitForIdle(0) Then Return False
        If _capturedBitmap IsNot Nothing Then
            ReleaseCaptureBitmap()
            Return True
        End If
        SyncLock _frameLock
            If _spareFrame IsNot Nothing Then
                _spareFrame.Dispose()
                _spareFrame = Nothing
                Return True
            End If
            If _mappedStaticFrame IsNot Nothing Then
                DisposeMappedStaticFrameNoLock()
                Return True
            End If
            If _currentFrame IsNot Nothing Then
                _currentFrame.Dispose()
                _currentFrame = Nothing
                Interlocked.Increment(_frameVersion)
                Volatile.Write(_publishedAverage, -1)
                Return True
            End If
        End SyncLock
        Return False
    End Function

    Private Sub ReleaseCpuCaches()
        If Not WaitForIdle(500) Then Return
        SyncLock _frameLock
            _currentFrame?.Dispose()
            _currentFrame = Nothing
            _spareFrame?.Dispose()
            _spareFrame = Nothing
            DisposeMappedStaticFrameNoLock()
            Interlocked.Increment(_frameVersion)
        End SyncLock
        ReleaseCaptureBitmap()
        Volatile.Write(_publishedAverage, -1)
    End Sub

    Private Function TrimGpuCaches() As Boolean
        If _gpuTarget IsNot Nothing Then
            Try : _gpuTarget.Dispose() : Catch : End Try
            _gpuTarget = Nothing
            _gpuTargetSize = Size.Empty
            Return True
        End If
        If _gpuBlurEffect IsNot Nothing Then
            Try : _gpuBlurEffect.Dispose() : Catch : End Try
            _gpuBlurEffect = Nothing
            Return True
        End If
        If _gpuSource IsNot Nothing Then
            Try : _gpuSource.Dispose() : Catch : End Try
            _gpuSource = Nothing
            _gpuSourceVersion = -1
            Return True
        End If
        If _noiseD2DBrush IsNot Nothing OrElse _noiseD2DBitmap IsNot Nothing Then
            DisposeNoiseD2DResources()
            Return True
        End If
        Return False
    End Function

    Private Sub InvalidateMappedStaticFrameCache()
        SyncLock _frameLock
            DisposeMappedStaticFrameNoLock()
        End SyncLock
    End Sub

    Private Shared Function CreateStableImageSnapshot(source As Image) As Image
        SyncLock source
            Dim width = source.Width
            Dim height = source.Height
            If width <= 0 OrElse height <= 0 Then Return Nothing

            Dim snapshot As New Bitmap(width, height, PixelFormat.Format32bppPArgb)
            snapshot.SetResolution(96.0F, 96.0F)
            Try
                Using g = Graphics.FromImage(snapshot)
                    g.CompositingMode = CompositingMode.SourceCopy
                    g.DrawImage(source, New Rectangle(0, 0, width, height))
                End Using
                Return snapshot
            Catch
                snapshot.Dispose()
                Throw
            End Try
        End SyncLock
    End Function

    Private Sub QueueOrDisposeSourceImage(image As Image)
        If image Is Nothing Then Return
        If Not _workerIdle.IsSet Then
            _retiredSourceImages.Add(image)
        Else
            Try : image.Dispose() : Catch : End Try
        End If
    End Sub

    Private Sub DisposeRetiredSourceImages()
        If _retiredSourceImages.Count = 0 Then Return
        Dim retired = _retiredSourceImages.ToArray()
        _retiredSourceImages.Clear()
        For Each image In retired
            Try : image.Dispose() : Catch : End Try
        Next
    End Sub

    Private Sub DisposeMappedStaticFrameNoLock()
        If _mappedStaticFrame IsNot Nothing Then
            Try : _mappedStaticFrame.Dispose() : Catch : End Try
            _mappedStaticFrame = Nothing
        End If
        _mappedStaticFrameVersion = -1
        _mappedStaticFrameHdrRevision = -1
    End Sub

    Private Sub DisposeGpuResources()
        If _gpuBlurEffect IsNot Nothing Then
            Try : _gpuBlurEffect.Dispose() : Catch : End Try
            _gpuBlurEffect = Nothing
        End If
        If _gpuSource IsNot Nothing Then
            Try : _gpuSource.Dispose() : Catch : End Try
            _gpuSource = Nothing
        End If
        _gpuSourceOwnerContext = Nothing
        If _gpuTarget IsNot Nothing Then
            Try : _gpuTarget.Dispose() : Catch : End Try
            _gpuTarget = Nothing
        End If
        If _gpuContext IsNot Nothing Then
            Try : _gpuContext.Dispose() : Catch : End Try
            _gpuContext = Nothing
        End If
        _gpuSourceVersion = -1
        _gpuTargetSize = Size.Empty
        _gpuGeneration = -1
    End Sub

    Private Sub DisposeNoiseD2DResources()
        If _noiseD2DBrush IsNot Nothing Then
            Try : _noiseD2DBrush.Dispose() : Catch : End Try
            _noiseD2DBrush = Nothing
        End If
        If _noiseD2DBitmap IsNot Nothing Then
            Try : _noiseD2DBitmap.Dispose() : Catch : End Try
            _noiseD2DBitmap = Nothing
        End If
        _noiseD2DOwnerRT = Nothing
        _noiseD2DBrushTile = 0
    End Sub

    Public ReadOnly Property HasFrame As Boolean
        Get
            SyncLock _frameLock
                Return _currentFrame IsNot Nothing
            End SyncLock
        End Get
    End Property

    Friend ReadOnly Property IsImageSource As Boolean
        Get
            Return Volatile.Read(_sourceMode) = 1
        End Get
    End Property

    ''' <summary>请求一帧静态源图处理。多次调用只保留最新一组 bounds；commit 标志按"或"合并不会丢。</summary>
    ''' <param name="formBounds">源图目标矩形；仅用于确定输出尺寸，不访问窗口 DC。</param>
    ''' <param name="commitAverage">
    ''' 是否将本帧平均色发布为"已稳定"——仅在首帧 / 拖动结束帧使用。
    ''' Sticky 语义：若已有未消费的 commit=true 请求，再来的 commit=false 不会清掉它。
    ''' </param>
    Public Sub RequestFrame(formBounds As Rectangle, commitAverage As Boolean)
        If Volatile.Read(_disposed) <> 0 Then Return
        ' RequestFrame is called on the UI thread; refresh the cached handle lazily
        ' because dialog renderers are often constructed before their HWND exists.
        SyncLock _pendingLock
            _hostHandle = If(_host IsNot Nothing AndAlso _host.IsHandleCreated, _host.Handle, IntPtr.Zero)
            _pendingX = formBounds.X
            _pendingY = formBounds.Y
            _pendingW = formBounds.Width
            _pendingH = formBounds.Height
            If commitAverage Then _pendingCommitAverage = 1
            _hasPending = 1
        End SyncLock
        RenderBackendStartup.ObserveHost(_host)
        ScheduleWorker()
    End Sub

    Friend Shared Sub ReplayStartupRequests()
        SyncLock _instancesLock
            For Each reference In _instances
                Dim renderer As D3D_BackdropSurfaceRenderer = Nothing
                If reference.TryGetTarget(renderer) AndAlso Volatile.Read(renderer._hasPending) <> 0 Then renderer.ScheduleWorker()
            Next
        End SyncLock
    End Sub

    Friend Shared Sub DrainWorkersForSwitch()
        Dim snapshot As New List(Of D3D_BackdropSurfaceRenderer)()
        SyncLock _instancesLock
            For Each reference In _instances
                Dim renderer As D3D_BackdropSurfaceRenderer = Nothing
                If reference.TryGetTarget(renderer) Then snapshot.Add(renderer)
            Next
        End SyncLock
        ' Do not drain behind unrelated work. Admitted frames finish; unstarted frames keep their pending request.
        For Each renderer In snapshot
            renderer.CancelWorkerAdmission()
        Next
        Dim start = Stopwatch.GetTimestamp()
        For Each renderer In snapshot
            Dim remaining = Math.Max(0, 2000 - CInt(Stopwatch.GetElapsedTime(start).TotalMilliseconds))
            If Not renderer.WaitForIdle(remaining) Then Throw New TimeoutException("Backdrop worker did not drain before switching.")
        Next
    End Sub

    Public Function WaitForIdle(timeoutMilliseconds As Integer) As Boolean
        If Volatile.Read(_disposed) <> 0 Then Return True
        Return _workerIdle.Wait(Math.Max(0, timeoutMilliseconds))
    End Function

    Private Sub ScheduleWorker()
        If Not CanProduceFrame() Then Return
        If Volatile.Read(_disposed) <> 0 Then Return
        SyncLock _workerLock
            If Volatile.Read(_disposed) <> 0 OrElse Not CanProduceFrame() Then Return
            If _workerAdmission IsNot Nothing Then Return
            _workerAdmission = New CancellationTokenSource()
            _workerIdle.Reset()
            Dim work = RunPendingFrameAsync(_workerAdmission.Token)
        End SyncLock
    End Sub

    Private Sub CancelWorkerAdmission()
        SyncLock _workerLock
            _workerAdmission?.Cancel()
        End SyncLock
    End Sub

    Private Async Function RunPendingFrameAsync(cancellation As CancellationToken) As Task
        Try
            Await D3D_BackgroundWork.RunAsync(Function() ProducePendingFrame(cancellation), cancellation).ConfigureAwait(False)
        Catch ex As OperationCanceledException When cancellation.IsCancellationRequested
        Catch ex As Exception
            Trace.TraceWarning("Backdrop frame preparation: {0}", ex)
        Finally
            SyncLock _workerLock
                _workerAdmission.Dispose()
                _workerAdmission = Nothing
                If Volatile.Read(_disposed) <> 0 Then
                    If _releaseCpuOnWorkerExit Then ReleaseCpuResources()
                    _workerIdle.Set()
                ElseIf Volatile.Read(_hasPending) <> 0 AndAlso CanProduceFrame() Then
                    ScheduleWorker()
                Else
                    SyncLock _sourceLock
                        DisposeRetiredSourceImages()
                    End SyncLock
                    RequestCpuBudgetTrim()
                    _workerIdle.Set()
                End If
            End SyncLock
        End Try
    End Function

    Private Function ProducePendingFrame(cancellation As CancellationToken) As Boolean
        Dim bounds As Rectangle
        Dim commitAvg As Boolean
        Dim hwnd As IntPtr
        SyncLock _pendingLock
            If _hasPending = 0 OrElse cancellation.IsCancellationRequested OrElse Volatile.Read(_disposed) <> 0 OrElse Not CanProduceFrame() Then Return False
            bounds = New Rectangle(_pendingX, _pendingY, _pendingW, _pendingH)
            commitAvg = (_pendingCommitAverage <> 0)
            hwnd = _hostHandle
            _pendingCommitAverage = 0
            _hasPending = 0
        End SyncLock
        ProcessFrame(bounds, commitAvg, hwnd, RenderBackendStartup.RouteEpoch, Volatile.Read(_sourceRevision))
        Return True
    End Function

    Private Sub RequestCpuBudgetTrim()
        ' 背景 worker 每完成一帧都会到这里；预算未超限时不要向 UI 投递维护消息。
        If EstimateCpuCacheBytes() <= Math.Max(0L, GlobalOptions.CpuCacheBudgetBytes) Then Return
        SyncLock _cpuBudgetRequestLock
            Dim 当前时刻 = Environment.TickCount64
            If 当前时刻 - _lastCpuBudgetRequestTicks < CpuBudgetTrimRequestIntervalMilliseconds Then Return
            _lastCpuBudgetRequestTicks = 当前时刻
        End SyncLock
        If Interlocked.CompareExchange(_cpuBudgetTrimScheduled, 1, 0) <> 0 Then Return
        PostBudgetTrim(
            Sub()
                Interlocked.Exchange(_cpuBudgetTrimScheduled, 0)
                If Volatile.Read(_disposed) = 0 Then D3D_CpuCache.TrimToBudget(_cpuOwner)
            End Sub,
            _cpuBudgetTrimScheduled)
    End Sub

    Private Sub PostBudgetTrim(trimAction As MethodInvoker, ByRef scheduledFlag As Integer)
        Dim host = _host
        If host Is Nothing OrElse host.IsDisposed OrElse Not host.IsHandleCreated Then
            Interlocked.Exchange(scheduledFlag, 0)
            Return
        End If
        Try
            host.BeginInvoke(trimAction)
        Catch
            Interlocked.Exchange(scheduledFlag, 0)
        End Try
    End Sub

    Private Shared Function TryExcludeForCapture(hwnd As IntPtr, ByRef priorAffinity As Integer) As Boolean
        Return hwnd <> IntPtr.Zero AndAlso GetWindowDisplayAffinity(hwnd, priorAffinity) AndAlso
            priorAffinity <> WDA_EXCLUDEFROMCAPTURE AndAlso SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)
    End Function

    Private Sub ProcessFrame(bounds As Rectangle, commitAvg As Boolean, hwnd As IntPtr, epoch As Integer, sourceRevision As Integer)
        Dim w As Integer = bounds.Width
        Dim h As Integer = bounds.Height
        If w < 4 OrElse h < 4 Then Return

        Dim passes As Integer = Math.Max(0, Volatile.Read(_passes))
        Dim down As Integer = If(passes <= 0, 1, Volatile.Read(_downsample))
        Dim dw As Integer = Math.Max(2, w \ down)
        Dim dh As Integer = Math.Max(2, h \ down)

        ' 1+2. 准备下采样源 —— 复用 _spareFrame 作为下采样目标，避免每帧两次大位图分配。
        Dim small As Bitmap = AcquireSpareFrame(dw, dh)
        Dim smallCommitted As Boolean = False
        Dim mappedStaticFrame As Bitmap = Nothing
        Dim mappedStaticFrameHdrRevision As Integer = -1
        Try
            Dim useImage As Boolean = (Volatile.Read(_sourceMode) = 1)
            If useImage Then
                ReleaseCaptureBitmap()
                ' 从静态源图按 cover 撑满 → 直接缩到 dw×dh
                Dim src As Image
                SyncLock _sourceLock
                    src = _sourceImage
                End SyncLock
                If src Is Nothing Then Return
                Try
                    Using gs As Graphics = Graphics.FromImage(small)
                        gs.CompositingMode = CompositingMode.SourceCopy
                        gs.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic
                        gs.PixelOffsetMode = PixelOffsetMode.HighQuality
                        Dim sw As Integer, sh As Integer
                        SyncLock src
                            sw = src.Width
                            sh = src.Height
                        End SyncLock
                        If sw < 1 OrElse sh < 1 Then Return
                        ' cover：保持比例放大到刚好覆盖目标，再居中裁切
                        Dim ratio As Double = Math.Max(dw / CDbl(sw), dh / CDbl(sh))
                        Dim drawW As Integer = CInt(Math.Ceiling(sw * ratio))
                        Dim drawH As Integer = CInt(Math.Ceiling(sh * ratio))
                        Dim dx As Integer = (dw - drawW) \ 2
                        Dim dy As Integer = (dh - drawH) \ 2
                        SyncLock src
                            gs.DrawImage(src, New Rectangle(dx, dy, drawW, drawH))
                        End SyncLock
                    End Using
                Catch
                    Return
                End Try
            Else
                ' Auto 模式只采样桌面作为毛玻璃输入源；最终输出仍由 D2D/GPU 合成。
                Dim captured As Bitmap = AcquireCaptureBitmap(w, h)
                If captured Is Nothing Then Return

                Dim excludeSelf As Boolean
                Dim requireExclusion As Boolean
                Dim additionalHandle As IntPtr
                SyncLock _transientExcludeLock
                    excludeSelf = Volatile.Read(_transientExcludeOnCapture) <> 0
                    additionalHandle = _additionalTransientExcludeHandle
                    requireExclusion = _requireTransientExclusion
                End SyncLock

                Dim selfAffinity, additionalAffinity As Integer
                Dim selfExcluded = excludeSelf AndAlso TryExcludeForCapture(hwnd, selfAffinity)
                Dim additionalExcluded = excludeSelf AndAlso additionalHandle <> hwnd AndAlso TryExcludeForCapture(additionalHandle, additionalAffinity)
                Try
                    If requireExclusion AndAlso (Not selfExcluded AndAlso selfAffinity <> WDA_EXCLUDEFROMCAPTURE OrElse
                       additionalHandle <> IntPtr.Zero AndAlso additionalHandle <> hwnd AndAlso
                       Not additionalExcluded AndAlso additionalAffinity <> WDA_EXCLUDEFROMCAPTURE) Then Return
                    If requireExclusion OrElse selfExcluded OrElse additionalExcluded Then
                        If DwmFlush() < 0 AndAlso requireExclusion Then Return
                    End If
                    Using targetGraphics As Graphics = Graphics.FromImage(captured)
                        Dim screenDc As IntPtr = GetDC(IntPtr.Zero)
                        If screenDc = IntPtr.Zero Then Return
                        Try
                            Dim targetDc As IntPtr = targetGraphics.GetHdc()
                            Try
                                If Not BitBlt(targetDc, 0, 0, w, h, screenDc, bounds.X, bounds.Y, SRCCOPY) Then Return
                            Finally
                                targetGraphics.ReleaseHdc(targetDc)
                            End Try
                        Finally
                            ReleaseDC(IntPtr.Zero, screenDc)
                        End Try
                    End Using
                    Using smallGraphics As Graphics = Graphics.FromImage(small)
                        smallGraphics.CompositingMode = CompositingMode.SourceCopy
                        smallGraphics.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic
                        smallGraphics.PixelOffsetMode = PixelOffsetMode.HighQuality
                        smallGraphics.DrawImage(captured, New Rectangle(0, 0, dw, dh))
                    End Using
                Catch
                    Return
                Finally
                    If additionalExcluded Then SetWindowDisplayAffinity(additionalHandle, additionalAffinity)
                    If selfExcluded Then SetWindowDisplayAffinity(hwnd, selfAffinity)
                End Try
            End If

            ' 3. 平均色（直接对下采样源帧采样；blur 不改变整体平均色，避免为了自动色回读 GPU。）
            If epoch <> RenderBackendStartup.RouteEpoch OrElse sourceRevision <> Volatile.Read(_sourceRevision) OrElse Volatile.Read(_disposed) <> 0 Then Return
            Dim avg As Integer = ComputeAverage(small)
            Volatile.Write(_candidateAverage, avg)
            Dim publishedNow As Boolean = False
            If commitAvg OrElse Volatile.Read(_publishedAverage) = -1 Then
                Volatile.Write(_publishedAverage, avg)
                publishedNow = True
            End If

            If useImage AndAlso D3D_HdrOutput.ShouldMapImages Then
                mappedStaticFrameHdrRevision = D3D_HdrOutput.ImageRevision
                Try
                    mappedStaticFrame = DirectCast(small.Clone(), Bitmap)
                    D3D_HdrOutput.MapBitmapForImageUpload(mappedStaticFrame)
                Catch
                    If mappedStaticFrame IsNot Nothing Then
                        Try : mappedStaticFrame.Dispose() : Catch : End Try
                        mappedStaticFrame = Nothing
                    End If
                    mappedStaticFrameHdrRevision = -1
                End Try
            End If

            ' 4. 交换前后帧：旧的 _currentFrame 退役为下次的 _spareFrame，避免分配。
            '    同时递增 _frameVersion，让 UI 侧 D2D 上传缓存知道需要重传。
            SyncLock _frameLock
                Dim previousCurrent As Bitmap = _currentFrame
                _currentFrame = small
                _currentFrameEpoch = epoch
                _currentFrameSourceRevision = sourceRevision
                smallCommitted = True
                _spareFrame = previousCurrent ' 工作缓冲不是缓存；复用它避免后台每帧分配大位图。
                DisposeMappedStaticFrameNoLock()
                _lastCpuUse = D3D_CpuCache.NextTick()
                Dim newFrameVersion As Integer = Interlocked.Increment(_frameVersion)
                If mappedStaticFrame IsNot Nothing AndAlso
                   mappedStaticFrameHdrRevision = D3D_HdrOutput.ImageRevision AndAlso
                   D3D_HdrOutput.ShouldMapImages Then
                    _mappedStaticFrame = mappedStaticFrame
                    _mappedStaticFrameVersion = newFrameVersion
                    _mappedStaticFrameHdrRevision = mappedStaticFrameHdrRevision
                    mappedStaticFrame = Nothing
                End If
            End SyncLock

            ' 5. 触发 UI 重绘
            Try
                Dim host = _host
                If host IsNot Nothing Then
                    host.BeginInvoke(CType(Sub()
                                               If host.IsDisposed OrElse Not host.IsHandleCreated OrElse epoch <> RenderBackendStartup.RouteEpoch OrElse
                                                  sourceRevision <> Volatile.Read(_sourceRevision) OrElse Volatile.Read(_disposed) <> 0 Then Return
                                               If publishedNow Then RaiseEvent AverageCommitted(Me, EventArgs.Empty)
                                               OuterToInnerRefreshScheduler.RequestFull(host, invalidateChildren:=RenderBackendStartup.Requested = RenderBackend.Direct3D12)
                                           End Sub, MethodInvoker))
                End If
            Catch
            End Try
        Finally
            If Not smallCommitted Then ReturnSpareFrame(small)
            If mappedStaticFrame IsNot Nothing Then
                Try : mappedStaticFrame.Dispose() : Catch : End Try
            End If
        End Try
    End Sub

    ''' <summary>取得（必要时分配）合适尺寸的备用下采样位图。</summary>
    Private Function AcquireSpareFrame(dw As Integer, dh As Integer) As Bitmap
        Dim bmp As Bitmap
        SyncLock _frameLock
            bmp = _spareFrame
            _spareFrame = Nothing
        End SyncLock
        If bmp IsNot Nothing AndAlso bmp.Width = dw AndAlso bmp.Height = dh Then
            _lastCpuUse = D3D_CpuCache.NextTick()
            Return bmp
        End If
        bmp?.Dispose()
        Return New Bitmap(dw, dh, PixelFormat.Format32bppPArgb)
    End Function

    Private Sub ReturnSpareFrame(bmp As Bitmap)
        If bmp Is Nothing Then Return
        SyncLock _frameLock
            If _spareFrame Is Nothing Then
                _spareFrame = bmp
                _lastCpuUse = D3D_CpuCache.NextTick()
                Return
            End If
        End SyncLock
        Try : bmp.Dispose() : Catch : End Try
    End Sub

    Private Function AcquireCaptureBitmap(width As Integer, height As Integer) As Bitmap
        If _capturedBitmap IsNot Nothing AndAlso
           _capturedBitmap.Width = width AndAlso _capturedBitmap.Height = height Then
            _lastCpuUse = D3D_CpuCache.NextTick()
            Return _capturedBitmap
        End If
        If _capturedBitmap IsNot Nothing Then
            Try : _capturedBitmap.Dispose() : Catch : End Try
            _capturedBitmap = Nothing
        End If
        Try
            _capturedBitmap = New Bitmap(width, height, PixelFormat.Format32bppRgb)
            _lastCpuUse = D3D_CpuCache.NextTick()
            Return _capturedBitmap
        Catch
            Return Nothing
        End Try
    End Function

    Private Sub ReleaseCaptureBitmap()
        Dim captured = _capturedBitmap
        _capturedBitmap = Nothing
        If captured IsNot Nothing Then
            Try : captured.Dispose() : Catch : End Try
        End If
    End Sub

    ''' <summary>
    ''' 直接对当前源小图采样取平均色。
    ''' 当像素总数较大时按 4 的步长抽样，仍然提供稳定且代表性的均值。
    ''' </summary>
    Private Function ComputeAverage(bmp As Bitmap) As Integer
        Dim w As Integer = bmp.Width
        Dim h As Integer = bmp.Height
        Dim rect As New Rectangle(0, 0, w, h)
        Dim data = bmp.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb)
        Try
            Dim stride As Integer = data.Stride
            Dim total As Integer = w * h
            ' 像素 ≥ 4096 时步长 = 4，否则步长 = 1。32bppPArgb 字节序：B G R A
            Dim step_ As Integer = If(total >= 4096, 4, 1)
            Dim sumB As Long = 0, sumG As Long = 0, sumR As Long = 0, sumA As Long = 0
            Dim count As Long = 0
            Dim y As Integer = 0
            Do While y < h
                Dim rowOff As Integer = y * stride
                Dim x As Integer = 0
                Do While x < w
                    Dim pixel = Marshal.ReadInt32(data.Scan0, rowOff + x * 4)
                    sumB += pixel And &HFF
                    sumG += (pixel >> 8) And &HFF
                    sumR += (pixel >> 16) And &HFF
                    sumA += (pixel >> 24) And &HFF
                    count += 1
                    x += step_
                Loop
                y += step_
            Loop
            If count = 0 Then Return 0
            Dim a As Integer = CInt(sumA \ count)
            Dim r As Integer = CInt(sumR \ count)
            Dim g As Integer = CInt(sumG \ count)
            Dim b As Integer = CInt(sumB \ count)
            ' 32bppPArgb 是预乘的，反演到非预乘以保持 DeriveBorder/ShadowColor 行为一致
            If a >= 16 AndAlso a < 255 Then
                r = Math.Min(255, CInt(r * 255 \ a))
                g = Math.Min(255, CInt(g * 255 \ a))
                b = Math.Min(255, CInt(b * 255 \ a))
            End If
            Return (&HFF << 24) Or (r << 16) Or (g << 8) Or b
        Finally
            bmp.UnlockBits(data)
        End Try
    End Function

    Public Function DrawTo(context As D3D_PaintContext,
                           target As RectangleF,
                           tint As Color,
                           noiseOpacity As Byte) As Boolean
        If context Is Nothing OrElse target.Width <= 0 OrElse target.Height <= 0 Then Return False
        If Volatile.Read(_disposed) <> 0 Then Return False

        Try
            Dim sourceSize As Size = Size.Empty
            If Not EnsureGpuSource(context.DeviceContext, sourceSize) Then Return False

            Dim previousTransform As Matrix3x2 = context.DeviceContext.Transform
            Try
                Dim sx As Single = target.Width / CSng(Math.Max(1, sourceSize.Width))
                Dim sy As Single = target.Height / CSng(Math.Max(1, sourceSize.Height))
                context.DeviceContext.Transform =
                    Matrix3x2.CreateScale(sx, sy) *
                    Matrix3x2.CreateTranslation(target.X, target.Y) *
                    previousTransform

                Dim image As ID2D1Image = GetGpuOutputImage(context.DeviceContext)
                If image Is Nothing Then Return False
                Try
                    context.DeviceContext.DrawImage(image,
                                                    New Nullable(Of Vector2)(),
                                                    New Nullable(Of Vortice.RawRectF)(),
                                                    Vortice.Direct2D1.InterpolationMode.HighQualityCubic,
                                                    CompositeMode.SourceOver)
                Finally
                    If image IsNot _gpuSource Then
                        Try : image.Dispose() : Catch : End Try
                    End If
                End Try
            Finally
                context.DeviceContext.Transform = previousTransform
            End Try

            If tint.A > 0 Then context.FillRectangle(target, tint)
            If noiseOpacity > 0 Then
                DrawNoiseCore(context.DeviceContext,
                              Rectangle.Round(target),
                              noiseOpacity,
                              New Point(CInt(Math.Floor(target.X)), CInt(Math.Floor(target.Y))))
            End If
            _lastGpuUse = D3D_GpuCache.NextTick()
            ' DrawTo 是每帧背景热路径；不要在这里投递预算扫描消息。
            ' GPU target/noise 创建处会在资源增长时请求维护，显式清理仍可立即执行。
            Return True
        Catch ex As Exception
            If D3D_DeviceManager.IsDeviceLostException(ex) Then
                If context.Compositor IsNot Nothing Then context.Compositor.HandleDeviceLost()
                DisposeGpuResources()
                Return False
            End If
            Throw
        End Try
    End Function

    Private Sub EnsureGpuContext()
        If _gpuContext IsNot Nothing AndAlso _gpuGeneration = D3D_DeviceGlobals.DeviceGeneration Then Return
        DisposeGpuResources()
        _gpuContext = D3D_DeviceGlobals.CreateDeviceContext()
        _gpuGeneration = D3D_DeviceGlobals.DeviceGeneration
    End Sub

    Private Function EnsureGpuSource(ByRef sourceSize As Size) As Boolean
        If _gpuContext Is Nothing Then Throw New InvalidOperationException("D3D11 device context is not available.")
        Return EnsureGpuSource(_gpuContext, sourceSize)
    End Function

    Private Function EnsureGpuSource(deviceContext As ID2D1DeviceContext, ByRef sourceSize As Size) As Boolean
        If deviceContext Is Nothing Then Throw New InvalidOperationException("D3D11 device context is not available.")

        Dim curVer As Integer = Volatile.Read(_frameVersion)
        Dim sourceVersion As Integer = curVer
        Dim staticImageSource As Boolean = (Volatile.Read(_sourceMode) = 1)
        Dim imageHdrRevision As Integer = D3D_HdrOutput.ImageRevision
        If staticImageSource Then sourceVersion = HashCode.Combine(curVer, imageHdrRevision)
        Dim ownerAlive As Boolean = _gpuSourceOwnerContext IsNot Nothing AndAlso
                                    ReferenceEquals(_gpuSourceOwnerContext.Target, deviceContext)
        If _gpuSource IsNot Nothing AndAlso _gpuSourceVersion = sourceVersion AndAlso ownerAlive Then
            Dim ps = _gpuSource.PixelSize
            sourceSize = New Size(ps.Width, ps.Height)
            _lastGpuUse = D3D_GpuCache.NextTick()
            Return True
        End If

        If _gpuSource IsNot Nothing Then
            Try : _gpuSource.Dispose() : Catch : End Try
            _gpuSource = Nothing
            _gpuSourceVersion = -1
            _gpuSourceOwnerContext = Nothing
        End If
        If _gpuBlurEffect IsNot Nothing Then
            Try : _gpuBlurEffect.Dispose() : Catch : End Try
            _gpuBlurEffect = Nothing
        End If

        Dim useMappedStaticFrame As Boolean = staticImageSource AndAlso D3D_HdrOutput.ShouldMapImages
        If useMappedStaticFrame AndAlso Not EnsureMappedStaticFrame(curVer, imageHdrRevision) Then Return False

        Dim uploadFrame As Bitmap = Nothing
        SyncLock _frameLock
            If _currentFrame Is Nothing Then Return False
            If Not useMappedStaticFrame AndAlso _mappedStaticFrame IsNot Nothing Then DisposeMappedStaticFrameNoLock()
            If useMappedStaticFrame Then
                If _mappedStaticFrame Is Nothing OrElse
                   _mappedStaticFrameVersion <> curVer OrElse
                   _mappedStaticFrameHdrRevision <> imageHdrRevision Then Return False
                uploadFrame = _mappedStaticFrame
            Else
                uploadFrame = _currentFrame
            End If

            sourceSize = New Size(uploadFrame.Width, uploadFrame.Height)
            _gpuSource = D3D_ImageCache.UploadBitmap(deviceContext, uploadFrame, New Rectangle(Point.Empty, sourceSize))
            _gpuSourceVersion = sourceVersion
            _gpuSourceOwnerContext = New WeakReference(deviceContext)
            _lastGpuUse = D3D_GpuCache.NextTick()
            If useMappedStaticFrame Then DisposeMappedStaticFrameNoLock()
        End SyncLock

        Return _gpuSource IsNot Nothing
    End Function

    Private Function EnsureMappedStaticFrame(frameVersion As Integer, hdrRevision As Integer) As Boolean
        SyncLock _frameLock
            If _mappedStaticFrame IsNot Nothing AndAlso
               _mappedStaticFrameVersion = frameVersion AndAlso
               _mappedStaticFrameHdrRevision = hdrRevision Then
                _lastCpuUse = D3D_CpuCache.NextTick()
                Return True
            End If
        End SyncLock

        Dim mapped As Bitmap = Nothing
        Try
            SyncLock _frameLock
                If _currentFrame Is Nothing OrElse Volatile.Read(_frameVersion) <> frameVersion Then Return False
                mapped = DirectCast(_currentFrame.Clone(), Bitmap)
            End SyncLock

            D3D_HdrOutput.MapBitmapForImageUpload(mapped)

            SyncLock _frameLock
                If Volatile.Read(_sourceMode) <> 1 OrElse
                   Not D3D_HdrOutput.ShouldMapImages OrElse
                   Volatile.Read(_frameVersion) <> frameVersion OrElse
                   D3D_HdrOutput.ImageRevision <> hdrRevision Then
                    Return False
                End If

                DisposeMappedStaticFrameNoLock()
                _mappedStaticFrame = mapped
                _mappedStaticFrameVersion = frameVersion
                _mappedStaticFrameHdrRevision = hdrRevision
                mapped = Nothing
                _lastCpuUse = D3D_CpuCache.NextTick()
                Return True
            End SyncLock
        Finally
            If mapped IsNot Nothing Then
                Try : mapped.Dispose() : Catch : End Try
            End If
        End Try
    End Function

    Private Sub EnsureGpuTarget(size As Size)
        If _gpuContext Is Nothing OrElse size.Width <= 0 OrElse size.Height <= 0 Then Return
        If _gpuTarget IsNot Nothing AndAlso _gpuTargetSize = size Then
            _lastGpuUse = D3D_GpuCache.NextTick()
            Return
        End If

        If _gpuTarget IsNot Nothing Then
            Try : _gpuTarget.Dispose() : Catch : End Try
            _gpuTarget = Nothing
        End If
        _gpuTargetSize = Size.Empty

        Dim props As New BitmapProperties1(
            New Vortice.DCommon.PixelFormat(Vortice.DXGI.Format.B8G8R8A8_UNorm, Vortice.DCommon.AlphaMode.Ignore),
            96.0F, 96.0F,
            BitmapOptions.Target Or BitmapOptions.GdiCompatible)
        _gpuTarget = _gpuContext.CreateBitmap(
            New Vortice.Mathematics.SizeI(size.Width, size.Height),
            IntPtr.Zero, 0UI, props)
        _gpuTargetSize = size
        _lastGpuUse = D3D_GpuCache.NextTick()
        D3D_GpuCache.TrimToBudget(_gpuOwner)
    End Sub

    Private Function GetGpuOutputImage(deviceContext As ID2D1DeviceContext) As ID2D1Image
        If _gpuSource Is Nothing Then Return Nothing
        Dim passes As Integer = Math.Max(0, Volatile.Read(_passes))
        If passes <= 0 Then Return _gpuSource

        If _gpuBlurEffect Is Nothing Then
            _gpuBlurEffect = deviceContext.CreateEffect(EffectGuids.GaussianBlur)
            _gpuBlurEffect.SetInput(0UI, _gpuSource, True)
        End If

        Dim down As Integer = Math.Max(1, Volatile.Read(_downsample))
        Dim radius As Single = Math.Max(0.1F, Volatile.Read(_radius) / CSng(down))
        Dim sigma As Single = CSng(Math.Sqrt(passes) * radius / Math.Sqrt(3.0))
        SetEffectFloat(_gpuBlurEffect, "StandardDeviation", Math.Max(0.1F, sigma))
        SetEffectEnum(_gpuBlurEffect, "Optimization", CInt(GaussianBlurOptimization.Quality))
        SetEffectEnum(_gpuBlurEffect, "BorderMode", CInt(BorderMode.Hard))
        Return _gpuBlurEffect.Output
    End Function

    Private Shared Sub SetEffectFloat(effect As ID2D1Effect, name As String, value As Single)
        Dim bytes = BitConverter.GetBytes(value)
        effect.SetValueByName(name, PropertyType.Float, bytes, CUInt(bytes.Length))
    End Sub

    Private Shared Sub SetEffectEnum(effect As ID2D1Effect, name As String, value As Integer)
        Dim bytes = BitConverter.GetBytes(value)
        effect.SetValueByName(name, PropertyType.[Enum], bytes, CUInt(bytes.Length))
    End Sub

    ''' <summary>
    ''' D2D 重载：用 <see cref="ID2D1BitmapBrush"/> 平铺噪点。
    ''' opacity 通过 brush.Opacity 直接给 GPU，scale 通过 brush.Transform 给 GPU。
    ''' </summary>
    ''' <remarks>
    ''' 缓存策略：
    ''' • 确定性噪点仅缓存为当前 RT 的 GPU 纹理。
    ''' • <see cref="_noiseD2DBrush"/> 同 RT 内复用，每帧仅按需更新 Opacity 与 Transform(scale)。
    ''' </remarks>
    Private Sub DrawNoiseCore(rt As ID2D1RenderTarget, target As Rectangle, opacity As Byte, patternAnchor As Point)
        If rt Is Nothing OrElse opacity = 0 OrElse target.Width <= 0 OrElse target.Height <= 0 Then Return

        Dim tile As Integer = Math.Max(1, CInt(D3D_NoiseTexture.Edge * _noiseScale))
        Dim brush As ID2D1BitmapBrush = AcquireNoiseD2DBrush(rt, tile)
        If brush Is Nothing Then Return

        ' Opacity 走 brush.Opacity，每帧便宜地改一下；不需要为不同 opacity 维持多份 brush。
        brush.Opacity = opacity / 255.0F
        ' brush 默认在世界坐标 (0,0) 起铺；patternAnchor 决定 tile 在目标 RT 中的相位。
        Dim t = Matrix3x2.CreateScale(tile / D3D_NoiseTexture.Edge) *
                Matrix3x2.CreateTranslation(patternAnchor.X, patternAnchor.Y)
        brush.Transform = t
        rt.FillRectangle(D3D_D2DInterop.ToD2DRect(target), brush)
    End Sub

    ''' <summary>
    ''' 取得（或重建）当前 RT 下用于平铺噪点的 <see cref="ID2D1BitmapBrush"/>。
    ''' RT 变了或位图缓存还没建好，会重新上传 + 重新创建 brush。
    ''' </summary>
    Private Function AcquireNoiseD2DBrush(rt As ID2D1RenderTarget, tile As Integer) As ID2D1BitmapBrush
        Dim ownerAlive As Boolean = _noiseD2DOwnerRT IsNot Nothing AndAlso ReferenceEquals(_noiseD2DOwnerRT.Target, rt)
        If Not ownerAlive Then
            ' RT 变了：旧 brush / bitmap 都来自旧 RT，必须释放。
            If _noiseD2DBrush IsNot Nothing Then
                Try : _noiseD2DBrush.Dispose() : Catch : End Try
                _noiseD2DBrush = Nothing
            End If
            If _noiseD2DBitmap IsNot Nothing Then
                Try : _noiseD2DBitmap.Dispose() : Catch : End Try
                _noiseD2DBitmap = Nothing
            End If
            _noiseD2DOwnerRT = Nothing
        End If

        If _noiseD2DBitmap Is Nothing Then
            _noiseD2DBitmap = D3D_NoiseTexture.Create(rt)
            If _noiseD2DBitmap Is Nothing Then Return Nothing
            _noiseD2DOwnerRT = New WeakReference(rt)
            _lastGpuUse = D3D_GpuCache.NextTick()
        End If

        If _noiseD2DBrush Is Nothing Then
            Try
                Dim bbp As New BitmapBrushProperties() With {
                    .ExtendModeX = ExtendMode.Wrap,
                    .ExtendModeY = ExtendMode.Wrap,
                    .InterpolationMode = BitmapInterpolationMode.Linear
                }
                _noiseD2DBrush = rt.CreateBitmapBrush(_noiseD2DBitmap, bbp)
                _noiseD2DBrushTile = tile
                _lastGpuUse = D3D_GpuCache.NextTick()
                D3D_GpuCache.TrimToBudget(_gpuOwner)
            Catch
                Return Nothing
            End Try
        End If
        _lastGpuUse = D3D_GpuCache.NextTick()
        Return _noiseD2DBrush
    End Function

    Public Function GetPublishedAverageColor() As Color?
        Dim v As Integer = Volatile.Read(_publishedAverage)
        If v = -1 Then Return Nothing
        Return Color.FromArgb((v >> 24) And &HFF, (v >> 16) And &HFF, (v >> 8) And &HFF, v And &HFF)
    End Function

    Public Function DeriveBorderColor(active As Boolean, fallback As Color) As Color
        Dim avg As Color? = GetPublishedAverageColor()
        If Not avg.HasValue Then Return fallback
        Dim c As Color = avg.Value
        Dim luma As Double = RelativeLuma(c)
        If luma < 72 Then
            Return Blend(c, Color.White, If(active, 0.48, 0.34))
        End If
        If luma > 205 Then
            Return Darken(c, If(active, 0.45, 0.58))
        End If
        Return Darken(c, If(active, 0.28, 0.42))
    End Function

    Public Function DeriveShadowColor(fallback As Color) As Color
        Dim avg As Color? = GetPublishedAverageColor()
        If Not avg.HasValue Then Return fallback
        Dim c As Color = avg.Value
        Dim luma As Double = RelativeLuma(c)
        Dim tint As Double = If(luma < 96, 0.5, If(luma > 190, 0.18, 0.3))
        Return Blend(Color.Black, c, tint)
    End Function

    Private Shared Function RelativeLuma(c As Color) As Double
        Return c.R * 0.299 + c.G * 0.587 + c.B * 0.114
    End Function

    Private Shared Function Blend(a As Color, b As Color, amountB As Double) As Color
        Dim t As Double = Math.Max(0.0, Math.Min(1.0, amountB))
        Dim r As Integer = CInt(a.R + (b.R - a.R) * t)
        Dim g As Integer = CInt(a.G + (b.G - a.G) * t)
        Dim blue As Integer = CInt(a.B + (b.B - a.B) * t)
        Return Color.FromArgb(255, r, g, blue)
    End Function

    Private Shared Function Darken(c As Color, k As Double) As Color
        Dim m As Double = 1.0 - k
        Dim r As Integer = CInt(c.R * m) : If r < 0 Then r = 0
        Dim g As Integer = CInt(c.G * m) : If g < 0 Then g = 0
        Dim b As Integer = CInt(c.B * m) : If b < 0 Then b = 0
        Return Color.FromArgb(255, r, g, b)
    End Function

    Public Sub Dispose() Implements IDisposable.Dispose
        If Interlocked.Exchange(_disposed, 1) <> 0 Then Return
        ConfigurePersistentCaptureExclusion(False)
        DisposeGpuResources()
        DisposeNoiseD2DResources()
        SyncLock _workerLock
            If _workerAdmission IsNot Nothing Then
                _releaseCpuOnWorkerExit = True
                _workerAdmission.Cancel()
            Else
                ReleaseCpuResources()
            End If
        End SyncLock
    End Sub

    Private Sub ReleaseCpuResources()
        SyncLock _frameLock
            _currentFrame?.Dispose()
            _currentFrame = Nothing
            _spareFrame?.Dispose()
            _spareFrame = Nothing
            DisposeMappedStaticFrameNoLock()
        End SyncLock
        SyncLock _sourceLock
            If _sourceImage IsNot Nothing Then
                Try : _sourceImage.Dispose() : Catch : End Try
                _sourceImage = Nothing
            End If
            DisposeRetiredSourceImages()
            _sourceIdentity = Nothing
        End SyncLock
        ReleaseCaptureBitmap()
    End Sub

End Class
