using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace BlinkCam;

internal enum DrawingTool { Pen, Highlighter, Line, Arrow, Rectangle, Ellipse, Text, Eraser }
internal sealed record DrawingMark(DrawingTool Tool, Point[] Points, Color Color, double Width, string Text = "");

internal sealed class DrawingDocument
{
    private readonly List<DrawingMark> marks = new();
    private readonly Stack<DrawingMark[]> undo = new(), redo = new();
    public event Action? Changed;
    public int Width { get; private set; } = 1280;
    public int Height { get; private set; } = 720;
    public int Count => marks.Count;
    public bool CanUndo => undo.Count > 0;
    public bool CanRedo => redo.Count > 0;
    public IReadOnlyList<DrawingMark> Marks => marks;
    public int RasterWidth => Math.Min(1920, Width);
    public int RasterHeight => Math.Max(2, (int)Math.Round(Height * (RasterWidth / (double)Width)) / 2 * 2);

    public void Resize(int width, int height)
    {
        if (width < 2 || height < 2 || width > 16384 || height > 16384 || (long)width * height > 40_000_000) throw new ArgumentException("그리기 대상은 2픽셀 이상, 4천만 픽셀 이하로 선택해 주세요.");
        if (Width == width && Height == height) return;
        double x = width / (double)Width, y = height / (double)Height;
        DrawingMark Scale(DrawingMark mark) => mark with { Points = mark.Points.Select(p => new Point(p.X * x, p.Y * y)).ToArray(), Width = mark.Width * Math.Min(x, y) };
        for (int i = 0; i < marks.Count; i++) marks[i] = Scale(marks[i]);
        // A target change creates a new coordinate space; stale undo states cannot be applied.
        undo.Clear(); redo.Clear(); Width = width; Height = height; Changed?.Invoke();
    }

    private void SaveUndo()
    {
        undo.Push(marks.ToArray()); redo.Clear();
        if (undo.Count > 100)
        {
            var recent = undo.Take(100).Reverse().ToArray(); undo.Clear(); foreach (var state in recent) undo.Push(state);
        }
    }
    public void Add(DrawingMark mark)
    {
        if (mark.Points.Length == 0 || mark.Width <= 0 || !double.IsFinite(mark.Width)) return;
        SaveUndo(); marks.Add(mark with { Points = mark.Points.ToArray() }); Changed?.Invoke();
    }
    public static Point Constrain(DrawingTool tool, Point anchor, Point point)
    {
        var delta = point - anchor;
        if (tool is DrawingTool.Line or DrawingTool.Arrow)
            return Math.Abs(delta.X) >= Math.Abs(delta.Y) ? new Point(point.X, anchor.Y) : new Point(anchor.X, point.Y);
        if (tool is DrawingTool.Rectangle or DrawingTool.Ellipse)
        {
            var size = Math.Max(Math.Abs(delta.X), Math.Abs(delta.Y));
            return new Point(anchor.X + (delta.X < 0 ? -size : size), anchor.Y + (delta.Y < 0 ? -size : size));
        }
        return point;
    }
    public void MovePoint(int markIndex, int pointIndex, Point point)
    {
        if (markIndex < 0 || markIndex >= marks.Count || pointIndex < 0 || pointIndex >= marks[markIndex].Points.Length || !double.IsFinite(point.X) || !double.IsFinite(point.Y)) return;
        if (marks[markIndex].Points[pointIndex] == point) return;
        SaveUndo();
        var points = marks[markIndex].Points.ToArray(); points[pointIndex] = point;
        marks[markIndex] = marks[markIndex] with { Points = points }; Changed?.Invoke();
    }

    public void Clear() { if (marks.Count == 0) return; SaveUndo(); marks.Clear(); Changed?.Invoke(); }
    public void Undo() { if (!CanUndo) return; redo.Push(marks.ToArray()); marks.Clear(); marks.AddRange(undo.Pop()); Changed?.Invoke(); }
    public void Redo() { if (!CanRedo) return; undo.Push(marks.ToArray()); marks.Clear(); marks.AddRange(redo.Pop()); Changed?.Invoke(); }
    public void Erase(Point point)
    {
        for (int i = marks.Count - 1; i >= 0; i--)
        {
            var mark = marks[i];
            bool hit = mark.Tool == DrawingTool.Text
                ? new Rect(mark.Points[0], new Size(Math.Max(30, mark.Text.Length * mark.Width * 2), mark.Width * 5)).Contains(point)
                : mark.Points.Length == 1 ? (point - mark.Points[0]).Length <= Math.Max(8, mark.Width / 2 + 5)
                : Geometry(mark).StrokeContains(new Pen(Brushes.Black, Math.Max(16, mark.Width + 10)), point);
            if (!hit) continue;
            SaveUndo(); marks.RemoveAt(i); Changed?.Invoke(); return;
        }
    }

    private static System.Windows.Media.Geometry Geometry(DrawingMark mark)
    {
        var a = mark.Points[0]; var b = mark.Points[^1];
        if (mark.Tool == DrawingTool.Rectangle) return new RectangleGeometry(new Rect(a, b));
        if (mark.Tool == DrawingTool.Ellipse) return new EllipseGeometry(new Rect(a, b));
        var path = new StreamGeometry();
        using (var context = path.Open())
        {
            context.BeginFigure(a, false, false);
            context.PolyLineTo(mark.Points.Skip(1).ToArray(), true, false);
            if (mark.Tool == DrawingTool.Arrow && mark.Points.Length >= 2)
            {
                var vector = mark.Points[^2] - b;
                if (vector.Length >= 1)
                {
                    vector.Normalize(); vector *= Math.Max(14, mark.Width * 4); var side = new Vector(-vector.Y, vector.X) * .45;
                    context.BeginFigure(b + vector + side, false, false); context.LineTo(b, true, false); context.LineTo(b + vector - side, true, false);
                }
            }
        }
        return path;
    }

    public void Draw(DrawingContext context, int previewIndex = -1, DrawingMark? preview = null)
    {
        context.PushClip(new RectangleGeometry(new Rect(0, 0, Width, Height)));
        for (var index = 0; index < marks.Count; index++)
        {
            var mark = index == previewIndex && preview is not null ? preview : marks[index];
            var brush = new SolidColorBrush(mark.Color);
            if (mark.Tool == DrawingTool.Highlighter) brush.Opacity = .35;
            var pen = new Pen(brush, mark.Width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            if (mark.Tool == DrawingTool.Text)
                context.DrawText(new FormattedText(mark.Text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, new Typeface("Malgun Gothic"), Math.Max(14, mark.Width * 4), brush, 1), mark.Points[0]);
            else if (mark.Points.Length == 1) context.DrawEllipse(brush, null, mark.Points[0], mark.Width / 2, mark.Width / 2);
            else context.DrawGeometry(null, pen, Geometry(mark));
        }
        context.Pop();
    }

    public byte[] Pixels()
    {
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen()) { context.PushTransform(new ScaleTransform(RasterWidth / (double)Width, RasterHeight / (double)Height)); Draw(context); context.Pop(); }
        var bitmap = new RenderTargetBitmap(RasterWidth, RasterHeight, 96, 96, PixelFormats.Pbgra32); bitmap.Render(visual);
        var straight = new FormatConvertedBitmap(bitmap, PixelFormats.Bgra32, null, 0);
        var pixels = new byte[RasterWidth * RasterHeight * 4]; straight.CopyPixels(pixels, RasterWidth * 4, 0); return pixels;
    }
}
