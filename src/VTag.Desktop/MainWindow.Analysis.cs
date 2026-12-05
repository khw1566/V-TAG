using System.IO;
using System.Diagnostics;
using System.Windows;
using Microsoft.Win32;
using VTag.Media;
using VTag.Timeline;
using FrameReference = VTag.Media.FrameReference;

namespace VTag.Desktop;

public partial class MainWindow
{
    private readonly AnalysisReader analysisReader = new();
    private AnalysisDisplay? previousAnalysis;
    private int analysisRevision = -1;
    private bool readingAnalysis;
    private bool windowClosed;
    private DetectionBatch? detectionBatch;
    private DetectionQuery? failedDetectionQuery;
    private bool readingDetections;
    private Dictionary<Guid, DeviceSample> deviceSamples = [];

    private async void OpenAnalysis(object sender, RoutedEventArgs e)
    {
        if (realProject is not { } project)
            return;
        SetPlaying(false);
        var file = new OpenFileDialog
        {
            Filter = "분석 DB|*.db;*.sqlite;*.sqlite3|모든 파일|*.*"
        };
        if (file.ShowDialog(this) != true)
            return;

        Camera camera = selectedCamera;
        AnalysisOpenButton.IsEnabled = false;
        try
        {
            string path = Path.GetFullPath(file.FileName);
            Status.Text = "분석 확인";
            var runs = await Task.Run(() => analysisReader.ListRuns(path));
            if (windowClosed)
                return;
            if (runs.Length == 0)
            {
                Status.Text = "분석 없음";
                MessageBox.Show(this, "DB에 연결할 CPU 분석 실행이 없습니다.", "분석 없음", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            var dialog = new AnalysisRunDialog(runs) { Owner = this };
            if (dialog.ShowDialog() != true)
            {
                Status.Text = "준비";
                return;
            }

            var video = project.AttachAnalysis(path, dialog.Run, camera);
            SelectCamera(project.Cameras[video.CameraId - 1]);
            Detections.IsEnabled = Score.IsEnabled = PlayButton.IsEnabled = true;
            SetupCalendar();
            var source = video.Source;
            var anchor = new FrameReference(source.MediaId, source.StreamIndex, source.StartPts!.Value, source.TimeBase);
            SetPosition(project.OriginalTime(anchor));
            RefreshDay();
            Status.Text = "분석 연결";
            Status.ToolTip = path;
        }
        catch (Exception ex) when (AnalysisReader.IsReadError(ex))
        {
            Status.Text = "분석 오류";
            if (!windowClosed)
                MessageBox.Show(this, ErrorText.Describe(ex), "분석 오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally { AnalysisOpenButton.IsEnabled = true; }
    }

    private async void RequestAnalysisRefresh()
    {
        if (realProject is not { HasAnalysis: true } project || readingAnalysis || windowClosed || !IsLoaded)
            return;

        readingAnalysis = true;
        var requestedDay = day;
        int revision = project.Revision;
        try
        {
            var requests = project.AnalysisRequests(requestedDay);
            var snapshot = await Task.Run(() => analysisReader.Read(requestedDay, requests));
            if (windowClosed || day != requestedDay || project.Revision != revision)
                return;
            UpdateDeviceJobs(snapshot.Jobs);
            if (analysisRevision == revision && previousAnalysis is { } previous && previous.Day == snapshot.Day &&
                previous.Error == snapshot.Error && previous.Events.SequenceEqual(snapshot.Events) &&
                previous.States.SequenceEqual(snapshot.States) && previous.Sources.SequenceEqual(snapshot.Sources) &&
                previous.Features.SequenceEqual(snapshot.Features))
                return;
            analysisRevision = revision;
            previousAnalysis = snapshot;
            project.UseAnalysis(snapshot);
            detectionBatch = null;
            failedDetectionQuery = null;
            if (snapshot.Error is { } error)
            {
                Status.Text = "분석 오류";
                Status.ToolTip = ErrorText.Describe(error, "분석 결과를 읽지 못했습니다. 결과 열기에서 DB 연결을 확인하세요.");
            }
            else if (Status.Text == "분석 오류")
            {
                Status.Text = "분석 연결";
                Status.ToolTip = null;
            }
            RefreshScope();
        }
        catch (Exception ex) when (AnalysisReader.IsReadError(ex))
        {
            Status.Text = "분석 오류";
            Status.ToolTip = ErrorText.Describe(ex);
        }
        finally
        {
            readingAnalysis = false;
            if (!windowClosed && (day != requestedDay || project.Revision != revision))
                RequestAnalysisRefresh();
        }
    }

    private void UpdateDeviceJobs(DeviceJob[] jobs)
    {
        long now = Stopwatch.GetTimestamp();
        var updated = new Dictionary<Guid, DeviceSample>();
        var rows = new List<DeviceJobRow>();
        foreach (var job in jobs)
        {
            if (job.CanClearHistory && realProject!.IsJobHistoryCleared(job))
                continue;
            double? rate = null;
            if (deviceSamples.TryGetValue(job.Id, out var previous))
            {
                double seconds = Stopwatch.GetElapsedTime(previous.Timestamp, now).TotalSeconds;
                double completed = (job.Completed - previous.Completed).TotalSeconds;
                rate = completed > 0 && seconds > 0 ? completed / seconds : previous.Rate;
            }
            updated[job.Id] = new DeviceSample(now, job.Completed, rate);
            rows.Add(new DeviceJobRow(job, rate));
        }
        deviceSamples = updated;
        var selected = preferJobSelection ?? (RealJobList.SelectedItem as DeviceJobRow)?.Job.Id;
        if (RealJobList.ItemsSource is not IReadOnlyList<DeviceJobRow> previousRows || !previousRows.SequenceEqual(rows))
        {
            RealJobList.ItemsSource = rows;
            RealJobList.SelectedItem = rows.FirstOrDefault(item => item.Job.Id == selected) ?? rows.FirstOrDefault();
        }
        if (preferJobSelection == (RealJobList.SelectedItem as DeviceJobRow)?.Job.Id)
            preferJobSelection = null;
        RealJobEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        RefreshStartGuide();
        UpdateOverallProgress(rows.Select(row => (row.Job, row.Rate)).ToArray());
        RefreshRealJobButtons();
    }

    private sealed record DeviceSample(long Timestamp, TimeSpan Completed, double? Rate);

    private sealed record DeviceJobRow(DeviceJob Job, double? Rate)
    {
        private string State => Job.PauseRequested ? "정지 대기" : Job.DetailPaused && Job.State == VTag.Storage.JobState.Completed
            ? "상세 정지" : Job.State switch
        {
            VTag.Storage.JobState.Running => "처리 중",
            VTag.Storage.JobState.Paused => "일시정지",
            VTag.Storage.JobState.WaitingForInput => "입력 대기",
            VTag.Storage.JobState.Completed => "완료",
            VTag.Storage.JobState.CompletedWithGaps => "누락 포함",
            VTag.Storage.JobState.Failed => "실패",
            _ => "대기"
        };
        public string Title => $"{Job.Camera}  {State}  P{Job.Priority}";
        public string VideoName => System.IO.Path.GetFileName(Job.VideoPath);
        public string Device => Job.LatestDevice is { } device
            ? device.AdapterIndex is int index ? $"{device.Provider} [{index}] {device.Name}" : device.Name
            : Job.Assignment;
        public double Percent => Job.Target <= TimeSpan.Zero ? 0 : 100d * Job.Completed.Ticks / Job.Target.Ticks;
        public string Progress => $"{Percent:0.#}%  {Duration(Job.Completed)}/{Duration(Job.Target)}" +
            (Rate is double rate ? $"  {rate:0.#}×" : "");
        public string Detail => $"{Title}\n배정 {Job.Assignment}\n최근 완료 {Device}\n{Progress}\n상세 남음 {Job.PendingDetails}" +
            (Job.Reason is null ? "" : $"\n{ErrorText.Describe(Job.Reason)}");

        private static string Duration(TimeSpan time) => $"{(long)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}";
    }

    private async void RefreshDetections(CameraTile tile)
    {
        if (tile.CurrentReference is not { } frame || realProject is not { } project)
        {
            ObjectCounts.Text = tile.PlaybackStatus;
            return;
        }
        if (analysisRevision != project.Revision || previousAnalysis?.Day != day ||
            previousAnalysis.Sources.FirstOrDefault(item => item.Stream.MediaId == frame.MediaId &&
                item.Stream.StreamIndex == frame.StreamIndex) is not { } source ||
            !previousAnalysis.States.Any(state => state.Stream == source.Stream && state.State == AnalysisState.Completed &&
                state.Range.Contains(project.OriginalTime(frame))))
        {
            tile.SetDetections(null, []);
            ObjectCounts.Text = "집계 없음";
            return;
        }

        DateTimeOffset time = project.RecordedTime(frame) + source.RecordedToStored;
        const long window = TimeSpan.TicksPerSecond * 2;
        var start = new DateTimeOffset(time.UtcTicks / window * window, TimeSpan.Zero);
        var query = new DetectionQuery(source, new TimeRange(start, start.AddTicks(window)));
        if (detectionBatch is { } cached && cached.Query == query)
        {
            var boxes = cached.BoxesAt(frame).Where(item => item.Score >= MinScore / 100d).ToArray();
            tile.SetDetections(frame, boxes);
            int people = boxes.Count(item => item.Kind == "사람");
            ObjectCounts.Text = boxes.Length == 0 ? "표시 없음" : $"사람 {people}명 / 차량 {boxes.Length - people}대";
            return;
        }
        ObjectCounts.Text = "집계 대기";
        if (readingDetections || failedDetectionQuery == query)
            return;

        var snapshot = previousAnalysis;
        readingDetections = true;
        try
        {
            var batch = await Task.Run(() => analysisReader.ReadDetections(query));
            if (!windowClosed && previousAnalysis == snapshot)
                detectionBatch = batch;
        }
        catch (Exception ex) when (AnalysisReader.IsReadError(ex))
        {
            failedDetectionQuery = query;
            Status.Text = "분석 오류";
            Status.ToolTip = ErrorText.Describe(ex);
        }
        finally
        {
            readingDetections = false;
        }
        if (!windowClosed && cameraTiles.FirstOrDefault(item => item.Camera == selectedCamera) is { } selected)
            RefreshDetections(selected);
    }
}
