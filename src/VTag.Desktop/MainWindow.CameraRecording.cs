using System.ComponentModel;
using System.IO;
using System.Threading.Channels;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using VTag.Inference;
using VTag.Media;
using VTag.Worker;

namespace VTag.Desktop;

public partial class MainWindow
{
    private readonly ICameraRecorder cameraRecorder;
    private CameraRecordingSelection? lastCameraRecording;
    private CancellationTokenSource? stopCamera;
    private Task? cameraRecording;
    private bool closeAfterCamera;
    private bool showCameraPreview;
    private PlaybackFrame? pendingCameraPreview;
    private PlaybackFrame? cameraPreview;

    private async void ToggleCameraRecording(object sender, RoutedEventArgs args)
    {
        if (stopCamera is not null)
        {
            StopCameraRecording();
            return;
        }
        if (realProject is null)
            return;

        var dialog = new CameraRecordingDialog(cameraRecorder, playback.Cameras, selectedCamera, lastCameraRecording)
        {
            Owner = this
        };
        if (dialog.ShowDialog() != true || dialog.Selection is not { } selection)
            return;
        if (!ConfirmDiskSpace(selection.Capture.Folder, "녹화"))
            return;

        lastCameraRecording = selection;
        using var stop = new CancellationTokenSource();
        stopCamera = stop;
        showCameraPreview = true;
        SelectCamera(selection.Channel);
        var previewTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(80)
        };
        previewTimer.Tick += (_, _) =>
        {
            if (Interlocked.Exchange(ref pendingCameraPreview, null) is { } latest)
            {
                cameraPreview = latest;
                UpdateLiveTile();
            }
        };
        previewTimer.Start();
        // Recording writes continuously; stop cleanly with the current file saved before the drive fills.
        var diskTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        diskTimer.Tick += (_, _) =>
        {
            if (DiskSpace.Free(selection.Capture.Folder) is not long free || free >= DiskSpace.RunMinimum ||
                stop.IsCancellationRequested)
                return;
            diskTimer.Stop();
            AppLog.Warning($"Recording stopped for low disk space: {DiskSpace.Format(free)} free, camera={selection.Channel.Id}");
            StopCameraRecording();
            string message = $"디스크 여유 공간이 {DiskSpace.Format(free)}로 줄어 녹화를 저장하고 멈췄습니다. " +
                "공간을 확보한 뒤 다시 녹화하세요.";
            SetCameraState("공간 부족", message);
            Status.Text = "녹화 중지";
            Status.ToolTip = message;
            if (!IsActive && new System.Windows.Interop.WindowInteropHelper(this).Handle is var handle && handle != IntPtr.Zero)
                FlashWindow(handle, true);
        };
        diskTimer.Start();
        IconContent.SetIcon(CaptureButton, "StopIcon", "녹화 중지", "현재 녹화 파일을 저장한 뒤 녹화를 중지합니다.");
        SetCameraState("연결 중", selection.Device.Name);
        try
        {
            cameraRecording = RunCameraRecordingAsync(selection, stop.Token);
            await cameraRecording;
        }
        finally
        {
            previewTimer.Stop();
            diskTimer.Stop();
            Interlocked.Exchange(ref pendingCameraPreview, null);
            cameraPreview = null;
            UpdateLiveTile();
            cameraRecording = null;
            stopCamera = null;
            IconContent.SetIcon(CaptureButton, "CameraIcon", "카메라 녹화", "USB 웹캠 또는 내장 카메라 녹화 및 주기 분석 설정");
            CaptureButton.IsEnabled = true;
        }
    }

    private void StopCameraRecording()
    {
        if (stopCamera is null || stopCamera.IsCancellationRequested)
            return;
        CaptureButton.IsEnabled = false;
        SetCameraState("저장 중", "마지막 구간을 저장하고 등록합니다.");
        stopCamera.Cancel();
    }

    private async void FinishRecordingBeforeClose(object? sender, CancelEventArgs args)
    {
        if (cameraRecording is not { } recording || recording.IsCompleted)
            return;
        args.Cancel = true;
        if (closeAfterCamera)
            return;

        closeAfterCamera = true;
        StopCameraRecording();
        await recording;
        await Dispatcher.InvokeAsync(Close, DispatcherPriority.Background);
    }

    private async Task RunCameraRecordingAsync(CameraRecordingSelection selection, CancellationToken stop)
    {
        var clips = Channel.CreateUnbounded<CameraClip>(new() { SingleWriter = true, SingleReader = true });
        Task capture = Task.Run(async () =>
        {
            try
            {
                await cameraRecorder.RecordAsync(selection.Device, selection.Capture, clip => clips.Writer.TryWrite(clip),
                    _ => Dispatcher.BeginInvoke(() =>
                    {
                        if (!stop.IsCancellationRequested)
                            SetCameraState("녹화 중", selection.Device.Name);
                    }), (pixels, width, height) =>
                    {
                        var image = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgr24, null, pixels, width * 3);
                        image.Freeze();
                        var frame = new PlaybackFrame(selection.Channel, DateTimeOffset.UtcNow.ToOffset(RecordingProject.Offset),
                            default, true, image, SourceWidth: width, SourceHeight: height);
                        Interlocked.Exchange(ref pendingCameraPreview, frame);
                    }, stop);
            }
            finally { clips.Writer.TryComplete(); }
        });

        int saved = 0;
        int registered = 0;
        int queued = 0;
        int errors = 0;
        string? lastError = null;
        string Summary() => $"파일 {saved:N0}개 · 등록 {registered:N0}개" +
            (selection.AutoAnalyze ? $" · 분석 등록 {queued:N0}개" : "") +
            (lastError is null ? "" : $"\n오류 {errors:N0}건\n{lastError}");

        await foreach (var clip in clips.Reader.ReadAllAsync())
        {
            saved++;
            try
            {
                var video = await RegisterCameraClipAsync(clip, selection.Channel);
                registered++;
                if (selection.AutoAnalyze)
                {
                    var range = realProject!.GetProjectedRange(video);
                    await EnqueueAnalysisAsync(new AnalysisJobSelection(video, range, [],
                        AnalysisJobDialog.BuiltInModelPath, 416, 416, selection.Priority, selection.Detail, true, new MotionOptions()),
                        showJob: false);
                    queued++;
                }
            }
            catch (Exception error) when (IsProjectError(error) || AnalysisReader.IsReadError(error)
                || error is Microsoft.ML.OnnxRuntime.OnnxRuntimeException)
            {
                errors++;
                AppLog.Error($"Recording clip registration failed camera={selection.Channel.Id} file={Path.GetFileName(clip.Path)}", error);
                lastError = $"{Path.GetFileName(clip.Path)}\n{ErrorText.Describe(error)}";
            }
            SetCameraState(stop.IsCancellationRequested ? "저장 중" : errors > 0 ? "녹화 확인" : "녹화 중", Summary());
        }

        try { await capture; }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        catch (Exception error) when (IsProjectError(error) || error is TimeoutException)
        {
            errors++;
            AppLog.Error($"Camera recording failed camera={selection.Channel.Id}", error);
            lastError = error switch
            {
                MediaException { Error: MediaError.ToolUnavailable } => "FFmpeg를 설치하고 PATH에 등록하세요.",
                MediaException { Error: MediaError.UnsupportedStream } => error.Message,
                _ => $"카메라 연결과 Windows 카메라 접근 권한을 확인하세요.\n\n상세: {error.Message}"
            };
            if (!closeAfterCamera)
                MessageBox.Show(this, lastError, "녹화 오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        SetCameraState(errors > 0 ? "녹화 확인" : "녹화 종료", Summary());
    }

    private async Task<RegisteredVideo> RegisterCameraClipAsync(CameraClip clip, Camera channel)
    {
        var project = realProject!;
        var source = await media.ProbeAsync(Guid.NewGuid().ToString("N"), clip.Path);
        if (source.DurationSeconds is not > 0 || source.StartPts is null)
            throw new InvalidDataException("녹화 영상의 길이와 시작 프레임을 확인할 수 없습니다.");

        var video = new RegisteredVideo(channel.Id, source with { MediaId = CpuAnalysisInput.GetMediaId(source) },
            clip.Start.ToOffset(RecordingProject.Offset));
        bool firstRecording = project.Range is null;
        project.Register(video);
        SetupCalendar();
        PlayButton.IsEnabled = true;
        if (firstRecording && selectedCamera == channel)
        {
            SetPosition(project.GetProjectedRange(video).Start);
        }
        RefreshDay();
        return video;
    }

    private bool IsRecordingCamera(Camera camera) =>
        stopCamera is not null && lastCameraRecording?.Channel == camera;

    private void UpdateLiveTile()
    {
        var tile = cameraTiles.FirstOrDefault(item => IsRecordingCamera(item.Camera));
        if (tile is null)
            return;
        bool wasLive = tile.IsLive;
        tile.SetLiveFrame(showCameraPreview ? cameraPreview : null);
        if (tile.IsLive != wasLive)
            RefreshPosition();
    }

    private void SetCameraState(string label, string hint)
    {
        CameraRecordingState.Visibility = Visibility.Visible;
        CameraRecordingState.Text = label;
        CameraRecordingState.ToolTip = hint;
        AutomationProperties.SetHelpText(CameraRecordingState, hint);
    }
}
