using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace VTag.Desktop;

/// <summary>Status details, narrow-window sidebar folding and window-wide shortcuts.</summary>
public partial class MainWindow
{
    // Below this window width the video column keeps priority over the side panel.
    internal const double SidebarAutoFoldWidth = 1100;
    private bool sidebarCollapsedByWidth;
    private bool sidebarCollapsedByUser;
    private bool? narrowWindow;

    private void InitializeUiFeedback()
    {
        DependencyPropertyDescriptor.FromProperty(ToolTipProperty, typeof(TextBlock))
            .AddValueChanged(Status, (_, _) => UpdateStatusDetails());
        DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock))
            .AddValueChanged(Status, (_, _) => UpdateStatusDetails());
        SizeChanged += (_, _) => { ApplySidebarWidthRule(); ApplyLegendWidthRule(); };
        Loaded += (_, _) => { ApplySidebarWidthRule(); ApplyLegendWidthRule(); RefreshStartGuide(); };
        PreviewKeyDown += HandleShortcutKeys;
        PlayButton.ToolTip = "재생 (Space)";
    }

    // Narrow windows keep the legend to one row of swatches; each name moves to its tooltip.
    internal const double CompactLegendWidth = 900;

    private void AddLegendItem(StackPanel item, string label)
    {
        item.Background = Drawing.Brush("Paper");
        item.ToolTip = label;
        AutomationProperties.SetName(item, label);
        Legend.Children.Add(item);
    }

    private void ApplyLegendWidthRule()
    {
        var visibility = IsLoaded && ActualWidth < CompactLegendWidth ? Visibility.Collapsed : Visibility.Visible;
        foreach (var label in Legend.Children.OfType<StackPanel>().SelectMany(item => item.Children.OfType<TextBlock>()))
            label.Visibility = visibility;
    }

    /// <summary>While no job exists, the job tab shows the three first steps and marks the next one.</summary>
    private void RefreshStartGuide()
    {
        if (realProject is not { } project)
            return;
        string[] steps = ["1. 영상 등록", "2. 분석 시작", "3. 이벤트 확인"];
        int next = project.Range is null ? 0 : !project.HasAnalysis ? 1 : 2;
        RealJobEmpty.Inlines.Clear();
        for (int index = 0; index < steps.Length; index++)
        {
            if (index > 0)
                RealJobEmpty.Inlines.Add(new System.Windows.Documents.LineBreak());
            RealJobEmpty.Inlines.Add(new System.Windows.Documents.Run(steps[index])
            {
                FontWeight = index == next ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = Drawing.Brush(index == next ? "Ink" : "Muted")
            });
        }
        RealJobEmpty.ToolTip = "영상을 등록하고 분석을 시작하면 장치와 진행률이 여기에 표시됩니다. 저장한 분석은 결과 열기로 연결합니다.";
        AutomationProperties.SetName(RealJobEmpty, $"{string.Join(", ", steps)}. 다음 단계 {steps[next]}");
    }

    private void UpdateStatusDetails()
    {
        bool hasDetails = StatusDetailText() is { Length: > 0 };
        StatusDetails.Visibility = hasDetails ? Visibility.Visible : Visibility.Collapsed;
        AutomationProperties.SetHelpText(Status, hasDetails ? "상태 자세히 버튼으로 원인을 확인할 수 있습니다." : "");
    }

    private string? StatusDetailText() => Status.ToolTip switch
    {
        string text when !string.IsNullOrWhiteSpace(text) => text,
        ToolTip { Content: string text } when !string.IsNullOrWhiteSpace(text) => text,
        _ => null
    };

    private void ShowStatusDetails(object sender, RoutedEventArgs e)
    {
        if (StatusDetailText() is not { } detail)
            return;
        new StatusDetailDialog(Status.Text, detail) { Owner = this }.ShowDialog();
        StatusDetails.Focus();
    }

    private void ApplySidebarWidthRule()
    {
        if (!IsLoaded)
            return;
        bool narrow = ActualWidth < SidebarAutoFoldWidth;
        if (narrow == narrowWindow)
            return;
        narrowWindow = narrow;
        if (narrow && expandedSidebar is null)
        {
            ToggleFeedSidebar(this, new RoutedEventArgs());
            sidebarCollapsedByWidth = true;
        }
        else if (!narrow && sidebarCollapsedByWidth && !sidebarCollapsedByUser)
        {
            RestoreFeedSidebar();
        }
    }

    private void ToggleSidebarByUser(object sender, RoutedEventArgs e)
    {
        bool collapse = expandedSidebar is null;
        ToggleFeedSidebar(sender, e);
        sidebarCollapsedByUser = collapse;
        sidebarCollapsedByWidth = false;
    }

    private void HandleShortcutKeys(object sender, KeyEventArgs e)
    {
        if (e.Handled || DayPopup.IsOpen)
            return;
        var modifiers = Keyboard.Modifiers;
        if (modifiers == ModifierKeys.Control && e.Key == Key.F)
        {
            OpenEvents(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (modifiers == ModifierKeys.Control && e.Key == Key.S)
        {
            SaveSelected(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (modifiers == ModifierKeys.None && e.Key == Key.Space && !UsesSpaceItself(e.OriginalSource) &&
                 PlayButton.IsEnabled && PlayButton.IsVisible)
        {
            TogglePlayback(PlayButton, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    // Space keeps its native meaning in text, buttons, lists, menus and other selectors.
    private static bool UsesSpaceItself(object source) => source is TextBoxBase or ButtonBase or ComboBox or
        ComboBoxItem or ListBoxItem or ListBox or MenuItem or Slider or Calendar or TabItem or ScrollBar;
}

internal sealed class StatusDetailDialog : Window
{
    public StatusDetailDialog(string title, string detail)
    {
        Title = string.IsNullOrWhiteSpace(title) ? "상태 자세히" : title;
        Style = (Style)Application.Current.FindResource(typeof(Window));
        Width = 460;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;

        var text = new TextBox
        {
            Text = detail, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 260, MinHeight = 64,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Padding = new Thickness(6),
            Margin = new Thickness(0, 0, 0, 12)
        };
        AutomationProperties.SetName(text, "상태 내용");
        var copy = new Button { Content = "복사", MinWidth = 62, Margin = new Thickness(0, 0, 6, 0),
            ToolTip = "내용을 클립보드에 복사합니다." };
        copy.Click += (_, _) =>
        {
            try
            {
                Clipboard.SetText(detail);
                copy.Content = "복사됨";
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                copy.Content = "복사 실패";
            }
        };
        var logs = new Button { Content = "로그 폴더", MinWidth = 62, Margin = new Thickness(0, 0, 6, 0),
            ToolTip = $"오류 기록이 남는 폴더를 엽니다. 기록은 {VTag.Media.AppLog.RetentionDays}일 동안 보관합니다." };
        AutomationProperties.SetName(logs, "로그 폴더 열기");
        logs.Click += (_, _) => OpenLogFolder();
        var close = new Button { Content = "닫기", MinWidth = 62, IsCancel = true, IsDefault = true, ToolTip = "창을 닫습니다. (Esc)" };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(logs);
        actions.Children.Add(copy);
        actions.Children.Add(close);
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(text);
        panel.Children.Add(actions);
        Content = panel;
        Loaded += (_, _) => text.Focus();
    }

    internal static void OpenLogFolder()
    {
        try
        {
            System.IO.Directory.CreateDirectory(VTag.Media.AppLog.Directory);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(VTag.Media.AppLog.Directory)
            {
                UseShellExecute = true
            });
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException
            or System.ComponentModel.Win32Exception)
        {
            VTag.Media.AppLog.Error("Could not open the log folder", error);
            MessageBox.Show($"로그 폴더를 열지 못했습니다.\n{VTag.Media.AppLog.Directory}", "로그 폴더",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
