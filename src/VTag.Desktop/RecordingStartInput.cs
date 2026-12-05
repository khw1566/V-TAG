using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace VTag.Desktop;

internal sealed class RecordingStartInput : StackPanel
{
    private readonly Calendar calendar = new()
    {
        DisplayDateStart = new DateTime(1901, 1, 1), DisplayDateEnd = new DateTime(9998, 12, 31)
    };
    private bool syncing;

    internal RecordingStartInput(TextBox text, string subject = "촬영", string id = "RecordingStart",
        bool offerNow = true)
    {
        Orientation = Orientation.Horizontal;
        Margin = new Thickness(0, 0, 0, 9);
        AutomationProperties.SetName(text, offerNow ? $"{subject} 시작" : $"{subject} 시각");
        AutomationProperties.SetAutomationId(text, $"{id}Text");
        AutomationProperties.SetName(calendar, $"{subject} 날짜");
        AutomationProperties.SetAutomationId(calendar, $"{id}Calendar");

        var choose = new Button
        {
            Style = (Style)Application.Current.FindResource("IconButton"),
            Content = new System.Windows.Shapes.Path
            {
                Style = (Style)Application.Current.FindResource("Icon"),
                Data = (Geometry)Application.Current.FindResource("CalendarIcon")
            },
            ToolTip = "캘린더에서 날짜를 선택합니다. 입력한 시각은 유지합니다.",
            Margin = new Thickness(0, 0, 6, 0)
        };
        AutomationProperties.SetName(choose, $"{subject} 날짜");
        var popup = new Popup { PlacementTarget = choose, Placement = PlacementMode.Bottom, StaysOpen = false, Child = calendar };
        choose.Click += (_, _) =>
        {
            if (popup.IsOpen)
            {
                popup.IsOpen = false;
                return;
            }
            var date = RecordingDateInput.TryParse(text.Text, out var entered) ? entered : DateTimeOffset.Now.ToOffset(RecordingProject.Offset);
            calendar.DisplayDate = date.Date;
            calendar.DisplayMode = CalendarMode.Month;
            popup.IsOpen = true;
        };
        popup.Opened += (_, _) => calendar.Focus();
        calendar.PreviewKeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape)
            {
                popup.IsOpen = false;
                choose.Focus();
                args.Handled = true;
            }
        };
        calendar.SelectedDatesChanged += (_, _) =>
        {
            if (syncing || calendar.SelectedDate is not DateTime date)
                return;
            var time = RecordingDateInput.TryParse(text.Text, out var entered)
                ? entered : new DateTimeOffset(date.Date, RecordingProject.Offset);
            text.Text = RecordingDateInput.Format(RecordingDateInput.WithDate(date, time));
            popup.IsOpen = false;
            text.Focus();
        };
        text.TextChanged += (_, _) => SyncDate();
        SyncDate();

        var now = new Button { Content = "현재 시각", ToolTip = "현재 프로젝트 시각을 촬영 시작에 입력합니다." };
        AutomationProperties.SetAutomationId(now, "RecordingStartNow");
        now.Click += (_, _) => text.Text = RecordingDateInput.Format(DateTimeOffset.Now);
        Children.Add(choose);
        if (offerNow)
            Children.Add(now);
        Children.Add(popup);

        void SyncDate()
        {
            syncing = true;
            calendar.SelectedDate = RecordingDateInput.TryParse(text.Text, out var entered) ? entered.Date : null;
            syncing = false;
        }
    }
}
