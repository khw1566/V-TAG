using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using VTag.Media;

namespace VTag.Desktop;

internal abstract class InputDialog : Window
{
    private readonly Button confirm;
    protected StackPanel Fields { get; } = new() { Margin = new Thickness(18) };

    protected InputDialog(string title, double? maxFieldsHeight = null, string confirmLabel = "저장")
    {
        Title = title;
        Style = (Style)Application.Current.FindResource(typeof(Window));
        Width = 350;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        DockPanel panel = new();
        StackPanel actions = new()
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(18, 0, 18, 16)
        };
        confirm = new Button { Content = confirmLabel, IsDefault = true, MinWidth = 62, Margin = new Thickness(0, 0, 6, 0),
            ToolTip = "입력한 내용을 적용합니다. (Enter)" };
        confirm.Click += (_, _) =>
        {
            if (Confirm())
                DialogResult = true;
        };
        actions.Children.Add(confirm);
        actions.Children.Add(new Button { Content = "취소", IsCancel = true, MinWidth = 62,
            ToolTip = "적용하지 않고 닫습니다. (Esc)" });
        DockPanel.SetDock(actions, Dock.Bottom);
        panel.Children.Add(actions);
        panel.Children.Add(maxFieldsHeight is double limit ? new ScrollViewer
        {
            Content = Fields, MaxHeight = limit, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        } : Fields);
        Content = panel;
        // A field's explanation also applies to its caption.
        Loaded += (_, _) => ExplainCaptions(Fields);
    }

    private static void ExplainCaptions(DependencyObject root)
    {
        if (root is Label { Target: FrameworkElement { ToolTip: string tip }, ToolTip: null } caption)
            caption.ToolTip = tip;
        foreach (var child in LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>())
            ExplainCaptions(child);
    }

    /// <summary>Runs when the confirm button is pressed; false keeps the dialog open.</summary>
    protected virtual bool Confirm() => true;

    protected void AllowSave(bool allowed) => confirm.IsEnabled = allowed;
    protected void SetConfirmLabel(string label) => confirm.Content = label;

    protected Label AddField(string label, FrameworkElement field, Panel? group = null)
    {
        Label caption = new() { Content = label, Target = field, Padding = new Thickness(0, 0, 0, 5) };
        AutomationProperties.SetLabeledBy(field, caption);
        var container = group ?? Fields;
        container.Children.Add(caption);
        container.Children.Add(field);
        field.Margin = new Thickness(0, 0, 0, 8);
        return caption;
    }
}

internal sealed class TagDialog : InputDialog
{
    private readonly TextBox name = new() { Padding = new Thickness(5), ToolTip = "이벤트 목록과 시간축에 표시할 이름" };
    private readonly TextBox note = new()
    {
        Padding = new Thickness(5), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        Height = 72, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, ToolTip = "태그와 함께 저장할 설명. 비워 둘 수 있습니다."
    };

    public TagDialog() : base("태그 저장")
    {
        AddField("태그 이름", name);
        AddField("메모", note);
        AllowSave(false);
        name.TextChanged += (_, _) => AllowSave(!string.IsNullOrWhiteSpace(name.Text));
        Loaded += (_, _) => name.Focus();
    }

    public string TagName => name.Text.Trim();
    public string Note => note.Text;

}

internal sealed class DetailReviewDialog : InputDialog
{
    private sealed record Choice<T>(string Label, T? Value) where T : struct, Enum;
    private readonly ComboBox vehicle;
    private readonly ComboBox color;

    internal DetailReviewDialog(DetailCard card) : base("상세 수정")
    {
        vehicle = Choices<VTag.Storage.DetailVehicle>(card.Detail.Review?.Vehicle,
            card.Detail.Result?.Vehicle?.Value, value => DetailLabels.Vehicle(value));
        color = Choices<VTag.Storage.DetailColor>(card.Detail.Review?.Color,
            card.Detail.Result?.Color?.Value, value => DetailLabels.Color(value));
        AddField("차종", vehicle);
        AddField("색상", color);
        Loaded += (_, _) => vehicle.Focus();
    }

    internal VTag.Storage.DetailReview Review => new(
        ((Choice<VTag.Storage.DetailVehicle>)vehicle.SelectedItem).Value,
        ((Choice<VTag.Storage.DetailColor>)color.SelectedItem).Value);

    private static ComboBox Choices<T>(T? selected, T? predicted, Func<T, string> label) where T : struct, Enum
    {
        string auto = predicted is T value ? $"자동 ({label(value)})" : "자동";
        var choices = new[] { new Choice<T>(auto, null) }.Concat(Enum.GetValues<T>()
            .Select(item => new Choice<T>(label(item), item))).ToArray();
        return new ComboBox { ItemsSource = choices, DisplayMemberPath = "Label",
            ItemContainerStyle = Tips.FromBinding("Label"),
            SelectedItem = choices.Single(item => Nullable.Equals(item.Value, selected)),
            ToolTip = "자동을 선택하면 저장된 자동 판정을 적용합니다." };
    }
}

internal sealed class CaptureDialog : InputDialog
{
    private readonly CheckBox overlays = new()
    {
        Content = "표식 포함", IsChecked = true, ToolTip = "카메라명, 재생 시각과 현재 탐지 표식을 PNG에 포함"
    };

    public CaptureDialog() : base("화면 저장")
    {
        Fields.Children.Add(overlays);
        Loaded += (_, _) => overlays.Focus();
    }

    public bool IncludeOverlays => overlays.IsChecked == true;
}

internal sealed class RecordingStartDialog : InputDialog
{
    private readonly TextBox start = new() { Padding = new Thickness(5), ToolTip = RecordingDateInput.ToolTip };

    public RecordingStartDialog(Camera camera, VideoSource source) : base("영상 등록")
    {
        string file = Path.GetFileName(source.Path);
        Fields.Children.Add(new TextBlock { Text = camera.Name });
        Fields.Children.Add(new TextBlock { Text = file, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = file,
            Margin = new Thickness(0, 4, 0, 12) });
        AddField("촬영 시작", start);
        Fields.Children.Add(new RecordingStartInput(start));
        start.TextChanged += (_, _) => AllowSave(RecordingDateInput.TryParse(start.Text, out _));
        AllowSave(false);
        start.Text = RecordingDateInput.SuggestedStart(source);
        AllowSave(RecordingDateInput.TryParse(start.Text, out _));
        Loaded += (_, _) => { start.Focus(); start.SelectAll(); };
    }

    internal DateTimeOffset Start => RecordingDateInput.TryParse(start.Text, out var time) ? time
        : throw new InvalidOperationException("촬영 시작 시각을 확인하세요.");
}

internal sealed class RemoveVideoDialog : InputDialog
{
    private sealed record Choice(RegisteredVideo Video)
    {
        public string Label => $"{RecordingDateInput.Format(Video.Start)}  {Path.GetFileName(Video.Source.Path)}";
    }

    private readonly ComboBox videos;

    internal RemoveVideoDialog(RegisteredVideo[] registered, VideoSource? current) : base("영상 제거", confirmLabel: "제거")
    {
        Width = 430;
        var choices = registered.Select(video => new Choice(video)).ToArray();
        videos = new ComboBox
        {
            ItemsSource = choices, DisplayMemberPath = nameof(Choice.Label),
            SelectedItem = choices.FirstOrDefault(choice => choice.Video.Source == current) ?? choices[0],
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            ItemContainerStyle = Tips.FromBinding("Video.Source.Path")
        };
        videos.SelectionChanged += (_, _) => videos.ToolTip = Video.Source.Path;
        videos.ToolTip = Video.Source.Path;
        AddField("등록 영상", videos);
        Fields.Children.Add(new TextBlock
        {
            Text = "이 카메라에서 선택한 영상의 등록을 해제합니다. 원본 파일과 저장된 분석 결과는 보관됩니다.",
            TextWrapping = TextWrapping.Wrap
        });
        Loaded += (_, _) => videos.Focus();
    }

    internal RegisteredVideo Video => ((Choice)videos.SelectedItem).Video;
}

/// <summary>Asks before an action that cannot be undone from the screen.</summary>
internal sealed class ConfirmDialog : InputDialog
{
    internal ConfirmDialog(string title, string message, string confirmLabel) : base(title, confirmLabel: confirmLabel)
    {
        Width = 380;
        var text = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetName(text, message);
        Fields.Children.Add(text);
    }
}

internal static class RecordingDateInput
{
    internal const string ToolTip = "촬영 시각을 yyyy-MM-dd HH:mm:ss.fff 형식으로 입력 (UTC+09:00). 영상의 생성 시각이 입력되어 있으면 실제 촬영 시작과 일치하는지 확인하세요.";
    internal static string Format(DateTimeOffset time) =>
        time.ToOffset(RecordingProject.Offset).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

    internal static string SuggestedStart(VideoSource source) =>
        DateTimeOffset.TryParse(source.CreationTimeTag, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal,
            out var created) && created.ToOffset(RecordingProject.Offset).Year is >= 1901 and <= 9998 ? Format(created) : "";

    internal static DateTimeOffset WithDate(DateTime date, DateTimeOffset time) =>
        new(date.Date + time.ToOffset(RecordingProject.Offset).TimeOfDay, RecordingProject.Offset);

    internal static bool TryParse(string value, out DateTimeOffset time)
    {
        time = default;
        if (!DateTime.TryParseExact(value.Trim(), ["yyyy-MM-dd HH:mm:ss.FFFFFFF", "yyyy-MM-dd HH:mm:ss"],
            CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTime local) || local.Year is < 1901 or > 9998)
            return false;
        time = new DateTimeOffset(local, RecordingProject.Offset);
        return true;
    }
}

internal sealed class EventRangeDialog : InputDialog
{
    private readonly TextBox start = new() { Padding = new Thickness(5) };
    private readonly TextBox end = new() { Padding = new Thickness(5) };

    internal EventRangeDialog(DateTimeOffset day, DateTimeOffset from, DateTimeOffset to) : base("검색 기간")
    {
        const string tip = "선택 날짜의 UTC+09:00 시각입니다. 예: 09:30 또는 09:30:15. 종료는 24:00까지 지정할 수 있습니다.";
        start.ToolTip = end.ToolTip = tip;
        start.Text = from.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);
        end.Text = to == day.AddDays(1) ? "24:00" : to.ToString("HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture);
        Fields.Children.Add(new TextBlock { Text = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            Margin = new Thickness(0, 0, 0, 8) });
        AddField("시작 시각", start);
        AddField("종료 시각", end);
        start.TextChanged += (_, _) => Validate();
        end.TextChanged += (_, _) => Validate();
        Loaded += (_, _) => { start.Focus(); start.SelectAll(); };
        Validate();

        void Validate()
        {
            if (TryRead(start.Text, out var first) && TryRead(end.Text, out var last) &&
                first >= day && last <= day.AddDays(1) && first < last)
            {
                Start = first;
                End = last;
                AllowSave(true);
            }
            else
                AllowSave(false);
        }

        bool TryRead(string value, out DateTimeOffset time)
        {
            value = value.Trim();
            if (value is "24:00" or "24:00:00")
            {
                time = day.AddDays(1);
                return true;
            }
            if (TimeOnly.TryParseExact(value, ["H:mm", "H:mm:ss", "H:mm:ss.FFFFFFF"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            {
                time = day + local.ToTimeSpan();
                return true;
            }
            return RecordingDateInput.TryParse(value, out time);
        }
    }

    internal DateTimeOffset Start { get; private set; }
    internal DateTimeOffset End { get; private set; }
}

internal sealed class ClockDialog : InputDialog
{
    private readonly ComboBox scope = Tips.Options(0, ("카메라", "이 카메라의 모든 영상에 적용"), ("파일", "대상 영상 파일에만 적용"),
        ("기간", "지정한 기록 시각 범위에만 적용"));
    private readonly TextBox seconds = new() { Padding = new Thickness(5),
        ToolTip = "프로젝트 시각 = 기록된 시각 + 보정값. 영상이 기준보다 7초 늦으면 -7을 입력하세요." };
    private readonly TextBox start = new() { Padding = new Thickness(5), ToolTip = RecordingDateInput.ToolTip };
    private readonly TextBox end = new() { Padding = new Thickness(5),
        ToolTip = "기록 시각 기준입니다. 종료 시각은 적용 범위에서 제외합니다. " + RecordingDateInput.ToolTip };
    private readonly TextBlock projected = new() { Margin = new Thickness(0, 0, 0, 10) };
    private readonly PlaybackFrame target;
    private readonly RecordingProject project;
    private readonly DateTimeOffset recorded;
    private readonly Label startLabel;
    private readonly Label endLabel;

    internal ClockDialog(RecordingProject project, PlaybackFrame target, PlaybackFrame? reference) : base("시각 보정")
    {
        this.project = project;
        this.target = target;
        recorded = project.RecordedTime(target.Source);
        DateTimeOffset? referenceTime = reference is { HasVideo: true } ? project.OriginalTime(reference.Source) : null;
        var comparison = new System.Windows.Controls.Primitives.UniformGrid { Columns = 2, Margin = new Thickness(0, 0, 0, 12) };
        AddPreview(comparison, target, "대상", recorded);
        if (referenceTime is { } comparisonTime)
            AddPreview(comparison, reference!, "기준", comparisonTime);
        Fields.Children.Add(comparison);
        scope.ToolTip = "보정값을 적용할 범위";
        AddField("적용 범위", scope);
        startLabel = AddField("시작 시각", start);
        endLabel = AddField("종료 시각", end);
        AddField("보정 초", seconds);
        Fields.Children.Add(projected);
        start.Text = RecordingDateInput.Format(RecordingProject.StartOfDay(DateOnly.FromDateTime(recorded.DateTime)));
        end.Text = RecordingDateInput.Format(RecordingProject.StartOfDay(DateOnly.FromDateTime(recorded.DateTime)).AddDays(1));
        TimeSpan value = referenceTime is { } time ? time - recorded : project.OriginalTime(target.Source) - recorded;
        seconds.Text = value.TotalSeconds.ToString("0.#######", CultureInfo.InvariantCulture);
        scope.SelectionChanged += (_, _) => Refresh();
        seconds.TextChanged += (_, _) => Refresh();
        start.TextChanged += (_, _) => Refresh();
        end.TextChanged += (_, _) => Refresh();
        Refresh();
        Loaded += (_, _) => { seconds.Focus(); seconds.SelectAll(); };
    }

    internal ClockEdit Edit { get; private set; } = null!;

    private static void AddPreview(Panel comparison, PlaybackFrame frame, string title, DateTimeOffset time)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 6, 0) };
        panel.Children.Add(new TextBlock { Text = $"{title} · {frame.Camera.Name}", TextTrimming = TextTrimming.CharacterEllipsis });
        panel.Children.Add(new Image { Source = frame.Image, Height = 82, Stretch = System.Windows.Media.Stretch.Uniform });
        panel.Children.Add(new TextBlock { Text = time.ToString("MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
            ToolTip = RecordingDateInput.Format(time) });
        comparison.Children.Add(panel);
    }

    private void Refresh()
    {
        var selection = (CorrectionScope)scope.SelectedIndex;
        startLabel.Visibility = endLabel.Visibility = start.Visibility = end.Visibility =
            selection == CorrectionScope.Period ? Visibility.Visible : Visibility.Collapsed;
        bool parsedStart = RecordingDateInput.TryParse(start.Text, out var first);
        bool parsedEnd = RecordingDateInput.TryParse(end.Text, out var last);
        bool validPeriod = parsedStart && parsedEnd && last > first;
        bool validOffset = decimal.TryParse(seconds.Text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out decimal value) && value is >= -(365 * 86400) and <= 365 * 86400;
        bool valid = validOffset && (selection != CorrectionScope.Period || validPeriod);
        AllowSave(valid);
        if (!valid)
        {
            projected.Text = "";
            return;
        }
        var offset = TimeSpan.FromTicks((long)decimal.Round(value * TimeSpan.TicksPerSecond));
        Edit = new(selection, target.Camera.Id, target.Source.MediaId, offset,
            selection == CorrectionScope.Period ? first : null, selection == CorrectionScope.Period ? last : null);
        try
        {
            DateTimeOffset result = project.PreviewCorrection(Edit, target.Source);
            projected.Text = $"보정 시각  {RecordingDateInput.Format(result)}";
            projected.ToolTip = "기존 파일·기간 보정과 새 설정을 함께 적용한 결과";
        }
        catch (ArgumentException)
        {
            AllowSave(false);
            projected.Text = "기간 중복";
            projected.ToolTip = "같은 카메라의 기간 보정은 겹칠 수 없습니다.";
        }
    }
}

internal sealed class AnalysisRunDialog : InputDialog
{
    private readonly ComboBox runs;

    internal AnalysisRunDialog(StoredAnalysis[] items) : base("결과 열기")
    {
        Width = 480;
        runs = new ComboBox { ItemsSource = items, DisplayMemberPath = nameof(StoredAnalysis.Display),
            ItemContainerStyle = Tips.FromBinding(nameof(StoredAnalysis.Detail)), ToolTip = "연결할 저장된 분석 실행" };
        var details = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        AddField("분석 실행", runs);
        Fields.Children.Add(details);
        runs.SelectionChanged += (_, _) =>
        {
            AllowSave(runs.SelectedItem is StoredAnalysis);
            details.Text = (runs.SelectedItem as StoredAnalysis)?.Detail ?? "";
        };
        runs.SelectedIndex = 0;
        Loaded += (_, _) => runs.Focus();
    }

    internal StoredAnalysis Run => (StoredAnalysis)runs.SelectedItem;
}
