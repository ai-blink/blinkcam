using System.Runtime.InteropServices;

namespace BlinkCam;

// Windows Graphics Capture는 창 내용이 바뀔 때만 프레임을 준다. 변하지 않는 창은 첫 프레임조차 안 나와 캡처가 멈추므로,
// 캡처하는 동안 대상 창을 주기적으로 다시 그리게 해 프레임을 유도한다.
internal sealed class WindowRefresher : IDisposable
{
    private const uint RedrawInvalidate = 0x0001, RedrawUpdateNow = 0x0100, RedrawAllChildren = 0x0080;
    [DllImport("user32.dll")] private static extern bool RedrawWindow(nint handle, nint rect, nint region, uint flags);

    private readonly Timer timer;

    public WindowRefresher(nint handle) =>
        timer = new Timer(_ => RedrawWindow(handle, 0, 0, RedrawInvalidate | RedrawUpdateNow | RedrawAllChildren), null, 0, 500);

    public void Dispose() => timer.Dispose();
}
