using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using VTag.Media;

namespace VTag.Desktop;

internal sealed class BatchRecordingDialog : InputDialog
{
    private sealed record Row(VideoSource Source, string Start, bool Include)
    {
        public string Label => $"{(Include ? Start.Length > 0 ? Start : "시각 필요" : "제외")}   {Path.GetFileName(Source.Path)}";
    }

    private readonly Camera camera;
    private readonly ObservableCollection<Row> rows;
    private readonly ListBox files = new() { DisplayMemberPath = nameof(Row.Label), MaxHeight = 240 };
    private readonly TextBox start = new() { Padding = new Thickness(5), ToolTip = RecordingDateInput.ToolTip };
    private readonly CheckBox include = new() { Content = "등록 대상", Margin = new Thickness(0, 0, 0, 7),
        ToolTip = "선택한 파일을 등록에 포함합니다." };
    private readonly TextBlock status = new() { Margin = new Thickness(0, 7, 0, 4), TextWrapping = TextWrapping.Wrap };
    private bool updating;

    internal BatchRecordingDialog(Camera camera, IEnumerable<VideoSource> sources) : base("일괄 등록", 525, "영상 등록")
    {
        this.camera = camera;
        Width = 590;
        rows = new ObservableCollection<Row>(sources.Select(source => new Row(source, RecordingDateInput.SuggestedStart(source), true)));
        files.ItemsSource = rows;
        files.ToolTip = "등록할 파일 목록. 선택해 촬영 시작을 지정합니다.";
        AddField("등록 영상", files);
        Fields.Children.Add(include);
        AddField("촬영 시작", start);
        Fields.Children.Add(new RecordingStartInput(start));

        var fill = new Button { Content = "순서로 채움", HorizontalAlignment = HorizontalAlignment.Left,
            ToolTip = "선택 영상부터 아래의 등록 대상까지 파일 순서대로 직전 영상 길이를 더해 촬영 시작 시각을 입력합니다." };
        fill.Click += (_, _) => FillSequential();
        Fields.Children.Add(fill);
        Fields.Children.Add(status);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);

        files.SelectionChanged += (_, _) => LoadSelection();
        start.TextChanged += (_, _) => UpdateSelection();
        include.Click += (_, _) => UpdateSelection();
        files.SelectedIndex = 0;
        Loaded += (_, _) => files.Focus();
    }

    internal RegisteredVideo[] Recordings => rows.Where(row => row.Include).Select(row =>
    {
        RecordingDateInput.TryParse(row.Start, out var time);
        return new RegisteredVideo(camera.Id, row.Source, time);
    }).ToArray();

    private void LoadSelection()
    {
        if (updating || files.SelectedItem is not Row row)
            return;
        updating = true;
        start.Text = row.Start;
        include.IsChecked = row.Include;
        files.ToolTip = row.Source.Path;
        updating = false;
        RefreshStatus();
    }

    private void UpdateSelection()
    {
        if (updating || files.SelectedIndex < 0)
            return;
        int index = files.SelectedIndex;
        updating = true;
        rows[index] = rows[index] with { Start = start.Text, Include = include.IsChecked == true };
        files.SelectedIndex = index;
        updating = false;
        RefreshStatus();
    }

    private void FillSequential()
    {
        int index = files.SelectedIndex;
        if (index < 0 || !RecordingDateInput.TryParse(start.Text, out var time))
        {
            status.Text = "기준 영상의 촬영 시작 시각을 먼저 입력하세요.";
            return;
        }

        int[] targets = Enumerable.Range(index, rows.Count - index).Where(i => rows[i].Include).ToArray();
        var values = new List<string>();
        try
        {
            foreach (int target in targets)
            {
                string formatted = RecordingDateInput.Format(time);
                if (!RecordingDateInput.TryParse(formatted, out _))
                    throw new ArgumentOutOfRangeException(nameof(time));
                values.Add(formatted);
                time = time.AddSeconds((double)rows[target].Source.DurationSeconds!.Value);
            }
        }
        catch (ArgumentOutOfRangeException)
        {
            status.Text = "자동 입력한 시각이 허용 범위를 벗어납니다.";
            return;
        }

        updating = true;
        for (int i = 0; i < targets.Length; i++)
            rows[targets[i]] = rows[targets[i]] with { Start = values[i] };
        files.SelectedIndex = index;
        updating = false;
        LoadSelection();
    }

    private void RefreshStatus()
    {
        int included = rows.Count(row => row.Include);
        int invalid = rows.Count(row => row.Include && !RecordingDateInput.TryParse(row.Start, out _));
        status.Text = invalid > 0 ? $"등록 {included:N0}개 · 시각 확인 {invalid:N0}개" : $"등록 {included:N0}개";
        AllowSave(included > 0 && invalid == 0);
    }
}
