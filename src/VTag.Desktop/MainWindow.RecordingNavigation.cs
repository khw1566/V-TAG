using System.Windows;
using VTag.Timeline;

namespace VTag.Desktop;

public partial class MainWindow
{
    private (int Revision, Camera? Camera)? recordingScope;
    private List<TimeRange> recordingRanges = [];
    private DateTimeOffset? previousRecordingTarget;
    private DateTimeOffset? nextRecordingTarget;
    private TimeRange? currentRecording;

    private void RefreshRecordingNavigation()
    {
        Camera? camera = AllCameras.IsChecked == true ? null : selectedCamera;
        var scope = (realProject?.Revision ?? 0, camera);
        if (recordingScope != scope)
        {
            var ranges = realProject?.RecordingRanges(camera) ??
                (camera is null ? playback.Cameras : [camera]).SelectMany(channel => playback.RecordingDays
                    .SelectMany(date => results.Progress(channel, date))
                    .Where(span => span.State != AnalysisState.Missing)
                    .Select(span => new TimeRange(span.Start, span.End)));
            recordingRanges = [];
            foreach (var range in ranges.OrderBy(range => range.Start))
            {
                if (recordingRanges.Count == 0 || recordingRanges[^1].End < range.Start)
                    recordingRanges.Add(range);
                else if (recordingRanges[^1].End < range.End)
                    recordingRanges[^1] = new TimeRange(recordingRanges[^1].Start, range.End);
            }
            recordingScope = scope;
        }

        previousRecordingTarget = recordingRanges.LastOrDefault(range => range.Start < position)?.Start;
        nextRecordingTarget = recordingRanges.FirstOrDefault(range => range.Start > position)?.Start;
        PreviousRecording.IsEnabled = previousRecordingTarget.HasValue;
        NextRecording.IsEnabled = nextRecordingTarget.HasValue;
        currentRecording = realProject is { } project ? project.Locate(selectedCamera, position)?.Segment.ProjectRange :
            recordingRanges.FirstOrDefault(range => range.Start <= position && position < range.End);
        static DateTimeOffset Local(DateTimeOffset time) => time.ToOffset(RecordingProject.Offset);
        var rangeLabel = currentRecording is { } current
            ? $"현재 녹화  {Local(current.Start):HH:mm:ss.fff} ~ {Local(current.End):HH:mm:ss.fff}" : "";
        if (CurrentRecordingRange.Text != rangeLabel)
        {
            CurrentRecordingRange.Text = rangeLabel;
            CurrentRecordingRange.ToolTip = currentRecording is { } full
                ? $"{Local(full.Start):yyyy-MM-dd HH:mm:ss.fff} ~ {Local(full.End):yyyy-MM-dd HH:mm:ss.fff}" : null;
        }
        CurrentRecordingRange.Visibility = currentRecording is null ? Visibility.Collapsed : Visibility.Visible;
        FitRecording.IsEnabled = currentRecording is not null;
    }

    private void FitCurrentRecording(object sender, RoutedEventArgs e)
    {
        if (currentRecording?.Intersect(new TimeRange(DayStart, DayEnd)) is not { } range)
            return;
        var width = range.Duration < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : range.Duration;
        SetViewport(range.Start, width);
        RefreshScope();
    }

    private void MoveRecording(object sender, RoutedEventArgs e)
    {
        var target = sender == PreviousRecording ? previousRecordingTarget : nextRecordingTarget;
        if (target is not { } time)
            return;

        SetPlaying(false);
        if (AllCameras.IsChecked == true)
        {
            var date = DateOnly.FromDateTime(time.ToOffset(RecordingProject.Offset).DateTime);
            bool HasRecording(Camera camera) => realProject is { } project
                ? project.Locate(camera, time) is not null
                : results.Progress(camera, date).Any(span =>
                    span.State != AnalysisState.Missing && span.Start <= time && time < span.End);
            if (!HasRecording(selectedCamera) && playback.Cameras.FirstOrDefault(HasRecording) is { } source)
                SelectCamera(source);
        }
        SetPosition(time);
    }
}
