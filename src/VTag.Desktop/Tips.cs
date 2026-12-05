using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace VTag.Desktop;

/// <summary>Tooltips for the options inside drop-down and list controls.</summary>
internal static class Tips
{
    /// <summary>A drop-down whose fixed options each explain themselves.</summary>
    internal static ComboBox Options(int selected, params (string Label, string Tip)[] options)
    {
        var combo = new ComboBox();
        foreach (var (label, tip) in options)
            combo.Items.Add(new ComboBoxItem { Content = label, ToolTip = tip });
        combo.SelectedIndex = selected;
        return combo;
    }

    /// <summary>Shows a property of each bound item, which also reveals values the control trims.</summary>
    internal static Style FromBinding(string path)
    {
        var style = new Style(typeof(Control));
        style.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, Application.Current.FindResource("FocusRing")));
        style.Setters.Add(new Setter(FrameworkElement.ToolTipProperty, new Binding(path)));
        return style;
    }
}
