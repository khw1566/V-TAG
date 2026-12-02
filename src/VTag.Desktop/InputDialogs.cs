using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace VTag.Desktop;

internal abstract class InputDialog : Window
{
    private readonly Button confirm;
    protected StackPanel Fields { get; } = new() { Margin = new Thickness(18) };

    protected InputDialog(string title)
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
        confirm = new Button { Content = "저장", IsDefault = true, MinWidth = 62, Margin = new Thickness(0, 0, 6, 0) };
        confirm.Click += (_, _) => DialogResult = true;
        actions.Children.Add(confirm);
        actions.Children.Add(new Button { Content = "취소", IsCancel = true, MinWidth = 62 });
        DockPanel.SetDock(actions, Dock.Bottom);
        panel.Children.Add(actions);
        panel.Children.Add(Fields);
        Content = panel;
    }

    protected void AllowSave(bool allowed) => confirm.IsEnabled = allowed;
}

internal sealed class TagDialog : InputDialog
{
    private readonly TextBox name = new() { Padding = new Thickness(5) };
    private readonly TextBox note = new()
    {
        Padding = new Thickness(5), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
        Height = 72, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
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

    private void AddField(string label, TextBox field)
    {
        Label caption = new() { Content = label, Target = field, Padding = new Thickness(0, 0, 0, 5) };
        AutomationProperties.SetLabeledBy(field, caption);
        Fields.Children.Add(caption);
        Fields.Children.Add(field);
        field.Margin = new Thickness(0, 0, 0, 8);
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
