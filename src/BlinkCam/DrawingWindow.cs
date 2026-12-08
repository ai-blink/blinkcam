using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace BlinkCam;

internal sealed class DrawingWindow : Window
{
    private readonly DrawingDocument document;
    private readonly DrawingSurface surface;
    private readonly ComboBox tools = new() { MinWidth = 150, MinHeight = 44, SelectedIndex = 0 };
    private readonly ComboBox colors = new() { MinWidth = 110, MinHeight = 44, SelectedIndex = 0 };
    private readonly Slider thickness = new() { Minimum = 2, Maximum = 30, Value = 5, Width = 110, IsMoveToPointEnabled = true };
    private readonly TextBox text = new() { Width = 190, MinHeight = 44, Text = "설명", MaxLength = 500, VerticalContentAlignment = VerticalAlignment.Center };
    private readonly TextBlock status = new() { Foreground = Brushes.White, TextWrapping = TextWrapping.Wrap };
    private readonly Button undo = new(), redo = new();
    private readonly List<Point> pending = new();
    private readonly CheckBox rightAngle = new() { Content = "직각 유지", MinHeight = 34 };
    private readonly CheckBox editPoints = new() { Content = "점 편집", MinHeight = 34 };
    private int dragMark = -1, dragPoint = -1;
    private Point dragPosition;

    public DrawingWindow(DrawingDocument document, ImageSource? background)
    {
        this.document = document;
        Title = "BlinkCam · 그리기"; Width = 940; Height = 640; MinWidth = 720; MinHeight = 480;
        Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/BlinkCam;component/Controls.xaml", UriKind.Relative) });
        var compactButton = new Style(typeof(Button), (Style)FindResource(typeof(Button)));
        compactButton.Setters.Add(new Setter(Control.MinHeightProperty, 34d));
        compactButton.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(10,4,10,4)));
        Resources[typeof(Button)] = compactButton;
        FontFamily = new FontFamily("Malgun Gothic"); FontSize = 13;
        UseLayoutRounding = true;
        Background = (Brush)FindResource("WindowSurface"); Foreground = (Brush)FindResource("Ink");
        AutomationProperties.SetName(tools, "그리기 도구"); AutomationProperties.SetName(colors, "그리기 색상");
        AutomationProperties.SetName(thickness, "선 두께"); AutomationProperties.SetName(text, "그림에 넣을 문자");
        var root = new DockPanel { Margin = new Thickness(10) }; Content = root;
        var drawingScale = new ComboBox { Width = 85, MinHeight = 34, Margin = new Thickness(0,0,8,8) };
        foreach (var percent in new[] { 75, 85, 100, 110, 125 }) drawingScale.Items.Add(new ComboBoxItem { Content = $"{percent}%", Tag = percent / 100d });
        drawingScale.SelectionChanged += (_, _) => { if (drawingScale.SelectedItem is ComboBoxItem { Tag: double scale }) root.LayoutTransform = new ScaleTransform(scale, scale); };
        AutomationProperties.SetName(drawingScale, "그리기 UI 배율");
        drawingScale.SelectedIndex = 1;
        var top = new WrapPanel { Margin = new Thickness(0, 0, 0, 12) }; DockPanel.SetDock(top, Dock.Top); root.Children.Add(top); top.Children.Add(drawingScale);
        foreach (var name in new[] { "펜 (여러 점)", "형광펜 (여러 점)", "선 (두 점)", "화살표 (두 점)", "사각형 (두 점)", "원 (두 점)", "문자 (한 점)", "지우기 (한 점)" }) tools.Items.Add(name);
        foreach (var (name, color) in new[] { ("빨강", Colors.Red), ("노랑", Colors.Yellow), ("초록", Colors.Lime), ("파랑", Colors.DeepSkyBlue), ("흰색", Colors.White), ("검정", Colors.Black) }) colors.Items.Add(new ComboBoxItem { Content = name, Tag = color });
        foreach (var control in new FrameworkElement[] { tools, colors, thickness, text }) { control.Margin = new Thickness(0, 0, 10, 8); top.Children.Add(control); }
        Button Button(string label, Action action)
        {
            var button = new Button { Content = label, MinHeight = 34, Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 10, 8) };
            button.Click += (_, _) => action(); top.Children.Add(button); return button;
        }
        Button("획 마침", FinishStroke); Button("선택 취소", () => { pending.Clear(); Update(); });
        undo = Button("되돌리기", () => { pending.Clear(); document.Undo(); }); redo = Button("다시 실행", () => { pending.Clear(); document.Redo(); });
        Button("모두 지우기", () => { pending.Clear(); document.Clear(); }); Button("완료", () => { FinishStroke(); Close(); });
        var toolRail = new StackPanel { Width = 116, Margin = new Thickness(0, 0, 10, 0) };
        DockPanel.SetDock(toolRail, Dock.Left); root.Children.Add(toolRail);
        tools.Visibility = Visibility.Collapsed;
        foreach (var (label, index) in new[] { ("펜", 0), ("형광펜", 1), ("직선", 2), ("화살표", 3), ("사각형", 4), ("타원", 5), ("문자", 6), ("지우개", 7) })
        {
            var glyphs = new[] { "M2,18 L15,3 L20,8 L7,21 Z", "M2,18 L13,4 L20,11 L9,22 Z", "M2,20 L20,2", "M2,20 L20,2 M10,2 H20 V12", "M2,2 H20 V20 H2 Z", "M11,2 A9,9 0 1 1 10.99,2", "M2,3 H20 M11,3 V21 M6,21 H16", "M2,14 L13,3 L21,11 L10,22 H7 Z" };
            var toolContent = new StackPanel { Orientation = Orientation.Horizontal };
            toolContent.Children.Add(new System.Windows.Shapes.Path { Data = Geometry.Parse(glyphs[index]), Stroke = Brushes.White, StrokeThickness = 1.5, Width = 20, Height = 20, Stretch = Stretch.Uniform, Margin = new Thickness(0,0,8,0) });
            toolContent.Children.Add(new TextBlock { Text = label });
            var toolButton = new RadioButton { Content = toolContent, GroupName = "DrawingTools", MinHeight = 36, Margin = new Thickness(4), IsChecked = index == 0 };
            toolButton.Template = (ControlTemplate)System.Windows.Markup.XamlReader.Parse("<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' TargetType='RadioButton'><Border Name='Tile' Background='#202936' BorderBrush='#43566F' BorderThickness='1' Padding='7' CornerRadius='2'><ContentPresenter/></Border><ControlTemplate.Triggers><Trigger Property='IsChecked' Value='True'><Setter TargetName='Tile' Property='Background' Value='#345A80'/><Setter TargetName='Tile' Property='BorderBrush' Value='#8CCBFF'/></Trigger><Trigger Property='IsKeyboardFocused' Value='True'><Setter TargetName='Tile' Property='BorderBrush' Value='White'/></Trigger></ControlTemplate.Triggers></ControlTemplate>");
            toolButton.Checked += (_, _) => { editPoints.IsChecked = false; tools.SelectedIndex = index; };
            toolRail.Children.Add(toolButton);
        }
        toolRail.Children.Add(rightAngle); toolRail.Children.Add(editPoints);

        var bottom = new StackPanel(); DockPanel.SetDock(bottom, Dock.Bottom); root.Children.Add(bottom);
        bottom.Children.Add(new TextBlock { Text = "클릭으로 그리기 · 점 편집: 표시된 점을 드래그 · 직각 유지: 선은 수평/수직, 도형은 같은 너비/높이", Foreground = Brushes.LightGray, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) });
        bottom.Children.Add(status);
        var preview = new Grid { Width = document.Width, Height = document.Height, Background = new SolidColorBrush(Color.FromRgb(55, 55, 60)) };
        if (background is not null) preview.Children.Add(new Image { Source = background, Stretch = Stretch.Fill, IsHitTestVisible = false });
        surface = new DrawingSurface(document, pending); preview.Children.Add(surface);
        editPoints.Checked += (_, _) => { FinishStroke(); surface.EditMode = true; Update(); };
        editPoints.Unchecked += (_, _) => { surface.EditMode = false; Update(); };
        AutomationProperties.SetName(surface, "그리기 영역");
        root.Children.Add(new Viewbox { Stretch = Stretch.Uniform, Child = preview });
        surface.MouseLeftButtonDown += SelectPoint;
        surface.MouseMove += (_, e) =>
        {
            if (dragMark < 0) return;
            dragPosition = e.GetPosition(surface);
            var mark = document.Marks[dragMark];
            if (rightAngle.IsChecked == true && mark.Points.Length == 2)
                dragPosition = DrawingDocument.Constrain(mark.Tool, mark.Points[1 - dragPoint], dragPosition);
            var points = mark.Points.ToArray(); points[dragPoint] = dragPosition;
            surface.PreviewIndex = dragMark; surface.Preview = mark with { Points = points }; surface.InvalidateVisual();
        };
        surface.MouseLeftButtonUp += (_, _) =>
        {
            if (dragMark < 0) return;
            var mark = dragMark; var point = dragPoint; dragMark = -1;
            surface.PreviewIndex = -1; surface.Preview = null; surface.ReleaseMouseCapture();
            document.MovePoint(mark, point, dragPosition); Update();
        };
        surface.LostMouseCapture += (_, _) => { dragMark = -1; surface.PreviewIndex = -1; surface.Preview = null; surface.InvalidateVisual(); };
        tools.SelectionChanged += (_, e) =>
        {
            if (e.RemovedItems.Count > 0) { var previous = tools.Items.IndexOf(e.RemovedItems[0]); if (previous >= 0) CommitStroke((DrawingTool)previous); }
            pending.Clear(); Update();
        };
        document.Changed += Update;
        Closed += (_, _) => document.Changed -= Update;
        Closing += (_, _) => FinishStroke();
        Update();
    }

    private DrawingTool Tool => (DrawingTool)tools.SelectedIndex;
    private void SelectPoint(object sender, MouseButtonEventArgs e)
    {
        var point = e.GetPosition(surface);
        if (editPoints.IsChecked == true)
        {
            var transform = surface.TransformToAncestor(this);
            var origin = transform.Transform(new Point());
            var unit = transform.Transform(new Point(1, 0));
            var tolerance = 10 / Math.Max(.01, (unit - origin).Length);
            for (var m = document.Marks.Count - 1; m >= 0; m--)
                for (var i = 0; i < document.Marks[m].Points.Length; i++)
                    if ((point - document.Marks[m].Points[i]).Length <= tolerance)
                    {
                        dragMark = m; dragPoint = i; dragPosition = document.Marks[m].Points[i]; surface.CaptureMouse(); e.Handled = true; return;
                    }
            return;
        }
        if (rightAngle.IsChecked == true && pending.Count > 0) point = DrawingDocument.Constrain(Tool, pending[0], point);
        if (Tool == DrawingTool.Eraser) { document.Erase(point); return; }
        pending.Add(point);
        if (Tool == DrawingTool.Text || Tool is not (DrawingTool.Pen or DrawingTool.Highlighter) && pending.Count == 2) FinishStroke();
        else Update();
    }
    private void FinishStroke() => CommitStroke(Tool);
    private void CommitStroke(DrawingTool tool)
    {
        if (pending.Count == 0) return;
        if (tool != DrawingTool.Text && tool is not (DrawingTool.Pen or DrawingTool.Highlighter) && pending.Count < 2) return;
        document.Add(new DrawingMark(tool, pending.ToArray(), (Color)((ComboBoxItem)colors.SelectedItem).Tag, tool == DrawingTool.Highlighter ? thickness.Value * 3 : thickness.Value, text.Text));
        pending.Clear(); Update();
    }
    private void Update()
    {
        surface.InvalidateVisual(); undo.IsEnabled = document.CanUndo; redo.IsEnabled = document.CanRedo;
        status.Text = $"그림 {document.Count}개 · 현재 획 {pending.Count}점 · {document.Width}×{document.Height}";
    }
    private sealed class DrawingSurface(DrawingDocument document, IReadOnlyList<Point> pending) : FrameworkElement
    {
        public bool EditMode { get; set; }
        public int PreviewIndex { get; set; } = -1;
        public DrawingMark? Preview { get; set; }
        protected override AutomationPeer OnCreateAutomationPeer() => new FrameworkElementAutomationPeer(this);
        protected override void OnRender(DrawingContext context)
        {
            context.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, ActualWidth, ActualHeight)); document.Draw(context, PreviewIndex, Preview);
            if (EditMode)
                for (var m = 0; m < document.Marks.Count; m++)
                    foreach (var point in (m == PreviewIndex && Preview is not null ? Preview : document.Marks[m]).Points)
                        context.DrawRectangle(Brushes.White, new Pen(Brushes.DeepSkyBlue, 2), new Rect(point.X - 6, point.Y - 6, 12, 12));
            for (var i = 0; i < pending.Count; i++)
            {
                var radius = Math.Max(5, document.Width / 200d);
                context.DrawEllipse(Brushes.DeepSkyBlue, null, pending[i], radius, radius);
                if (i > 0) context.DrawLine(new Pen(Brushes.DeepSkyBlue, 2), pending[i - 1], pending[i]);
            }
        }
    }
}
