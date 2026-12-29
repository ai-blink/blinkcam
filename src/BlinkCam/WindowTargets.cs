using System.Runtime.InteropServices;
using System.Text;

namespace BlinkCam;

internal sealed record WindowTarget(nint Handle, string Title, uint ProcessId);
internal sealed record PickableWindow(WindowTarget Target, CaptureRegion Bounds);

internal static class WindowTargets
{
    private delegate bool EnumWindowsProc(nint handle, nint state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, nint state);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint handle);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(nint handle);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint handle, StringBuilder text, int maxCount);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint handle, out uint processId);

    private static readonly HashSet<string> IgnoredClasses = new(StringComparer.Ordinal) { "Progman", "WorkerW", "Shell_TrayWnd", "TfrmFullScreen" };
    private static readonly HashSet<string> IgnoredTitles = new(StringComparer.OrdinalIgnoreCase) { "GazeScroll", "Shell Handwriting Canvas" };
    private const int GwlExStyle = -20, WsExTransparent = 0x20, WsExLayered = 0x80000, DwmwaExtendedFrameBounds = 9, DwmwaCloaked = 14;
    [StructLayout(LayoutKind.Sequential)] private struct NativeRect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")] private static extern int GetWindowLong(nint handle, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint handle, StringBuilder text, int maxCount);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint handle, out NativeRect rect);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] private static extern int DwmGetRect(nint handle, int attribute, out NativeRect value, int size);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] private static extern int DwmGetInt(nint handle, int attribute, out int value, int size);

    /// <summary>
    /// 화면 좌표 아래에 있는 맨 위 창. EnumWindows의 z-order 순서로 찾는다(mini-capture WindowPickerService 규칙).
    /// 클릭이 통과하는 전체 화면 오버레이(시선 추적·커서 층)는 건너뛴다. 제목 없는 창은 녹화 시작 검사를 통과하지 못하므로 제외한다.
    /// </summary>
    public static PickableWindow? AtPoint(int x, int y, uint? excludedProcess = null)
    {
        var excluded = excludedProcess ?? (uint)Environment.ProcessId;
        PickableWindow? found = null;
        EnumWindows((handle, _) =>
        {
            if (!IsWindowVisible(handle) || IsIconic(handle)) return true;
            if (DwmGetWindowAttribute(handle, out var bounds) is false) return true;
            if (x < bounds.X || y < bounds.Y || x >= bounds.X + bounds.Width || y >= bounds.Y + bounds.Height || bounds.Width < 24 || bounds.Height < 24) return true;
            if (DwmGetInt(handle, DwmwaCloaked, out var cloaked, sizeof(int)) == 0 && cloaked != 0) return true;
            var style = GetWindowLong(handle, GwlExStyle);
            if ((style & WsExLayered) != 0 && (style & WsExTransparent) != 0) return true;
            GetWindowThreadProcessId(handle, out var processId);
            if (processId == excluded) return true;
            var className = new StringBuilder(256);
            GetClassName(handle, className, className.Capacity);
            if (IgnoredClasses.Contains(className.ToString())) return true;
            var length = GetWindowTextLength(handle);
            if (length <= 0) return true;
            var text = new StringBuilder(length + 1);
            if (GetWindowText(handle, text, text.Capacity) <= 0 || string.IsNullOrWhiteSpace(text.ToString()) || IgnoredTitles.Contains(text.ToString())) return true;
            if (IsDimScreen(processId)) return true;
            found = new PickableWindow(new WindowTarget(handle, text.ToString(), processId), bounds);
            return false;
        }, 0);
        return found;
    }

    public static bool Contains(nint handle, int x, int y) =>
        GetWindowRect(handle, out var rect) && x >= rect.Left && x < rect.Right && y >= rect.Top && y < rect.Bottom;

    private static bool DwmGetWindowAttribute(nint handle, out CaptureRegion bounds)
    {
        bounds = default;
        if (DwmGetRect(handle, DwmwaExtendedFrameBounds, out var rect, Marshal.SizeOf<NativeRect>()) != 0 && !GetWindowRect(handle, out rect)) return false;
        if (rect.Right <= rect.Left || rect.Bottom <= rect.Top) return false;
        bounds = new CaptureRegion(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
        return true;
    }

    private static bool IsDimScreen(uint processId)
    {
        try { using var process = System.Diagnostics.Process.GetProcessById((int)processId); return string.Equals(process.ProcessName, "DimScreen", StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }

    public static WindowTarget[] Enumerate()
    {
        var found = new List<WindowTarget>();
        EnumWindows((handle, _) =>
        {
            GetWindowThreadProcessId(handle, out var processId);
            var length = GetWindowTextLength(handle);
            if (length <= 0) return true;
            var text = new StringBuilder(length + 1);
            if (GetWindowText(handle, text, text.Capacity) > 0 && !string.IsNullOrWhiteSpace(text.ToString()) && IsWindowVisible(handle) && !IsIconic(handle) && processId != (uint)Environment.ProcessId)
                found.Add(new WindowTarget(handle, text.ToString(), processId));
            return true;
        }, 0);
        return found.OrderBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase).ThenBy(item => item.ProcessId).ThenBy(item => item.Handle).ToArray();
    }
}
