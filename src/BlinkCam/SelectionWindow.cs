using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace BlinkCam;

public readonly record struct CaptureRegion(int X, int Y, int Width, int Height);

public sealed class SelectionWindow : Window
{
    private readonly Canvas canvas = new() { Background = Brushes.Transparent };
    private readonly Rectangle outline = new() { Stroke = Brushes.LimeGreen, StrokeThickness = 3, Fill = new SolidColorBrush(Color.FromArgb(45, 40, 200, 80)), IsHitTestVisible = false };
    private readonly TextBlock instruction = new() { Text = "녹화할 영역의 첫 번째 모서리를 선택하세요", Foreground = Brushes.White, FontSize = 20, Margin = new Thickness(16), IsHitTestVisible = false };
    private Point? first;
    public CaptureRegion? SelectedRegion { get; private set; }

    public SelectionWindow()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = true;
        Background = new SolidColorBrush(Color.FromArgb(75, 0, 0, 0));
        ShowInTaskbar = false;
        Left = SystemParameters.VirtualScreenLeft;
        Top = SystemParameters.VirtualScreenTop;
        Width = SystemParameters.VirtualScreenWidth;
        Height = SystemParameters.VirtualScreenHeight;
        Cursor = Cursors.Cross;
        Content = canvas;
        canvas.Children.Add(outline);
        canvas.Children.Add(instruction);
        var cancel = new Button { Content = "선택 취소", Width = 140, Height = 48, Margin = new Thickness(16), Cursor = Cursors.Arrow };
        Canvas.SetTop(cancel, 50);
        cancel.Click += (_, e) => { e.Handled = true; DialogResult = false; };
        canvas.Children.Add(cancel);
        canvas.MouseLeftButtonDown += SelectPoint;
        canvas.MouseMove += PreviewSelection;
        KeyDown += (_, e) => { if (e.Key == Key.Escape) DialogResult = false; };
    }

    private void PreviewSelection(object sender, MouseEventArgs e)
    {
        if (first is not { } start) return;
        var end = e.GetPosition(canvas);
        Canvas.SetLeft(outline, Math.Min(start.X, end.X));
        Canvas.SetTop(outline, Math.Min(start.Y, end.Y));
        outline.Width = Math.Abs(end.X - start.X);
        outline.Height = Math.Abs(end.Y - start.Y);
    }

    private void SelectPoint(object sender, MouseButtonEventArgs e)
    {
        var end = e.GetPosition(canvas);
        if (first is not { } start)
        {
            first = end;
            instruction.Text = "반대쪽 모서리를 선택하세요. 취소 버튼으로 돌아갈 수 있습니다.";
            return;
        }
        var p1 = canvas.PointToScreen(start);
        var p2 = canvas.PointToScreen(end);
        var x = (int)Math.Round(Math.Min(p1.X, p2.X));
        var y = (int)Math.Round(Math.Min(p1.Y, p2.Y));
        var width = (int)Math.Floor(Math.Abs(p2.X - p1.X));
        var height = (int)Math.Floor(Math.Abs(p2.Y - p1.Y));
        width -= width % 2;
        height -= height % 2;
        if (width < 2 || height < 2)
        {
            first = null;
            outline.Width = 0;
            outline.Height = 0;
            instruction.Text = "영역이 너무 작습니다. 첫 번째 모서리부터 다시 선택하세요.";
            return;
        }
        SelectedRegion = new CaptureRegion(x, y, width, height);
        DialogResult = true;
    }
}

