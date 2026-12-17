using System.IO;
using System.Windows;
using System.Windows.Threading;
using VTag.Media;
using VTag.Storage;

namespace VTag.Desktop;

/// <summary>Capture retention: expired captures are disposed of when the project opens and every hour after.</summary>
public partial class MainWindow
{
    private DispatcherTimer? retentionTimer;
    private bool purgingCaptures;

    private void StartCaptureRetention()
    {
        _ = ApplyCaptureRetentionAsync();
        retentionTimer = new DispatcherTimer { Interval = TimeSpan.FromHours(1) };
        retentionTimer.Tick += async (_, _) => await ApplyCaptureRetentionAsync();
        retentionTimer.Start();
    }

    private async Task ApplyCaptureRetentionAsync()
    {
        if (realProject is not { CaptureRetentionDays: int days } project || purgingCaptures || windowClosed)
            return;
        purgingCaptures = true;
        try
        {
            var cutoff = DateTimeOffset.UtcNow.AddDays(-days);
            var databases = project.AnalysisDatabases;
            var result = await Task.Run(() => PurgeCaptures(databases, cutoff, $"보관 기간 {days}일"));
            if (result.Files > 0 && !windowClosed)
            {
                Status.Text = $"캡처 {result.Files:N0}장 파기";
                Status.ToolTip = $"보관 기간 {days}일이 지난 캡처 {result.Files:N0}장({DiskSpace.Format(result.Bytes)})을 지웠습니다. " +
                    "탐지 기록과 원본 영상은 그대로 있습니다.";
            }
        }
        catch (Exception error) when (AnalysisReader.IsReadError(error))
        {
            AppLog.Error("Capture retention failed", error);
            if (!windowClosed)
            {
                Status.Text = "파기 오류";
                Status.ToolTip = ErrorText.Describe(error);
            }
        }
        finally
        {
            purgingCaptures = false;
        }
    }

    /// <summary>Purges every database; the purge record in each database and the app log keep the disposal history.</summary>
    internal static CapturePurgeResult PurgeCaptures(IEnumerable<string> databases, DateTimeOffset? cutoff, string reason)
    {
        int files = 0;
        long bytes = 0;
        foreach (var database in databases)
        {
            var store = new ProjectStore(database);
            if (cutoff is { } before && store.GetCaptureUsage(before).Files == 0)
                continue;
            var result = store.PurgeCaptures(cutoff, reason);
            files += result.Files;
            bytes += result.Bytes;
            AppLog.Info($"Captures purged: {result.Files} files, {result.Bytes} bytes, reason={reason}, " +
                $"cutoff={cutoff?.ToString("O") ?? "all"}, db={Path.GetFileName(database)}");
        }
        return new CapturePurgeResult(files, bytes);
    }

    private void OpenCaptureRetention()
    {
        if (realProject is not { } project)
            return;
        var dialog = new CaptureRetentionDialog(project) { Owner = this };
        dialog.ShowDialog();
        if (dialog.Result is { } result)
        {
            Status.Text = result.Text;
            Status.ToolTip = result.Detail;
        }
    }
}
