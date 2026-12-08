using System.Runtime.InteropServices;

namespace BlinkCam;

internal sealed record MonitorTarget(string Name, CaptureRegion Region);
internal static class DisplayTargets
{
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    private delegate bool MonitorCallback(nint monitor, nint hdc, ref Rect rect, nint state);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint hdc, nint clip, MonitorCallback callback, nint state);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out Rect rect);
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Rect Bounds, Work; public uint Flags; }
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
    public static System.Windows.Rect WorkArea(System.Windows.Window window)
    {
        var handle = new System.Windows.Interop.WindowInteropHelper(window).Handle;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(MonitorFromWindow(handle, 2), ref info)) return System.Windows.SystemParameters.WorkArea;
        var dpi = GetDpiForWindow(handle);
        var scale = 96d / (dpi == 0 ? 96 : dpi);
        var transform = new System.Windows.Media.Matrix(scale, 0, 0, scale, 0, 0);
        var start = transform.Transform(new System.Windows.Point(info.Work.Left, info.Work.Top));
        var end = transform.Transform(new System.Windows.Point(info.Work.Right, info.Work.Bottom));
        return new System.Windows.Rect(start, end);
    }

    public static CaptureRegion Desktop => new(GetSystemMetrics(76), GetSystemMetrics(77), GetSystemMetrics(78), GetSystemMetrics(79));
    public static MonitorTarget[] Enumerate()
    {
        var monitors = new List<MonitorTarget>();
        EnumDisplayMonitors(0, 0, (nint monitor, nint hdc, ref Rect rect, nint state) =>
        {
            var region = new CaptureRegion(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
            monitors.Add(new($"모니터 {monitors.Count + 1}: {region.Width}×{region.Height} ({region.X}, {region.Y})", region)); return true;
        }, 0);
        return monitors.ToArray();
    }
    public static CaptureRegion Window(WindowTarget target)
    {
        if (!GetClientRect(target.Handle, out var rect) || rect.Right <= rect.Left || rect.Bottom <= rect.Top) throw new InvalidOperationException("녹화할 창의 크기를 확인할 수 없습니다.");
        return new(0, 0, rect.Right - rect.Left, rect.Bottom - rect.Top);
    }
}
