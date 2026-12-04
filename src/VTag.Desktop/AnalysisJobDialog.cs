using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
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
    PlannedVideo? Plan = null, TrackingOptions? Tracking = null, string? ClockVersion = null);

internal sealed class AnalysisJobDialog : InputDialog
{
    private const string BuiltInModelName = "YOLOX-Nano";
    private const string BuiltInModelSize = "416x416";
    internal static readonly string BuiltInModelPath =
        Path.Combine(AppContext.BaseDirectory, "Models", "yolox-nano-vtag.onnx");

    private sealed record VideoChoice(RegisteredVideo? Video)
    {
        public string Label => Video is null ? "기간 내 전체" :
            $"{Path.GetFileName(Video.Source.Path)}  {Video.Start.ToOffset(RecordingProject.Offset):yyyy-MM-dd HH:mm:ss}";
    }

    private readonly RegisteredVideo[] videos;
    private readonly Func<RegisteredVideo[], TimeRange, RecurringExclusion[], AnalysisBatchPlan> plan;
    private (RegisteredVideo? Video, TimeRange Range, string Exclusions, AnalysisBatchPlan Plan)? cachedPlan;
    private readonly TextBlock preview = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };

    private readonly ComboBox video;
    private readonly TextBox start = new();
    private readonly TextBox end = new();
    private readonly TextBox exclusions = new() { AcceptsReturn = true, Height = 52, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    private readonly TextBox model = new() { IsReadOnly = true, Text = BuiltInModelName };
    private readonly TextBox size = new() { Text = BuiltInModelSize, IsReadOnly = true };
    private readonly TextBox priority = new() { Text = "3" };
    private readonly ComboBox detail = new() { ItemsSource = new[] { "검색 시", "즉시" }, SelectedIndex = 0 };
    private readonly ComboBox execution = new() { ItemsSource = new[] { "바로 실행", "대기열 추가" }, SelectedIndex = 0 };
    private readonly ComboBox sampling = new() { ItemsSource = new[] { "균형", "정밀" }, SelectedIndex = 0 };
    internal AnalysisJobSelection[] Selections { get; private set; } = [];

    internal AnalysisJobDialog(RegisteredVideo[] videos, DateTimeOffset from, DateTimeOffset to,
        Func<RegisteredVideo[], TimeRange, RecurringExclusion[], AnalysisBatchPlan> plan)
        : base("분석 시작", maxFieldsHeight: 515, confirmLabel: "분석 시작")
    {
        Width = 455;
        this.videos = videos;
        this.plan = plan;
        var choices = videos.Select(item => new VideoChoice(item)).ToList();
        if (choices.Count > 1)
            choices.Insert(0, new VideoChoice(null));
        video = new ComboBox { ItemsSource = choices, DisplayMemberPath = "Label", SelectedIndex = 0 };
        start.Text = RecordingDateInput.Format(from);
        end.Text = RecordingDateInput.Format(to);
        const string timeTip = "보정된 UTC+09:00 시각을 yyyy-MM-dd HH:mm:ss 형식으로 입력합니다.";
        start.ToolTip = end.ToolTip = timeTip;
        exclusions.ToolTip = "매일 제외할 시간대를 한 줄에 하나씩 입력합니다. 예: 22:00-06:00";
        size.ToolTip = "ONNX 모델의 입력 가로x세로 픽셀 크기";
        model.ToolTip = File.Exists(BuiltInModelPath)
            ? "사람과 차량을 감지하는 기본 모델입니다."
            : "기본 모델 파일을 찾을 수 없습니다. 사용자 모델을 선택하세요.";
        priority.ToolTip = "정수로 입력합니다. 숫자가 클수록 먼저 처리합니다.";
        detail.ToolTip = "기본 분석 뒤 바로 상세 분석하거나 상세 검색이 요청할 때 실행합니다.";
        execution.ToolTip = "바로 실행은 워커를 시작합니다. 대기열 추가는 작업을 등록합니다.";
        sampling.ToolTip = "균형은 움직임을 기준으로 검사합니다. 정밀은 움직임과 관계없이 초당 최대 10프레임을 검사합니다.";
        AddField("등록 영상", video);
        AddPair("시작 시각", start, "종료 시각", end);
        AddField("제외 시간", exclusions);
        AutomationProperties.SetAutomationId(preview, "AnalysisPreview");
        AutomationProperties.SetLiveSetting(preview, AutomationLiveSetting.Polite);
        Fields.Children.Add(preview);
        AddField("ONNX 모델", model);
        var browse = new Button { Content = "모델 변경",
            ToolTip = "기본 모델 대신 호환되는 객체 탐지 ONNX 파일을 사용합니다.",
            Margin = new Thickness(0, 0, 6, 0) };
        browse.Click += (_, _) =>
        {
            var file = new OpenFileDialog { Filter = "ONNX 모델|*.onnx" };
            if (file.ShowDialog(this) == true)
            {
                if (model.Text == BuiltInModelName)
                    size.Text = "640x640";
                model.Text = file.FileName;
            }
        };
        var reset = new Button { Content = "기본 모델", IsEnabled = false,
            ToolTip = "기본 YOLOX-Nano 모델과 입력 크기로 돌아갑니다." };
        reset.Click += (_, _) => model.Text = BuiltInModelName;
        var modelActions = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        modelActions.Children.Add(browse);
        modelActions.Children.Add(reset);
        Fields.Children.Add(modelActions);
        AddPair("입력 크기", size, "우선순위", priority);
        AddPair("상세 분석", detail, "실행 방식", execution);
        AddField("탐지 모드", sampling);
        AutomationProperties.SetAutomationId(start, "AnalysisStart");
        AutomationProperties.SetAutomationId(end, "AnalysisEnd");
        AutomationProperties.SetAutomationId(exclusions, "AnalysisExclusions");
        AutomationProperties.SetAutomationId(model, "AnalysisModel");
        AutomationProperties.SetAutomationId(size, "AnalysisInputSize");
        AutomationProperties.SetAutomationId(priority, "AnalysisPriority");
        AutomationProperties.SetAutomationId(detail, "AnalysisDetailMode");
        AutomationProperties.SetAutomationId(execution, "AnalysisExecution");
        AutomationProperties.SetAutomationId(sampling, "AnalysisSampling");

        foreach (var input in new[] { start, end, exclusions, size, priority })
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
        foreach (var input in new[] { video, detail, execution, sampling })
            input.SelectionChanged += (_, _) => Validate();
        Loaded += (_, _) => start.Focus();
        Validate();
    }

    private void AddPair(string first, FrameworkElement left, string second, FrameworkElement right)
    {
        var pair = new UniformGrid { Columns = 2 };
        var leading = new StackPanel { Margin = new Thickness(0, 0, 4, 0) };
        var trailing = new StackPanel { Margin = new Thickness(4, 0, 0, 0) };
        AddField(first, left, leading);
        AddField(second, right, trailing);
        pair.Children.Add(leading);
        pair.Children.Add(trailing);
        Fields.Children.Add(pair);
    }

    private void Validate()
    {
        Selections = [];
        SetConfirmLabel(execution.SelectedIndex == 0 ? "분석 시작" : "대기열 추가");
        if (!RecordingDateInput.TryParse(start.Text, out var first) ||
            !RecordingDateInput.TryParse(end.Text, out var last) || first >= last)
        {
            preview.Text = "시작과 종료 시각을 확인하세요.";
            AllowSave(false);
            return;
        }
        if (!TryParseExclusions(exclusions.Text, out var excludes))
        {
            preview.Text = "제외 시간은 22:00-06:00 형식으로 입력하세요.";
            AllowSave(false);
            return;
        }
        var range = new TimeRange(first, last);
        var single = (video.SelectedItem as VideoChoice)?.Video;
        if (cachedPlan is not { } cached || cached.Video != single || cached.Range != range || cached.Exclusions != exclusions.Text)
            cachedPlan = (single, range, exclusions.Text, plan(single is null ? videos : [single], range, excludes));
        var batch = cachedPlan.Value.Plan;
        preview.Text = $"{batch.Files.Length:N0}개 파일 · 분석 {Duration(batch.Duration)}\n제외 {Duration(batch.Excluded)} · 공백 {Duration(batch.Gap)}";
        if (batch.Files.Length == 0)
            preview.Text += "\n이 기간에 분석할 녹화가 없습니다.";
        preview.ToolTip = "분석은 작업에 들어가는 파일별 시간의 합입니다. 제외와 공백은 선택한 시간축 기준입니다.\n" +
            string.Join("\n", batch.Files.Take(12).Select(file => $"{Path.GetFileName(file.Video.Source.Path)}  ·  {Duration(file.Duration)}"));
        string modelPath = model.Text == BuiltInModelName ? BuiltInModelPath : model.Text;
        if (batch.Files.Length > 0 && File.Exists(modelPath) &&
            int.TryParse(priority.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rank) &&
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
            Selections = batch.Files.Select(file => new AnalysisJobSelection(file.Video, range, excludes, modelPath, w, h, rank,
                detail.SelectedIndex == 1 ? DetailMode.Immediate : DetailMode.OnSearch, execution.SelectedIndex == 0, motion, file)).ToArray();
        }
        AllowSave(Selections.Length > 0);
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
