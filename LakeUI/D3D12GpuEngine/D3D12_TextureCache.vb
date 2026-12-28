Imports Vortice.Direct3D12

''' <summary>Device-wide, reusable DX12 textures under the same global LRU budget as DX11.</summary>
Friend NotInheritable Class D3D12_TextureCache
    Implements D3D_IRenderCacheOwner, D3D_IOptionalRenderCacheOwner

    Private NotInheritable Class Entry
        Public Key As Object
        Public Family As Object
        Public Texture As ID3D12Resource
        Public Bytes As Long
        Public LastUse As Long
    End Class

    Private ReadOnly gate As New Object()
    Private ReadOnly entries As New Dictionary(Of Object, LinkedListNode(Of Entry))()
    Private ReadOnly variants As New Dictionary(Of Object, LinkedListNode(Of Entry))()
    Private ReadOnly byAge As New LinkedList(Of Entry)()
    ' A scrolling list of one-shot images must not flush repeatedly sampled sources.
    ' Promotion needs an actual hit. Both lists count against the same global budget.
    Private ReadOnly reused As New LinkedList(Of Entry)()
    Private reusedBytes As Long
    Private cacheSize As Long

    Private Function ReuseLimit() As Long
        Return Math.Min(16L * 1024 * 1024, GlobalOptions.GpuCacheBudgetBytes \ 4)
    End Function

    Private Function Victim() As LinkedListNode(Of Entry)
        If reusedBytes > ReuseLimit() Then Return reused.First
        ' Do not protect a once-hot source forever when the working set changes.
        If reused.First IsNot Nothing AndAlso byAge.First IsNot Nothing AndAlso
           byAge.First.Value.LastUse - reused.First.Value.LastUse > 256 Then Return reused.First
        Return If(byAge.First, reused.First)
    End Function

    Friend Shared Function CanCacheVariant(textureBytes As Long, budgetBytes As Long) As Boolean
        Return textureBytes > 0 AndAlso textureBytes <= Math.Max(0L, budgetBytes)
    End Function

    Friend Enum TextureKind
        Image
        Tile
        BackdropSource
        Backdrop
        Noise
    End Enum

    Friend Sub New()
        D3D_GpuCache.Register(Me)
    End Sub

    Friend Function Acquire(key As Object) As ID3D12Resource
        SyncLock gate
            Dim node As LinkedListNode(Of Entry) = Nothing
            If Not entries.TryGetValue(key, node) Then Return Nothing
            node.Value.LastUse = D3D_GpuCache.NextTick()
            Dim limit = ReuseLimit()
            Unlink(node)
            If node.Value.Bytes <= limit Then
                While reusedBytes > limit - node.Value.Bytes
                    Dim prior = reused.First
                    Unlink(prior)
                    byAge.AddFirst(prior)
                End While
                reused.AddLast(node)
                reusedBytes += node.Value.Bytes
            Else
                byAge.AddLast(node)
            End If
            Return node.Value.Texture.QueryInterface(Of ID3D12Resource)()
        End SyncLock
    End Function

    ' Called only after Submit succeeded. The recording independently owns a reference until its fence completes.
    Friend Sub Publish(key As Object, texture As ID3D12Resource, device As ID3D12Device, Optional family As Object = Nothing)
        SyncLock gate
            If entries.ContainsKey(key) Then Return
            Dim bytes = CLng(device.GetResourceAllocationInfo(0UI, texture.Description).SizeInBytes)
            If Not CanCacheVariant(bytes, D3D_GpuMemoryBudget.EffectiveCacheBudgetBytes()) Then Return
            Dim previous As LinkedListNode(Of Entry) = Nothing
            If family IsNot Nothing AndAlso variants.TryGetValue(family, previous) Then Remove(previous)
            Dim reference = texture.QueryInterface(Of ID3D12Resource)()
            Dim entry As New Entry With {.Key = key, .Family = family, .Texture = reference, .Bytes = bytes, .LastUse = D3D_GpuCache.NextTick()}
            Dim node = byAge.AddLast(entry)
            entries.Add(key, node)
            If family IsNot Nothing Then variants.Add(family, node)
            cacheSize += bytes
        End SyncLock
    End Sub

    Private Sub Unlink(node As LinkedListNode(Of Entry))
        If node.List Is reused Then reusedBytes -= node.Value.Bytes
        node.List.Remove(node)
    End Sub

    Private Sub Remove(node As LinkedListNode(Of Entry))
        Dim entry = node.Value
        Unlink(node)
        entries.Remove(entry.Key)
        If entry.Family IsNot Nothing Then variants.Remove(entry.Family)
        cacheSize -= entry.Bytes
        entry.Texture.Dispose()
    End Sub

    Private ReadOnly Property CacheBytes As Long Implements D3D_IRenderCacheOwner.CacheBytes
        Get
            SyncLock gate
                Return cacheSize
            End SyncLock
        End Get
    End Property

    Private ReadOnly Property OldestUseTick As Long Implements D3D_IRenderCacheOwner.OldestUseTick
        Get
            SyncLock gate
                Dim oldest = Victim()
                Return If(oldest Is Nothing, Long.MaxValue, oldest.Value.LastUse)
            End SyncLock
        End Get
    End Property

    Private Function TrimOldest() As Boolean Implements D3D_IRenderCacheOwner.TrimOldest
        SyncLock gate
            Dim oldest = Victim()
            If oldest Is Nothing Then Return False
            Remove(oldest)
            Return True
        End SyncLock
    End Function

    Friend Sub ReleaseOptionalCaches() Implements D3D_IOptionalRenderCacheOwner.ReleaseOptionalCaches
        ReleaseAll()
    End Sub

    Friend Sub ReleaseAll() Implements D3D_IRenderCacheOwner.ReleaseAll
        SyncLock gate
            For Each node In entries.Values
                node.Value.Texture.Dispose()
            Next
            entries.Clear()
            variants.Clear()
            byAge.Clear()
            reused.Clear()
            reusedBytes = 0
            cacheSize = 0
        End SyncLock
    End Sub
End Class
