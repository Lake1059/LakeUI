Imports Microsoft.VisualBasic.ApplicationServices
Imports System.IO

Namespace My
    ' The following events are available for MyApplication:
    ' Startup: Raised when the application starts, before the startup form is created.
    ' Shutdown: Raised after all application forms are closed. This event is not raised if the application terminates abnormally.
    ' UnhandledException: Raised if the application encounters an unhandled exception.
    ' StartupNextInstance: Raised when launching a single-instance application and the application is already active.
    ' NetworkAvailabilityChanged: Raised when the network connection is connected or disconnected.

    ' **NEW** ApplyApplicationDefaults: Raised when the application queries default values to be set for the application.

    ' Example:
    ' Private Sub MyApplication_ApplyApplicationDefaults(sender As Object, e As ApplyApplicationDefaultsEventArgs) Handles Me.ApplyApplicationDefaults
    '
    '   ' Setting the application-wide default Font:
    '   e.Font = New Font(FontFamily.GenericSansSerif, 12, FontStyle.Regular)
    '
    '   ' Setting the HighDpiMode for the Application:
    '   e.HighDpiMode = HighDpiMode.PerMonitorV2
    '
    '   ' If a splash dialog is used, this sets the minimum display time:
    '   e.MinimumSplashScreenDisplayTime = 4000
    ' End Sub

    Partial Friend Class MyApplication
        Private timeline As FrameTimelineCapture
        Private timelinePath As String

        Private Sub StartFrameTimeline(sender As Object, e As StartupEventArgs) Handles Me.Startup
            Const prefix As String = "--frame-timeline="
            Dim argument = e.CommandLine.FirstOrDefault(Function(arg) arg.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            If argument Is Nothing Then Return
            Dim requestedPath = argument.Substring(prefix.Length)
            ArgumentException.ThrowIfNullOrWhiteSpace(requestedPath)
            timelinePath = Path.GetFullPath(requestedPath)
            If File.Exists(timelinePath) Then Throw New IOException("The frame timeline output already exists.")
            timeline = New FrameTimelineCapture()
        End Sub

        Private Sub FinishFrameTimeline(sender As Object, e As EventArgs) Handles Me.Shutdown
            If timeline Is Nothing Then Return
            timeline.Dispose()
            timeline.WriteCsv(timelinePath)
            timeline = Nothing
        End Sub
    End Class
End Namespace
