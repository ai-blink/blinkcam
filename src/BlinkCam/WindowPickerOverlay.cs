using CaptureCommon;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace BlinkCam;

/// <summary>
/// 실제 창을 눌러 녹화 대상을 고른다(mini-capture WindowPickerOverlay 방식).
/// 투명 창을 포인터 아래 창 위치로 옮겨 강조하고, 왼쪽 클릭과 Esc는 전역 훅이 받아 대상 앱에 전달하지 않는다.
/// 훅 콜백은 모든 입력을 지연시키므로 마우스 이동 때는 계산하지 않고 70ms 타이머로 추적한다.
/// </summary>
internal sealed class WindowPickerOverlay : Window
{
    private const double HintWidth = 340, HintHeight = 36;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(70) };
    private readonly Canvas canvas = new() { Background = Brushes.Transparent };
    private readonly Border highlight = new() { Visibility = Visibility.Collapsed, BorderThickness = new Thickness(3), CornerRadius = new CornerRadius(7),
        BorderBrush = new SolidColorBrush(Color.FromRgb(0xE0, 0x4F, 0x6B)), Background = new SolidColorBrush(Color.FromArgb(0x18, 0xE0, 0x4F, 0x6B)) };
    private readonly TextBlock hint = new() { Text = "녹화할 창을 클릭하세요 · 취소는 위쪽 단추", Padding = new Thickness(10, 7, 10, 7), FontSize = 13, Foreground = Brushes.White, Background = new SolidColorBrush(Color.FromArgb(0xCC, 0x18, 0x21, 0x2F)) };
    private readonly TextBlock title = new() { Visibility = Visibility.Collapsed, Padding = new Thickness(9, 6, 9, 6), FontSize = 12, MaxWidth = 420, TextTrimming = TextTrimming.CharacterEllipsis, Foreground = Brushes.White, Background = new SolidColorBrush(Color.FromArgb(0xE0, 0xB7, 0x36, 0x51)) };
    private readonly Window cancel;
    private PickerInputHook? hook;
    private Matrix fromDevice = Matrix.Identity;
    private PickableWindow? current;

    public WindowTarget? SelectedTarget { get; private set; }
    public string? Error { get; private set; }

    /// <param name="workArea">취소 단추를 놓을 모니터의 작업 영역. 위쪽 가운데에 둔다.</param>
    public WindowPickerOverlay(Rect workArea)
    {
        Title = "BlinkCam 창 선택";
        AllowsTransparency = true; Background = Brushes.Transparent; WindowStyle = WindowStyle.None; ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false; ShowActivated = false; Topmost = true; Focusable = false; WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = new FontFamily("Malgun Gothic"); Cursor = System.Windows.Input.Cursors.Cross;
        canvas.Children.Add(highlight); canvas.Children.Add(hint); canvas.Children.Add(title);
        Content = canvas; Width = HintWidth; Height = HintHeight;
        // 클릭은 전역 훅이 먼저 받으므로 단추 동작 대신 창의 자리로 판정한다. Esc를 누를 수 없어도 마우스만으로 취소할 수 있다.
        cancel = new Window
        {
            Title = "BlinkCam 창 선택 취소", Width = 240, Height = 72, Left = workArea.Left + (workArea.Width - 240) / 2, Top = workArea.Top + 12,
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, ShowActivated = false, Topmost = true, Focusable = false,
            WindowStartupLocation = WindowStartupLocation.Manual, FontFamily = FontFamily, Background = new SolidColorBrush(Color.FromRgb(0xB7, 0x36, 0x51)),
            Content = new TextBlock { Text = "창 선택 취소", FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        timer.Tick += (_, _) => Track();
        Loaded += OnLoaded;
        Closed += (_, _) => { timer.Stop(); hook?.Dispose(); hook = null; cancel.Close(); };
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        fromDevice = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
        try { hook = new PickerInputHook(OnLeftButtonDown, OnEscape); }
        catch (Win32Exception ex) { Error = "창 선택을 시작하지 못했습니다: " + ex.Message; Finish(false); return; }
        cancel.Show();
        timer.Start();
        Track();
    }

    private void Finish(bool result)
    {
        timer.Stop();
        if (ComponentDispatcher.IsThreadModal) DialogResult = result;
        else Close();
    }

    private bool OnLeftButtonDown()
    {
        Track();
        switch (RecordingPlan.Classify(OverCancel(), current is not null))
        {
            case PickerClick.Cancel: Finish(false); return true;
            case PickerClick.Select: SelectedTarget = current!.Target; Finish(true); return true;
            default: return false; // 빈 곳 클릭은 그대로 흘려보내고 계속 기다린다.
        }
    }

    private bool OverCancel() => PickerInputHook.TryGetCursor(out var x, out var y) && WindowTargets.Contains(new WindowInteropHelper(cancel).Handle, x, y);

    private bool OnEscape() { Finish(false); return true; }

    private void Track()
    {
        if (!PickerInputHook.TryGetCursor(out var x, out var y)) return;
        var next = OverCancel() ? null : WindowTargets.AtPoint(x, y);
        if (next is null)
        {
            current = null;
            highlight.Visibility = Visibility.Collapsed; title.Visibility = Visibility.Collapsed; hint.Visibility = Visibility.Visible;
            var cursor = fromDevice.Transform(new Point(x, y));
            Left = cursor.X + 18; Top = cursor.Y + 18; Width = HintWidth; Height = HintHeight;
            return;
        }
        if (next == current) return;
        current = next;
        var bounds = next.Bounds;
        var topLeft = fromDevice.Transform(new Point(bounds.X, bounds.Y));
        var bottomRight = fromDevice.Transform(new Point(bounds.X + bounds.Width, bounds.Y + bounds.Height));
        Left = topLeft.X; Top = topLeft.Y;
        Width = Math.Max(1, bottomRight.X - topLeft.X); Height = Math.Max(1, bottomRight.Y - topLeft.Y);
        hint.Visibility = Visibility.Collapsed;
        highlight.Width = Width; highlight.Height = Height; highlight.Visibility = Visibility.Visible;
        title.Text = next.Target.Title;
        Canvas.SetLeft(title, 8); Canvas.SetTop(title, 8);
        title.Visibility = Visibility.Visible;
    }
}

/// <summary>왼쪽 버튼 누름과 Esc만 받는 저수준 훅. 콜백이 true를 돌려주면 입력을 대상 앱에 전달하지 않는다.</summary>
internal sealed class PickerInputHook : IDisposable
{
    private const int WhKeyboardLl = 13, WhMouseLl = 14, WmKeyDown = 0x0100, WmSysKeyDown = 0x0104, WmLButtonDown = 0x0201, VkEscape = 0x1B;
    private readonly HookProc mouseProc, keyboardProc; // 훅이 살아 있는 동안 GC되지 않게 필드로 잡는다.
    private readonly Func<bool> onLeftDown, onEscape;
    private nint mouseHook, keyboardHook;

    public PickerInputHook(Func<bool> onLeftDown, Func<bool> onEscape)
    {
        this.onLeftDown = onLeftDown; this.onEscape = onEscape;
        mouseProc = OnMouse; keyboardProc = OnKeyboard;
        using var process = Process.GetCurrentProcess();
        var module = process.MainModule?.ModuleName is { } name ? GetModuleHandle(name) : 0;
        mouseHook = SetWindowsHookEx(WhMouseLl, mouseProc, module, 0);
        keyboardHook = SetWindowsHookEx(WhKeyboardLl, keyboardProc, module, 0);
        if (mouseHook == 0 || keyboardHook == 0)
        {
            var error = Marshal.GetLastWin32Error();
            Dispose();
            throw new Win32Exception(error);
        }
    }

    public static bool TryGetCursor(out int x, out int y)
    {
        var ok = GetCursorPos(out var point);
        x = point.X; y = point.Y;
        return ok;
    }

    private nint OnMouse(int code, nint message, nint data)
        => code >= 0 && message == WmLButtonDown && onLeftDown() ? 1 : CallNextHookEx(mouseHook, code, message, data);

    private nint OnKeyboard(int code, nint message, nint data)
        => code >= 0 && (message == WmKeyDown || message == WmSysKeyDown) && Marshal.ReadInt32(data) == VkEscape && onEscape() ? 1 : CallNextHookEx(keyboardHook, code, message, data);

    public void Dispose()
    {
        if (mouseHook != 0) { UnhookWindowsHookEx(mouseHook); mouseHook = 0; }
        if (keyboardHook != 0) { UnhookWindowsHookEx(keyboardHook); keyboardHook = 0; }
    }

    private delegate nint HookProc(int code, nint message, nint data);
    [StructLayout(LayoutKind.Sequential)] private struct NativePoint { public int X, Y; }
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookEx(int id, HookProc callback, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint GetModuleHandle(string name);
}
