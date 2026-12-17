using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using Microsoft.Win32;
using VTag.Inference;
using VTag.Storage;
using VTag.Timeline;
using VTag.Tracking;

namespace VTag.Desktop;

internal sealed record PlannedVideo(RegisteredVideo Video, TimeRange Bounds, TimeRange[] Cuts,
    TimeRange[] Exclusions, TimeSpan Duration);
internal sealed record AnalysisBatchPlan(PlannedVideo[] Files, TimeSpan Excluded, TimeSpan Gap)
{
    internal TimeSpan Duration => TimeSpan.FromTicks(Files.Sum(file => file.Duration.Ticks));
}
internal sealed record AnalysisJobSelection(RegisteredVideo Video, TimeRange Range, RecurringExclusion[] Exclusions,
    string Model, int Width, int Height, int Priority, DetailMode Detail, bool StartNow, MotionOptions Motion,
    PlannedVideo? Plan = null, TrackingOptions? Tracking = null, string? ClockVersion = null, int TileGrid = 1);

internal sealed class AnalysisJobDialog : InputDialog
{
    private const string BuiltInModelName = "YOLOX-Nano";
    private const string BuiltInModelSize = "416x416";
    internal static readonly string BuiltInModelPath =
        Path.Combine(AppContext.BaseDirectory, "Models", "yolox-nano-vtag.onnx");

    private sealed record VideoChoice(string Label, RegisteredVideo[] Videos);
    private sealed record FileRow(string Label, string Path);

    internal static string CameraLabel(int cameraId) => $"CAM {cameraId:00}";

    private static string VideoLabel(RegisteredVideo video) =>
        $"{CameraLabel(video.CameraId)} · {Path.GetFileName(video.Source.Path)}";

    private static VideoChoice ChooseFile(RegisteredVideo video) => new(
        $"{VideoLabel(video)}  {video.Start.ToOffset(RecordingProject.Offset):yyyy-MM-dd HH:mm:ss}", [video]);

    private readonly Func<RegisteredVideo[], TimeRange, RecurringExclusion[], AnalysisBatchPlan> plan;
    private (VideoChoice Choice, TimeRange Range, string Exclusions, AnalysisBatchPlan Plan)? cachedPlan;
    private readonly TextBlock preview = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };

    private readonly ListBox files = new() { MaxHeight = 93, DisplayMemberPath = nameof(FileRow.Label) };
    private readonly ComboBox video;
    private readonly TextBox start = new();
    private readonly TextBox end = new();
    private readonly TextBox exclusions = new() { AcceptsReturn = true, Height = 52, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBox model = new() { IsReadOnly = true, Text = BuiltInModelName };
    private readonly TextBox size = new() { Text = BuiltInModelSize, IsReadOnly = true };
    private sealed record PriorityChoice(string Label, int Value, string Tip);
    private readonly ComboBox priority = new()
    {
        ItemsSource = new[]
        {
            new PriorityChoice("낮음", 1, "다른 작업을 먼저 처리합니다."),
            new PriorityChoice("보통", 3, "기본 순서로 처리합니다."),
            new PriorityChoice("높음", 5, "대기열에서 먼저 처리합니다.")
        },
        DisplayMemberPath = nameof(PriorityChoice.Label), SelectedIndex = 1
    };
    private readonly TextBlock modelNote = new() { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed,
        Margin = new Thickness(0, 0, 0, 8) };
    private readonly Expander advanced = new()
    {
        Header = new TextBlock { Text = "고급 설정", Background = System.Windows.Media.Brushes.Transparent,
            ToolTip = "제외 시간, 대상 파일, 우선순위, 상세 분석, 탐지 모드와 모델을 바꿉니다." }
    };
    private readonly Button reset = new() { Content = "기본 모델", IsEnabled = false,
        ToolTip = "기본 YOLOX-Nano 모델과 입력 크기로 돌아갑니다." };
    private readonly ComboBox detail = Tips.Options(0, ("검색 시", "상세 검색에서 요청할 때 차종과 색상을 분석합니다."),
        ("즉시", "기본 분석이 끝나면 바로 차종과 색상을 분석합니다."));
    private readonly ComboBox execution = Tips.Options(0, ("바로 실행", "작업을 등록하고 분석을 바로 시작합니다."),
        ("대기열 추가", "작업만 등록합니다. 작업 탭에서 실행합니다."));
    private readonly ComboBox sampling = Tips.Options(0, ("균형", "움직임이 있는 구간을 더 자주 검사합니다. 더 빠릅니다."),
        ("정밀", "움직임과 관계없이 초당 최대 10프레임을 검사합니다. 더 오래 걸립니다."));
    // 2x2 tiles raised vehicle recall on the 1080p overhead set from 0.186 to 0.370 at about 2.7x real time
    // on 720p (2026-12-04 measurement), so it stays an opt-in for cameras that see distant, small vehicles.
    private readonly ComboBox tiles = Tips.Options(0, ("끄기", "영상 전체를 한 번에 검사합니다. 가장 빠릅니다."),
        ("2×2 분할", "화면을 네 조각으로 나눠 각각 검사합니다. 멀리 있는 작은 차량과 사람을 더 찾지만 처리 시간이 약 3배 걸립니다."));
    internal AnalysisJobSelection[] Selections { get; private set; } = [];

    internal AnalysisJobDialog(RegisteredVideo[] videos, DateTimeOffset from, DateTimeOffset to,
        Func<RegisteredVideo[], TimeRange, RecurringExclusion[], AnalysisBatchPlan> plan, int? selectedCameraId = null)
        : base(selectedCameraId.HasValue ? "분석 시작" : "일괄 분석", maxFieldsHeight: 540, confirmLabel: "분석 시작")
    {
        Width = 475;
        this.plan = plan;
        var groups = videos.GroupBy(item => item.CameraId).OrderBy(group => group.Key).ToArray();
        var choices = new List<VideoChoice>();
        if (groups.Length > 1)
            choices.Add(new("전체 카메라", videos));
        VideoChoice? selected = null;
        foreach (var group in groups)
        {
            var items = group.ToArray();
            var choice = items.Length == 1 ? ChooseFile(items[0]) : new VideoChoice($"{CameraLabel(group.Key)} 전체", items);
            choices.Add(choice);
            if (items.Length > 1)
                choices.AddRange(items.Select(ChooseFile));
            if (group.Key == selectedCameraId)
                selected = choice;
        }
        video = new ComboBox { ItemsSource = choices, DisplayMemberPath = nameof(VideoChoice.Label),
            ItemContainerStyle = Tips.FromBinding(nameof(VideoChoice.Label)),
            SelectedItem = selected ?? choices.FirstOrDefault(),
            ToolTip = "전체 카메라, 한 카메라의 모든 영상 또는 개별 파일을 선택합니다." };
        start.Text = Seconds(from);
        end.Text = Seconds(to);
        const string timeTip = "보정된 UTC+09:00 시각입니다. 달력으로 날짜를 고르거나 yyyy-MM-dd HH:mm:ss 형식으로 입력합니다.";
        start.ToolTip = end.ToolTip = timeTip;
        exclusions.ToolTip = "매일 제외할 시간대를 한 줄에 하나씩 입력합니다. 예: 22:00-06:00";
        size.ToolTip = "ONNX 모델의 입력 가로x세로 픽셀 크기. 모델에 크기가 정해져 있으면 자동으로 채웁니다.";
        model.ToolTip = File.Exists(BuiltInModelPath)
            ? "사람과 차량을 감지하는 기본 모델입니다."
            : "기본 모델 파일을 찾을 수 없습니다. 사용자 모델을 선택하세요.";
        priority.ItemContainerStyle = Tips.FromBinding(nameof(PriorityChoice.Tip));
        priority.ToolTip = "대기열에서 처리하는 순서입니다. 등록한 뒤 대기열에서 더 세밀하게 조정할 수 있습니다.";
        detail.ToolTip = "기본 분석 뒤 바로 상세 분석하거나 상세 검색이 요청할 때 실행합니다.";
        execution.ToolTip = "바로 실행은 워커를 시작합니다. 대기열 추가는 작업을 등록합니다.";
        tiles.ToolTip = "멀리 있는 작은 객체를 찾기 위해 화면을 나눠 검사합니다. 켜면 처리 시간이 약 3배 걸립니다.";
        sampling.ToolTip = "균형은 움직임을 기준으로 검사합니다. 정밀은 움직임과 관계없이 초당 최대 10프레임을 검사합니다.";

        // Everyday choices stay visible; the rest keeps its defaults until the section is opened.
        AutomationProperties.SetAutomationId(video, "AnalysisTarget");
        AddField("분석 대상", video);
        AddTimeField("시작 시각", start, "시작", "AnalysisStartPicker");
        AddTimeField("종료 시각", end, "종료", "AnalysisEndPicker");
        AddField("실행 방식", execution);
        AutomationProperties.SetAutomationId(preview, "AnalysisPreview");
        AutomationProperties.SetLiveSetting(preview, AutomationLiveSetting.Polite);
        Fields.Children.Add(preview);

        var more = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        AutomationProperties.SetAutomationId(advanced, "AnalysisAdvanced");
        AutomationProperties.SetName(advanced, "고급 설정");
        advanced.ToolTip = null;
        advanced.Content = more;
        Fields.Children.Add(advanced);
        AddField("제외 시간", exclusions, more);
        AutomationProperties.SetAutomationId(files, "AnalysisFiles");
        files.ToolTip = "분석 작업에 들어가는 파일과 길이";
        ScrollViewer.SetHorizontalScrollBarVisibility(files, ScrollBarVisibility.Disabled);
        var rowStyle = new Style(typeof(ListBoxItem));
        rowStyle.Setters.Add(new Setter(ToolTipProperty, new System.Windows.Data.Binding(nameof(FileRow.Path))));
        files.ItemContainerStyle = rowStyle;
        AddField("대상 파일", files, more);
        AddPair(more, "우선순위", priority, "상세 분석", detail);
        AddPair(more, "탐지 모드", sampling, "세밀 분석", tiles);
        AddField("ONNX 모델", model, more);
        var browse = new Button { Content = "모델 변경",
            ToolTip = "기본 모델 대신 호환되는 객체 탐지 ONNX 파일을 사용합니다.",
            Margin = new Thickness(0, 0, 6, 0) };
        browse.Click += (_, _) =>
        {
            var file = new OpenFileDialog { Filter = "ONNX 모델|*.onnx" };
            if (file.ShowDialog(this) == true)
                UseModel(file.FileName);
        };
        reset.Click += (_, _) =>
        {
            modelNote.Visibility = Visibility.Collapsed;
            model.Text = BuiltInModelName;
        };
        var modelActions = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        modelActions.Children.Add(browse);
        modelActions.Children.Add(reset);
        more.Children.Add(modelActions);
        AutomationProperties.SetAutomationId(modelNote, "AnalysisModelNote");
        AutomationProperties.SetLiveSetting(modelNote, AutomationLiveSetting.Polite);
        more.Children.Add(modelNote);
        AddField("입력 크기", size, more);
        AutomationProperties.SetAutomationId(start, "AnalysisStart");
        AutomationProperties.SetAutomationId(end, "AnalysisEnd");
        AutomationProperties.SetAutomationId(exclusions, "AnalysisExclusions");
        AutomationProperties.SetAutomationId(model, "AnalysisModel");
        AutomationProperties.SetAutomationId(size, "AnalysisInputSize");
        AutomationProperties.SetAutomationId(priority, "AnalysisPriority");
        AutomationProperties.SetAutomationId(detail, "AnalysisDetailMode");
        AutomationProperties.SetAutomationId(execution, "AnalysisExecution");
        AutomationProperties.SetAutomationId(sampling, "AnalysisSampling");
        AutomationProperties.SetAutomationId(tiles, "AnalysisTiles");

        foreach (var input in new[] { start, end, exclusions, size })
            input.TextChanged += (_, _) => Validate();
        model.TextChanged += (_, _) =>
        {
            bool builtIn = model.Text == BuiltInModelName;
            size.IsReadOnly = builtIn;
            if (builtIn)
                size.Text = BuiltInModelSize;
            model.ToolTip = builtIn ? "사람과 차량을 감지하는 기본 모델입니다." : model.Text;
            reset.IsEnabled = !builtIn && File.Exists(BuiltInModelPath);
            Validate();
        };
        foreach (var input in new[] { video, priority, detail, execution, sampling, tiles })
            input.SelectionChanged += (_, _) => Validate();
        Loaded += (_, _) => (selectedCameraId.HasValue ? (Control)start : video).Focus();
        Validate();
    }

    /// <summary>Switches to a user model, filling in its input size. An incompatible file keeps the current model.</summary>
    internal bool UseModel(string path)
    {
        ModelShape shape;
        var cursor = Mouse.OverrideCursor;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            shape = ModelShape.Read(path);
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
            or Microsoft.ML.OnnxRuntime.OnnxRuntimeException)
        {
            modelNote.Text = $"이 파일은 사용할 수 없습니다. {ModelShape.Requirement}";
            modelNote.ToolTip = error.Message;
            modelNote.Visibility = Visibility.Visible;
            advanced.IsExpanded = true;
            return false;
        }
        finally
        {
            Mouse.OverrideCursor = cursor;
        }
        modelNote.Visibility = Visibility.Collapsed;
        model.Text = path;
        bool fixedSize = shape is { Width: not null, Height: not null };
        size.IsReadOnly = fixedSize;
        size.Text = $"{shape.Width ?? 640}x{shape.Height ?? 640}";
        return true;
    }

    private static string Seconds(DateTimeOffset time)
    {
        string text = RecordingDateInput.Format(time);
        return text.EndsWith(".000", StringComparison.Ordinal) ? text[..^4] : text;
    }

    private void AddTimeField(string label, TextBox input, string subject, string pickerId)
    {
        var picker = new RecordingStartInput(input, subject, pickerId, offerNow: false)
        {
            Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center
        };
        ((FrameworkElement)picker.Children[0]).Margin = new Thickness(0);
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(picker, Dock.Right);
        row.Children.Add(picker);
        row.Children.Add(input);
        input.VerticalContentAlignment = VerticalAlignment.Center;
        var caption = new Label { Content = label, Target = input, Padding = new Thickness(0, 0, 0, 5) };
        AutomationProperties.SetName(input, label);
        AutomationProperties.SetLabeledBy(input, caption);
        Fields.Children.Add(caption);
        Fields.Children.Add(row);
    }

    private void AddPair(Panel group, string first, FrameworkElement left, string second, FrameworkElement right)
    {
        var pair = new UniformGrid { Columns = 2 };
        var leading = new StackPanel { Margin = new Thickness(0, 0, 4, 0) };
        var trailing = new StackPanel { Margin = new Thickness(4, 0, 0, 0) };
        AddField(first, left, leading);
        AddField(second, right, trailing);
        pair.Children.Add(leading);
        pair.Children.Add(trailing);
        group.Children.Add(pair);
    }

    private void Validate()
    {
        Selections = [];
        SetConfirmLabel(execution.SelectedIndex == 0 ? "분석 시작" : "대기열 추가");
        if (!RecordingDateInput.TryParse(start.Text, out var first) ||
            !RecordingDateInput.TryParse(end.Text, out var last) || first >= last)
        {
            ShowInvalidRange("시작과 종료 시각을 확인하세요.");
            return;
        }
        if (!TryParseExclusions(exclusions.Text, out var excludes))
        {
            advanced.IsExpanded = true;
            ShowInvalidRange("고급 설정의 제외 시간은 22:00-06:00 형식으로 입력하세요.");
            return;
        }
        if (video.SelectedItem is not VideoChoice choice)
        {
            ShowInvalidRange("등록된 영상을 선택하세요.");
            return;
        }
        var range = new TimeRange(first, last);
        if (cachedPlan is not { } cached || cached.Choice != choice || cached.Range != range || cached.Exclusions != exclusions.Text)
        {
            var updated = plan(choice.Videos, range, excludes);
            cachedPlan = (choice, range, exclusions.Text, updated);
            files.ItemsSource = updated.Files.Select(file => new FileRow(
                $"{VideoLabel(file.Video)} · {Duration(file.Duration)}", file.Video.Source.Path)).ToArray();
        }
        var batch = cachedPlan.Value.Plan;
        int cameraCount = batch.Files.Select(file => file.Video.CameraId).Distinct().Count();
        preview.Text = $"카메라 {cameraCount:N0}대 · {batch.Files.Length:N0}개 파일 · 분석 {Duration(batch.Duration)}\n제외 {Duration(batch.Excluded)} · 공백 {Duration(batch.Gap)}" +
            (tiles.SelectedIndex == 1 ? " · 세밀 분석" : "");
        if (batch.Files.Length == 0)
            preview.Text += "\n이 기간에 분석할 녹화가 없습니다.";
        preview.ToolTip = "분석은 작업에 들어가는 파일별 시간의 합입니다. 제외와 공백은 카메라별 시간축을 합산합니다.";
        string modelPath = model.Text == BuiltInModelName ? BuiltInModelPath : model.Text;
        if (batch.Files.Length > 0 && File.Exists(modelPath) &&
            priority.SelectedItem is PriorityChoice rank &&
            size.Text.ToLowerInvariant().Split('x', StringSplitOptions.TrimEntries) is [var width, var height] &&
            int.TryParse(width, out var w) && int.TryParse(height, out var h) && w > 0 && h > 0)
        {
            var motion = sampling.SelectedIndex == 1
                ? new MotionOptions { Enabled = false, DynamicInterval = TimeSpan.FromMilliseconds(100) }
                : new MotionOptions
                {
                    CheckInterval = TimeSpan.FromMilliseconds(125),
                    ConsecutiveChecks = 1,
                    ChangedFraction = 0.005,
                    StaticInterval = TimeSpan.FromSeconds(2)
                };
            Selections = batch.Files.Select(file => new AnalysisJobSelection(file.Video, range, excludes, modelPath, w, h, rank.Value,
                detail.SelectedIndex == 1 ? DetailMode.Immediate : DetailMode.OnSearch, execution.SelectedIndex == 0, motion, file,
                TileGrid: tiles.SelectedIndex == 1 ? 2 : 1)).ToArray();
        }
        else if (batch.Files.Length > 0)
        {
            advanced.IsExpanded = true;
            preview.Text += File.Exists(modelPath)
                ? "\n고급 설정의 입력 크기를 416x416 형식으로 입력하세요."
                : "\n분석 모델 파일이 없습니다. 고급 설정에서 모델을 선택하세요.";
        }
        AllowSave(Selections.Length > 0);
    }

    private void ShowInvalidRange(string message)
    {
        preview.Text = message;
        files.ItemsSource = null;
        cachedPlan = null;
        AllowSave(false);
    }

    private static string Duration(TimeSpan duration) => duration < TimeSpan.FromMinutes(1)
        ? $"{duration.TotalSeconds:0.###}초" : $"{(long)duration.TotalHours:N0}:{duration.Minutes:00}:{duration.Seconds:00}";

    internal static bool TryParseExclusions(string text, out RecurringExclusion[] exclusions)
    {
        var parsed = new List<RecurringExclusion>();
        foreach (string line in text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Split('-', StringSplitOptions.TrimEntries) is not [var start, var end] ||
                !TimeOnly.TryParseExact(start, ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var first) ||
                !TimeOnly.TryParseExact(end, ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var last) ||
                first == last)
            {
                exclusions = [];
                return false;
            }
            parsed.Add(new RecurringExclusion(first, last));
        }
        exclusions = parsed.ToArray();
        return true;
    }
}
