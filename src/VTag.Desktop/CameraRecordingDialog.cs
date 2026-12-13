using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using VTag.Media;
using VTag.Storage;

namespace VTag.Desktop;

internal sealed record CameraRecordingSelection(CameraDevice Device, Camera Channel, CameraCaptureOptions Capture,
    bool AutoAnalyze, int Priority, DetailMode Detail);

internal sealed class CameraRecordingDialog : InputDialog
{
    private readonly ICameraRecorder recorder;
    private readonly CameraRecordingSelection? previous;
    private readonly CancellationTokenSource lifetime = new();
    private readonly ComboBox input = new() { DisplayMemberPath = nameof(CameraDevice.Name) };
    private readonly ComboBox channel = new() { DisplayMemberPath = nameof(Camera.Name) };
    private readonly ComboBox mode = new() { DisplayMemberPath = nameof(ModeChoice.Label) };
    private readonly TextBox folder = new() { IsReadOnly = true };
    private readonly TextBox interval = new();
    private readonly CheckBox automatic = new() { Content = "자동 분석" };
    private readonly TextBox priority = new();
    private readonly ComboBox detail = Tips.Options(0, ("검색 시", "상세 검색에서 요청할 때 속성을 분석합니다."),
        ("즉시", "기본 분석 직후 속성을 분석합니다."));
    private readonly TextBlock deviceState = new() { Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock validation = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button refresh = new() { Style = (Style)Application.Current.FindResource("IconButton") };
    private bool loading;
    private bool closed;

    private sealed record ModeChoice(CameraMode? Mode)
    {
        public string Label => Mode is { } value
            ? $"{value.Resolution} · {value.FrameRate} fps · {(value.PixelFormat ?? value.Codec)?.ToUpperInvariant()}"
            : "자동";
    }

    internal CameraRecordingSelection? Selection { get; private set; }

    internal CameraRecordingDialog(ICameraRecorder recorder, IReadOnlyList<Camera> cameras, Camera selected,
        CameraRecordingSelection? previous) : base("카메라 녹화", maxFieldsHeight: 510, confirmLabel: "녹화 시작")
    {
        this.recorder = recorder;
        this.previous = previous;
        Width = 418;
        channel.ItemsSource = cameras;
        input.ItemContainerStyle = Tips.FromBinding(nameof(CameraDevice.Name));
        channel.ItemContainerStyle = Tips.FromBinding(nameof(Camera.Name));
        mode.ItemContainerStyle = Tips.FromBinding(nameof(ModeChoice.Label));
        channel.SelectedItem = selected;
        folder.Text = previous?.Capture.Folder ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "V-TAG");
        interval.Text = (previous?.Capture.IntervalSeconds ?? 60).ToString(CultureInfo.InvariantCulture);
        automatic.IsChecked = previous?.AutoAnalyze ?? true;
        priority.Text = (previous?.Priority ?? 3).ToString(CultureInfo.InvariantCulture);
        detail.SelectedIndex = previous?.Detail == DetailMode.Immediate ? 1 : 0;

        input.ToolTip = "사용할 USB 웹캠 또는 노트북 내장 카메라";
        mode.ToolTip = "자동은 카메라 기본값을 사용합니다. 나머지는 장치가 제공한 해상도, 프레임률과 형식입니다.";
        channel.ToolTip = "저장된 영상 및 분석 결과를 표시할 V-TAG 카메라 번호";
        folder.ToolTip = folder.Text;
        interval.ToolTip = "5~3600초. 이 간격으로 MP4를 닫고 자동 분석을 사용하면 작업을 등록합니다.";
        automatic.ToolTip = "저장이 끝난 구간을 기본 YOLOX-Nano 모델로 분석합니다.";
        priority.ToolTip = "숫자가 클수록 대기 중인 작업을 먼저 처리합니다.";
        detail.ToolTip = "기본 분석 직후 또는 상세 검색에 요청이 들어올 때 속성을 분석합니다.";

        AutomationProperties.SetAutomationId(input, "CaptureDevice");
        AutomationProperties.SetAutomationId(channel, "CaptureChannel");
        AutomationProperties.SetAutomationId(mode, "CaptureMode");
        AutomationProperties.SetAutomationId(folder, "CaptureFolder");
        AutomationProperties.SetAutomationId(interval, "CaptureInterval");
        AutomationProperties.SetAutomationId(automatic, "CaptureAutomatic");
        AutomationProperties.SetAutomationId(priority, "CapturePriority");
        AutomationProperties.SetAutomationId(detail, "CaptureDetail");

        AddHeading("영상 입력");
        DockPanel devices = new();
        refresh.Margin = new Thickness(6, 0, 0, 0);
        IconContent.SetIcon(refresh, "RefreshIcon", "새로 고침", "연결된 Windows 카메라를 다시 검색합니다.");
        DockPanel.SetDock(refresh, Dock.Right);
        devices.Children.Add(refresh);
        devices.Children.Add(input);
        var deviceLabel = AddField("카메라", devices);
        deviceLabel.Target = input;
        AutomationProperties.SetLabeledBy(input, deviceLabel);
        Fields.Children.Add(deviceState);
        AddField("저장 카메라", channel);
        AddField("영상 모드", mode);
        var browse = new Button { Content = "폴더 선택", ToolTip = "녹화 MP4를 저장할 폴더를 선택합니다.",
            Margin = new Thickness(6, 0, 0, 8) };
        DockPanel location = new();
        DockPanel.SetDock(browse, Dock.Right);
        location.Children.Add(browse);
        location.Children.Add(folder);
        var folderLabel = AddField("저장 위치", location);
        folderLabel.Target = folder;
        AutomationProperties.SetLabeledBy(folder, folderLabel);
        browse.Click += (_, _) =>
        {
            var picker = new OpenFolderDialog { Title = "녹화 저장 폴더" };
            if (Directory.Exists(folder.Text))
                picker.InitialDirectory = folder.Text;
            if (picker.ShowDialog(this) == true)
                folder.Text = picker.FolderName;
        };

        Fields.Children.Add(new Separator { Margin = new Thickness(0, 6, 0, 12) });
        AddHeading("주기 분석");
        AddField("구간 초", interval);
        automatic.Margin = new Thickness(0, 0, 0, 9);
        Fields.Children.Add(automatic);
        AddPair("우선순위", priority, "상세 분석", detail);
        Fields.Children.Add(validation);

        input.SelectionChanged += async (_, _) =>
        {
            if (!loading)
                await RefreshDevicesAsync(reload: false);
        };
        foreach (var choice in new[] { channel, mode, detail })
            choice.SelectionChanged += (_, _) => Validate();
        foreach (var box in new[] { folder, interval, priority })
            box.TextChanged += (_, _) => Validate();
        automatic.Checked += (_, _) => Validate();
        automatic.Unchecked += (_, _) => Validate();
        refresh.Click += async (_, _) => await RefreshDevicesAsync();
        Loaded += async (_, _) =>
        {
            await RefreshDevicesAsync();
            if (!closed)
                (input.Items.Count > 0 ? (Control)input : refresh).Focus();
        };
        Closed += (_, _) =>
        {
            closed = true;
            lifetime.Cancel();
            lifetime.Dispose();
        };
        Validate();
    }

    private async Task RefreshDevicesAsync(bool reload = true)
    {
        if (loading)
            return;

        var selected = input.SelectedItem as CameraDevice;
        string? preferredDevice = selected?.InputName ?? previous?.Device.InputName;
        CameraMode? preferredMode = reload
            ? mode.SelectedItem is ModeChoice current ? current.Mode : previous?.Capture.Mode
            : null;
        bool listed = !reload;
        loading = true;
        deviceState.Visibility = Visibility.Visible;
        deviceState.Text = "검색 중";
        refresh.IsEnabled = input.IsEnabled = mode.IsEnabled = false;
        mode.ItemsSource = null;
        Validate();
        try
        {
            if (reload)
            {
                var cameras = await recorder.ListDevicesAsync(lifetime.Token);
                if (closed)
                    return;
                listed = true;
                input.ItemsSource = cameras;
                input.SelectedItem = cameras.FirstOrDefault(item => item.InputName == preferredDevice) ?? cameras.FirstOrDefault();
            }

            if (input.SelectedItem is not CameraDevice camera)
            {
                deviceState.Text = "카메라 연결과 Windows 카메라 접근 권한을 확인하세요.";
                return;
            }

            var modes = await recorder.ListModesAsync(camera, lifetime.Token);
            if (closed)
                return;
            SetModes(modes, camera.InputName == preferredDevice ? preferredMode : null);
            deviceState.Visibility = modes.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
            deviceState.Text = modes.Length == 0 ? "지원 모드를 읽지 못했습니다. 자동을 사용할 수 있습니다." : "";
        }
        catch (OperationCanceledException) when (closed) { }
        catch (MediaException error)
        {
            if (!closed)
            {
                if (!listed)
                    input.ItemsSource = null;
                if (input.SelectedItem is CameraDevice && error.Error != MediaError.ToolUnavailable)
                    SetModes([], null);
                deviceState.Text = error.Error == MediaError.ToolUnavailable
                    ? "FFmpeg를 설치하고 PATH에 등록하세요."
                    : ErrorText.Summary(error);
                deviceState.ToolTip = error.Message;
            }
        }
        finally
        {
            if (!closed)
            {
                loading = false;
                refresh.IsEnabled = true;
                input.IsEnabled = input.Items.Count > 0;
                mode.IsEnabled = mode.Items.Count > 0;
                Validate();
            }
        }
    }

    private void SetModes(CameraMode[] supported, CameraMode? preferred)
    {
        ModeChoice[] choices = [new(null), .. supported.Select(value => new ModeChoice(value))];
        mode.ItemsSource = choices;
        mode.SelectedItem = choices.FirstOrDefault(choice => choice.Mode == preferred) ?? choices[0];
    }

    private void AddHeading(string heading) => Fields.Children.Add(new TextBlock
    {
        Text = heading, Style = (Style)FindResource("SectionTitle"), Margin = new Thickness(0, 0, 0, 9)
    });

    private void AddPair(string first, Control left, string second, Control right)
    {
        Grid row = new();
        row.ColumnDefinitions.Add(new ColumnDefinition());
        row.ColumnDefinitions.Add(new ColumnDefinition());
        var leftFields = new StackPanel { Margin = new Thickness(0, 0, 5, 0) };
        var rightFields = new StackPanel { Margin = new Thickness(5, 0, 0, 0) };
        AddField(first, left, leftFields);
        AddField(second, right, rightFields);
        Grid.SetColumn(rightFields, 1);
        row.Children.Add(leftFields);
        row.Children.Add(rightFields);
        Fields.Children.Add(row);
    }

    private void Validate()
    {
        Selection = null;
        bool analyze = automatic.IsChecked == true;
        detail.IsEnabled = priority.IsEnabled = analyze;
        folder.ToolTip = folder.Text;
        int rank = 3;
        bool validInterval = int.TryParse(interval.Text, out int seconds) && seconds is >= 5 and <= 3600;
        string? error = !validInterval ? "구간은 5~3600초로 입력하세요."
            : !Path.IsPathFullyQualified(folder.Text) ? "저장 폴더를 선택하세요."
            : analyze && !int.TryParse(priority.Text, out rank) ? "우선순위는 정수로 입력하세요."
            : analyze && !File.Exists(AnalysisJobDialog.BuiltInModelPath) ? "기본 분석 모델을 찾을 수 없습니다."
            : null;
        validation.Text = error ?? "";
        validation.Visibility = error is null ? Visibility.Collapsed : Visibility.Visible;
        if (error is null && !loading && input.SelectedItem is CameraDevice device &&
            channel.SelectedItem is Camera target && mode.SelectedItem is ModeChoice choice)
        {
            Selection = new(device, target, new(folder.Text, seconds, choice.Mode), analyze, rank,
                detail.SelectedIndex == 1 ? DetailMode.Immediate : DetailMode.OnSearch);
        }
        AllowSave(Selection is not null);
    }
}
