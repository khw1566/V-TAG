using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Shapes;

namespace VTag.Desktop;

/// <summary>
/// 상태에 따라 아이콘이 바뀌는 버튼의 내용, 툴팁과 접근성 이름을 함께 바꾼다.
/// 아이콘만 있는 버튼도 화면 낭독기와 툴팁에서 같은 동작 이름을 쓰게 한다.
/// </summary>
internal static class IconContent
{
    public static void SetIcon(ButtonBase button, string iconKey, string name, string? tip = null)
    {
        button.Content = CreateIcon(iconKey);
        Describe(button, name, tip);
    }

    public static void SetIconLabel(ButtonBase button, string iconKey, string label, string? tip = null)
    {
        var content = new StackPanel { Orientation = Orientation.Horizontal };
        content.Children.Add(CreateIcon(iconKey));
        content.Children.Add(new TextBlock { Text = label, Style = (Style)Application.Current.FindResource("IconLabel") });
        button.Content = content;
        Describe(button, label, tip);
    }

    private static Path CreateIcon(string iconKey) => new()
    {
        Style = (Style)Application.Current.FindResource("Icon"),
        Data = (Geometry)Application.Current.FindResource(iconKey)
    };

    private static void Describe(ButtonBase button, string name, string? tip)
    {
        button.ToolTip = tip is null || tip.StartsWith(name, StringComparison.Ordinal) ? tip ?? name : $"{name} · {tip}";
        AutomationProperties.SetName(button, name);
    }
}
