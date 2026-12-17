using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using VTag.Media;
using VTag.Storage;
using VTag.Worker;
using State = VTag.Storage.JobState;

namespace VTag.Desktop;

public partial class MainWindow
{
    private bool submittingJob;
    private Guid? preferJobSelection;
    private readonly HashSet<string> activeBasicWorkers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> requestedBasicWorkers = new(StringComparer.OrdinalIgnoreCase);

    private async void StartBatchAnalysis(object sender, RoutedEventArgs e) => await OpenAnalysisJobAsync(allCameras: true);

    private async Task OpenAnalysisJobAsync(bool allCameras = false)
    {
        if (realProject is not { } project || submittingJob)
            return;
        var videos = project.VideosFor(allCameras ? null : selectedCamera);
        if (videos.Length == 0)
            return;
        SetPlaying(false);
        var range = allCameras ? project.Range : null;
        var end = range?.End ?? viewEnd;
        long remainder = end.Ticks % TimeSpan.TicksPerMillisecond;
        if (range is not null && remainder != 0)
            end = end.AddTicks(TimeSpan.TicksPerMillisecond - remainder);
        var dialog = new AnalysisJobDialog(videos, range?.Start ?? viewStart, end, project.PlanBatch,
            allCameras ? null : selectedCamera.Id)
        {
            Owner = this
        };
        if (dialog.ShowDialog() != true || dialog.Selections.Length == 0)
            return;
        if (!ConfirmDiskSpace(project.DefaultAnalysisDatabase, "분석"))
            return;

        submittingJob = true;
        AnalysisButton.IsEnabled = BatchAnalysisButton.IsEnabled = false;
        try
        {
            var databases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var failures = new List<string>();
            int added = 0;
            var selections = dialog.Selections.Select(selection => selection with
            {
                Tracking = project.TrackingFor(selection.Video), ClockVersion = project.ClockVersion
            }).ToArray();
            foreach (var selection in selections)
            {
                try
                {
                    var database = await EnqueueAnalysisAsync(selection, deferStart: true);
                    if (selection.StartNow)
                        databases.Add(database);
                    added++;
                }
                catch (Exception error) when (AnalysisReader.IsReadError(error) || error is Microsoft.ML.OnnxRuntime.OnnxRuntimeException
                    or InvalidDataException or OverflowException)
                {
                    failures.Add($"{AnalysisJobDialog.CameraLabel(selection.Video.CameraId)} · {Path.GetFileName(selection.Video.Source.Path)}: {ErrorText.Summary(error)}");
                }
            }
            foreach (var database in databases)
                StartBasicWorker(database);
            if (!windowClosed)
            {
                if (failures.Count > 0)
                    ShowJobError(new InvalidOperationException($"{added:N0}건 등록, {failures.Count:N0}건 실패\n{string.Join("\n", failures)}"));
                else
                    Status.Text = $"작업 {added:N0}건 등록";
            }
        }
        finally
        {
            submittingJob = false;
            RefreshJobAvailability();
        }
    }

    private async Task<string> EnqueueAnalysisAsync(AnalysisJobSelection selection, bool showJob = true, bool deferStart = false)
    {
        var project = realProject ?? throw new InvalidOperationException("실제 프로젝트가 필요합니다.");
        var linked = project.AnalysisFor(selection.Video);
        string database = linked?.Path ?? project.DefaultAnalysisDatabase;
        var plan = selection.Plan is { } planned ? (planned.Bounds, planned.Cuts, planned.Exclusions) :
            project.PlanJob(selection.Video, selection.Range, selection.Exclusions);
        var request = new CpuAnalysisRequest(selection.Video.Source.Path, selection.Model,
            selection.Video.CameraId.ToString(CultureInfo.InvariantCulture), selection.Video.Start,
            plan.Bounds, Path.GetFileNameWithoutExtension(selection.Model))
        {
            StreamIndex = selection.Video.Source.StreamIndex,
            ClockVersion = selection.ClockVersion ?? project.ClockVersion,
            ExcludedRanges = plan.Cuts,
            ModelWidth = selection.Width,
            ModelHeight = selection.Height,
            Priority = selection.Priority,
            DetailMode = selection.Detail,
            SegmentDuration = TimeSpan.FromSeconds(30),
            Motion = selection.Motion,
            TileColumns = selection.TileGrid,
            TileRows = selection.TileGrid,
            Tracking = selection.Tracking ?? project.TrackingFor(selection.Video)
        };
        var job = await Task.Run(async () =>
        {
            var input = request;
            if (linked is not null)
            {
                var previous = ProjectStore.OpenReadOnly(database).GetJobs().SingleOrDefault(item => item.JobId == linked.JobId)
                    ?? throw new InvalidOperationException("연결된 DB에서 기존 분석 작업을 찾을 수 없습니다.");
                input = request with { CameraId = previous.Options.CameraId };
            }
            var prepared = await CpuAnalysisJob.CreateAsync(new FfmpegVideoMedia(), input).ConfigureAwait(false);
            if (prepared.Segments[0].Stream != selection.Video.ToRecording().Stream)
                throw new InvalidOperationException("등록한 영상이 변경되었습니다. 영상을 다시 등록하세요.");
            prepared = prepared with { Options = prepared.Options with { ExcludedRanges = plan.Exclusions } };
            new ProjectStore(database).Enqueue(prepared);
            return prepared;
        });
        try { project.AttachSubmittedJob(database, job); }
        catch (Exception error) when (AnalysisReader.IsReadError(error))
        {
            throw new IOException($"작업 {job.JobId}을 {database}에 등록했지만 화면 연결을 저장하지 못했습니다. 결과 열기에서 연결하세요.", error);
        }
        if (!windowClosed)
        {
            if (showJob)
            {
                RestoreFeedSidebar();
                preferJobSelection = job.JobId;
                JobsTab.IsSelected = true;
                Status.Text = "작업 1건 등록";
            }
            Detections.IsEnabled = Score.IsEnabled = true;
            RequestAnalysisRefresh();
            if (selection.StartNow && !deferStart)
                StartBasicWorker(database, reportDialog: showJob);
        }
        return database;
    }

    private void RefreshJobAvailability()
    {
        if (realProject is { } project)
        {
            AnalysisButton.IsEnabled = !submittingJob && project.HasRecording(selectedCamera);
            BatchAnalysisButton.IsEnabled = !submittingJob && project.Range is not null;
            RefreshStartGuide();
        }
    }

    private void SelectRealJob(object sender, SelectionChangedEventArgs e) => RefreshRealJobButtons();

    private void RefreshRealJobButtons()
    {
        if (realProject is null || RealJobToggle is null)
            return;
        var job = (RealJobList.SelectedItem as DeviceJobRow)?.Job;
        bool resume = job is { DetailPaused: true } or { PauseRequested: true } or { State: State.Paused or State.WaitingForInput };
        bool control = job is not null && (resume || job.State is State.Running or State.Queued || job.PendingDetails > 0);
        string description = resume ? "선택 작업의 기본·상세 분석을 재개"
            : "현재 구간 또는 객체 저장 뒤 기본·상세 분석을 일시정지";
        IconContent.SetIcon(RealJobToggle, resume ? "PlayIcon" : "PauseIcon", resume ? "재개" : "일시정지", description);
        SetToolbarJobAction(resume, description);
        RealJobToggle.IsEnabled = ToolbarJob.IsEnabled = RealPriorityUp.IsEnabled = RealPriorityDown.IsEnabled = control;
        RealJobRun.IsEnabled = job is { DetailPaused: false } &&
            (job.State == State.Queued || job.State != State.Paused && job.PendingDetails > 0);
        ClearRealHistory.IsEnabled = RealJobList.Items.Cast<DeviceJobRow>().Any(row => row.Job.CanClearHistory);
    }

    private void ClearJobHistory(object sender, RoutedEventArgs e)
    {
        int count = realProject is not null
            ? RealJobList.Items.Cast<DeviceJobRow>().Count(row => row.Job.CanClearHistory)
            : jobs.Jobs.Count(job => job.State == JobState.Done);
        var confirm = new ConfirmDialog("기록 정리",
            $"완료·실패한 작업 {count:N0}건을 목록에서 제거합니다. 분석 결과와 원본 영상은 그대로 남지만 목록은 되돌릴 수 없습니다.",
            "정리") { Owner = this };
        if (confirm.ShowDialog() != true)
            return;
        RunProjectChange(() =>
        {
            if (realProject is { } project)
            {
                var displayed = RealJobList.Items.Cast<DeviceJobRow>().Select(row => row.Job).ToArray();
                project.ClearJobHistory(displayed);
                UpdateDeviceJobs(displayed);
            }
            else
            {
                jobs.ClearCompletedJobs();
                RefreshJobs();
            }
            Status.ToolTip = null;
            Status.Text = $"기록 {count:N0}건 정리";
        });
    }

    private void RunRealJob(object sender, RoutedEventArgs e)
    {
        if (RealJobList.SelectedItem is DeviceJobRow row)
            StartBasicWorker(row.Job.Database);
    }

    private async void ChangeRealJob(object sender, RoutedEventArgs e)
    {
        if (RealJobList.SelectedItem is not DeviceJobRow row)
            return;
        var job = row.Job;
        bool resume = job.DetailPaused || job.PauseRequested || job.State is State.Paused or State.WaitingForInput;
        int? delta = sender == RealPriorityUp ? 1 : sender == RealPriorityDown ? -1 : null;
        try
        {
            bool changed = await Task.Run(() =>
            {
                var store = new ProjectStore(job.Database);
                return delta is int step ? store.AdjustPriority(job.Id, step)
                    : resume ? store.Resume(job.Id) : store.Pause(job.Id);
            });
            if (windowClosed)
                return;
            if (changed && delta is null && resume)
                StartBasicWorker(job.Database);
            RequestAnalysisRefresh();
        }
        catch (Exception error) when (AnalysisReader.IsReadError(error))
        {
            ShowJobError(error);
        }
    }

    private async void StartBasicWorker(string database, bool reportDialog = true)
    {
        requestedBasicWorkers.Add(database);
        if (!activeBasicWorkers.Add(database))
            return;
        try
        {
            while (!windowClosed && requestedBasicWorkers.Remove(database))
            {
                var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "VTag.Worker.exe"))
                {
                    CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true
                };
                info.ArgumentList.Add("run");
                info.ArgumentList.Add(database);
                using var process = Process.Start(info) ?? throw new InvalidOperationException("분석 워커를 시작할 수 없습니다.");
                string error = await process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync();
                if (process.ExitCode == 3)
                {
                    bool pending = await Task.Run(() => ProjectStore.OpenReadOnly(database).GetJobs().Any(job =>
                        job.State == State.Queued || (!job.DetailPaused && !job.PauseRequested &&
                            job.State != State.Paused && job.PendingDetails > 0)));
                    if (pending)
                    {
                        requestedBasicWorkers.Add(database);
                        await Task.Delay(500);
                    }
                }
                else if (process.ExitCode != 0)
                    throw new IOException(string.IsNullOrWhiteSpace(error) ? "분석 워커가 종료되었습니다." : error.Trim());
                RequestAnalysisRefresh();
            }
        }
        catch (Exception error) when (AnalysisReader.IsReadError(error) || error is Win32Exception)
        {
            ShowJobError(error, reportDialog);
        }
        finally
        {
            activeBasicWorkers.Remove(database);
            requestedBasicWorkers.Remove(database);
        }
    }

    /// <summary>Asks before starting work on a drive with less than <see cref="DiskSpace.StartMinimum"/> free.</summary>
    private bool ConfirmDiskSpace(string path, string work)
    {
        if (DiskSpace.Free(path) is not long free || free >= DiskSpace.StartMinimum)
            return true;
        string target = work + ((work[^1] - '가') % 28 == 0 ? "를" : "을");
        AppLog.Warning($"Low disk space before {work}: {DiskSpace.Format(free)} free at {Path.GetPathRoot(Path.GetFullPath(path))}");
        var confirm = new ConfirmDialog("공간 부족",
            $"{Path.GetPathRoot(Path.GetFullPath(path))} 드라이브의 여유 공간이 {DiskSpace.Format(free)}입니다. " +
            $"{work} 중 {DiskSpace.Format(DiskSpace.RunMinimum)} 아래로 내려가면 {target} 멈춥니다. " +
            $"캡처 관리에서 오래된 캡처를 지우거나 다른 드라이브를 쓰는 것이 좋습니다. 그래도 {target} 시작할까요?",
            "계속") { Owner = this };
        return confirm.ShowDialog() == true;
    }

    private void ShowJobError(Exception error, bool reportDialog = true)
    {
        AppLog.Error("Analysis job error", error);
        if (!windowClosed)
        {
            Status.Text = "분석 오류";
            Status.ToolTip = ErrorText.Describe(error);
            if (reportDialog)
                MessageBox.Show(this, ErrorText.Describe(error), "분석 오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
