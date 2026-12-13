''' <summary>
''' 进程级渲染缓存预算协调器。GPU 与 CPU 缓存分别注册 owner，
''' 由 owner 自己负责释放最旧条目，协调器只做总量统计与全局 LRU 调度。
''' </summary>
Friend Interface D3D_IRenderCacheOwner
    ReadOnly Property CacheBytes As Long
    ReadOnly Property OldestUseTick As Long
    Function TrimOldest() As Boolean
    Sub ReleaseAll()
End Interface

''' <summary>
''' 可选的内部淘汰优先级。数值越低越容易被回收；同一优先级内仍按原有全局 LRU
''' 语义排序。不实现时使用基础优先级 0，不新增或改名任何 GlobalOptions。
''' </summary>
Friend Interface D3D_IRenderCachePriority
    ReadOnly Property EvictionPriority As Integer
End Interface

Friend Interface D3D_IOptionalRenderCacheOwner
    Sub ReleaseOptionalCaches()
End Interface

Friend NotInheritable Class D3D_RenderCacheBudgetCoordinator
    Private ReadOnly _lock As New Object()
    Private ReadOnly _trimLock As New Object()
    Private ReadOnly _owners As New List(Of WeakReference(Of D3D_IRenderCacheOwner))()
    Private ReadOnly _注册索引 As New Runtime.CompilerServices.ConditionalWeakTable(Of D3D_IRenderCacheOwner, WeakReference(Of D3D_IRenderCacheOwner))()
    Private _注册版本 As Long
    Private _trimActive As Boolean

    Friend Sub Register(owner As D3D_IRenderCacheOwner)
        If owner Is Nothing Then Return
        SyncLock _lock
            If _注册索引.TryGetValue(owner, Nothing) Then Return
            Dim 弱引用 As New WeakReference(Of D3D_IRenderCacheOwner)(owner)
            _注册索引.Add(owner, 弱引用)
            _owners.Add(弱引用)
            _注册版本 += 1
            If _注册版本 Mod 64 = 0 Then CompactNoLock()
        End SyncLock
    End Sub

    Friend Sub TrimToBudget(budget As Long,
                            protectedOwner As D3D_IRenderCacheOwner,
                            evictionCallback As Action)
        D3D_RenderDiagnostics.BudgetScan()
        budget = Math.Max(0L, budget)

        SyncLock _trimLock
            ' 淘汰表面可能结束帧使用范围并在同一 UI 线程再次请求清理；
            ' 外层清理尚未结束时禁止递归进入协调器。
            If _trimActive Then Return
            _trimActive = True
            Try
            Dim 失败所有者 As New HashSet(Of D3D_IRenderCacheOwner)(ReferenceEqualityComparer.Instance)
            Dim 守卫次数 As Integer = 0
            Dim 快照版本 As Long = -1
            Dim 所有者快照 As List(Of D3D_IRenderCacheOwner) = Nothing
            Do
                If 快照版本 <> Threading.Volatile.Read(_注册版本) Then 所有者快照 = SnapshotOwners(快照版本)
                Dim 总字节数 As Long = 0
                Dim 最旧所有者 As D3D_IRenderCacheOwner = Nothing
                Dim 最旧时钟 As Long = Long.MaxValue
                Dim 最低优先级 As Integer = Integer.MaxValue

                For Each 所有者 In 所有者快照
                    Dim 字节数 As Long
                    Try
                        字节数 = Math.Max(0L, 所有者.CacheBytes)
                    Catch
                        失败所有者.Add(所有者)
                        Continue For
                    End Try
                    总字节数 = SaturatingAdd(总字节数, 字节数)
                    If 字节数 <= 0 OrElse ReferenceEquals(所有者, protectedOwner) OrElse 失败所有者.Contains(所有者) Then Continue For

                    Dim 使用时钟 As Long
                    Try
                        使用时钟 = 所有者.OldestUseTick
                    Catch
                        失败所有者.Add(所有者)
                        Continue For
                    End Try
                    If 使用时钟 = Long.MaxValue Then Continue For
                    Dim 优先级 As Integer = 0
                    Dim 优先级所有者 = TryCast(所有者, D3D_IRenderCachePriority)
                    If 优先级所有者 IsNot Nothing Then
                        优先级 = 优先级所有者.EvictionPriority
                    End If
                    If 优先级 < 最低优先级 OrElse
                       (优先级 = 最低优先级 AndAlso 使用时钟 < 最旧时钟) Then
                        最低优先级 = 优先级
                        最旧时钟 = 使用时钟
                        最旧所有者 = 所有者
                    End If
                Next

                If 总字节数 <= budget OrElse 最旧所有者 Is Nothing Then Exit Do

                Dim 已淘汰 As Boolean
                Try
                    已淘汰 = 最旧所有者.TrimOldest()
                Catch
                    已淘汰 = False
                End Try
                If Not 已淘汰 Then
                    ' 正在绘制或后台处理中的 owner 暂时不可回收；本轮跳过它，
                    ' 继续处理其他全局 LRU 候选项。
                    失败所有者.Add(最旧所有者)
                    Continue Do
                End If

                evictionCallback?.Invoke()
                守卫次数 += 1
            Loop While 守卫次数 < 4096
            Finally
                _trimActive = False
            End Try
        End SyncLock
    End Sub

    Friend Sub ReleaseOptionalCaches()
        SyncLock _trimLock
            For Each owner In SnapshotOwners()
                Dim optionalOwner = TryCast(owner, D3D_IOptionalRenderCacheOwner)
                If optionalOwner Is Nothing Then Continue For
                Try : optionalOwner.ReleaseOptionalCaches() : Catch : End Try
            Next
        End SyncLock
    End Sub

    Friend Sub ReleaseAll()
        SyncLock _trimLock
            Dim owners As List(Of D3D_IRenderCacheOwner) = SnapshotOwners()
            For Each owner In owners
                Try : owner.ReleaseAll() : Catch : End Try
            Next
        End SyncLock
    End Sub

    Private Function SnapshotOwners() As List(Of D3D_IRenderCacheOwner)
        Dim 快照版本 As Long
        Return SnapshotOwners(快照版本)
    End Function

    Private Function SnapshotOwners(ByRef 快照版本 As Long) As List(Of D3D_IRenderCacheOwner)
        Dim result As New List(Of D3D_IRenderCacheOwner)()
        SyncLock _lock
            CompactNoLock()
            快照版本 = _注册版本
            For Each wr In _owners
                Dim owner As D3D_IRenderCacheOwner = Nothing
                If wr.TryGetTarget(owner) AndAlso owner IsNot Nothing Then result.Add(owner)
            Next
        End SyncLock
        Return result
    End Function

    Friend Function TotalCacheBytes() As Long
        Dim total As Long
        For Each owner In SnapshotOwners()
            Try
                total = SaturatingAdd(total, Math.Max(0L, owner.CacheBytes))
            Catch
            End Try
        Next
        Return total
    End Function

    Friend Function NonEvictableCacheBytes() As Long
        Dim total As Long
        For Each owner In SnapshotOwners()
            Try
                Dim bytes = Math.Max(0L, owner.CacheBytes)
                If bytes > 0 AndAlso owner.OldestUseTick = Long.MaxValue Then total = SaturatingAdd(total, bytes)
            Catch
            End Try
        Next
        Return total
    End Function

    Private Shared Function SaturatingAdd(current As Long, value As Long) As Long
        If value <= 0 Then Return current
        If current >= Long.MaxValue - value Then Return Long.MaxValue
        Return current + value
    End Function

    Private Sub CompactNoLock()
        For i As Integer = _owners.Count - 1 To 0 Step -1
            Dim owner As D3D_IRenderCacheOwner = Nothing
            If Not _owners(i).TryGetTarget(owner) OrElse owner Is Nothing Then _owners.RemoveAt(i)
        Next
    End Sub
End Class

Friend Module D3D_GpuCache
    Private ReadOnly _coordinator As New D3D_RenderCacheBudgetCoordinator()
    Private _tick As Long
    Private _lastBudgetTrimMilliseconds As Long

    Private Const BudgetTrimIntervalMilliseconds As Long = 100L

    Friend Function NextTick() As Long
        Return Threading.Interlocked.Increment(_tick)
    End Function

    Friend Sub Register(owner As D3D_IRenderCacheOwner)
        _coordinator.Register(owner)
    End Sub

    Friend Sub TrimToBudget(Optional protectedOwner As D3D_IRenderCacheOwner = Nothing,
                             Optional immediate As Boolean = False)
        If Not immediate AndAlso Not D3D_CacheThrottle.ShouldRun(_lastBudgetTrimMilliseconds, BudgetTrimIntervalMilliseconds) Then Return
        _coordinator.TrimToBudget(D3D_GpuMemoryBudget.EffectiveTotalCacheBudgetBytes(),
                                  protectedOwner,
                                  AddressOf D3D_RenderDiagnostics.CacheEviction)
    End Sub

    Friend Function TotalCacheBytes() As Long
        Return _coordinator.TotalCacheBytes()
    End Function

    Friend Function NonEvictableCacheBytes() As Long
        Return _coordinator.NonEvictableCacheBytes()
    End Function

    Friend Sub ReleaseOptionalCaches()
        _coordinator.ReleaseOptionalCaches()
    End Sub

    Friend Sub ReleaseAll()
        _coordinator.ReleaseAll()
    End Sub
End Module

Friend Module D3D_CpuCache
    Private ReadOnly _coordinator As New D3D_RenderCacheBudgetCoordinator()
    Private _tick As Long
    Private _lastBudgetTrimMilliseconds As Long

    Private Const BudgetTrimIntervalMilliseconds As Long = 100L

    Friend Function NextTick() As Long
        Return Threading.Interlocked.Increment(_tick)
    End Function

    Friend Sub Register(owner As D3D_IRenderCacheOwner)
        _coordinator.Register(owner)
    End Sub

    Friend Sub TrimToBudget(Optional protectedOwner As D3D_IRenderCacheOwner = Nothing,
                             Optional immediate As Boolean = False)
        If Not immediate AndAlso Not D3D_CacheThrottle.ShouldRun(_lastBudgetTrimMilliseconds, BudgetTrimIntervalMilliseconds) Then Return
        _coordinator.TrimToBudget(GlobalOptions.CpuCacheBudgetBytes,
                                  protectedOwner,
                                  AddressOf D3D_RenderDiagnostics.CacheEviction)
    End Sub

    Friend Function TotalCacheBytes() As Long
        Return _coordinator.TotalCacheBytes()
    End Function

    Friend Sub ReleaseAll()
        _coordinator.ReleaseAll()
    End Sub
End Module

''' <summary>缓存预算节流器，避免 GPU 与 CPU 模块重复实现时间窗口和并发闸门。</summary>
Friend Module D3D_CacheThrottle
    Friend Function ShouldRun(ByRef lastTick As Long, intervalMilliseconds As Long) As Boolean
        Dim 当前时刻 = Environment.TickCount64
        Dim 上次时刻 = Threading.Interlocked.Read(lastTick)
        If 当前时刻 - 上次时刻 < intervalMilliseconds Then Return False
        Return Threading.Interlocked.CompareExchange(lastTick, 当前时刻, 上次时刻) = 上次时刻
    End Function
End Module


Friend Module D3D_GpuMemoryBudget
    Private Const MinimumHeadroomBytes As Long = 16L * 1024L * 1024L
    Private Const MaximumHeadroomBytes As Long = 256L * 1024L * 1024L

    Friend Function EffectiveCacheBudgetBytes() As Long
        Return CalculatePressureLimitedBudget(TryGetUsageInfo())
    End Function

    Friend Function EffectiveTotalCacheBudgetBytes() As Long
        Return CalculateEffectiveTotalBudget(EffectiveCacheBudgetBytes(), D3D_GpuCache.NonEvictableCacheBytes())
    End Function

    Friend Function CalculateEffectiveTotalBudget(pressureLimitedBudget As Long, nonEvictableBytes As Long) As Long
        Return Math.Max(Math.Max(0L, pressureLimitedBudget), Math.Max(0L, nonEvictableBytes))
    End Function

    Private Function TryGetUsageInfo() As (HasInfo As Boolean, Budget As Long, Usage As Long, Headroom As Long)
        Dim localInfo As Vortice.DXGI.QueryVideoMemoryInfo
        Dim hasBudget As Boolean
        Try
            If GlobalOptions.ActiveBackend = RenderBackend.Direct3D12 Then
                Dim manager = D3D12StartupDispatch.CurrentGroup
                hasBudget = manager IsNot Nothing AndAlso manager.TryGetVideoMemoryInfo(Vortice.DXGI.MemorySegmentGroup.Local, localInfo)
            Else
                hasBudget = D3D_RenderCore.DeviceManager.TryGetVideoMemoryInfo(Vortice.DXGI.MemorySegmentGroup.Local, localInfo)
            End If
        Catch
            hasBudget = False
        End Try
        If Not hasBudget OrElse localInfo.Budget = 0UL OrElse
           localInfo.Budget > CULng(Long.MaxValue) OrElse localInfo.CurrentUsage > CULng(Long.MaxValue) Then
            Return (False, 0L, 0L, 0L)
        End If
        Dim budget = CLng(localInfo.Budget)
        Dim headroom = Math.Clamp(budget \ 20L, MinimumHeadroomBytes, MaximumHeadroomBytes)
        Return (True, budget, CLng(localInfo.CurrentUsage), headroom)
    End Function

    Private Function CalculatePressureLimitedBudget(info As (HasInfo As Boolean, Budget As Long, Usage As Long, Headroom As Long)) As Long
        Dim configuredBudget = Math.Max(0L, GlobalOptions.GpuCacheBudgetBytes)
        If Not info.HasInfo Then Return configuredBudget
        Return CalculateEffectiveCacheBudget(configuredBudget, info.Budget, info.Usage,
                                             D3D_GpuCache.TotalCacheBytes(), info.Headroom)
    End Function

    Friend Function CalculateEffectiveCacheBudget(configuredBudget As Long,
                                                   localBudget As Long,
                                                   localUsage As Long,
                                                   trackedCacheBytes As Long,
                                                   headroomBytes As Long) As Long
        configuredBudget = Math.Max(0L, configuredBudget)
        localBudget = Math.Max(0L, localBudget)
        localUsage = Math.Max(0L, localUsage)
        trackedCacheBytes = Math.Max(0L, trackedCacheBytes)
        headroomBytes = Math.Max(0L, headroomBytes)
        Dim target As Decimal = CDec(localBudget) - CDec(localUsage) + CDec(trackedCacheBytes) - CDec(headroomBytes)
        If target <= 0D Then Return 0L
        If target >= CDec(configuredBudget) Then Return configuredBudget
        Return CLng(target)
    End Function
End Module
