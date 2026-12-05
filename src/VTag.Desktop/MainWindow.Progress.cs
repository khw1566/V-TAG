using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Shell;
using State = VTag.Storage.JobState;

namespace VTag.Desktop;

/// <summary>Overall analysis progress in the status bar and taskbar, and a notice when a job ends.</summary>
public partial class MainWindow
{
    private HashSet<Guid> activeJobIds = [];

    private void UpdateOverallProgress((DeviceJob Job, double? Rate)[] items)
    {
        var finished = items.Select(item => item.Job)
            .Where(job => activeJobIds.Contains(job.Id) &&
                job.State is State.Completed or State.CompletedWithGaps or State.Failed).ToArray();
        var active = items.Where(item => !item.Job.PauseRequested &&
            item.Job.State is State.Running or State.Queued).ToArray();
        activeJobIds = active.Select(item => item.Job.Id).ToHashSet();
        if (finished.Length > 0)
            AnnounceFinished(finished);

        bool running = active.Any(item => item.Job.State == State.Running);
        OverallPanel.Visibility = active.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        TaskbarItemInfo ??= new TaskbarItemInfo();
        if (active.Length == 0)
        {
            TaskbarItemInfo.ProgressState = TaskbarItemProgressState.None;
            return;
        }
        double target = active.Sum(item => item.Job.Target.TotalSeconds);
        double done = active.Sum(item => item.Job.Completed.TotalSeconds);
        double ratio = target > 0 ? Math.Clamp(done / target, 0, 1) : 0;
        double rate = active.Where(item => item.Job.State == State.Running).Sum(item => item.Rate ?? 0);
        OverallProgress.Value = ratio * 100;
        OverallText.Text = $"{(running ? "분석" : "대기")} {ratio * 100:0}%" +
            (running && rate > 0 ? $" · {Remaining(TimeSpan.FromSeconds((target - done) / rate))}" : "");
        OverallPanel.ToolTip = $"대기·처리 중인 작업 {active.Length:N0}건의 영상 처리 비율입니다. 남은 시간은 최근 처리 속도로 계산한 추정치입니다.";
        TaskbarItemInfo.ProgressState = running ? TaskbarItemProgressState.Normal : TaskbarItemProgressState.Paused;
        TaskbarItemInfo.ProgressValue = ratio;
    }

    private static string Remaining(TimeSpan time) => time.TotalMinutes < 1 ? "1분 미만"
        : time.TotalHours < 1 ? $"{Math.Ceiling(time.TotalMinutes):0}분 남음"
        : $"{(int)time.TotalHours}시간 {time.Minutes}분";

    private void AnnounceFinished(DeviceJob[] jobs)
    {
        int failed = jobs.Count(job => job.State == State.Failed);
        int gaps = jobs.Count(job => job.State == State.CompletedWithGaps);
        int done = jobs.Length - failed;
        Status.Text = failed == 0 ? $"분석 {done:N0}건 완료" : $"완료 {done:N0} 실패 {failed:N0}";
        Status.ToolTip = (gaps > 0 ? $"누락 구간 포함 {gaps:N0}건\n" : "") + string.Join("\n", jobs.Select(job => $"{job.Camera}  {System.IO.Path.GetFileName(job.VideoPath)}" +
            (job.State == State.Failed ? "  실패" : "") + (job.Reason is null ? "" : $"\n{ErrorText.Describe(job.Reason)}")));
        if (!IsActive && new WindowInteropHelper(this).Handle is var handle && handle != IntPtr.Zero)
            FlashWindow(handle, true);
    }

    [DllImport("user32.dll")]
    private static extern bool FlashWindow(IntPtr window, bool invert);
}
