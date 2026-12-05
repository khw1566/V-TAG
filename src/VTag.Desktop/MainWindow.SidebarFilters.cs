using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace VTag.Desktop;

public partial class MainWindow
{
    private (DateTimeOffset Start, DateTimeOffset End)? eventTimeFilter;
    private (DateTimeOffset Start, DateTimeOffset End)? detailTimeFilter;

    private void SetupSidebarFilters()
    {
        foreach (var combo in new[] { EventCameraFilter, DetailCameraFilter })
        {
            combo.Items.Add(new ComboBoxItem { Content = "재생 화면", ToolTip = "재생 화면의 선택 카메라 또는 전체 합계 기준" });
            combo.Items.Add(new ComboBoxItem { Content = "모든 카메라", ToolTip = "카메라를 가리지 않고 표시" });
            foreach (var camera in playback.Cameras)
                combo.Items.Add(new ComboBoxItem { Content = $"카메라 {camera.Id:00}", Tag = camera, ToolTip = camera.Name });
            combo.SelectedIndex = 0;
        }
    }

    private Camera? FilterCamera(ComboBox combo) => combo.SelectedIndex == 0
        ? AllCameras.IsChecked == true ? null : selectedCamera
        : (combo.SelectedItem as ComboBoxItem)?.Tag as Camera;

    private (DateTimeOffset Start, DateTimeOffset End) FilterTime(bool detail) =>
        ActiveTimeFilter(detail) ?? (viewStart, viewEnd);

    private (DateTimeOffset Start, DateTimeOffset End)? ActiveTimeFilter(bool detail)
    {
        var filter = detail ? detailTimeFilter : eventTimeFilter;
        return filter is { } range && range.Start >= DayStart && range.End <= DayEnd ? range : null;
    }

    private void UpdateTimeFilterButtons()
    {
        ResetEventRange.IsEnabled = ActiveTimeFilter(false) is not null;
        ResetDetailRange.IsEnabled = ActiveTimeFilter(true) is not null;
    }

    private void ToggleEventFilters(object sender, RoutedEventArgs e) => EventFilterPopup.IsOpen = !EventFilterPopup.IsOpen;
    private void ToggleDetailFilters(object sender, RoutedEventArgs e) => DetailFilterPopup.IsOpen = !DetailFilterPopup.IsOpen;

    private void FocusSidebarFilters(object sender, EventArgs e) =>
        (sender == DetailFilterPopup ? DetailObjectFilter : ObjectFilter).Focus();

    private void CloseSidebarFiltersByKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || Keyboard.FocusedElement is ComboBox { IsDropDownOpen: true })
            return;
        CloseSidebarFilters(DetailFilterPopup.IsOpen);
        e.Handled = true;
    }

    private void CloseSidebarFilters(bool detail)
    {
        Popup popup = detail ? DetailFilterPopup : EventFilterPopup;
        popup.IsOpen = false;
        (detail ? DetailFilterButton : EventFilterButton).Focus();
    }

    private void EditSidebarRange(object sender, RoutedEventArgs e)
    {
        bool detail = sender == EditDetailTime;
        CloseSidebarFilters(detail);
        SetPlaying(false);
        var range = FilterTime(detail);
        var dialog = new EventRangeDialog(DayStart, range.Start, range.End) { Owner = this };
        if (dialog.ShowDialog() == true)
            SetSidebarRange(detail, (dialog.Start, dialog.End));
    }

    private void ResetSidebarRange(object sender, RoutedEventArgs e)
    {
        bool detail = sender == ResetDetailRange;
        CloseSidebarFilters(detail);
        SetSidebarRange(detail, null);
    }

    private void SetSidebarRange(bool detail, (DateTimeOffset Start, DateTimeOffset End)? range)
    {
        if (detail)
        {
            detailTimeFilter = range;
            detailRevision++;
            RequestDetailRefresh();
        }
        else
        {
            eventTimeFilter = range;
            RefreshReport();
        }
        UpdateTimeFilterButtons();
    }
}
