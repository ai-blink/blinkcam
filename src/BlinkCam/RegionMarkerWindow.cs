using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;

namespace BlinkCam;

/// <summary>지정한 녹화 영역의 테두리. 입력을 통과시키고 활성화되지 않으며 화면 캡처에서 제외된다. 테두리는 영역 바깥에 그린다.</summary>
internal sealed class RegionMarkerWindow : Window
{
    private const double Line = 3;
    private const int GwlExStyle = -20, WsExTransparent = 0x20, WsExToolWindow = 0x80, WsExNoActivate = 0x08000000;

    public RegionMarkerWindow(CaptureRegion region, Matrix fromDevice)
    {
        Title = "BlinkCam 녹화 영역";
        AllowsTransparency = true; Background = Brushes.Transparent; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false; ShowActivated = false; Topmost = true; Focusable = false; IsHitTestVisible = false;
        WindowStartupLocation = WindowStartupLocation.Manual; FontFamily = new FontFamily("Malgun Gothic");
        var topLeft = fromDevice.Transform(new Point(region.X, region.Y));
        var bottomRight = fromDevice.Transform(new Point(region.X + region.Width, region.Y + region.Height));
        Left = topLeft.X - Line; Top = topLeft.Y - Line;
        Width = bottomRight.X - topLeft.X + Line * 2; Height = bottomRight.Y - topLeft.Y + Line * 2;
        var label = new TextBlock { Text = $"녹화 영역 {region.Width}×{region.Height}", FontSize = 12, Foreground = Brushes.White, Padding = new Thickness(8, 4, 8, 4),
            Background = new SolidColorBrush(Color.FromArgb(0xE0, 0xB7, 0x36, 0x51)), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        Content = new Border { BorderThickness = new Thickness(Line), BorderBrush = new SolidColorBrush(Color.FromRgb(0xE0, 0x4F, 0x6B)), Child = label };
        SourceInitialized += (_, _) =>
        {
            var handle = new WindowInteropHelper(this).Handle;
            SetWindowLong(handle, GwlExStyle, GetWindowLong(handle, GwlExStyle) | WsExTransparent | WsExToolWindow | WsExNoActivate);
            SetWindowDisplayAffinity(handle, 0x11);
        };
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")] private static extern int SetWindowLong(nint window, int index, int value);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
}
