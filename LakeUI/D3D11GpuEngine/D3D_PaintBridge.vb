Public Enum D3DCacheCleanupLevel
    TrimToBudget = 0
    ReleaseVolatileCaches = 1
    ReleaseAllCaches = 2
    ReleaseRenderTargets = 3
    RecreateDevice = 4
    ReleaseEverything = 5
End Enum

Public Module D3D_PaintBridge
    ''' <summary>
    ''' 合并 UI 线程上的初始化和布局变更，须在 Await 前释放。
    ''' 嵌套作用域由最外层统一交给现有从外到内调度器提交。
    ''' </summary>
    Public Function BeginRenderUpdate(root As Control) As IDisposable
        Return D3D_RenderUpdate.Begin(root)
    End Function

    ''' <summary>
    ''' 识别设计器及其子树（包括尚未分配 Site 的嵌套控件）。
    ''' </summary>
    Friend Function IsDesignTimeControl(control As Control) As Boolean
        If System.ComponentModel.LicenseManager.UsageMode = System.ComponentModel.LicenseUsageMode.Designtime Then Return True
        Dim current = control
        While current IsNot Nothing
            Try
                If current.Site IsNot Nothing AndAlso current.Site.DesignMode Then Return True
            Catch
            End Try
            current = current.Parent
        End While
        Return False
    End Function

    Public Sub InvalidateTextFormatCache(control As Control)
        D3D_RenderCore.InvalidateExistingTextResources(control)
    End Sub

    ''' <summary>
    ''' 开关 V5 运行时探针。启用后会记录背景映射和顶层 chrome 的真实状态，
    ''' 供自动化验收读取；不依赖截图或 WM_PAINT 时序。
    ''' </summary>
    Public Property V5ProbeEnabled As Boolean
        Get
            Return D3D_RenderDiagnostics.Enabled
        End Get
        Set(value As Boolean)
            D3D_RenderDiagnostics.Enabled = value
        End Set
    End Property

    Public Function GetV5ProbeSnapshot() As D3D_V5ProbeSnapshot
        Return D3D_RenderDiagnostics.GetV5ProbeSnapshot()
    End Function

    Public Sub ResetV5Probe()
        D3D_RenderDiagnostics.Reset()
    End Sub

    Public Function GetV5RefreshTimings() As D3D_RefreshTiming()
        Return D3D_RefreshDiagnostics.Snapshot()
    End Function

    Public Sub SetV5CrossFormProbePair(consumer As Control, source As Control)
        D3D_RenderDiagnostics.SetV5CrossFormProbePair(consumer, source)
    End Sub

    Public Sub RefreshFontDependentRendering(control As Control,
                                              Optional invalidateChildren As Boolean = True,
                                              Optional immediate As Boolean = True)
        InvalidateTextFormatCache(control)
        If control Is Nothing OrElse control.IsDisposed Then Return
        OuterToInnerRefreshScheduler.RequestFull(control, invalidateChildren, immediate)
    End Sub

    Friend Function IsPainting(control As Control) As Boolean
        Return D3D_RenderCore.HasActivePaint(control)
    End Function

    Public Function CleanupD2DResources(level As D3DCacheCleanupLevel,
                                        Optional owner As Control = Nothing,
                                        Optional invalidateAfterCleanup As Boolean = False) As Integer
        ' 设备由进程内所有窗口共享；重建设备及以上级别不能只恢复 owner 窗体。
        Dim targetForm = If(level >= D3DCacheCleanupLevel.RecreateDevice, Nothing, D3D_RenderCore.ResolveCompositorForm(owner))
        ' A global target reload rebuilds presenters and caches, not the driver stack.
        Dim reloadTargets = level = D3DCacheCleanupLevel.ReleaseRenderTargets AndAlso owner Is Nothing
        Dim shouldRecover = invalidateAfterCleanup OrElse level >= D3DCacheCleanupLevel.RecreateDevice
        Dim recoveryForms = If(shouldRecover,
                               D3D_RenderCore.GetCleanupRecoveryForms(targetForm),
                               Array.Empty(Of Form)())
        Dim hasActivePaint = D3D_RenderCore.HasActivePaint(targetForm)
        If hasActivePaint Then
            Dim 恢复窗体 = D3D_RenderCore.GetCleanupRecoveryForms(targetForm).FirstOrDefault()
            If 恢复窗体 IsNot Nothing AndAlso 恢复窗体.IsHandleCreated Then
                Try
                    恢复窗体.BeginInvoke(CType(Sub() CleanupD2DResources(level, owner, invalidateAfterCleanup), MethodInvoker))
                Catch 异常 As InvalidOperationException
                    System.Diagnostics.Debug.WriteLine(异常)
                End Try
            End If
            Return 0
        End If
        Dim cacheLevel = If(reloadTargets, D3DCacheCleanupLevel.ReleaseEverything, level)
        Dim cleaned = D3D_RenderCore.CleanupD2DResources(cacheLevel, targetForm, invalidateAfterCleanup:=False)
        D3D_BackgroundPenetration.CleanupD2DResources(cacheLevel, targetForm)
        D3D_BackdropSurfaceRenderer.CleanupAllD2DResources(cacheLevel, targetForm)
        MarkdownViewerCore.CleanupAllD2DResources(cacheLevel, targetForm)

        If cacheLevel = D3DCacheCleanupLevel.TrimToBudget Then
            D3D_CpuCache.TrimToBudget(immediate:=True)
            D3D_GpuCache.TrimToBudget(immediate:=True)
        ElseIf cacheLevel = D3DCacheCleanupLevel.ReleaseAllCaches AndAlso RenderBackendStartup.Requested = RenderBackend.Direct3D12 Then
            D3D12StartupDispatch.ReleaseOptionalCaches()
        ElseIf cacheLevel = D3DCacheCleanupLevel.ReleaseEverything Then
            D3D_GpuCache.ReleaseAll()
        End If

        If cacheLevel >= D3DCacheCleanupLevel.RecreateDevice Then
            D3D_RenderCore.InvalidateDeviceForCleanup(reloadTargets)
        End If
        If targetForm Is Nothing Then D3D_D2DInterop.CleanupD2DResources(level)

        If shouldRecover Then D3D_RenderCore.QueueCleanupRecovery(recoveryForms)

        Return cleaned
    End Function

    Public Function ResetRenderCore(Optional owner As Control = Nothing,
                                    Optional invalidateAfterCleanup As Boolean = False) As Integer
        Return CleanupD2DResources(D3DCacheCleanupLevel.ReleaseEverything, owner, invalidateAfterCleanup)
    End Function

    Public Function ReleaseImageD2DCache(image As Image,
                                         Optional owner As Control = Nothing,
                                         Optional invalidateAfterCleanup As Boolean = False) As Integer
        Return D3D_RenderCore.ReleaseImageCache(image, owner, invalidateAfterCleanup)
    End Function

    ''' <summary>
    ''' 将 WinForms 的绘制通知转发到 V5 控件表面。
    ''' </summary>
    ''' <param name="e">当前绘制参数；仅设计时将 GPU 预览帧交给 WinForms 的 Graphics。</param>
    ''' <param name="control">需要呈现的控件，必须已创建句柄且尺寸大于零。</param>
    ''' <param name="renderable">实现 <see cref="D3D_IGpuRenderable"/> 的控件绘制契约。</param>
    ''' <returns>控件由 V5 提交时返回 <c>True</c>；非 V5 控件返回 <c>False</c>。</returns>
    Public Function PaintRenderable(e As PaintEventArgs,
                                    control As Control,
                                    renderable As D3D_IGpuRenderable) As Boolean
        If e Is Nothing OrElse control Is Nothing OrElse renderable Is Nothing Then Return False
        If control.IsDisposed OrElse control.Width <= 0 OrElse control.Height <= 0 Then Return False
        ' 设计器必须保留 WinForms 的默认绘制和设计时装饰层（选中边框、调整手柄）。
        ' 控件外观由项目配置的后端预览，同时让调用方继续执行 MyBase.OnPaint。
        If RenderBackendStartup.IsDesignerPreview OrElse IsDesignTimeControl(control) Then
            Try
                If D3D_V5Presentation.IsV5Control(control) AndAlso control.IsHandleCreated AndAlso
                   D3D_ControlTreeWalker.IsEffectivelyVisible(control) AndAlso RenderBackendStartup.TryStartDesignerPreview() Then
                    D3D_V5Presentation.PaintDesigner(e, control, renderable)
                End If
            Catch ex As Exception
                System.Diagnostics.Debug.WriteLine(ex)
            End Try
            Return False
        End If
        If Not D3D_V5Presentation.IsV5Control(control) Then Return False
        Return D3D_V5Presentation.Paint(control, renderable, dirtyRect:=e.ClipRectangle)
    End Function

End Module
