using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.Win32;
using VTag.Storage;

namespace VTag.Desktop;

public partial class MainWindow
{
    private DetailQuery detailQuery = new(null, null);
    private bool readingDetails;
    private bool queueingDetails;
    private bool invalidDetailQuery;
    private int detailRevision;
    private DetailCard[] displayedDetailCards = [];
    private string? activeDetailDatabase;
    private readonly HashSet<string> queuedDetailDatabases = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> detailErrors = new(StringComparer.OrdinalIgnoreCase);

    private void DetailSelected(object sender, SelectionChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, sender))
            RequestDetailRefresh();
    }

    private async void SearchDetails(object sender, RoutedEventArgs e)
    {
        if (!DetailQuery.TryParse(DetailText.Text, out var query))
        {
            invalidDetailQuery = true;
            detailRevision++;
            DetailSummary.Text = "검색어 확인";
            DetailSummary.ToolTip = "예: 빨간색 오토바이, 파란색 자동차. 색상 또는 차종만 입력할 수도 있습니다.";
            return;
        }
        invalidDetailQuery = false;
        detailQuery = query;
        DetailScopeChanged(sender, e);
        await QueueVehicleDetailsAsync();
    }

    private void DetailScopeChanged(object sender, RoutedEventArgs e)
    {
        if (!ready)
            return;
        detailRevision++;
        RequestDetailRefresh();
    }

    private async void StartVehicleDetails(object sender, RoutedEventArgs e) => await QueueVehicleDetailsAsync();

    private async Task QueueVehicleDetailsAsync()
    {
        if (queueingDetails || realProject is not { HasAnalysis: true } project ||
            FilterValue(DetailObjectFilter) == "Person")
            return;
        var time = FilterTime(true);
        var candidates = project.DetailCandidates(FilterCamera(DetailCameraFilter), time.Start, time.End, MinScore, "Vehicle");
        if (candidates.Length == 0)
            return;

        queueingDetails = true;
        DetailStartButton.IsEnabled = false;
        try
        {
            var databases = await Task.Run(() => QueueDetails(candidates));
            if (windowClosed)
                return;
            foreach (var database in databases)
            {
                detailErrors.Remove(database);
                StartDetailProcess(database);
            }
            Status.ToolTip = null;
            Status.Text = databases.Length == 0 ? "상세 확인" : "상세 등록";
        }
        catch (Exception error) when (AnalysisReader.IsReadError(error))
        {
            Status.Text = "상세 오류";
            Status.ToolTip = ErrorText.Describe(error);
        }
        finally
        {
            queueingDetails = false;
            detailRevision++;
            if (!windowClosed)
                RequestDetailRefresh();
        }
    }

    private async void RequestDetailRefresh()
    {
        if (!ready || !DetailTab.IsSelected || windowClosed)
            return;
        if (realProject is not { HasAnalysis: true } project)
        {
            DetailStartButton.IsEnabled = false;
            displayedDetailCards = [];
            DetailList.ItemsSource = null;
            DetailSummary.Text = "분석 연결";
            DetailSummary.ToolTip = "결과 열기에서 캡처가 있는 분석 실행을 연결하세요.";
            return;
        }

        var scope = Scope();
        var candidates = project.DetailCandidates(scope.Camera, scope.Start, scope.End, scope.Score, scope.Kind);
        DetailStartButton.IsEnabled = !queueingDetails && candidates.Any(item => !item.IsPerson);
        if (readingDetails || invalidDetailQuery)
            return;
        bool mismatches = DetailMismatches.IsChecked == true;
        var query = detailQuery;
        readingDetails = true;
        try
        {
            var (cards, pendingDatabases) = await Task.Run(() => ReadDetails(candidates, query));
            if (windowClosed || scope != Scope())
                return;
            var displayed = cards.Where(card => mismatches || card.Match != DetailMatch.Mismatch).ToArray();
            if (!displayedDetailCards.SequenceEqual(displayed) || DetailList.ItemsSource is null)
            {
                var selected = (DetailList.SelectedItem as DetailCard)?.Candidate;
                displayedDetailCards = displayed;
                var groups = new ListCollectionView(displayed);
                groups.GroupDescriptions.Add(new PropertyGroupDescription(nameof(DetailCard.Group)));
                DetailList.ItemsSource = groups;
                if (selected is not null)
                    DetailList.SelectedItem = displayed.FirstOrDefault(item => item.Candidate == selected);
            }
            var vehicles = cards.Where(card => !card.Candidate.IsPerson).ToArray();
            DetailSummary.Text = $"사람 {cards.Length - vehicles.Length:N0}  차량 {vehicles.Count(card => card.Detail.Result is not null):N0}/{vehicles.Length:N0}";
            DetailSummary.ToolTip = cards.FirstOrDefault(item => item.Detail.Error is not null)?.Detail.Error
                ?? $"{scope.Camera?.Name ?? "모든 카메라"}  {scope.Start:HH:mm:ss} ~ {scope.End:HH:mm:ss}\n" +
                   $"차량 분석 완료 {vehicles.Count(card => card.Detail.Result is not null):N0}건, 검색 일치 {vehicles.Count(card => card.Match == DetailMatch.Match):N0}건";
            foreach (string database in pendingDatabases)
            {
                if (detailErrors.TryGetValue(database, out var error))
                {
                    DetailSummary.Text = "상세 오류";
                    DetailSummary.ToolTip = error;
                }
                else
                    StartDetailProcess(database);
            }
        }
        catch (Exception error) when (AnalysisReader.IsReadError(error))
        {
            DetailSummary.Text = "상세 오류";
            DetailSummary.ToolTip = ErrorText.Describe(error);
        }
        finally
        {
            readingDetails = false;
            if (!windowClosed && scope != Scope())
                RequestDetailRefresh();
        }

        (int Revision, int Search, Camera? Camera, DateTimeOffset Start, DateTimeOffset End, int Score, string? Kind) Scope()
        {
            var time = FilterTime(true);
            return (project.Revision, detailRevision, FilterCamera(DetailCameraFilter),
                time.Start, time.End, MinScore, FilterValue(DetailObjectFilter));
        }
    }

    private static (DetailCard[] Cards, string[] Pending) ReadDetails(DetailCandidate[] candidates, DetailQuery query)
    {
        var cards = new List<DetailCard>();
        var pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var database in candidates.GroupBy(item => item.Database, StringComparer.OrdinalIgnoreCase))
        {
            var store = ProjectStore.OpenReadOnly(database.Key);
            foreach (var job in database.GroupBy(item => item.JobId))
            {
                var tracks = job.Select(item => item.TrackId).ToArray();
                var entries = store.GetDetails(job.Key, tracks);
                if (job.Any(item => !item.IsPerson && entries[item.TrackId] is { Queued: true, Paused: false }))
                    pending.Add(database.Key);
                cards.AddRange(job.Select(item => new DetailCard(item, entries[item.TrackId],
                    item.IsPerson ? DetailMatch.Person : query.Match(entries[item.TrackId]))));
            }
        }
        return (cards.OrderByDescending(item => item.Candidate.IsPerson).ThenBy(item => item.Match)
            .ThenBy(item => item.Candidate.Event.Time).ToArray(), pending.ToArray());
    }

    private static string[] QueueDetails(DetailCandidate[] candidates)
    {
        var pending = new List<string>();
        foreach (var database in candidates.GroupBy(item => item.Database, StringComparer.OrdinalIgnoreCase))
        {
            var store = new ProjectStore(database.Key);
            bool hasWork = false;
            foreach (var job in database.GroupBy(item => item.JobId))
            {
                var tracks = job.Select(item => item.TrackId).ToArray();
                var entries = store.GetDetails(job.Key, tracks);
                store.QueueDetails(job.Key, entries.Values.Where(item => !item.Queued && item.Result is null && item.Error is null)
                    .Select(item => item.TrackId));
                var failed = entries.Values.Where(item => item.Error is not null).Select(item => item.TrackId).ToArray();
                if (failed.Length > 0)
                    store.RetryDetails(job.Key, failed);
                hasWork |= store.GetDetails(job.Key, tracks).Values.Any(item => item.Queued && !item.Paused);
            }
            if (hasWork)
                pending.Add(database.Key);
        }
        return pending.ToArray();
    }

    private async void StartDetailProcess(string database)
    {
        if (string.Equals(activeDetailDatabase, database, StringComparison.OrdinalIgnoreCase))
            return;
        queuedDetailDatabases.Add(database);
        if (activeDetailDatabase is not null)
            return;
        while (!windowClosed && queuedDetailDatabases.FirstOrDefault() is { } next)
        {
            activeDetailDatabase = next;
            queuedDetailDatabases.Remove(next);
            await RunDetailProcess(next);
        }
        activeDetailDatabase = null;
    }

    private async Task RunDetailProcess(string database)
    {
        try
        {
            string name = Path.Combine(AppContext.BaseDirectory, "VTag.Worker.exe");
            var info = new ProcessStartInfo(name)
            {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardError = true
            };
            info.ArgumentList.Add("detail");
            info.ArgumentList.Add(database);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("상세 워커를 시작할 수 없습니다.");
            string error = await process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                detailErrors[database] = error.Trim();
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or Win32Exception)
        {
            detailErrors[database] = error.Message;
        }
    }

    private void ChooseDetail(object sender, SelectionChangedEventArgs e)
    {
        if (!ready)
            return;
        var card = DetailList.SelectedItem as DetailCard;
        DetailJump.IsEnabled = card is not null;
        bool person = card?.Candidate.IsPerson == true;
        SavePersonButton.Visibility = person ? Visibility.Visible : Visibility.Collapsed;
        SavePersonButton.IsEnabled = card?.CapturePath is not null;
        DetailEdit.Visibility = DetailConfirm.Visibility = person ? Visibility.Collapsed : Visibility.Visible;
        DetailEdit.IsEnabled = card is { Candidate.IsPerson: false };
        DetailRevert.Visibility = !person && card?.Detail.Review is { } review &&
            (review.Confirmed || review.Vehicle is not null || review.Color is not null)
            ? Visibility.Visible : Visibility.Collapsed;
        DetailConfirm.IsEnabled = card is { Candidate.IsPerson: false } &&
            (card.Detail.Review?.Vehicle ?? card.Detail.Result?.Vehicle?.Value) is not null &&
            (card.Detail.Review?.Color ?? card.Detail.Result?.Color?.Value) is not null;
    }

    private void DetailTextKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            SearchDetails(sender, e);
            e.Handled = true;
        }
    }

    private void OpenDetailByKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            JumpToDetail(sender, e);
            e.Handled = true;
        }
    }

    private void OpenDetailFromList(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(DetailList, e.OriginalSource as DependencyObject) is ListBoxItem)
            JumpToDetail(sender, e);
    }

    private void JumpToDetail(object sender, RoutedEventArgs e)
    {
        if (DetailList.SelectedItem is not DetailCard card)
            return;
        var item = card.Candidate.Event;
        if (card.Detail.Capture is { } capture)
        {
            var source = capture.Frame;
            item = item with { Source = new(source.Stream.MediaId, source.Stream.StreamIndex, source.Pts,
                new(source.Numerator, source.Denominator)) };
        }
        OpenTimelineMarker(item);
    }

    private void SavePersonCapture(object sender, RoutedEventArgs e)
    {
        if (DetailList.SelectedItem is not DetailCard { Candidate.IsPerson: true, CapturePath: { } path } card)
            return;
        var item = card.Candidate.Event;
        var file = new SaveFileDialog
        {
            Filter = "PNG 이미지|*.png", DefaultExt = ".png", AddExtension = true,
            FileName = $"사람-{item.Camera.Id:00}-{item.Time:yyyyMMdd-HHmmss-fff}.png"
        };
        if (file.ShowDialog(this) != true)
            return;
        RunProjectChange(() =>
        {
            File.Copy(path, file.FileName, overwrite: true);
            Status.Text = "캡처 저장됨";
            Status.ToolTip = file.FileName;
        });
    }

    private async void EditDetail(object sender, RoutedEventArgs e)
    {
        if (DetailList.SelectedItem is not DetailCard { Candidate.IsPerson: false } card)
            return;
        SetPlaying(false);
        var dialog = new DetailReviewDialog(card) { Owner = this };
        if (dialog.ShowDialog() != true)
            return;
        await SaveDetailReviewAsync(card.Candidate, dialog.Review);
    }

    private async void ConfirmDetail(object sender, RoutedEventArgs e)
    {
        if (DetailList.SelectedItem is DetailCard { Candidate.IsPerson: false } card &&
            (card.Detail.Review?.Vehicle ?? card.Detail.Result?.Vehicle?.Value) is { } vehicle &&
            (card.Detail.Review?.Color ?? card.Detail.Result?.Color?.Value) is { } color)
            await SaveDetailReviewAsync(card.Candidate, new DetailReview(vehicle, color, Confirmed: true));
    }

    private async void RevertDetail(object sender, RoutedEventArgs e)
    {
        if (DetailList.SelectedItem is DetailCard { Candidate.IsPerson: false } card)
            await SaveDetailReviewAsync(card.Candidate, new DetailReview(null, null));
    }

    private async Task SaveDetailReviewAsync(DetailCandidate candidate, DetailReview review)
    {
        try
        {
            await Task.Run(() => new ProjectStore(candidate.Database).SetDetailReview(candidate.JobId, candidate.TrackId, review));
            if (windowClosed)
                return;
            Status.Text = review.Confirmed ? "상세 확정됨"
                : review.Vehicle is null && review.Color is null ? "자동 복귀됨" : "상세 저장됨";
            detailRevision++;
            RequestDetailRefresh();
        }
        catch (Exception error) when (AnalysisReader.IsReadError(error))
        {
            MessageBox.Show(this, ErrorText.Describe(error), "저장 오류", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
