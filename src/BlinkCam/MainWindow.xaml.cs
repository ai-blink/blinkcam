using CaptureCommon;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Text;

namespace BlinkCam;

public partial class MainWindow : Window
{
    private FfmpegRecordingSession? recorder;
    private Stopwatch? displayElapsed;
    private readonly System.Windows.Threading.DispatcherTimer displayTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private string? outputFile;
    private string? savedAudio1, savedAudio2;
    private string? savedSystemAudio;
    private string[]? activeSystemDevices; // 마지막으로 확인한 재생 장치. 확인하지 못했으면 null이다.
    private string? SelectedSystemDevice => SystemAudioDevice.SelectedIndex > 0 ? (string?)((ComboBoxItem)SystemAudioDevice.SelectedItem).Tag : savedSystemAudio;
    private bool devicesLoaded;
    private bool targetNeedsConfirmation;
    private bool settingsLoadFailed, refreshingTargets;
    private string? pendingMode; // 모드 타일을 눌러 목록을 연 동안만 그 모드의 항목을 보여 준다.
    private static readonly object AudioOnly = new();
    private static readonly object SystemAudioOnly = new();
    private string RecordingFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "BlinkCam");

    public MainWindow()
    {
        InitializeComponent();
#if DEBUG
        Title = "BlinkCam · Debug";
#else
        Title = "BlinkCam";
#endif
        displayTimer.Tick += (_, _) => UpdateElapsed();
        try
        {
            if (AppSettings.Load() is { } settings)
            {
                RecordingFolder = settings.RecordingFolder;
                chosenFfmpeg = settings.FfmpegPath;
                UiScalePicker.SelectedIndex = Array.FindIndex(new[] { .75, .85, 1, 1.1, 1.25 }, scale => Math.Abs(scale - settings.UiScale) < .001);
                if (UiScalePicker.SelectedIndex < 0) UiScalePicker.SelectedIndex = 1;
                savedAudio1 = settings.AudioDevice1; savedAudio2 = settings.AudioDevice2;
                FrameRate.SelectedIndex = Math.Clamp(settings.FrameRateIndex, 0, 2);
                VideoQuality.SelectedIndex = Math.Clamp(settings.QualityIndex, 0, 2);
                OutputFormat.SelectedIndex = Math.Clamp(settings.FormatIndex, 0, 3);
                ImageFormat.SelectedIndex = Math.Clamp(settings.ImageFormatIndex, 0, 2);
                AudioFormat.SelectedIndex = Math.Clamp(settings.AudioFormatIndex, 0, 2);
                DrawCursor.IsChecked = settings.DrawCursor;
                UseRegion.IsChecked = settings.UseRegion;
                RegionX.Text = settings.RegionX ?? "0"; RegionY.Text = settings.RegionY ?? "0";
                RegionWidth.Text = settings.RegionWidth ?? "1280"; RegionHeight.Text = settings.RegionHeight ?? "720";
                UseTimeLimit.IsChecked = settings.UseTimeLimit; TimeLimitSeconds.Text = settings.TimeLimitSeconds ?? "60";
                UseSizeLimit.IsChecked = settings.UseSizeLimit; SizeLimitMiB.Text = settings.SizeLimitMiB ?? "100";
                AudioGain1.Value = Math.Clamp(settings.AudioGain1, 0, 200); AudioGain2.Value = Math.Clamp(settings.AudioGain2, 0, 200);
                IncludeSystemAudio.IsChecked = settings.IncludeSystemAudio;
                savedSystemAudio = settings.SystemAudioDevice;
                SystemAudioGain.Value = Math.Clamp(settings.SystemAudioGain, 0, 200);
                SystemAudioMute.IsChecked = settings.SystemAudioMute;
                AudioMute1.IsChecked = settings.AudioMute1; AudioMute2.IsChecked = settings.AudioMute2;
                IncludeCamera.IsChecked = settings.IncludeCamera; savedCamera = settings.CameraDevice;
                CameraCorner.SelectedIndex = Math.Clamp(settings.CameraCorner, 0, 3); CameraWidth.Text = settings.CameraWidth;
                IncludeDrawing.IsChecked = settings.IncludeDrawing;
                CameraProfile.SelectedIndex = Math.Clamp(settings.CameraProfile, 0, 2); OutputSize.SelectedIndex = Math.Clamp(settings.OutputSize, 0, 3);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or ArgumentException) { settingsLoadFailed = true; Status.Text = "저장 위치 설정을 읽지 못했습니다: " + ex.Message; }
        FolderPathText.Text = RecordingFolder;
        try { RefreshSystemDevices(); }
        catch (Exception ex) { Status.Text = "재생 장치 검색 실패: " + ex.Message; }
        VideoDevice.Items.Add(new ComboBoxItem { Content = "오디오만 녹음", Tag = AudioOnly });
        VideoDevice.Items.Add(new ComboBoxItem { Content = "시스템 소리만 녹음 (WAV)", Tag = SystemAudioOnly });
        InitializeVisuals();
        VideoDevice.SelectionChanged += (_, _) => { if (recorder is null && !refreshingTargets) drawingWindow?.Close(); targetNeedsConfirmation = false; UpdateVideoMode(); if ((VideoDevice.SelectedItem as ComboBoxItem)?.Tag is not null) ClearRegionMarker(); if (recorder is null && !refreshingTargets) Status.Text = ReadyStatus(); };
        VideoDevice.DropDownOpened += (_, _) => { if (pendingMode is null && (VideoDevice.SelectedItem as ComboBoxItem)?.Tag is WindowTarget) RefreshWindowsQuietly(); };
        VideoDevice.DropDownClosed += (_, _) => { pendingMode = null; UpdateTargetList(); };
        UseRegion.Checked += (_, _) => { UpdateVideoMode(); Status.Text = ReadyStatus(); };
        UseRegion.Unchecked += (_, _) => { ClearRegionMarker(); UpdateVideoMode(); Status.Text = ReadyStatus(); };
        regionMarkerTimer.Tick += (_, _) => ClearRegionMarker();
        StateChanged += (_, _) => UpdateWindowFrame();
        foreach (var size in new[] { RegionWidth, RegionHeight }) size.TextChanged += (_, _) => UpdateTargetList();
        Recordings.SizeChanged += (_, e) => { var columns = ((GridView)Recordings.View).Columns; columns[0].Width = Math.Max(180, e.NewSize.Width - columns[1].Width - columns[2].Width - 14); };
        OutputFormat.SelectionChanged += (_, _) => UpdateVideoMode();
        // 입력 요약 줄은 소리·카메라·그림·자동 종료 선택이 바뀔 때마다 다시 쓴다.
        foreach (var toggle in new[] { IncludeSystemAudio, SystemAudioMute, AudioMute1, AudioMute2, IncludeCamera, IncludeDrawing, UseTimeLimit, UseSizeLimit })
        { toggle.Checked += (_, _) => UpdateInputSummary(); toggle.Unchecked += (_, _) => UpdateInputSummary(); }
        foreach (var box in new[] { AudioDevice, AudioDevice2, SystemAudioDevice }) box.SelectionChanged += (_, _) => UpdateInputSummary();
        foreach (var text in new[] { TimeLimitSeconds, SizeLimitMiB }) text.TextChanged += (_, _) => UpdateInputSummary();
        UpdateVideoMode();
        RefreshRecordings();
        if (Status.Text == "녹화 준비됨") Status.Text = ReadyStatus();
    }

    private static readonly TimeSpan RegionMarkerDuration = TimeSpan.FromSeconds(10);
    private readonly System.Windows.Threading.DispatcherTimer regionMarkerTimer = new() { Interval = RegionMarkerDuration };
    private RegionMarkerWindow? regionMarker;

    /// <summary>지정한 영역을 화면에 표시한다. 녹화·캡처 시작 직전이나 10초 뒤에 사라진다. 영역 설정 자체는 유지된다.</summary>
    private void ShowRegionMarker(CaptureRegion region)
    {
        ClearRegionMarker();
        var fromDevice = PresentationSource.FromVisual(this)?.CompositionTarget?.TransformFromDevice ?? System.Windows.Media.Matrix.Identity;
        regionMarker = new RegionMarkerWindow(region, fromDevice);
        regionMarker.Show();
        regionMarkerTimer.Start();
    }

    private void ClearRegionMarker()
    {
        regionMarkerTimer.Stop();
        var marker = regionMarker; regionMarker = null;
        marker?.Close();
    }

    /// <summary>메인을 숨기고 실제 창을 클릭해 녹화 대상을 고른다. 취소하면 기존 대상을 유지한다.</summary>
    private async Task PickWindowAsync()
    {
        ClearRegionMarker();
        Hide();
        try
        {
            await Task.Delay(180); // 메인 창이 사라진 뒤에 감지를 시작한다.
            var picker = new WindowPickerOverlay(DisplayTargets.WorkArea(this));
            if (picker.ShowDialog() == true && picker.SelectedTarget is { } target) ApplyPickedWindow(target);
            else if (picker.Error is { } error) Status.Text = error;
        }
        finally { Show(); if (ShowActivated) Activate(); }
    }

    private void ApplyPickedWindow(WindowTarget target)
    {
        RefreshWindowsQuietly();
        bool Same(ComboBoxItem item) => item.Tag is WindowTarget current && current.Handle == target.Handle && current.ProcessId == target.ProcessId;
        var item = VideoDevice.Items.Cast<ComboBoxItem>().FirstOrDefault(Same);
        if (item is null) VideoDevice.Items.Add(item = new ComboBoxItem { Content = $"창: {target.Title} (PID {target.ProcessId}, 0x{target.Handle.ToInt64():x})", Tag = target });
        VideoDevice.SelectedItem = item;
        targetNeedsConfirmation = false;
        UpdateVideoMode();
        Status.Text = ReadyStatus();
    }

    /// <summary>대기 중 상태 문구: 지금 시작하면 무엇을 녹화하는지 쓴다.</summary>
    private string ReadyStatus()
    {
        if (VideoDevice.SelectedIndex < 0) return "녹화 대상을 선택해 주세요.";
        var item = (ComboBoxItem)VideoDevice.SelectedItem;
        return item.Tag switch
        {
            DirectShowDevice => $"카메라 · {item.Content} 준비됨",
            WindowTarget => "녹화 준비됨",
            MonitorTarget monitor => $"모니터 {monitor.Region.Width}×{monitor.Region.Height} 준비됨",
            null when UseRegion.IsChecked == true => "녹화 준비됨",
            null => $"전체 화면 {DisplayTargets.Desktop.Width}×{DisplayTargets.Desktop.Height} 준비됨",
            var tag when ReferenceEquals(tag, SystemAudioOnly) => "시스템 소리 녹음 준비됨",
            _ => "오디오 녹음 준비됨"
        };
    }

    /// <summary>대상 목록에는 고른 모드의 항목만 보인다. 항목 자체와 순서는 유지한다. 모니터가 하나면 "화면"과 같으므로 숨긴다.</summary>
    private void UpdateTargetList()
    {
        var selected = VideoDevice.SelectedItem as ComboBoxItem;
        var mode = pendingMode ?? selected?.Tag switch
        {
            WindowTarget => "window", DirectShowDevice => "camera",
            var tag when ReferenceEquals(tag, AudioOnly) || ReferenceEquals(tag, SystemAudioOnly) => "audio",
            _ => "screen"
        };
        var items = VideoDevice.Items.Cast<ComboBoxItem>().ToArray();
        var monitors = items.Count(item => item.Tag is MonitorTarget);
        foreach (var item in items)
        {
            var show = mode switch
            {
                "window" => item.Tag is WindowTarget,
                "camera" => item.Tag is DirectShowDevice,
                "audio" => ReferenceEquals(item.Tag, AudioOnly) || ReferenceEquals(item.Tag, SystemAudioOnly),
                _ => item.Tag is null || item.Tag is MonitorTarget && monitors > 1
            } || pendingMode is null && ReferenceEquals(item, selected);
            item.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            item.IsEnabled = show;
        }
        // 창과 영역은 화면에서 직접 고르므로 목록 대신 고른 대상과 다시 선택만 보여 준다. 대상을 잃으면 목록으로 돌아간다.
        var summary = pendingMode is not null || targetNeedsConfirmation || selected is null ? null : selected.Tag switch
        {
            WindowTarget window => ("window", $"선택한 창: {window.Title}"),
            null when UseRegion.IsChecked == true => ("region", $"선택한 영역: {RegionWidth.Text}×{RegionHeight.Text}"),
            _ => ((string, string)?)null
        };
        TargetSummaryPanel.Visibility = summary is null ? Visibility.Collapsed : Visibility.Visible;
        VideoDevice.Visibility = summary is null ? Visibility.Visible : Visibility.Collapsed;
        if (summary is { } shown) { TargetReselectButton.Tag = shown.Item1; TargetSummary.Text = shown.Item2; }
    }

    /// <summary>창 모드에서 목록을 열 때 창 목록을 자동으로 새로 읽는다. 선택 유지·유실 판정은 기존 경로를 쓴다.</summary>
    private void RefreshWindowsQuietly()
    {
        var before = Status.Text;
        refreshingTargets = true;
        try { RefreshWindows_Click(this, new RoutedEventArgs()); }
        finally { refreshingTargets = false; }
        if (!targetNeedsConfirmation) Status.Text = before;
        UpdateTargetList();
    }

    private static string UniqueOutputPath(string folder, string prefix, string extension)
    {
        var stem = $"{prefix}-{DateTime.Now:yyyyMMdd-HHmmss}";
        var path = Path.Combine(folder, $"{stem}.{extension}");
        for (var number = 2; File.Exists(path); number++) path = Path.Combine(folder, $"{stem}-{number}.{extension}");
        return path;
    }

    /// <summary>설정 창을 닫거나 녹화를 시작하거나 앱을 닫을 때 저장한다. 읽지 못한 설정 파일은 기본값으로 덮어쓰지 않는다.</summary>
    private void AutoSaveSettings()
    {
        if (settingsLoadFailed) return;
        try { CurrentSettings(RecordingFolder).Save(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { Status.Text = "설정을 저장하지 못했습니다: " + ex.Message; }
    }

    /// <summary>지금 녹화를 시작하면 무엇이 담기는지(소리·카메라·그림·자동 종료)를 한 줄로 쓴다.</summary>
    private void UpdateInputSummary()
    {
        if (InputSummary is null) return;
        var tag = (VideoDevice.SelectedItem as ComboBoxItem)?.Tag;
        var systemOnly = ReferenceEquals(tag, SystemAudioOnly);
        var audioOnly = ReferenceEquals(tag, AudioOnly) || systemOnly;
        var gif = !audioOnly && OutputFormat.SelectedIndex == 1;
        var parts = new List<string>();
        static string Mic(ComboBox box, CheckBox mute) => box.SelectedItem is ComboBoxItem { Tag: DirectShowDevice, Content: var name }
            ? (mute.IsChecked == true ? $"{name}(음소거)" : name?.ToString() ?? "") : "";
        if (gif) parts.Add("GIF · 소리 없음");
        else
        {
            var system = RecordingPlan.ChooseSystemAudio(systemOnly || IncludeSystemAudio.IsChecked == true, SelectedSystemDevice, activeSystemDevices);
            if (system.Use) parts.Add(SystemAudioMute.IsChecked == true ? "시스템 소리(음소거)" : "시스템 소리");
            else if (system.Notice is not null) parts.Add(activeSystemDevices!.Length == 0 ? "시스템 소리 없음(재생 장치 없음)" : "시스템 소리 없음(고른 장치 연결 안 됨)");
            if (!systemOnly)
                foreach (var mic in new[] { Mic(AudioDevice, AudioMute1), Mic(AudioDevice2, AudioMute2) })
                    if (mic.Length > 0) parts.Add("마이크 " + mic);
            if (parts.Count == 0) parts.Add("소리 없음");
        }
        if (!audioOnly)
        {
            if (tag is DirectShowDevice) parts.Add("카메라 영상");
            else if (IncludeCamera.IsChecked == true) parts.Add("카메라 합성");
            if (IncludeDrawing.IsChecked == true) parts.Add("그림 포함");
        }
        if (UseTimeLimit.IsChecked == true) parts.Add($"{TimeLimitSeconds.Text}초 후 자동 종료");
        if (UseSizeLimit.IsChecked == true) parts.Add($"{SizeLimitMiB.Text} MiB에서 자동 종료");
        InputSummary.Text = (audioOnly ? "녹음에 담김: " : "녹화에 담김: ") + string.Join(" · ", parts);
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (Recordings.SelectedItem is FileInfo file && File.Exists(file.FullName))
            {
                Process.Start(new ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{file.FullName}\"", UseShellExecute = true });
                Status.Text = "탐색기에서 선택한 파일을 표시합니다.";
                return;
            }
            Directory.CreateDirectory(RecordingFolder);
            Process.Start(new ProcessStartInfo(RecordingFolder) { UseShellExecute = true });
            Status.Text = "저장 폴더를 열었습니다.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or ArgumentException)
        { Status.Text = "폴더를 열 수 없습니다: " + ex.Message; }
    }

    /// <summary>방금 저장한 파일을 목록에서 선택해 보이게 한다. 목록에 없으면 아무것도 하지 않는다.</summary>
    private void HighlightRecording(string? path)
    {
        if (path is null) return;
        var item = Recordings.Items.OfType<FileInfo>().FirstOrDefault(file => string.Equals(file.FullName, path, StringComparison.OrdinalIgnoreCase));
        if (item is null) return;
        Recordings.SelectedItem = item;
        Recordings.ScrollIntoView(item);
    }

    private void Minimize_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void Maximize_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this); else SystemCommands.MaximizeWindow(this);
    }
    private void Close_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    /// <summary>제목 표시줄이 없는 창은 최대화하면 테두리만큼 화면 밖으로 나가므로 그만큼 안쪽으로 들인다. 버튼 모양과 이름도 상태에 맞춘다.</summary>
    private void UpdateWindowFrame()
    {
        var maximized = WindowState == WindowState.Maximized;
        MainScroll.Margin = maximized ? new Thickness(8) : new Thickness(0);
        MaximizeButton.ContentTemplate = (DataTemplate)FindResource(maximized ? "GlyphRestore" : "GlyphMax");
        System.Windows.Automation.AutomationProperties.SetName(MaximizeButton, maximized ? "이전 크기로" : "최대화");
    }

    private async void CaptureMode_Click(object sender, RoutedEventArgs e)
    {
        if (!VideoDevice.IsEnabled || preparingRecording || captureBusy || recorder is not null) return;
        if (sender is not Button { Tag: string mode }) return;
        switch (mode)
        {
            case "screen":
                UseRegion.IsChecked = false;
                VideoDevice.SelectedIndex = 0;
                Status.Text = ReadyStatus();
                break;
            case "region":
                // Only switch the capture target after a successful selection.
                SelectRegion_Click(sender, e);
                break;
            case "window":
                await PickWindowAsync();
                break;
            case "camera":
                if (!VideoDevice.Items.Cast<ComboBoxItem>().Any(item => item.Tag is DirectShowDevice))
                {
                    Status.Text = "카메라를 찾는 중입니다.";
                    await RefreshDevicesAsync();
                    if (!VideoDevice.Items.Cast<ComboBoxItem>().Any(item => item.Tag is DirectShowDevice)) { Status.Text = "연결된 카메라를 찾지 못했습니다. 연결한 뒤 다시 눌러 주세요."; break; }
                }
                pendingMode = "camera"; UpdateTargetList();
                UpdateLayout(); // 숨겨져 있던 목록의 위치가 잡힌 뒤에 연다.
                VideoDevice.IsDropDownOpen = true;
                Status.Text = "녹화할 카메라를 선택하세요.";
                break;
            case "audio":
                VideoDevice.SelectedItem = VideoDevice.Items.Cast<ComboBoxItem>().First(item => ReferenceEquals(item.Tag, AudioOnly));
                OpenSettings_Click(SoundShortcut, new RoutedEventArgs());
                Status.Text = "오디오만 녹음 · 시스템 소리 또는 마이크를 선택하세요.";
                break;
        }
    }

    private void UiScale_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (UiRoot is null || UiScalePicker.SelectedItem is not ComboBoxItem { Tag: string value }) return;
        if (double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var scale))
        {
            UiRoot.LayoutTransform = new System.Windows.Media.ScaleTransform(scale, scale);
            if (settingsWindow?.Content is FrameworkElement content)
            {
                content.LayoutTransform = new System.Windows.Media.ScaleTransform(scale, scale);
                (settingsWindow.Width, settingsWindow.Height) = SettingsWindowSize();
            }
        }
    }

    private Window? recordingControls;

    private void ShowRecordingControls()
    {
        if (recordingControls is not null || !IsVisible) return;
        // 화면 배율을 키우면 함께 커지고, 줄여도 안구 마우스로 누를 크기 아래로는 작아지지 않는다.
        var scale = Math.Max(1, ((System.Windows.Media.ScaleTransform)UiRoot.LayoutTransform).ScaleX);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8), LayoutTransform = new System.Windows.Media.ScaleTransform(scale, scale) };
        var state = new TextBlock { Width = 120, MaxHeight = 60, FontSize = 13, TextWrapping = TextWrapping.Wrap,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(6, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        var stateStyle = new Style(typeof(TextBlock));
        stateStyle.Setters.Add(new Setter(TextBlock.ForegroundProperty, new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(243, 153, 169))));
        var paused = new DataTrigger { Binding = new System.Windows.Data.Binding("Content") { Source = PauseButton }, Value = "재개" };
        paused.Setters.Add(new Setter(TextBlock.ForegroundProperty, System.Windows.Media.Brushes.Khaki));
        stateStyle.Triggers.Add(paused); state.Style = stateStyle;
        state.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Text") { Source = Status });
        state.SetBinding(ToolTipProperty, new System.Windows.Data.Binding("Text") { Source = Status }); row.Children.Add(state);
        var time = new TextBlock { FontSize = 20, ToolTip = "시간 영역을 끌어 제어판을 이동합니다", MinWidth = 96, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        time.SetBinding(TextBlock.TextProperty, new System.Windows.Data.Binding("Text") { Source = ElapsedText });
        row.Children.Add(time);
        foreach (var original in new[] { StopButton, PauseButton })
        {
            // 중지와 일시정지를 잘못 누르지 않도록 크게 만들고 사이를 띄운다.
            var button = new Button { MinWidth = 160, Height = 64, FontSize = 16,
                Style = (Style)FindResource("QuietAction"), Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 24, 0), ContentTemplate = original.ContentTemplate };
            button.SetBinding(BackgroundProperty, new System.Windows.Data.Binding("Background") { Source = original });
            button.SetBinding(ContentControl.ContentProperty, new System.Windows.Data.Binding("Content") { Source = original });
            button.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding("IsEnabled") { Source = original });
            button.Click += (_, _) => { if (original.IsEnabled) original.RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); };
            row.Children.Add(button);
        }
        var back = new Button { Content = "설정으로", MinWidth = 110, Height = 64, FontSize = 14, Padding = new Thickness(10,4,10,4), Margin = new Thickness(0) };
        back.Style = (Style)FindResource("QuietAction");
        back.ToolTip = "녹화를 계속하면서 설정 화면으로 돌아갑니다";
        back.Click += (_, _) => ReturnToSettings(); row.Children.Add(back);
        recordingControls = new Window { Title = "BlinkCam · 녹화 제어", Content = row,
            SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize, WindowStyle = WindowStyle.None, Topmost = true,
            ShowActivated = false, Background = Background, Foreground = Foreground, FontFamily = FontFamily,
            WindowStartupLocation = WindowStartupLocation.Manual, Left = Left, Top = Top };
        recordingControls.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/BlinkCam;component/Controls.xaml", UriKind.Relative) });
        System.Windows.Shell.WindowChrome.SetWindowChrome(recordingControls, new System.Windows.Shell.WindowChrome {
            CaptionHeight = 80 * scale, ResizeBorderThickness = new Thickness(0), GlassFrameThickness = new Thickness(0), CornerRadius = new CornerRadius(5) });
        foreach (var action in row.Children.OfType<Button>())
        {
            System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(action, true);
            action.FocusVisualStyle = null;
        }
        recordingControls.Closed += (_, _) => recordingControls = null;
        recordingControls.SourceInitialized += (_, _) => ExcludeRecordingUi(recordingControls);
        recordingControls.Closing += (_, e) => { if (recorder is not null && displayElapsed is not null) { e.Cancel = true; ReturnToSettings(); } };
        recordingControls.Show();
        if (recorder is not null)
        {
            settingsWindow?.Close(); drawingWindow?.Hide();
            mainHiddenForRecording = true; Hide();
            StartRecordingPreview();
        }
    }

    private bool mainHiddenForRecording;
    private void ReturnToSettings()
    {
        mainHiddenForRecording = false; Show(); if (ShowActivated) Activate();
        OpenSettings_Click(SoundShortcut, new RoutedEventArgs());
    }

    private Window? settingsWindow;

    /// <summary>설정 창 크기: 기본 85% 배율에서 860×620이고, 배율에 비례해 키워 항목 두 열(360×2)이 항상 들어가게 한다. 작업 영역을 넘지 않는다.</summary>
    private (double Width, double Height) SettingsWindowSize()
    {
        var scale = ((System.Windows.Media.ScaleTransform)UiRoot.LayoutTransform).ScaleX;
        var area = SystemParameters.WorkArea;
        return (Math.Min(Math.Round(860 * scale / 0.85), Math.Max(780, area.Width - 40)), Math.Min(Math.Round(620 * scale / 0.85), Math.Max(520, area.Height - 60)));
    }

    private void OpenSettings_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string value } && int.TryParse(value, out var index)
            && index >= 0 && index < SettingsTabs.Items.Count)
        {
            SettingsExpander.IsExpanded = true;
            SettingsTabs.SelectedIndex = index;
            if (settingsWindow is null)
            {
                SettingsExpander.Content = null;
                var panel = new DockPanel { Margin = new Thickness(16) };
                var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
                var close = new Button { Content = "닫기", MinWidth = 100 };
                actions.Children.Add(close);
                var header = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
                var closeCaption = new Button { Style = (Style)FindResource("CaptionClose"), ContentTemplate = (DataTemplate)FindResource("GlyphClose"), Margin = new Thickness(0, -16, -16, 0) };
                System.Windows.Automation.AutomationProperties.SetName(closeCaption, "설정 닫기");
                closeCaption.Click += (_, _) => settingsWindow?.Close();
                DockPanel.SetDock(closeCaption, Dock.Right); header.Children.Add(closeCaption);
                header.Children.Add(new TextBlock { Text = "설정", FontSize = 18, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
                DockPanel.SetDock(header, Dock.Top); panel.Children.Add(header);
                DockPanel.SetDock(actions, Dock.Bottom); panel.Children.Add(actions); panel.Children.Add(SettingsTabs);
                var (settingsWidth, settingsHeight) = SettingsWindowSize();
                settingsWindow = new Window { Title = "BlinkCam · 설정", Owner = this, Width = settingsWidth, Height = settingsHeight,
                    MinWidth = 780, MinHeight = 520, Content = panel, Background = Background, Foreground = Foreground,
                    FontFamily = FontFamily, FontSize = FontSize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    ShowActivated = ShowActivated, BorderBrush = BorderBrush, BorderThickness = new Thickness(1) };
                System.Windows.Shell.WindowChrome.SetWindowChrome(settingsWindow, new System.Windows.Shell.WindowChrome { CaptionHeight = 40, ResizeBorderThickness = new Thickness(6), GlassFrameThickness = new Thickness(0), UseAeroCaptionButtons = false });
                settingsWindow.Resources.MergedDictionaries.Add(new ResourceDictionary { Source = new Uri("/BlinkCam;component/Controls.xaml", UriKind.Relative) });
                close.Click += (_, _) => settingsWindow?.Close();
                settingsWindow.Closed += (_, _) => { panel.Children.Remove(SettingsTabs); SettingsExpander.Content = SettingsTabs; SettingsExpander.IsExpanded = false; settingsWindow = null; AutoSaveSettings(); };
                SettingsExpander.Visibility = Visibility.Collapsed;
                panel.LayoutTransform = UiRoot.LayoutTransform.Clone();
                settingsWindow.Show();
            }
            else if (ShowActivated) settingsWindow.Activate();
        }
    }

    private void UpdateElapsed()
    {
        if (recorder is { } session)
        {
            PauseButton.IsEnabled = session.CanPause && session.State is (RecordingState.Recording or RecordingState.Paused);
            StopButton.IsEnabled = session.State is RecordingState.Starting or RecordingState.Recording or RecordingState.Paused;
            Status.Text = session.State switch
            {
                RecordingState.Starting => "입력 준비 중",
                RecordingState.Pausing => "일시정지 처리 중",
                RecordingState.Paused => "녹화 일시정지",
                RecordingState.Stopping => "녹화 중지 중",
                RecordingState.Finalizing => "녹화 파일 저장 중",
                RecordingState.Recording => "녹화 중" + ((session.Interruption is not null ? "시스템 소리 끊김" : recordingNote) is { } note ? " · " + note : ""),
                _ => Status.Text
            };
        }
        if (displayElapsed is null) return;
        var t = recorder?.Elapsed ?? displayElapsed.Elapsed;
        ElapsedText.Text = $"{(int)t.TotalHours:00}:{t.Minutes:00}:{t.Seconds:00}";
    }
    private void StartElapsed(Stopwatch clock)
    {
        displayElapsed = clock; UpdateElapsed(); displayTimer.Start(); ShowRecordingControls();
    }
    private void StopElapsed()
    {
        displayElapsed?.Stop(); UpdateElapsed(); displayTimer.Stop(); displayElapsed = null; recordingControls?.Close(); StopRecordingPreview();
        if (mainHiddenForRecording) { mainHiddenForRecording = false; Show(); if (ShowActivated) Activate(); }
    }

    private void UpdateVideoMode()
    {
        if (preparingRecording || captureBusy || recovering || recorder is not null) { RecordButton.IsEnabled = false; CaptureButton.IsEnabled = false; return; }
        var tag = (VideoDevice.SelectedItem as ComboBoxItem)?.Tag;
        var screen = tag is null;
        var activeMode = tag is DirectShowDevice ? ModeCamera : tag is WindowTarget ? ModeWindow
            : ReferenceEquals(tag, AudioOnly) || ReferenceEquals(tag, SystemAudioOnly) ? ModeAudio
            : screen && UseRegion.IsChecked == true ? ModeRegion : ModeScreen;
        foreach (var mode in new[] { ModeScreen, ModeRegion, ModeWindow, ModeCamera, ModeAudio })
        {
            var active = mode == activeMode;
            mode.Background = new System.Windows.Media.SolidColorBrush(active ? System.Windows.Media.Color.FromRgb(42,65,82) : System.Windows.Media.Colors.Transparent);
            mode.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
            // 선택된 대상은 색 외에 아래쪽 띠로도 구분한다(색각·배율과 무관하게 읽힌다).
            mode.BorderBrush = active ? (System.Windows.Media.Brush)FindResource("RecordSurface") : System.Windows.Media.Brushes.Transparent;
            mode.BorderThickness = active ? new Thickness(0, 0, 0, 3) : new Thickness(0);
        }
        RecordButton.IsEnabled = !targetNeedsConfirmation;
        RecordButton.Content = ReferenceEquals(tag, AudioOnly) || ReferenceEquals(tag, SystemAudioOnly) ? "녹음 시작" : "녹화 시작";

        var desktopCapture = screen || tag is WindowTarget or MonitorTarget;
        FrameRate.IsEnabled = desktopCapture;
        DrawCursor.IsEnabled = desktopCapture;
        RegionSettings.IsEnabled = screen;
        var systemOnly = ReferenceEquals(tag, SystemAudioOnly);
        var audioOnly = ReferenceEquals(tag, AudioOnly) || systemOnly;
        AudioFormat.IsEnabled = audioOnly && !systemOnly;
        CaptureButton.IsEnabled = !audioOnly;
        OutputFormat.IsEnabled = !audioOnly;
        OutputSize.IsEnabled = !audioOnly;
        VideoQuality.IsEnabled = !audioOnly && OutputFormat.SelectedIndex != 1;
        AudioDevice.IsEnabled = !systemOnly && (audioOnly || OutputFormat.SelectedIndex != 1);
        AudioDevice2.IsEnabled = !systemOnly && (audioOnly || OutputFormat.SelectedIndex != 1);
        AudioGain1.IsEnabled = AudioDevice.IsEnabled;
        AudioGain2.IsEnabled = AudioDevice2.IsEnabled;
        SystemAudioSettings.IsEnabled = audioOnly || OutputFormat.SelectedIndex != 1;
        IncludeSystemAudio.IsEnabled = !systemOnly;
        AudioMute1.IsEnabled = AudioDevice.IsEnabled; AudioMute2.IsEnabled = AudioDevice2.IsEnabled;
        VisualSettings.IsEnabled = !audioOnly;
        IncludeCamera.IsEnabled = !audioOnly && tag is not DirectShowDevice;
        IncludeDrawing.IsEnabled = !audioOnly;
        DrawingButton.IsEnabled = !audioOnly && !targetNeedsConfirmation;
        if (targetNeedsConfirmation) CaptureButton.IsEnabled = false;
        UpdateTargetList();
        UpdateInputSummary();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshRecordings();
    private AppSettings CurrentSettings(string folder) => new(folder)
    {
        FrameRateIndex = FrameRate.SelectedIndex, QualityIndex = VideoQuality.SelectedIndex, FormatIndex = OutputFormat.SelectedIndex, ImageFormatIndex = ImageFormat.SelectedIndex, AudioFormatIndex = AudioFormat.SelectedIndex,
        DrawCursor = DrawCursor.IsChecked == true, UseRegion = UseRegion.IsChecked == true,
        RegionX = RegionX.Text, RegionY = RegionY.Text, RegionWidth = RegionWidth.Text, RegionHeight = RegionHeight.Text,
        UseTimeLimit = UseTimeLimit.IsChecked == true, TimeLimitSeconds = TimeLimitSeconds.Text,
        UseSizeLimit = UseSizeLimit.IsChecked == true, SizeLimitMiB = SizeLimitMiB.Text,
        AudioGain1 = AudioGain1.Value, AudioGain2 = AudioGain2.Value,
        IncludeSystemAudio = IncludeSystemAudio.IsChecked == true,
        SystemAudioDevice = SystemAudioDevice.SelectedIndex > 0 ? (string?)((ComboBoxItem)SystemAudioDevice.SelectedItem).Tag : savedSystemAudio,
        SystemAudioGain = SystemAudioGain.Value, SystemAudioMute = SystemAudioMute.IsChecked == true,
        AudioMute1 = AudioMute1.IsChecked == true, AudioMute2 = AudioMute2.IsChecked == true,
        IncludeCamera = IncludeCamera.IsChecked == true,
        CameraDevice = ((CameraOverlayDevice.SelectedItem as ComboBoxItem)?.Tag as DirectShowDevice)?.Id ?? savedCamera,
        CameraCorner = CameraCorner.SelectedIndex, CameraWidth = CameraWidth.Text, IncludeDrawing = IncludeDrawing.IsChecked == true,
        UiScale = ((System.Windows.Media.ScaleTransform)UiRoot.LayoutTransform).ScaleX, CameraProfile = CameraProfile.SelectedIndex, OutputSize = OutputSize.SelectedIndex, FfmpegPath = chosenFfmpeg,
        AudioDevice1 = devicesLoaded ? ((AudioDevice.SelectedItem as ComboBoxItem)?.Tag as DirectShowDevice)?.Id : savedAudio1,
        AudioDevice2 = devicesLoaded ? ((AudioDevice2.SelectedItem as ComboBoxItem)?.Tag as DirectShowDevice)?.Id : savedAudio2
    };
    private void ChooseFolder_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "녹화와 캡처를 저장할 폴더 선택", InitialDirectory = Directory.Exists(RecordingFolder) ? RecordingFolder : Environment.GetFolderPath(Environment.SpecialFolder.MyVideos) };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var chosen = Path.GetFullPath(dialog.FolderName);
            CurrentSettings(chosen).Save();
            RecordingFolder = chosen;
            FolderPathText.Text = chosen;
            RefreshRecordings();
            _ = CheckRecoverableAsync();
            Status.Text = "저장 위치가 변경되었습니다.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { Status.Text = "저장 위치를 설정하지 못했습니다: " + ex.Message; }
    }
    private void RefreshWindows_Click(object sender, RoutedEventArgs e)
    {
        var needsSelection = targetNeedsConfirmation;
        var previousTarget = (VideoDevice.SelectedItem as ComboBoxItem)?.Tag as WindowTarget;
        var existing = VideoDevice.Items.Cast<ComboBoxItem>().Where(item => item.Tag is WindowTarget).ToArray();
        foreach (var item in existing) VideoDevice.Items.Remove(item);
        var windows = WindowTargets.Enumerate();
        foreach (var window in windows) VideoDevice.Items.Add(new ComboBoxItem { Content = $"창: {window.Title} (PID {window.ProcessId}, 0x{window.Handle.ToInt64():x})", Tag = window });
        if (previousTarget is not null)
            VideoDevice.SelectedItem = VideoDevice.Items.Cast<ComboBoxItem>().FirstOrDefault(item => item.Tag is WindowTarget target && target.Handle == previousTarget.Handle && target.ProcessId == previousTarget.ProcessId) ?? VideoDevice.Items[0];
        else if (VideoDevice.SelectedItem is null) VideoDevice.SelectedIndex = 0;
        targetNeedsConfirmation = needsSelection || previousTarget is not null && (VideoDevice.SelectedItem as ComboBoxItem)?.Tag is not WindowTarget;
        if (targetNeedsConfirmation) { VideoDevice.SelectedIndex = -1; targetNeedsConfirmation = true; }
        RecordButton.IsEnabled = !targetNeedsConfirmation; CaptureButton.IsEnabled = !targetNeedsConfirmation;
        Status.Text = targetNeedsConfirmation
            ? "선택한 창이 닫혔습니다. 녹화 대상을 다시 선택해 주세요."
            : $"선택 가능한 창 {windows.Length}개를 찾았습니다.";
    }
    private void RefreshSystemDevices()
    {
        var previousSystem = SystemAudioDevice.SelectedIndex > 0 ? (string?)((ComboBoxItem)SystemAudioDevice.SelectedItem).Tag : savedSystemAudio;
        activeSystemDevices = null;
        var endpoints = WasapiPipeInput.Enumerate();
        activeSystemDevices = endpoints.Select(endpoint => endpoint.Id).ToArray();
        SystemAudioDevice.Items.Clear();
        SystemAudioDevice.Items.Add(new ComboBoxItem { Content = "기본 재생 장치" });
        foreach (var endpoint in endpoints) SystemAudioDevice.Items.Add(new ComboBoxItem { Content = endpoint.Name, Tag = endpoint.Id });
        if (previousSystem is not null && !endpoints.Any(endpoint => endpoint.Id == previousSystem))
            SystemAudioDevice.Items.Add(new ComboBoxItem { Content = "이전 재생 장치 (연결되지 않음)", Tag = previousSystem });
        SystemAudioDevice.SelectedItem = SystemAudioDevice.Items.Cast<ComboBoxItem>().FirstOrDefault(item => (string?)item.Tag == previousSystem) ?? SystemAudioDevice.Items[0];
        savedSystemAudio = null;
    }

    /// <summary>지금 연결된 재생 장치. 오디오 서비스가 꺼져 읽을 수 없으면 없는 것으로 본다.</summary>
    private static string[] ActiveSystemDevices()
    {
        try { return WasapiPipeInput.Enumerate().Select(endpoint => endpoint.Id).ToArray(); }
        catch (System.Runtime.InteropServices.COMException) { return Array.Empty<string>(); }
    }

    private string[] recoverable = Array.Empty<string>();
    private bool recovering;

    /// <summary>비정상 종료로 완성되지 못한 녹화가 저장 폴더에 있으면 한 번에 살리는 줄을 보여 준다.</summary>
    private async Task CheckRecoverableAsync()
    {
        if (recovering) return;
        var folder = RecordingFolder;
        try
        {
            var found = (await FfmpegTool.FindAsync(chosenFfmpeg)) is { Problem: FfmpegProblem.None, Path: { } ffmpeg } ? await Task.Run(() => SegmentFiles.FindRecoverableAsync(ffmpeg, folder)) : Array.Empty<string>();
            if (recovering || folder != RecordingFolder) return;
            recoverable = found;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or System.ComponentModel.Win32Exception) { recoverable = Array.Empty<string>(); }
        RecoveryText.Text = $"끝까지 저장되지 않은 녹화가 {recoverable.Length}개 있습니다.";
        RecoveryBar.Visibility = recoverable.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void Recover_Click(object sender, RoutedEventArgs e)
    {
        if (recovering || recorder is not null || preparingRecording || captureBusy) return;
        recovering = true; RecoveryButton.IsEnabled = false; RecordButton.IsEnabled = false; FolderButton.IsEnabled = false;
        Status.Text = "녹화를 살리는 중입니다.";
        int saved = 0; string? last = null, failure = null;
        var folder = RecordingFolder;
        try
        {
            if (await ReadyFfmpegAsync() is not { } ffmpeg) return;
            foreach (var directory in recoverable)
            {
                try
                {
                    string? output = null;
                    await Task.Run(() => SegmentFiles.RecoverAsync(ffmpeg, directory, extension => output = UniqueOutputPath(folder, "녹화-복구", extension.TrimStart('.'))));
                    last = output; saved++;
                }
                catch (Exception ex) { failure = ex.Message; }
            }
        }
        finally { recovering = false; RecoveryButton.IsEnabled = true; FolderButton.IsEnabled = true; UpdateVideoMode(); }
        RefreshRecordings(); HighlightRecording(last);
        await CheckRecoverableAsync();
        Status.Text = (saved > 0 ? $"녹화 {saved}개를 살려 목록에 넣었습니다." : "") + (failure is null ? "" : " 살리지 못한 녹화는 그대로 두었습니다: " + failure);
    }

    private async void RefreshAudio_Click(object sender, RoutedEventArgs e) => await RefreshDevicesAsync();

    private async Task RefreshDevicesAsync()
    {
        var needsSelection = targetNeedsConfirmation;
        var previousAudio1 = devicesLoaded ? ((AudioDevice.SelectedItem as ComboBoxItem)?.Tag as DirectShowDevice)?.Id : savedAudio1;
        var previousAudio2 = devicesLoaded ? ((AudioDevice2.SelectedItem as ComboBoxItem)?.Tag as DirectShowDevice)?.Id : savedAudio2;
        var previousVideo = (VideoDevice.SelectedItem as ComboBoxItem)?.Tag;
        var windows = VideoDevice.Items.Cast<ComboBoxItem>().Where(item => item.Tag is WindowTarget).Select(item => (WindowTarget)item.Tag).ToArray();
        AudioRefreshButton.IsEnabled = false;
        RecordButton.IsEnabled = false;
        CaptureButton.IsEnabled = false;
        WindowRefreshButton.IsEnabled = false;
        VideoDevice.IsEnabled = false;
        OutputFormat.IsEnabled = false;
        FolderButton.IsEnabled = false;
        try
        {
            if (await ReadyFfmpegAsync("-f", "dshow") is not { } ffmpeg) return;
            RefreshSystemDevices();
            var info = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, RedirectStandardError = true, StandardErrorEncoding = Encoding.UTF8, CreateNoWindow = true };
            foreach (var arg in new[] { "-hide_banner", "-list_devices", "true", "-f", "dshow", "-i", "dummy" }) info.ArgumentList.Add(arg);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("장치 검색을 시작할 수 없습니다.");
            var outputTask = process.StandardError.ReadToEndAsync();
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
            catch { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); throw; }
            var output = await outputTask;
            var devices = DirectShowDevices.Parse(output);
            var names = devices.Where(device => device.Kind == "audio").ToArray();
            var cameras = devices.Where(device => device.Kind == "video").ToArray();
            SetCameraChoices(cameras);
            AudioDevice.Items.Clear();
            AudioDevice.Items.Add(new ComboBoxItem { Content = "소리 없음" });
            foreach (var device in names) AudioDevice.Items.Add(new ComboBoxItem { Content = names.Count(d => d.Name == device.Name) > 1 ? $"{device.Name} ({Array.IndexOf(names, device) + 1})" : device.Name, Tag = device });
            AudioDevice.SelectedItem = AudioDevice.Items.Cast<ComboBoxItem>().FirstOrDefault(item => item.Tag is DirectShowDevice device && (device.Id == previousAudio1 || (device.Name == previousAudio1 && names.Count(d => d.Name == device.Name) == 1))) ?? AudioDevice.Items[0];
            AudioDevice2.Items.Clear();
            AudioDevice2.Items.Add(new ComboBoxItem { Content = "소리 없음" });
            foreach (var device in names) AudioDevice2.Items.Add(new ComboBoxItem { Content = names.Count(d => d.Name == device.Name) > 1 ? $"{device.Name} ({Array.IndexOf(names, device) + 1})" : device.Name, Tag = device });
            AudioDevice2.SelectedItem = AudioDevice2.Items.Cast<ComboBoxItem>().FirstOrDefault(item => item.Tag is DirectShowDevice device && (device.Id == previousAudio2 || (device.Name == previousAudio2 && names.Count(d => d.Name == device.Name) == 1))) ?? AudioDevice2.Items[0];
            devicesLoaded = true;
            VideoDevice.Items.Clear();
            VideoDevice.Items.Add(new ComboBoxItem { Content = "화면" });
            VideoDevice.Items.Add(new ComboBoxItem { Content = "오디오만 녹음", Tag = AudioOnly });
            VideoDevice.Items.Add(new ComboBoxItem { Content = "시스템 소리만 녹음 (WAV)", Tag = SystemAudioOnly });
            foreach (var monitor in DisplayTargets.Enumerate()) VideoDevice.Items.Add(new ComboBoxItem { Content = monitor.Name, Tag = monitor });
            foreach (var device in cameras) VideoDevice.Items.Add(new ComboBoxItem { Content = cameras.Count(d => d.Name == device.Name) > 1 ? $"{device.Name} ({Array.IndexOf(cameras, device) + 1})" : device.Name, Tag = device });
            var liveWindows = WindowTargets.Enumerate();
            foreach (var window in windows.Where(window => liveWindows.Any(live => live.Handle == window.Handle && live.ProcessId == window.ProcessId)))
                VideoDevice.Items.Add(new ComboBoxItem { Content = $"창: {window.Title} (PID {window.ProcessId}, 0x{window.Handle.ToInt64():x})", Tag = window });
            var matchedVideo = VideoDevice.Items.Cast<ComboBoxItem>().FirstOrDefault(item => previousVideo switch
            {
                WindowTarget target => item.Tag is WindowTarget current && current.Handle == target.Handle && current.ProcessId == target.ProcessId,
                DirectShowDevice camera => item.Tag is DirectShowDevice device && device.Id == camera.Id,
                MonitorTarget monitor => item.Tag is MonitorTarget current && current.Region == monitor.Region,
                null => item.Tag is null,
                _ => ReferenceEquals(item.Tag, previousVideo)
            });
            VideoDevice.SelectedItem = matchedVideo ?? VideoDevice.Items[0];
            targetNeedsConfirmation = needsSelection || previousVideo is not null && matchedVideo is null;
            if (targetNeedsConfirmation) { VideoDevice.SelectedIndex = -1; targetNeedsConfirmation = true; }
            DeviceSummary.Text = $"영상 입력 {cameras.Length}개 · 오디오 입력 {names.Length}개";
            if (targetNeedsConfirmation) Status.Text = "선택한 녹화 대상을 찾을 수 없습니다. 녹화 대상을 다시 선택해 주세요.";
            else if (!settingsLoadFailed) Status.Text = ReadyStatus();
        }
        catch (Exception ex) { Status.Text = "장치 검색 실패: " + ex.Message; }
        finally { AudioRefreshButton.IsEnabled = true; WindowRefreshButton.IsEnabled = true; RecordButton.IsEnabled = true; VideoDevice.IsEnabled = true; FolderButton.IsEnabled = true; UpdateVideoMode(); }
    }
    private void SelectRegion_Click(object sender, RoutedEventArgs e)
    {
        var selection = new SelectionWindow { Owner = this };
        if (selection.ShowDialog() != true || selection.SelectedRegion is not { } region) return;
        ApplyRegion(region);
    }

    private void ApplyRegion(CaptureRegion region)
    {
        RegionX.Text = region.X.ToString();
        RegionY.Text = region.Y.ToString();
        RegionWidth.Text = region.Width.ToString();
        RegionHeight.Text = region.Height.ToString();
        VideoDevice.SelectedIndex = 0;
        UseRegion.IsChecked = true;
        UpdateVideoMode();
        Status.Text = "녹화 준비됨";
        ShowRegionMarker(region);
    }
    private void Sort_Changed(object sender, SelectionChangedEventArgs e) { if (Recordings is not null && SearchBox is not null) RefreshRecordings(); }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        if (Recordings is not null) RefreshRecordings();
    }

    private void OpenRecording_Click(object sender, RoutedEventArgs e)
    {
        if (Recordings.SelectedItem is not FileInfo file) { Status.Text = "열 파일을 선택해 주세요."; return; }
        try { Process.Start(new ProcessStartInfo(file.FullName) { UseShellExecute = true }); }
        catch (Exception ex) { Status.Text = "파일을 열 수 없습니다: " + ex.Message; }
    }

    private void RefreshRecordings()
    {
        try
        {
            Recordings.ItemsSource = Directory.Exists(RecordingFolder)
                ? RecordingSort.Apply(new DirectoryInfo(RecordingFolder).EnumerateFiles().Where(file => (file.Extension.Equals(".mkv", StringComparison.OrdinalIgnoreCase) || file.Extension.Equals(".avi", StringComparison.OrdinalIgnoreCase) || file.Extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) || file.Extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase) || file.Extension.Equals(".m4a", StringComparison.OrdinalIgnoreCase) || file.Extension.Equals(".wav", StringComparison.OrdinalIgnoreCase) || file.Extension.Equals(".gif", StringComparison.OrdinalIgnoreCase) || file.Extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) || file.Extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) || file.Extension.Equals(".bmp", StringComparison.OrdinalIgnoreCase) || file.Extension.Equals(".png", StringComparison.OrdinalIgnoreCase)) && KoreanSearch.Matches(file.Name, SearchBox.Text.Trim()) && RecordingSort.MatchesType(file.Extension, FilterBox?.SelectedIndex ?? 0)), SortBox?.SelectedIndex ?? 0)
                : Array.Empty<FileInfo>();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Status.Text = "녹화 목록을 읽을 수 없습니다: " + ex.Message;
        }
    }

    private async void Pause_Click(object sender, RoutedEventArgs e)
    {
        if (recorder is { } session)
        {
            PauseButton.IsEnabled = false;
            try
            {
                if (session.State == RecordingState.Paused) await session.ResumeAsync();
                else await session.PauseAsync();
                if (recorder != session) return;
                PauseButton.Content = session.State == RecordingState.Paused ? "재개" : "일시정지";
                Status.Text = session.State == RecordingState.Paused ? "녹화 일시정지" : "녹화 중";
                UpdateElapsed();
            }
            catch (Exception ex) { Status.Text = ex.Message; }
            finally { PauseButton.IsEnabled = recorder is { CanPause: true } active && active.State is (RecordingState.Recording or RecordingState.Paused); }
            return;
        }

    }

    private async void Stop_Click(object sender, RoutedEventArgs e)
    {
        if (recorder is null) return;
        StopButton.IsEnabled = false;
        try { await recorder.StopAsync(); }
        catch (Exception ex) { Status.Text = "녹화 중지 실패: " + ex.Message; StopButton.IsEnabled = recorder is not null; }
    }
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (recorder is not null || preparingRecording || previewBusy || captureBusy || drawingBusy || recovering) { e.Cancel = true; Status.Text = "먼저 녹화·캡처·카메라 준비를 마쳐 주세요."; return; }
        if (cameraSource is not null)
        {
            e.Cancel = true;
            _ = CloseWithCameraAsync(); return;
        }
        drawingWindow?.Close();
        ClearRegionMarker();
        AutoSaveSettings();
        base.OnClosing(e);
    }

    private async Task CloseWithCameraAsync()
    {
        try { await StopCameraAsync(); Close(); }
        catch (Exception ex) { Status.Text = "카메라 종료 실패: " + ex.Message; }
    }
}

/// <summary>파일 목록의 크기 열: 바이트 수를 KB/MB/GB로 읽기 쉽게 쓴다.</summary>
public sealed class FileSizeConverter : System.Windows.Data.IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture)
    {
        if (value is not long bytes) return "";
        return bytes switch
        {
            >= 1L << 30 => $"{bytes / (double)(1L << 30):0.00} GB",
            >= 1L << 20 => $"{bytes / (double)(1L << 20):0.0} MB",
            >= 1L << 10 => $"{bytes / 1024d:0} KB",
            _ => $"{bytes} B"
        };
    }
    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
}
