using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using VTag.Storage;

namespace VTag.Desktop;

public partial class MainWindow
{
    private EventReport? currentReport;

    private void SearchEvents(object sender, RoutedEventArgs e)
    {
        if (ready)
            RefreshReport();
    }

    private void RefreshReport()
    {
        Camera? selectedFilter = FilterCamera(EventCameraFilter);
        var range = FilterTime(false);
        var candidates = results.Events(selectedFilter, range.Start, range.End, 30);
        var cameras = new Dictionary<Camera, IReadOnlyList<AnalysisSpan>>();
        foreach (var camera in selectedFilter is null ? playback.Cameras : [selectedFilter])
        {
            var spans = visibleLanes.FirstOrDefault(lane => lane.Camera == camera)?.Progress ?? results.Progress(camera, day);
            if (selectedFilter is not null || spans.Any(span => span.State != AnalysisState.Missing &&
                    span.Start < range.End && span.End > range.Start) || candidates.Any(item => item.Camera == camera))
                cameras.Add(camera, spans);
        }

        var filter = new EventFilter(EventQuery.Text.Trim(), FilterValue(ObjectFilter), FilterValue(ActionFilter),
            FilterValue(DirectionFilter), Enum.Parse<ReviewFilter>(FilterValue(ReviewScope)!), MinScore);
        var report = EventReport.Create(range.Start, range.End, candidates, filter, cameras, realProject?.FlowFeatures(day));
        currentReport = report;
        Timeline.SetData(viewStart, viewEnd, position, visibleLanes, selectedCamera, report);
        RefreshFeedReport();

        var selected = EventList.SelectedItem as TimelineEvent;
        EventList.ItemsSource = report.Events;
        if (selected is not null)
            EventList.SelectedItem = report.Events.FirstOrDefault(item => selected.SameEvent(item));
        // An empty project has nothing to export yet, so the result actions stay out of the way.
        ExportActions.Visibility = realProject is { HasAnalysis: false } && report.Events.Length == 0
            ? Visibility.Collapsed : Visibility.Visible;
        EventCount.Text = $"{report.Events.Length:N0}건 · 점수 {MinScore}% 이상 · {((ComboBoxItem)ReviewScope.SelectedItem).Content}";
        EventCount.ToolTip = $"{selectedFilter?.Name ?? "모든 카메라"}\n{range.Start:yyyy-MM-dd HH:mm} ~ {range.End:HH:mm}  UTC+09:00\n" +
            "최소 점수는 설정 탭, 검토 범위는 필터에서 바꿉니다.";
        EventCsvButton.IsEnabled = report.Events.Length > 0;
        bool hasRecording = cameras.Values.SelectMany(spans => spans).Any(span => span.State != AnalysisState.Missing &&
            span.Start < range.End && range.Start < span.End);
        bool analyzed = report.Buckets.Any(bucket => bucket.Analyzed > TimeSpan.Zero);
        bool registered = (selectedFilter is null ? playback.Cameras : [selectedFilter]).Any(camera => realProject?.HasRecording(camera) ?? true);
        EventEmpty.Text = report.Events.Length > 0 ? "" : !registered ? "영상을 등록하면 이곳에서 이벤트를 확인할 수 있습니다." :
            !hasRecording ? "이 시간대에 녹화 영상이 없습니다." : !analyzed ? "이 시간대에 완료된 분석이 없습니다." :
            "현재 검색 조건에 맞는 이벤트가 없습니다.";
        EventEmpty.Visibility = report.Events.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        FlowCsvButton.IsEnabled = hasRecording;
        FlowCsvButton.ToolTip = !analyzed && hasRecording ? "이 범위의 미집계 시간을 CSV로 저장합니다." :
            "현재 그래프의 집계와 분석·미집계 시간 저장";
        UpdateEventDetails();
    }

    private static string? FilterValue(ComboBox combo) => (combo.SelectedItem as ComboBoxItem)?.Tag as string;

    private void ShowEventDetails(object sender, SelectionChangedEventArgs e) => UpdateEventDetails();

    private void UpdateEventDetails()
    {
        if (!ready)
            return;
        var item = EventList.SelectedItem as TimelineEvent;
        EventDetails.Text = item is null ? "" : item.Evidence is { } evidence
            ? $"{item.Camera.Name}  {(item.RawScore.GetValueOrDefault() * 100).ToString("0.##", CultureInfo.CurrentCulture)}%  " +
              $"{EventLabels.Review(item.Review)}  {EventLabels.Direction(evidence.Direction)}  {item.Note}"
            : item.Note;
        if (item is not null && FeedPanel.Visibility == Visibility.Visible)
        {
            var original = item.Evidence?.RecordedTime ?? (realProject?.RecordedTime(item.Source) ?? playback.OriginalTime(item.Source));
            EventDetails.Text = $"{item.Name}\n보정 {item.Time:HH:mm:ss.fff} · 원본 {original:HH:mm:ss.fff}\n{EventDetails.Text}".TrimEnd();
        }
        FeedTracks?.SelectEvent(item);
        EventJump.IsEnabled = item is not null;
        EventConfirm.IsEnabled = EventExclude.IsEnabled = EventReset.IsEnabled =
            item?.Evidence?.Identity is not null && realProject is not null;
    }

    private void SetEventReview(object sender, RoutedEventArgs e)
    {
        if (realProject is not { } project ||
            EventList.SelectedItem is not TimelineEvent { Evidence.Identity: { } key })
            return;
        var state = ((Button)sender).Tag is string tag ? Enum.Parse<ReviewState>(tag) : (ReviewState?)null;
        RunProjectChange(() =>
        {
            project.ReviewEvent(key, state);
            RefreshReport();
            Status.Text = "검토 저장됨";
        });
    }

    private void ExportReport(object sender, RoutedEventArgs e)
    {
        if (currentReport is not { } report)
            return;
        bool flow = sender == FlowCsvButton;
        var file = new SaveFileDialog
        {
            Filter = "CSV 파일|*.csv", DefaultExt = ".csv", AddExtension = true,
            FileName = $"{day:yyyy-MM-dd}-{(flow ? "집계" : "이벤트")}.csv"
        };
        if (file.ShowDialog(this) != true)
            return;

        RunProjectChange(() =>
        {
            if (flow)
                EventCsv.Save(file.FileName, writer => EventCsv.WriteFlow(writer, report));
            else
                EventCsv.Save(file.FileName, writer => EventCsv.WriteEvents(writer, report, realProject?.ClockVersion ?? "",
                    item => realProject is { } project
                        ? (project.RecordedTime(item.Source), project.GetVideo(item.Source)?.Source.Path ?? "")
                        : (playback.OriginalTime(item.Source), "")));
            Status.Text = "CSV 저장됨";
        });
    }
}
