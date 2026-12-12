Public Class Form_AgentRoom
    Friend Sub ConfigureScrollProbe()
        AgentRoom1.AllowSmoothScroll = True
        AgentRoom1.Dock = DockStyle.None
        AgentRoom1.Size = New Size(620, 180)
        AgentRoom1.Location = New Point(20, 170)
        AgentRoom1.Clear()
        For i As Integer = 1 To 80
            AgentRoom1.AddAssistantMessage($"# Probe message {i}" & vbCrLf &
                "Smooth scrolling keeps the Markdown message body moving with the transcript." & vbCrLf &
                "- item one" & vbCrLf & "- item two" & vbCrLf & "- item three")
        Next
    End Sub

    Private Sub Form_AgentRoom_Load(sender As Object, e As EventArgs) Handles MyBase.Load
        AgentRoom1.AddUserMessage("这是一段示例文本")

        Dim turnId = Guid.NewGuid().ToString("N")
        AgentRoom1.AddTurnHeader(turnId, "已工作 8.4 秒 · 2 次工具调用", expanded:=True)
        AgentRoom1.AddAssistantActivity(turnId, "这是一段推理中途的消息")
        AgentRoom1.AddToolCall(
            turnId,
            "读取面板 · 114 毫秒",
            "调用参数" & vbCrLf & "{}" & vbCrLf & vbCrLf &
            "返回结果",
            expanded:=False)
        AgentRoom1.AddAssistantActivity(turnId, "当前画面是 1080p60，接着确认准备文件的音视频流。")
        AgentRoom1.AddToolCall(
            turnId,
            "读取文件 · 514 毫秒",
            "调用参数" & vbCrLf & "{""include_details"":true}" & vbCrLf & vbCrLf &
            "返回结果",
            expanded:=True)

        AgentRoom1.AddAssistantMessage("这是一条 AI 消息")
    End Sub
End Class
