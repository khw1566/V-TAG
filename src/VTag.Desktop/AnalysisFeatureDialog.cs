using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using VTag.Tracking;

namespace VTag.Desktop;

internal sealed class AnalysisFeatureDialog : InputDialog
{
    private readonly List<AnalysisFeature> items;
    private readonly List<ImagePoint> points = [];
    private readonly FeatureCanvas canvas;
    private readonly ComboBox kind = Tips.Options(0, ("계수선", "두 점을 잇는 선을 지나는 객체를 셉니다."),
        ("관심 구역", "구역의 진입, 이탈과 체류를 기록합니다."), ("접근 구역", "구역에 다가오는 객체를 기록합니다."));
    private readonly ComboBox direction = Tips.Options(0, ("양방향", "두 방향의 통과를 모두 셉니다."),
        ("음→양", "선의 음수 쪽에서 양수 쪽으로 지날 때만 셉니다."), ("양→음", "선의 양수 쪽에서 음수 쪽으로 지날 때만 셉니다."));
    private readonly TextBox name = new() { MinWidth = 110, MaxLength = 40 };
    private readonly ListBox list = new() { DisplayMemberPath = nameof(AnalysisFeature.Name), MaxHeight = 75 };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private bool selecting;

    internal AnalysisFeatureDialog(Camera camera, BitmapSource image, AnalysisFeature[] existing)
        : base("구역 설정", 645)
    {
        Width = 710;
        kind.Width = 112;
        direction.Width = 84;
        kind.ToolTip = "그릴 구역의 종류";
        direction.ToolTip = "점 순서가 선의 기준 방향입니다. 화살표가 계수할 통과 방향을 표시합니다.";
        name.ToolTip = "구역 이름. 다른 구역과 겹치지 않아야 합니다.";
        list.ToolTip = "저장할 구역 목록. 선택하면 수정할 수 있습니다.";
        items = existing.ToList();
        Fields.Children.Add(new TextBlock { Text = camera.Name, Margin = new Thickness(0, 0, 0, 5) });
        canvas = new FeatureCanvas(image, () => items, Draft, AddPoint) { Height = 300 };
        Fields.Children.Add(canvas);
        var inputs = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var (label, control) in new (string, FrameworkElement)[] { ("종류", kind), ("방향", direction), ("이름", name) })
        {
            var group = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
            AddField(label, control, group);
            inputs.Children.Add(group);
        }
        Fields.Children.Add(inputs);
        Fields.Children.Add(new WrapPanel
        {
            Children =
            {
                Action("구역 적용", "그린 모양을 목록에 추가하거나 선택 구역을 수정합니다.", Apply),
                Action("점 취소", "마지막 점을 지웁니다.", () => { if (points.Count > 0) points.RemoveAt(points.Count - 1); Refresh(); }),
                Action("새로 그리기", "선택을 해제하고 새 모양을 그립니다.", Clear),
                Action("구역 삭제", "선택 구역을 목록에서 제거합니다.", Remove)
            }
        });
        AddField("설정 구역", list);
        Fields.Children.Add(status);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        kind.SelectionChanged += (_, _) =>
        {
            if (!selecting)
                points.Clear();
            Refresh();
        };
        direction.SelectionChanged += (_, _) => Refresh();
        name.TextChanged += (_, _) => Refresh();
        list.SelectionChanged += (_, _) => LoadSelection();
        ReloadList();
        Refresh();
    }

    internal AnalysisFeature[] Features => items.ToArray();

    private static Button Action(string text, string tip, Action run)
    {
        var button = new Button { Content = text, ToolTip = tip, Margin = new Thickness(0, 0, 5, 4) };
        button.Click += (_, _) => run();
        return button;
    }

    private FeatureKind Kind => (FeatureKind)kind.SelectedIndex;
    private AnalysisFeature Draft() => new(name.Text.Trim(), Kind, points.ToArray(), Kind != FeatureKind.Line ? null : direction.SelectedIndex switch
    {
        1 => CrossingDirection.NegativeToPositive, 2 => CrossingDirection.PositiveToNegative, _ => null
    });

    private void AddPoint(ImagePoint point)
    {
        if (Kind == FeatureKind.Line && points.Count == 2)
            points.Clear();
        if (!points.Contains(point))
            points.Add(point);
        Refresh();
    }

    private void Refresh()
    {
        direction.IsEnabled = Kind == FeatureKind.Line;
        var draft = Draft();
        var previous = list.SelectedItem as AnalysisFeature;
        bool pending = previous is null ? points.Count > 0 || draft.Name.Length > 0 :
            draft.Name != previous.Name || draft.Kind != previous.Kind || draft.Direction != previous.Direction ||
            !draft.Points.SequenceEqual(previous.Points);
        AllowSave(!pending);
        int count = Kind == FeatureKind.Line ? 2 : 3;
        status.Text = points.Count == 0 ? $"영상에서 점을 {count}개 이상 찍으세요." : $"{points.Count}개 점 · 구역 적용으로 반영";
        canvas.InvalidateVisual();
    }

    private void Apply()
    {
        var draft = Draft();
        int index = list.SelectedIndex;
        if (draft.Name.Length == 0 || items.Where((_, i) => i != index).Any(item => item.Name == draft.Name))
        {
            status.Text = "다른 구역과 겹치지 않는 이름을 입력하세요.";
            return;
        }

        if (draft.Points.Length < (draft.Kind == FeatureKind.Line ? 2 : 3))
        {
            status.Text = "모양을 완성할 점을 추가하세요.";
            return;
        }
        try
        {
            _ = new CameraTracker(new TrackingScope("preview", "camera"),
                AnalysisFeature.ToTracking([draft], 10001, 10001));
        }
        catch (ArgumentException)
        {
            status.Text = "서로 다른 점을 선택해 유효한 선이나 다각형을 그리세요.";
            return;
        }

        if (index < 0)
            items.Add(draft);
        else
            items[index] = draft;
        ReloadList();
        Clear();
        status.Text = "구역을 반영했습니다. 저장하면 이후 분석에 적용됩니다.";
    }

    private void ReloadList()
    {
        list.ItemsSource = items.ToArray();
        canvas.InvalidateVisual();
    }

    private void LoadSelection()
    {
        if (list.SelectedItem is not AnalysisFeature item)
            return;
        selecting = true;
        kind.SelectedIndex = (int)item.Kind;
        direction.SelectedIndex = item.Direction switch
        {
            CrossingDirection.NegativeToPositive => 1, CrossingDirection.PositiveToNegative => 2, _ => 0
        };
        name.Text = item.Name;
        points.Clear();
        points.AddRange(item.Points);
        selecting = false;
        Refresh();
    }

    private void Remove()
    {
        if (list.SelectedIndex < 0)
            return;
        items.RemoveAt(list.SelectedIndex);
        ReloadList();
        Clear();
    }

    private void Clear()
    {
        list.SelectedIndex = -1;
        points.Clear();
        name.Clear();
        Refresh();
        canvas.Focus();
    }

    private sealed class FeatureCanvas : FrameworkElement
    {
        private readonly BitmapSource image;
        private readonly Func<IEnumerable<AnalysisFeature>> saved;
        private readonly Func<AnalysisFeature> draft;
        private readonly Action<ImagePoint> add;
        private ImagePoint cursor = new(.5, .5);

        internal FeatureCanvas(BitmapSource image, Func<IEnumerable<AnalysisFeature>> saved, Func<AnalysisFeature> draft,
            Action<ImagePoint> add)
        {
            this.image = image;
            this.saved = saved;
            this.draft = draft;
            this.add = add;
            Focusable = true;
            ToolTip = "영상 클릭으로 점 추가. 키보드는 방향키로 이동하고 Enter로 점을 추가합니다.";
            AutomationProperties.SetName(this, "구역 그리기");
            AutomationProperties.SetHelpText(this, (string)ToolTip);
        }

        private Rect Bounds
        {
            get
            {
                double scale = Math.Min(ActualWidth / image.PixelWidth, ActualHeight / image.PixelHeight);
                double width = scale * image.PixelWidth, height = scale * image.PixelHeight;
                return new Rect((ActualWidth - width) / 2, (ActualHeight - height) / 2, width, height);
            }
        }

        protected override void OnRender(DrawingContext context)
        {
            context.DrawRectangle(Drawing.Brush("Surface"), null, new Rect(RenderSize));
            var bounds = Bounds;
            context.DrawImage(image, bounds);
            foreach (var feature in saved())
                feature.Draw(context, bounds, 1.5);
            var current = draft();
            current.Draw(context, bounds, 2);
            foreach (var point in current.Points)
                context.DrawEllipse(Drawing.Brush("Paper"), new Pen(Drawing.Brush("Ink"), 1), AnalysisFeature.At(point, bounds), 4, 4);
            if (IsKeyboardFocused)
            {
                var center = AnalysisFeature.At(cursor, bounds);
                var pen = new Pen(Drawing.Brush("Paper"), 2);
                context.DrawLine(pen, center - new Vector(8, 0), center + new Vector(8, 0));
                context.DrawLine(pen, center - new Vector(0, 8), center + new Vector(0, 8));
            }
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs args)
        {
            var point = args.GetPosition(this);
            var bounds = Bounds;
            if (!bounds.Contains(point) || bounds.Width == 0 || bounds.Height == 0)
                return;
            Focus();
            cursor = new((point.X - bounds.Left) / bounds.Width, (point.Y - bounds.Top) / bounds.Height);
            add(cursor);
            args.Handled = true;
        }

        protected override void OnKeyDown(KeyEventArgs args)
        {
            double step = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) ? .05 : .01;
            var offset = args.Key switch
            {
                Key.Left => new Vector(-step, 0), Key.Right => new Vector(step, 0),
                Key.Up => new Vector(0, -step), Key.Down => new Vector(0, step), _ => default
            };
            if (args.Key == Key.Enter)
                add(cursor);
            else if (offset.Length > 0)
                cursor = new(Math.Clamp(cursor.X + offset.X, 0, 1), Math.Clamp(cursor.Y + offset.Y, 0, 1));
            else
                return;
            InvalidateVisual();
            args.Handled = true;
        }

        protected override void OnIsKeyboardFocusedChanged(DependencyPropertyChangedEventArgs args) => InvalidateVisual();
    }
}
