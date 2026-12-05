using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using VTag.Media;
using VTag.Worker;

namespace VTag.Desktop;

public partial class MainWindow
{
    private readonly RecordingProject? realProject;
    private readonly IVideoMedia media = new FfmpegVideoMedia();
    private readonly SemaphoreSlim previewSlots = new(3);
    private readonly Dictionary<int, TileRead> reads = [];
    private CancellationTokenSource? readLifetime;
    private FrameReference? exactFrame;
    private PlaybackFrame? syncReference;
    private bool stepping;
    private bool importing;

    private sealed class TileRead(IVideoMedia media, CancellationToken token)
    {
        internal CancellationTokenSource Lifetime { get; } = CancellationTokenSource.CreateLinkedTokenSource(token);
        internal PlaybackReader Reader => reader ??= new PlaybackReader(media, Lifetime.Token);
        private PlaybackReader? reader;
        internal Task? Work { get; set; }
        internal PlaybackLocation? Location { get; set; }
        internal DateTimeOffset? Requested { get; set; }
        internal bool Transient { get; set; }
        internal bool Failed { get; set; }
    }

    private static (IPlaybackService, IResultsService, IJobService, string?) CreateServices()
    {
        if (Environment.GetCommandLineArgs().Contains("--demo", StringComparer.Ordinal))
        {
            var demo = new DemoServices();
            return (demo, demo, demo, null);
        }

        string path = Environment.GetEnvironmentVariable("VTAG_RECORDING_CATALOG") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VTag", "recordings.json");
        try
        {
            var project = new RecordingProject(Path.GetFullPath(path));
            return (project, project, project, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            var project = new RecordingProject(Path.Combine(Path.GetTempPath(), $"vtag-{Guid.NewGuid():N}", "recordings.json"));
            return (project, project, project, $"영상 목록을 열지 못했습니다. 이 창에서 등록한 영상은 임시 목록에 저장됩니다.\n\n{ErrorText.Describe(ex)}");
        }
    }

    private void ConfigureProjectControls()
    {
        bool real = realProject is not null;
        Tiles.AllowDrop = real;
        ProjectLabel.Text = real ? ProjectTitle(realProject!.CatalogPath) : "모의 프로젝트";
        ProjectLabel.ToolTip = realProject?.CatalogPath;
        ProjectButton.Visibility = FolderImportButton.Visibility = BatchAnalysisButton.Visibility = real ? Visibility.Visible : Visibility.Collapsed;
        Status.Text = !real ? "모의 입력" : realProject!.Range is null ? "영상 없음" : "준비";
        CaptureButton.Visibility = ImportButton.Visibility = AnalysisOpenButton.Visibility = CorrectionControls.Visibility =
            FileGroupDivider.Visibility = real ? Visibility.Visible : Visibility.Collapsed;
        DemoJobPanel.Visibility = real ? Visibility.Collapsed : Visibility.Visible;
        RealJobPanel.Visibility = real ? Visibility.Visible : Visibility.Collapsed;
        RefreshJobAvailability();
        RefreshRealJobButtons();
        Score.IsEnabled = !real || realProject!.HasAnalysis;
        Detections.IsEnabled = Score.IsEnabled;
        if (real)
            EventsTab.IsSelected = true;
        PlayButton.IsEnabled = !real || realProject!.Range is not null;
    }

    private async void ImportVideos(object sender, RoutedEventArgs e) => await BrowseVideosAsync(selectedCamera);

    private async Task BrowseVideosAsync(Camera camera)
    {
        if (realProject is null || importing)
            return;

        SetPlaying(false);
        var dialog = new OpenFileDialog
        {
            Multiselect = true,
            Filter = "녹화 영상|*.mp4;*.mov;*.m4v;*.mkv;*.webm;*.3gp|모든 파일|*.*"
        };
        if (dialog.ShowDialog(this) == true)
            await ImportVideoFilesAsync(camera, dialog.FileNames);
    }

    private void DragVideosOver(object sender, DragEventArgs e)
    {
        e.Effects = realProject is not null && !importing && e.AllowedEffects.HasFlag(DragDropEffects.Copy) &&
            e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void DropVideos(object sender, DragEventArgs e)
    {
        DragVideosOver(sender, e);
        if (e.Effects == DragDropEffects.None || e.Data.GetData(DataFormats.FileDrop) is not string[] paths)
            return;

        var target = e.OriginalSource as DependencyObject;
        while (target is Visual && target != Tiles && target is not CameraTile)
            target = VisualTreeHelper.GetParent(target);
        await ImportVideoFilesAsync((target as CameraTile)?.Camera ?? selectedCamera, paths);
    }

    private async Task ImportVideoFilesAsync(Camera camera, IEnumerable<string> paths)
    {
        if (realProject is not { } project || importing)
            return;

        SetPlaying(false);
        ImportButton.IsEnabled = FolderImportButton.IsEnabled = false;
        importing = true;
        using var lifetime = new CancellationTokenSource();
        EventHandler onClosed = (_, _) => lifetime.Cancel();
        Closed += onClosed;
        int imported = 0;
        try
        {
            var sources = new List<VideoSource>();
            var errors = new List<string>();
            var files = paths.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var (path, index) in files.Select((path, index) => (path, index)))
            {
                try
                {
                    Status.Text = files.Length > 1 ? $"확인 {index + 1:N0}/{files.Length:N0}" : "영상 확인";
                    Status.ToolTip = path;
                    var source = await Task.Run(() => media.ProbeAsync(Guid.NewGuid().ToString("N"), path,
                        cancellationToken: lifetime.Token), lifetime.Token);
                    lifetime.Token.ThrowIfCancellationRequested();
                    if (source.DurationSeconds is not > 0)
                        throw new InvalidOperationException("재생 길이가 기록된 영상만 등록할 수 있습니다.");
                    source = source with { MediaId = CpuAnalysisInput.GetMediaId(source) };
                    if (source.StartPts is null)
                        throw new InvalidOperationException("첫 프레임 시각을 읽을 수 없습니다.");
                    if (project.IsRegistered(source))
                        throw new InvalidOperationException("이미 등록된 영상입니다.");
                    sources.Add(source);
                }
                catch (Exception ex) when (IsProjectError(ex))
                {
                    errors.Add($"{Path.GetFileName(path)}: {ErrorText.Summary(ex)}");
                }
            }
            if (errors.Count > 0)
                MessageBox.Show(this, $"{errors.Count:N0}개 파일을 읽을 수 없습니다.\n{string.Join("\n", errors.Take(12))}",
                    "등록 확인", MessageBoxButton.OK, MessageBoxImage.Warning);
            RegisteredVideo[] registered = [];
            if (sources.Count == 1)
            {
                var anchor = new RecordingStartDialog(camera, sources[0]) { Owner = this };
                if (anchor.ShowDialog() == true)
                    registered = [new RegisteredVideo(camera.Id, sources[0], anchor.Start)];
            }
            else if (sources.Count > 1)
            {
                var batch = new BatchRecordingDialog(camera, sources) { Owner = this };
                if (batch.ShowDialog() == true)
                    registered = batch.Recordings;
            }
            project.RegisterBatch(registered);
            imported = registered.Length;
            if (imported > 0)
            {
                SetupCalendar();
                PlayButton.IsEnabled = true;
                SelectCamera(camera);
                Score.IsEnabled = Detections.IsEnabled = project.HasAnalysis;
                var source = registered[0].Source;
                SetPosition(project.OriginalTime(new FrameReference(source.MediaId, source.StreamIndex,
                    source.StartPts!.Value, source.TimeBase)));
                RefreshDay();
            }
            Status.ToolTip = errors.Count > 0 ? string.Join("\n", errors) : null;
            Status.Text = errors.Count > 0 ? $"등록 {imported:N0} 실패 {errors.Count:N0}"
                : imported == 0 ? "등록 0건" : $"영상 {imported:N0}개 등록";
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception ex) when (IsProjectError(ex))
        {
            MessageBox.Show(this, ErrorText.Describe(ex), "등록 오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            Closed -= onClosed;
            importing = false;
            ImportButton.IsEnabled = FolderImportButton.IsEnabled = true;
        }
    }

    private void RemoveVideo(CameraTile tile)
    {
        if (realProject is not { } project || importing || submittingJob)
            return;
        var videos = project.VideosFor(tile.Camera);
        if (videos.Length == 0)
            return;

        SetPlaying(false);
        var current = tile.CurrentReference is { } frame ? project.GetVideo(frame)?.Source : null;
        var dialog = new RemoveVideoDialog(videos, current ?? project.Locate(tile.Camera, position)?.Source) { Owner = this };
        if (dialog.ShowDialog() != true)
            return;

        RunProjectChange(() =>
        {
            project.RemoveVideo(dialog.Video);
            CancelReads();
            exactFrame = null;
            if (syncReference is { } reference && project.GetVideo(reference.Source) is null)
                syncReference = null;
            previousAnalysis = null;
            detectionBatch = null;
            failedDetectionQuery = null;
            DetailList.ItemsSource = null;
            UpdateDeviceJobs([]);
            PlayButton.IsEnabled = project.Range is not null;
            Score.IsEnabled = Detections.IsEnabled = project.HasAnalysis;
            SetupCalendar();
            if (project.Range is { } remaining && !playback.RecordingDays.Contains(day))
                SetPosition(remaining.Start);
            RefreshDay();
            Status.Text = "영상 1개 해제";
            Status.ToolTip = dialog.Video.Source.Path;
        });
    }

    private void RefreshRealFrames()
    {
        var project = realProject!;
        readLifetime ??= new CancellationTokenSource();
        var token = readLifetime.Token;
        var exactCamera = exactFrame is { } reference ? project.GetVideo(reference)?.CameraId : null;
        foreach (var tile in cameraTiles.OrderByDescending(tile => tile.Camera == selectedCamera))
        {
            var camera = tile.Camera;
            tile.IsSelected = camera == selectedCamera;
            if (FeedPanel.Visibility == Visibility.Visible && camera != selectedCamera)
            {
                if (reads.Remove(camera.Id, out var hiddenRead))
                    _ = DisposeReadAsync(hiddenRead);
                continue;
            }
            if (tile.IsLive)
            {
                if (reads.Remove(camera.Id, out var archivedRead))
                    _ = DisposeReadAsync(archivedRead);
                tile.SetFrame(null, position);
                continue;
            }
            var exact = exactCamera == camera.Id ? exactFrame : null;
            var location = project.Locate(camera, position, exact);
            if (location is null)
            {
                if (reads.Remove(camera.Id, out var previous))
                    _ = DisposeReadAsync(previous);
                tile.SetFrame(null, position);
                continue;
            }

            if (!reads.TryGetValue(camera.Id, out var read))
                reads.Add(camera.Id, read = new TileRead(media, token));
            bool preview = layout == 16 && camera != selectedCamera;
            if (read.Location != location)
                tile.SetFrame(new(camera, position, default, false, Status: "읽는 중"), position);
            else
                tile.SetFrame(tile.CurrentFrame, position);

            if (read.Work is { IsCompleted: false } || read.Location == location && read.Transient == preview &&
                (read.Failed || read.Requested == position || preview && read.Requested.HasValue))
                continue;

            read.Location = location;
            read.Requested = position;
            read.Transient = preview;
            read.Failed = false;
            read.Work = RefreshTileAsync(tile, read, location, position, exact, preview, read.Lifetime.Token);
        }

        var selected = cameraTiles.First(tile => tile.Camera == selectedCamera);
        RefreshDetections(selected);
        ReferenceButton.IsEnabled = selected.CurrentReference is not null;
        CorrectionButton.IsEnabled = selected.CurrentReference is not null;
        UndoCorrectionButton.IsEnabled = project.CanUndo;
    }

    private async Task RefreshTileAsync(CameraTile tile, TileRead read, PlaybackLocation input, DateTimeOffset at,
        FrameReference? exact, bool preview, CancellationToken token)
    {
        PlaybackFrame frame;
        try
        {
            frame = await Task.Run(async () =>
            {
                if (!preview)
                    return await read.Reader.ReadAsync(tile.Camera, input, at, exact);
                await previewSlots.WaitAsync(token);
                try { return await read.Reader.ReadAsync(tile.Camera, input, at, exact, transient: true); }
                finally { previewSlots.Release(); }
            }, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        catch (Exception ex) when (IsProjectError(ex))
        {
            read.Failed = true;
            string label = ex is MediaException { Error: MediaError.InputUnavailable or MediaError.InputChanged }
                ? "입력 오류" : "재생 오류";
            frame = new PlaybackFrame(tile.Camera, at, default, false, Status: label);
            if (!token.IsCancellationRequested && tile.Camera == selectedCamera)
            {
                Status.Text = label;
                Status.ToolTip = ErrorText.Describe(ex);
            }
        }

        if (token.IsCancellationRequested || reads.GetValueOrDefault(tile.Camera.Id) != read ||
            !input.Segment.ProjectRange.Contains(position))
            return;
        tile.SetFrame(frame, position);
        if (tile.Camera == selectedCamera)
        {
            RefreshDetections(tile);
            ReferenceButton.IsEnabled = CorrectionButton.IsEnabled = frame.HasVideo;
        }
    }

    private void CancelReads(bool clearFrames = true)
    {
        var lifetime = readLifetime;
        readLifetime = null;
        lifetime?.Cancel();
        var previous = reads.Values.ToArray();
        reads.Clear();
        _ = DisposeReadsAsync(previous, lifetime);
        if (clearFrames)
        {
            foreach (var tile in cameraTiles)
                tile.SetFrame(null, position);
        }
    }

    private static async Task DisposeReadsAsync(TileRead[] previous, CancellationTokenSource? lifetime)
    {
        try { await Task.WhenAll(previous.Select(DisposeReadAsync)); }
        finally { lifetime?.Dispose(); }
    }

    private static async Task DisposeReadAsync(TileRead read)
    {
        try
        {
            read.Lifetime.Cancel();
            if (read.Work is { } work)
                await work;
        }
        finally
        {
            try { await read.Reader.DisposeAsync(); }
            catch (IOException) { }
            catch (OperationCanceledException) { }
            finally { read.Lifetime.Dispose(); }
        }
    }

    private async void StepRealFrame(int direction)
    {
        var project = realProject!;
        var camera = selectedCamera;
        var tile = cameraTiles.First(item => item.Camera == camera);
        if (stepping || tile.CurrentReference is not { } reference)
            return;

        var input = project.LocateForStep(reference);
        var requested = position;
        stepping = true;
        var token = readLifetime?.Token ?? CancellationToken.None;
        try
        {
            var target = await Task.Run(async () =>
            {
                await using var reader = new PlaybackReader(media, token);
                return await reader.StepAsync(input, reference, direction);
            }, token);
            if (!token.IsCancellationRequested && !playbackTimer.IsEnabled && position == requested &&
                selectedCamera == camera && target is { } frame)
                SetPosition(project.OriginalTime(frame), continuous: false, exact: frame);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (IsProjectError(ex))
        {
            Status.Text = "탐색 오류";
            Status.ToolTip = ErrorText.Describe(ex);
        }
        finally { stepping = false; }
    }

    private void MarkReference(object sender, RoutedEventArgs e)
    {
        SetPlaying(false);
        syncReference = cameraTiles.First(tile => tile.Camera == selectedCamera).CurrentFrame;
        if (syncReference is { HasVideo: true } frame)
        {
            Status.Text = "기준 지정됨";
            Status.ToolTip = $"{frame.Camera.Name}  {frame.Time:yyyy-MM-dd HH:mm:ss.fff}";
        }
    }

    private void EditCorrection(object sender, RoutedEventArgs e)
    {
        if (realProject is not { } project)
            return;
        SetPlaying(false);
        if (cameraTiles.First(tile => tile.Camera == selectedCamera).CurrentFrame is not { HasVideo: true } frame)
            return;
        var dialog = new ClockDialog(project, frame, syncReference) { Owner = this };
        if (dialog.ShowDialog() == true)
            RunProjectChange(() =>
            {
                project.Correct(dialog.Edit);
                RefreshCorrection(frame.Source);
                Status.Text = "보정 적용됨";
            });
    }

    private void UndoCorrection(object sender, RoutedEventArgs e)
    {
        if (realProject is not { CanUndo: true } project)
            return;
        SetPlaying(false);
        var source = cameraTiles.First(tile => tile.Camera == selectedCamera).CurrentReference;
        RunProjectChange(() =>
        {
            project.UndoCorrection();
            RefreshCorrection(source);
            Status.Text = "보정 취소됨";
        });
    }

    private void RefreshCorrection(FrameReference? source)
    {
        SetupCalendar();
        if (source is { } frame)
            SetPosition(playback.OriginalTime(frame), continuous: false, exact: frame);
        else
            SetPosition(position);
        RefreshDay();
    }

    private void RunProjectChange(Action action)
    {
        try { action(); }
        catch (Exception ex) when (IsProjectError(ex))
        {
            MessageBox.Show(this, ErrorText.Describe(ex), "저장 오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static bool IsProjectError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or OverflowException;

    private static string FormatReference(FrameReference source) => FormattableString.Invariant(
        $"{source.MediaId}/{source.StreamIndex}/{source.Pts}/{source.TimeBase.Numerator}:{source.TimeBase.Denominator}");
}
