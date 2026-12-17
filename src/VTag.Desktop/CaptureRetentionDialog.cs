using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using VTag.Media;
using VTag.Storage;

namespace VTag.Desktop;

/// <summary>
/// Retention period and disposal of capture images. Captures are counted by recorded time, so a period follows
/// the footage, not the day the analysis ran. Detection records and original video are kept.
/// </summary>
internal sealed class CaptureRetentionDialog : InputDialog
{
    private sealed record PeriodChoice(string Label, int? Days);

    private static readonly PeriodChoice[] Periods =
    [
        new("제한 없음", null), new("7일", 7), new("14일", 14), new("30일", 30),
        new("60일", 60), new("90일", 90), new("180일", 180), new("1년", 365)
    ];

    private readonly RecordingProject project;
    private readonly TextBlock usage = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
    private readonly ComboBox period = new() { DisplayMemberPath = nameof(PeriodChoice.Label) };
    private readonly ListBox history = new() { MaxHeight = 96, Focusable = true };
    private readonly Button purgeAll = new() { Content = "전체 파기", HorizontalAlignment = HorizontalAlignment.Left,
        MinWidth = 62, Margin = new Thickness(0, 0, 0, 8) };

    internal (string Text, string Detail)? Result { get; private set; }

    internal CaptureRetentionDialog(RecordingProject project) : base("캡처 관리", confirmLabel: "저장")
    {
        this.project = project;
        Width = 400;
        var current = project.CaptureRetentionDays;
        period.ItemsSource = current is int days && Periods.All(item => item.Days != days)
            ? Periods.Append(new PeriodChoice($"{days}일", days)).ToArray() : Periods;
        period.SelectedItem = ((PeriodChoice[])period.ItemsSource).First(item => item.Days == current);
        period.ToolTip = "촬영 시각부터 이 기간이 지난 캡처를 앱을 열 때와 1시간마다 지웁니다. " +
            "탐지 기록과 원본 영상은 남습니다. 기간은 운영 기관의 영상정보 보관 기준에 맞춰 정하세요.";
        purgeAll.ToolTip = "이 프로젝트의 캡처를 모두 지웁니다. 원본 영상과 탐지 기록은 남고, 지운 캡처는 되돌릴 수 없습니다.";
        AutomationProperties.SetName(purgeAll, "캡처 전체 파기");
        history.ToolTip = "파기한 일시, 기준과 장수입니다. 기록은 분석 DB에 남습니다.";
        AutomationProperties.SetAutomationId(usage, "CaptureUsage");
        AutomationProperties.SetAutomationId(period, "CaptureRetention");
        AutomationProperties.SetAutomationId(history, "CapturePurges");
        AutomationProperties.SetLiveSetting(usage, AutomationLiveSetting.Polite);

        Fields.Children.Add(usage);
        AddField("보관 기간", period);
        Fields.Children.Add(purgeAll);
        AddField("파기 기록", history);
        purgeAll.Click += (_, _) => PurgeAll();
        Loaded += (_, _) =>
        {
            Refresh();
            period.Focus();
        };
    }

    internal int? SelectedDays => (period.SelectedItem as PeriodChoice)?.Days;

    private void Refresh()
    {
        try
        {
            var stores = project.AnalysisDatabases.Select(path => new ProjectStore(path)).ToArray();
            var totals = stores.Select(store => store.GetCaptureUsage()).ToArray();
            int files = totals.Sum(item => item.Files);
            long bytes = totals.Sum(item => item.Bytes);
            var oldest = totals.Where(item => item.Oldest is not null).Select(item => item.Oldest!.Value)
                .DefaultIfEmpty().Min();
            usage.Text = files == 0 ? "저장된 캡처 없음"
                : $"캡처 {files:N0}장 · {DiskSpace.Format(bytes)}\n가장 오래된 촬영 {oldest.ToOffset(RecordingProject.Offset):yyyy-MM-dd}";
            purgeAll.IsEnabled = files > 0;
            history.ItemsSource = stores.SelectMany(store => store.GetCapturePurges())
                .OrderByDescending(item => item.PurgedAt).Take(20)
                .Select(item => $"{item.PurgedAt.ToOffset(RecordingProject.Offset):yyyy-MM-dd HH:mm} · {item.Reason} · {item.Files:N0}장")
                .DefaultIfEmpty("기록 없음").ToArray();
        }
        catch (Exception error) when (AnalysisReader.IsReadError(error))
        {
            AppLog.Error("Capture usage could not be read", error);
            usage.Text = ErrorText.Describe(error);
            purgeAll.IsEnabled = false;
        }
    }

    private void PurgeAll()
    {
        var confirm = new ConfirmDialog("전체 파기",
            "이 프로젝트의 캡처를 모두 지웁니다. 원본 영상과 탐지 기록은 남지만 지운 캡처는 되돌릴 수 없습니다.", "파기")
        { Owner = this };
        if (confirm.ShowDialog() != true)
            return;
        Purge(null, "전체 파기");
    }

    private void Purge(DateTimeOffset? cutoff, string reason)
    {
        var cursor = Mouse.OverrideCursor;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            var result = MainWindow.PurgeCaptures(project.AnalysisDatabases, cutoff, reason);
            Result = ($"캡처 {result.Files:N0}장 파기",
                $"{reason}: 캡처 {result.Files:N0}장({DiskSpace.Format(result.Bytes)})을 지웠습니다. 탐지 기록과 원본 영상은 그대로 있습니다.");
        }
        catch (Exception error) when (AnalysisReader.IsReadError(error))
        {
            AppLog.Error("Capture purge failed", error);
            MessageBox.Show(this, ErrorText.Describe(error), "파기 오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            Mouse.OverrideCursor = cursor;
        }
        Refresh();
    }

    protected override bool Confirm()
    {
        int? days = SelectedDays;
        try
        {
            if (days is int keep)
            {
                var cutoff = DateTimeOffset.UtcNow.AddDays(-keep);
                int expired = project.AnalysisDatabases.Sum(path => new ProjectStore(path).GetCaptureUsage(cutoff).Files);
                if (expired > 0)
                {
                    var confirm = new ConfirmDialog("보관 기간",
                        $"촬영 후 {keep}일이 지난 캡처 {expired:N0}장을 지금 지웁니다. 지운 캡처는 되돌릴 수 없습니다.", "파기")
                    { Owner = this };
                    if (confirm.ShowDialog() != true)
                        return false;
                }
                project.SetCaptureRetention(days);
                if (expired > 0)
                    Purge(cutoff, $"보관 기간 {keep}일");
                else
                    Result ??= ("보관 기간 저장", $"촬영 후 {keep}일이 지난 캡처를 자동으로 지웁니다.");
            }
            else
            {
                project.SetCaptureRetention(null);
                Result ??= ("보관 기간 저장", "캡처를 기간 제한 없이 보관합니다.");
            }
            AppLog.Info($"Capture retention set to {(days is int value ? $"{value} days" : "unlimited")}");
            return true;
        }
        catch (Exception error) when (AnalysisReader.IsReadError(error))
        {
            AppLog.Error("Capture retention could not be saved", error);
            MessageBox.Show(this, ErrorText.Describe(error), "저장 오류", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }
}
