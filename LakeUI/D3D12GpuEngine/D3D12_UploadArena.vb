Imports Vortice.Direct3D12

''' <summary>Frame-owned upload memory. Reset is legal only after the frame's fence completes.</summary>
Friend NotInheritable Class D3D12_UploadArena
    Implements IDisposable

    Private Const PageSize As Integer = 128 * 1024
    Private Const MaxPages As Integer = 4
    Private ReadOnly pages As New List(Of ID3D12Resource)()
    Private pageIndex As Integer
    Private cursor As Integer
    Private streamUpload As ID3D12Resource
    Private streamTexture As ID3D12Resource
    Private streamUsed As Boolean

    ' One small animated icon per fence slot. Start and end in the same state so an
    ' abandoned command list never changes the state expected by the next recording.
    Friend Function AcquireStreamTexture(device As ID3D12Device, desc As ResourceDescription) As ID3D12Resource
        If desc.Width > 256 OrElse desc.Height > 256 Then Return Nothing
        If streamTexture Is Nothing Then
            streamTexture = device.CreateCommittedResource(HeapType.Default, desc, ResourceStates.PixelShaderResource)
        End If
        Dim prior = streamTexture.Description
        If prior.Width <> desc.Width OrElse prior.Height <> desc.Height OrElse prior.Format <> desc.Format Then Return Nothing
        Return streamTexture.QueryInterface(Of ID3D12Resource)()
    End Function

    Friend Structure Allocation
        Public ReadOnly Resource As ID3D12Resource
        Public ReadOnly Offset As Integer

        Public Sub New(resource As ID3D12Resource, offset As Integer)
            Me.Resource = resource
            Me.Offset = offset
        End Sub
    End Structure

    Friend ReadOnly Property HasPages As Boolean
        Get
            Return pages.Count > 0 OrElse streamUpload IsNot Nothing OrElse streamTexture IsNot Nothing
        End Get
    End Property

    ' A streaming control may keep submitting tiny frames indefinitely after a
    ' large first draw. Drop pages not used in the last completed recording.
    Friend Sub Reset()
        Dim used = If(cursor = 0, pageIndex, pageIndex + 1)
        For i = pages.Count - 1 To used Step -1
            pages(i).Dispose()
            pages.RemoveAt(i)
        Next
        streamUsed = False
        pageIndex = 0
        cursor = 0
    End Sub

    Friend Function Allocate(device As ID3D12Device, size As Integer, alignment As Integer, overflow As List(Of IDisposable), Optional streaming As Boolean = False) As Allocation
        If size <= 0 Then Throw New ArgumentOutOfRangeException(NameOf(size))
        If alignment <= 0 OrElse (alignment And (alignment - 1)) <> 0 Then Throw New ArgumentOutOfRangeException(NameOf(alignment))
        If size <= PageSize Then
            Dim start = (cursor + alignment - 1) And Not (alignment - 1)
            If start + size > PageSize Then
                pageIndex += 1
                start = 0
                cursor = 0
            End If
            If pageIndex < MaxPages Then
                If pageIndex = pages.Count Then
                    pages.Add(CreateUpload(device, PageSize))
                End If
                cursor = start + size
                Return New Allocation(pages(pageIndex), start)
            End If
        End If
        If streaming AndAlso Not streamUsed AndAlso size <= 256 * 1024 Then
            If streamUpload Is Nothing Then streamUpload = CreateUpload(device, 256 * 1024)
            streamUsed = True
            Return New Allocation(streamUpload, 0)
        End If
        Dim dedicated = CreateUpload(device, size)
        overflow.Add(dedicated)
        Return New Allocation(dedicated, 0)
    End Function

    Private Shared Function CreateUpload(device As ID3D12Device, bytes As Integer) As ID3D12Resource
        Return device.CreateCommittedResource(HeapType.Upload, ResourceDescription.Buffer(CULng(bytes)), ResourceStates.GenericRead)
    End Function

    Public Sub Dispose() Implements IDisposable.Dispose
        For Each page In pages
            page.Dispose()
        Next
        pages.Clear()
        streamUpload?.Dispose()
        streamUpload = Nothing
        streamTexture?.Dispose()
        streamTexture = Nothing
        Reset()
    End Sub
End Class
