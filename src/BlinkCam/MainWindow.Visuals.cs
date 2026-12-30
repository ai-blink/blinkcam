using CaptureCommon;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace BlinkCam;

public partial class MainWindow
{
    private CameraPreviewSource? cameraSource;
    private readonly DrawingDocument drawing = new();
    private DrawingWindow? drawingWindow;
    private byte[]? drawingPixels;
    private bool preparingRecording, previewBusy, captureBusy, drawingBusy;
    private string? savedCamera;
    private readonly System.Windows.Threading.DispatcherTimer previewTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };

    private Window? recordingPreview;
    private CameraPreviewSource? desktopPreview;
    private WindowRefresher? previewRefresher;
    private readonly System.Windows.Threading.DispatcherTimer recordingPreviewTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(nint window, uint affinity);
    private static void ExcludeRecordingUi(Window window)
        => SetWindowDisplayAffinity(new System.Windows.Interop.WindowInteropHelper(window).Handle, 0x11);

    private void StartRecordingPreview()
    {
        var image = new Image { Stretch = Stretch.Uniform, ClipToBounds = true };
        var ink = new SolidColorBrush(Color.FromRgb(229, 236, 245));
        var muted = new SolidColorBrush(Color.FromRgb(154, 171, 191));
        var surface = new SolidColorBrush(Color.FromRgb(16, 22, 30));
        var message = new TextBlock { Text = "미리보기 준비 중", Foreground = muted, FontSize = 12,
            Margin = new Thickness(12, 0, 12, 0), Padding = new Thickness(0, 6, 0, 0), Height = 30, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        message.SetBinding(ToolTipProperty, new System.Windows.Data.Binding("Text") { Source = message });
        var header = new DockPanel { Height = 36, Background = surface };
        var close = new Button { Content = "닫기", FontSize = 12, MinHeight = 26, Height = 26,
            Padding = new Thickness(10, 2, 10, 2), Margin = new Thickness(0, 0, 6, 0), Style = (Style)FindResource("QuietAction"), ToolTip = "미리보기만 닫기 · 녹화는 계속됩니다" };
        DockPanel.SetDock(close, Dock.Right); header.Children.Add(close);
        header.Children.Add(new TextBlock { Text = "미리보기", FontSize = 13, FontWeight = FontWeights.SemiBold,
            Foreground = ink, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) });
        var layout = new DockPanel { Background = Brushes.Black, LastChildFill = true };
        DockPanel.SetDock(header, Dock.Top); layout.Children.Add(header);
        DockPanel.SetDock(message, Dock.Bottom); layout.Children.Add(message); layout.Children.Add(image);
        var previewWidth = 480d; var previewHeight = 270d;
        try
        {
            var region = CurrentRegion(); var fit = Math.Min(480d / region.Width, 300d / region.Height);
            previewWidth = Math.Max(320, region.Width * fit); previewHeight = Math.Max(180, region.Height * fit);
        }
        catch (InvalidOperationException) { /* Audio-only recording has no video bounds. */ }
        recordingPreview = new Window { Title = "BlinkCam · 녹화 미리보기", Owner = recordingControls,
            Width = previewWidth, Height = previewHeight + 66, MinWidth = 280, MinHeight = 200, Content = layout,
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.CanResize, Background = surface, Foreground = ink,
            FontFamily = FontFamily, UseLayoutRounding = true, SnapsToDevicePixels = true, ShowActivated = false,
            Left = Left, Top = Top + (recordingControls?.ActualHeight ?? 75) + 6 };
        System.Windows.Shell.WindowChrome.SetWindowChrome(recordingPreview, new System.Windows.Shell.WindowChrome {
            CaptionHeight = 36, ResizeBorderThickness = new Thickness(5), GlassFrameThickness = new Thickness(0), CornerRadius = new CornerRadius(6) });
        System.Windows.Shell.WindowChrome.SetIsHitTestVisibleInChrome(close, true);
        close.Click += (_, _) => StopRecordingPreview();
        recordingPreview.Closed += (_, _) => StopRecordingPreview();
        var workArea = DisplayTargets.WorkArea(this);
        recordingPreview.Width = Math.Min(recordingPreview.Width, Math.Max(280, workArea.Width - 24));
        recordingPreview.Height = Math.Min(recordingPreview.Height, Math.Max(200, workArea.Height - 100));
        recordingPreview.Left = workArea.Left + 12;
        recordingPreview.Top = Math.Max(workArea.Top + 12, workArea.Bottom - recordingPreview.Height - 12);
        if (recordingControls is not null)
        {
            recordingControls.Left = recordingPreview.Left;
            recordingControls.Top = Math.Max(workArea.Top + 12, recordingPreview.Top - recordingControls.ActualHeight - 6);
        }
        recordingPreview.SourceInitialized += (_, _) => ExcludeRecordingUi(recordingPreview);
        recordingPreview.Show();
        var tag = (VideoDevice.SelectedItem as ComboBoxItem)?.Tag;
        if (ReferenceEquals(tag, AudioOnly) || ReferenceEquals(tag, SystemAudioOnly)) { message.Text = "오디오 녹음 중 · 영상 미리보기 없음"; return; }
        try
        {
            if (tag is not DirectShowDevice)
            {
                var region = CurrentRegion();
                var factor = Math.Min(640d / region.Width, 360d / region.Height);
                int width = Math.Max(2, (int)(region.Width * factor) / 2 * 2), height = Math.Max(2, (int)(region.Height * factor) / 2 * 2);
                var previewFfmpeg = recordingFfmpeg!;
                var info = new ProcessStartInfo(previewFfmpeg) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
                foreach (var arg in new[] { "-hide_banner", "-loglevel", "error" }) info.ArgumentList.Add(arg);
                if (tag is WindowTarget gfxTarget && HasGfxCapture(previewFfmpeg))
                    foreach (var arg in new[] { "-f", "lavfi", "-i", GfxWindowSource(gfxTarget, "5", DrawCursor.IsChecked == true ? "1" : "0") }) info.ArgumentList.Add(arg);
                else
                {
                    foreach (var arg in new[] { "-f", "gdigrab", "-framerate", "5", "-draw_mouse", DrawCursor.IsChecked == true ? "1" : "0" }) info.ArgumentList.Add(arg);
                    if (tag is not WindowTarget)
                        foreach (var arg in new[] { "-offset_x", region.X.ToString(), "-offset_y", region.Y.ToString(), "-video_size", $"{region.Width}x{region.Height}" }) info.ArgumentList.Add(arg);
                    info.ArgumentList.Add("-i"); info.ArgumentList.Add(tag is WindowTarget target ? $"hwnd=0x{target.Handle.ToInt64():x}" : "desktop");
                }
                foreach (var arg in new[] { "-an", "-vf", $"scale={width}:{height}", "-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1" }) info.ArgumentList.Add(arg);
                desktopPreview = new CameraPreviewSource(info, "recording-preview", width, height, 5);
                if (tag is WindowTarget refreshTarget && info.ArgumentList.Contains("lavfi")) previewRefresher = new WindowRefresher(refreshTarget.Handle);
            }
            recordingPreviewTick = (_, _) =>
            {
                try
                {
                    var source = tag is DirectShowDevice ? cameraSource : desktopPreview;
                    if (source is null) return;
                    var background = CameraBitmap(source);
                    var visual = new DrawingVisual();
                    using (var context = visual.RenderOpen())
                    {
                        context.DrawImage(background, new Rect(0, 0, source.Width, source.Height));
                        if (IncludeCamera.IsChecked == true && tag is not DirectShowDevice && cameraSource is not null)
                        {
                            var region = CurrentRegion(); var size = CameraOverlaySize(region.Width, region.Height);
                            double sx = source.Width / (double)region.Width, sy = source.Height / (double)region.Height;
                            var corner = CameraCorner.SelectedIndex;
                            context.DrawImage(CameraBitmap(cameraSource), new Rect((corner % 2 == 0 ? 16 : region.Width - size.Width - 16) * sx, (corner < 2 ? 16 : region.Height - size.Height - 16) * sy, size.Width * sx, size.Height * sy));
                        }
                        if (IncludeDrawing.IsChecked == true)
                        {
                            context.PushTransform(new ScaleTransform(source.Width / (double)drawing.Width, source.Height / (double)drawing.Height)); drawing.Draw(context); context.Pop();
                        }
                    }
                    var bitmap = new RenderTargetBitmap(source.Width, source.Height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(visual); bitmap.Freeze(); image.Source = bitmap;
                    message.Foreground = recorder?.State == RecordingState.Paused ? Brushes.Khaki : muted;
                    message.Text = recorder?.State == RecordingState.Paused ? "일시정지 · 미리보기는 계속 표시됩니다" : $"{source.Width} × {source.Height} · 실시간 미리보기 · 최대 5fps";
                }
                catch (Exception ex) { message.Text = "미리보기: " + ex.Message; }
            };
            recordingPreviewTimer.Tick += recordingPreviewTick; recordingPreviewTimer.Start();
        }
        catch (Exception ex) { message.Text = "미리보기를 열 수 없습니다: " + ex.Message; }
    }
    private EventHandler? recordingPreviewTick;
    private void StopRecordingPreview()
    {
        recordingPreviewTimer.Stop();
        if (recordingPreviewTick is not null) recordingPreviewTimer.Tick -= recordingPreviewTick;
        recordingPreviewTick = null; var preview = recordingPreview; recordingPreview = null; preview?.Close();
        previewRefresher?.Dispose(); previewRefresher = null;
        var source = desktopPreview; desktopPreview = null;
        if (source is not null) _ = DisposePreviewAsync(source);
    }
    private static async Task DisposePreviewAsync(CameraPreviewSource source)
    {
        try { await source.DisposeAsync(); } catch (Exception ex) { Debug.WriteLine(ex.Message); }
    }

    private void InitializeVisuals()
    {
        foreach (var monitor in DisplayTargets.Enumerate()) VideoDevice.Items.Add(new ComboBoxItem { Content = monitor.Name, Tag = monitor });
        drawing.Changed += () => drawingPixels = drawing.Pixels();
        Loaded += (_, _) => { if (!devicesLoaded) RefreshAudio_Click(this, new RoutedEventArgs()); _ = CheckRecoverableAsync(); };
        previewTimer.Tick += (_, _) =>
        {
            if (cameraSource is null) return;
            try { CameraImage.Source = CameraBitmap(cameraSource); CameraStatus.Text = $"카메라 미리보기 · {cameraSource.Width}×{cameraSource.Height} / {cameraSource.Fps}fps"; }
            catch (Exception ex) { CameraImage.Source = null; CameraStatus.Text = ex.Message; previewTimer.Stop(); }
        };
    }

    private static BitmapSource CameraBitmap(CameraPreviewSource source)
    {
        var bitmap = BitmapSource.Create(source.Width, source.Height, 96, 96, PixelFormats.Bgra32, null, source.Frame(), source.Width * 4);
        bitmap.Freeze(); return bitmap;
    }

    private void SetCameraChoices(DirectShowDevice[] cameras)
    {
        var previous = (CameraOverlayDevice.SelectedItem as ComboBoxItem)?.Tag as DirectShowDevice;
        var id = previous?.Id ?? savedCamera;
        CameraOverlayDevice.Items.Clear();
        foreach (var camera in cameras) CameraOverlayDevice.Items.Add(new ComboBoxItem { Content = camera.Name, Tag = camera });
        if (id is not null && cameras.All(camera => camera.Id != id))
            CameraOverlayDevice.Items.Add(new ComboBoxItem { Content = "이전 카메라 (연결되지 않음)", Tag = new DirectShowDevice("연결되지 않음", id, "video") });
        CameraOverlayDevice.SelectedItem = CameraOverlayDevice.Items.Cast<ComboBoxItem>().FirstOrDefault(item => ((DirectShowDevice)item.Tag).Id == id) ?? CameraOverlayDevice.Items.Cast<ComboBoxItem>().FirstOrDefault();
        savedCamera = null;
    }

    private async Task EnsureCameraAsync(DirectShowDevice device)
    {
        var profile = CameraPreset;
        if (cameraSource?.DeviceId == device.Id && cameraSource.Width == profile.Width && cameraSource.Height == profile.Height && cameraSource.Fps == profile.Fps)
        {
            try { cameraSource.Frame(); return; } catch (IOException) { /* An explicit preview/record action may reopen a failed input. */ }
        }
        await StopCameraAsync();
        CameraStatus.Text = "카메라 입력 준비 중 · 최대 15초";
        var source = new CameraPreviewSource(await ReadyFfmpegAsync("-f", "dshow", "-vf", "scale=,pad=") ?? throw new IOException("FFmpeg가 필요합니다. 주 화면의 안내를 봐 주세요."), device.Id, profile.Width, profile.Height, profile.Fps);
        cameraSource = source;
        try { await source.WaitReadyAsync(); previewTimer.Start(); CameraImage.Source = CameraBitmap(source); CameraStatus.Text = "카메라 미리보기 중"; }
        catch { cameraSource = null; await source.DisposeAsync(); throw; }
    }

    private async Task StopCameraAsync()
    {
        previewTimer.Stop(); var source = cameraSource; cameraSource = null;
        CameraImage.Source = null; CameraStatus.Text = "카메라 꺼짐";
        if (source is not null) await source.DisposeAsync();
    }

    private async void PreviewCamera_Click(object sender, RoutedEventArgs e)
    {
        if (previewBusy || preparingRecording || recorder is not null || captureBusy || drawingBusy) return;
        previewBusy = true; PreviewCameraButton.IsEnabled = false; StopCameraButton.IsEnabled = false;
        try
        {
            var selected = (VideoDevice.SelectedItem as ComboBoxItem)?.Tag as DirectShowDevice ?? (CameraOverlayDevice.SelectedItem as ComboBoxItem)?.Tag as DirectShowDevice;
            if (selected is null) throw new InvalidOperationException("장치 검색 후 카메라를 선택해 주세요.");
            await EnsureCameraAsync(selected);
        }
        catch (Exception ex) { CameraStatus.Text = "카메라 시작 실패: " + ex.Message; }
        finally { previewBusy = false; PreviewCameraButton.IsEnabled = true; StopCameraButton.IsEnabled = true; }
    }

    private async void StopCamera_Click(object sender, RoutedEventArgs e)
    {
        if (recorder is not null || preparingRecording || previewBusy || captureBusy || drawingBusy) return;
        previewBusy = true; PreviewCameraButton.IsEnabled = false; StopCameraButton.IsEnabled = false;
        try { await StopCameraAsync(); } catch (Exception ex) { CameraStatus.Text = ex.Message; }
        finally { previewBusy = false; PreviewCameraButton.IsEnabled = true; StopCameraButton.IsEnabled = true; }
    }

    private CaptureRegion CurrentRegion()
    {
        var tag = (VideoDevice.SelectedItem as ComboBoxItem)?.Tag;
        if (tag is DirectShowDevice) return new(0, 0, CameraPreset.Width, CameraPreset.Height);
        if (tag is MonitorTarget monitor)
        {
            if (!DisplayTargets.Enumerate().Any(current => current.Region == monitor.Region)) throw new InvalidOperationException("선택한 모니터가 변경되었습니다. 장치 검색 후 다시 선택해 주세요.");
            return monitor.Region;
        }
        if (tag is WindowTarget target) return DisplayTargets.Window(target);
        if (UseRegion.IsChecked != true) return DisplayTargets.Desktop;
        if (!int.TryParse(RegionX.Text, out int x) || !int.TryParse(RegionY.Text, out int y) || !int.TryParse(RegionWidth.Text, out int width) || !int.TryParse(RegionHeight.Text, out int height) || width < 2 || height < 2)
            throw new InvalidOperationException("녹화 영역의 좌표와 크기를 확인해 주세요.");
        return new(x, y, width, height);
    }

    private void PrepareDrawing(CaptureRegion region)
    {
        drawing.Resize(region.Width + region.Width % 2, region.Height + region.Height % 2);
        drawingPixels = drawing.Pixels();
    }

    private async void Drawing_Click(object sender, RoutedEventArgs e)
    {
        if (drawingWindow is not null) { drawingWindow.Activate(); return; }
        if (preparingRecording && recorder is null || previewBusy || captureBusy || drawingBusy) return;
        drawingBusy = true; DrawingButton.IsEnabled = false;
        try
        {
            if (recorder is null) PrepareDrawing(CurrentRegion());
            if (recorder is null) IncludeDrawing.IsChecked = true;
            var background = await CaptureBackgroundAsync();
            drawingWindow = new DrawingWindow(drawing, background) { Owner = this };
            drawingWindow.Closed += (_, _) => drawingWindow = null;
            drawingWindow.Show();
        }
        catch (Exception ex) { Status.Text = "그리기를 열지 못했습니다: " + ex.Message; }
        finally { drawingBusy = false; DrawingButton.IsEnabled = true; }
    }

    private async Task<BitmapSource> CaptureBackgroundAsync()
    {
        var tag = (VideoDevice.SelectedItem as ComboBoxItem)?.Tag;
        if (tag is DirectShowDevice camera) { await EnsureCameraAsync(camera); return CameraBitmap(cameraSource!); }
        var region = CurrentRegion();
        var ffmpeg = await ReadyFfmpegAsync("-f", "gdigrab", "-c:v", "png") ?? throw new IOException("FFmpeg가 필요합니다. 위 안내를 봐 주세요.");
        var info = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error" }) info.ArgumentList.Add(arg);
        if (tag is WindowTarget gfxWindow && HasGfxCapture(ffmpeg))
            foreach (var arg in new[] { "-f", "lavfi", "-i", GfxWindowSource(gfxWindow, "5", DrawCursor.IsChecked == true ? "1" : "0") }) info.ArgumentList.Add(arg);
        else
        {
            foreach (var arg in new[] { "-f", "gdigrab", "-draw_mouse", DrawCursor.IsChecked == true ? "1" : "0" }) info.ArgumentList.Add(arg);
            if (tag is not WindowTarget)
                foreach (var arg in new[] { "-offset_x", region.X.ToString(), "-offset_y", region.Y.ToString(), "-video_size", $"{region.Width}x{region.Height}" }) info.ArgumentList.Add(arg);
            info.ArgumentList.Add("-i"); info.ArgumentList.Add(tag is WindowTarget window ? $"hwnd=0x{window.Handle.ToInt64():x}" : "desktop");
        }
        foreach (var arg in new[] { "-frames:v", "1", "-f", "image2pipe", "-c:v", "png", "pipe:1" }) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new IOException("화면 캡처를 시작할 수 없습니다.");
        using var refresher = tag is WindowTarget refreshTarget && info.ArgumentList.Contains("lavfi") ? new WindowRefresher(refreshTarget.Handle) : null;
        var errors = process.StandardError.ReadToEndAsync(); using var data = new MemoryStream();
        var bytes = process.StandardOutput.BaseStream.CopyToAsync(data);
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
        catch { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); throw; }
        await bytes;
        if (process.ExitCode != 0) throw new IOException("화면 캡처 실패: " + await errors);
        await errors; data.Position = 0;
        var bitmap = BitmapFrame.Create(data, BitmapCreateOptions.None, BitmapCacheOption.OnLoad); bitmap.Freeze(); return bitmap;
    }

    private BitmapSource ComposeSnapshot(BitmapSource background)
    {
        var width = background.PixelWidth; var height = background.PixelHeight;
        var visual = new DrawingVisual();
        using (var context = visual.RenderOpen())
        {
            context.DrawImage(background, new Rect(0, 0, width, height));
            if (IncludeCamera.IsChecked == true && (VideoDevice.SelectedItem as ComboBoxItem)?.Tag is not DirectShowDevice && cameraSource is not null)
            {
                var size = CameraOverlaySize(width, height); var corner = CameraCorner.SelectedIndex;
                context.DrawImage(CameraBitmap(cameraSource), new Rect(corner % 2 == 0 ? 16 : width - size.Width - 16, corner < 2 ? 16 : height - size.Height - 16, size.Width, size.Height));
            }
            if (IncludeDrawing.IsChecked == true) { drawing.Resize(width, height); drawing.Draw(context); }
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32); bitmap.Render(visual); bitmap.Freeze();
        if (OutputPreset is not { } outputSize) return bitmap;
        var resized = new DrawingVisual();
        using (var context = resized.RenderOpen())
        {
            context.DrawRectangle(Brushes.Black, null, new Rect(0, 0, outputSize.Width, outputSize.Height));
            double factor = Math.Min(outputSize.Width / (double)width, outputSize.Height / (double)height);
            context.DrawImage(bitmap, new Rect((outputSize.Width - width * factor) / 2, (outputSize.Height - height * factor) / 2, width * factor, height * factor));
        }
        var output = new RenderTargetBitmap(outputSize.Width, outputSize.Height, 96, 96, PixelFormats.Pbgra32); output.Render(resized); output.Freeze(); return output;
    }

    private Size CameraOverlaySize(int width, int height)
    {
        if (!int.TryParse(CameraWidth.Text, out int value) || value < 80 || value > 1920) throw new ArgumentException("카메라 너비는 80~1920 픽셀로 입력해 주세요.");
        var w = Math.Min(value, Math.Min(width - 32, (height - 32) * 16 / 9));
        if (w < 16) throw new ArgumentException("카메라를 합성할 녹화 영역이 너무 작습니다.");
        w -= w % 2; return new(w, Math.Max(2, (int)(w * 9d / 16) / 2 * 2));
    }

    private (int Width, int Height, int Fps) CameraPreset => CameraProfile.SelectedIndex switch { 0 => (640, 360, 15), 2 => (1920, 1080, 30), _ => (1280, 720, 30) };
    private (int Width, int Height)? OutputPreset => OutputSize.SelectedIndex switch { 1 => (1920, 1080), 2 => (1280, 720), 3 => (854, 480), _ => null };

    private async void Record_Click(object sender, RoutedEventArgs e)
    {
        if (preparingRecording || previewBusy || captureBusy || drawingBusy || recovering || recorder is not null) return;
        ClearRegionMarker(); // 녹화 직전까지만 표시한다.
        preparingRecording = true; RecordButton.IsEnabled = false;
        SetEditingEnabled(false);
        AutoSaveSettings();
        var closeCamera = cameraSource is null;
        try { await RecordAsync(); }
        catch (Exception ex) { Status.Text = "녹화 준비 실패: " + ex.Message; }
        finally
        {
            if (closeCamera) { try { await StopCameraAsync(); } catch (Exception ex) { CameraStatus.Text = ex.Message; } }
            preparingRecording = false; PreviewCameraButton.IsEnabled = true; StopCameraButton.IsEnabled = true;
            SetEditingEnabled(true);
            UpdateVideoMode();
        }
    }

    private async void Capture_Click(object sender, RoutedEventArgs e)
    {
        if (preparingRecording || previewBusy || captureBusy || drawingBusy || recovering || recorder is not null) return;
        var tag = (VideoDevice.SelectedItem as ComboBoxItem)?.Tag;
        if (targetNeedsConfirmation || VideoDevice.SelectedIndex < 0 || ReferenceEquals(tag, AudioOnly) || ReferenceEquals(tag, SystemAudioOnly)) { Status.Text = "캡처할 영상 대상을 선택해 주세요."; return; }
        if (tag is WindowTarget target && !WindowTargets.Enumerate().Any(item => item.Handle == target.Handle && item.ProcessId == target.ProcessId)) { Status.Text = "선택한 창이 닫혔습니다. 다시 선택해 주세요."; return; }
        ClearRegionMarker();
        captureBusy = true; RecordButton.IsEnabled = false; CaptureButton.IsEnabled = false; VideoDevice.IsEnabled = false;
        SetEditingEnabled(false);
        AudioRefreshButton.IsEnabled = false; WindowRefreshButton.IsEnabled = false; FolderButton.IsEnabled = false;
        VisualSettings.IsEnabled = false; PreviewCameraButton.IsEnabled = false; StopCameraButton.IsEnabled = false;
        var closeCamera = cameraSource is null;
        try
        {
            if (IncludeCamera.IsChecked == true && tag is not DirectShowDevice)
            {
                var camera = (CameraOverlayDevice.SelectedItem as ComboBoxItem)?.Tag as DirectShowDevice ?? throw new InvalidOperationException("합성할 카메라를 선택해 주세요.");
                await EnsureCameraAsync(camera);
            }
            var image = ComposeSnapshot(await CaptureBackgroundAsync());
            BitmapEncoder encoder = ImageFormat.SelectedIndex switch { 1 => new JpegBitmapEncoder { QualityLevel = 95 }, 2 => new BmpBitmapEncoder(), _ => new PngBitmapEncoder() };
            encoder.Frames.Add(BitmapFrame.Create(image));
            var extension = ImageFormat.SelectedIndex switch { 1 => "jpg", 2 => "bmp", _ => "png" };
            Directory.CreateDirectory(RecordingFolder);
            var file = UniqueOutputPath(RecordingFolder, "캡처", extension);
            using (var stream = new FileStream(file, FileMode.CreateNew, FileAccess.Write)) encoder.Save(stream);
            OutputPath.Text = file; Status.Text = "캡처가 저장되었습니다."; RefreshRecordings(); HighlightRecording(file);
        }
        catch (Exception ex) { Status.Text = "캡처 실패: " + ex.Message; }
        finally
        {
            if (closeCamera) { try { await StopCameraAsync(); } catch (Exception ex) { CameraStatus.Text = ex.Message; } }
            captureBusy = false; VideoDevice.IsEnabled = true; AudioRefreshButton.IsEnabled = true; WindowRefreshButton.IsEnabled = true; FolderButton.IsEnabled = true;
            PreviewCameraButton.IsEnabled = true; StopCameraButton.IsEnabled = true; UpdateVideoMode();
            SetEditingEnabled(true); UpdateVideoMode();
        }
    }

    private void SetEditingEnabled(bool enabled)
    {
        foreach (var control in new System.Windows.UIElement[] { VideoDevice, AudioDevice, AudioDevice2, AudioGain1, AudioGain2, AudioMute1, AudioMute2, SystemAudioSettings,
            VisualSettings, IncludeDrawing, RegionSettings, OutputSize, OutputFormat, AudioFormat, VideoQuality, FrameRate, DrawCursor, ImageFormat, TimeSettings, FolderButton, AudioRefreshButton, WindowRefreshButton }) control.IsEnabled = enabled;
        if (!enabled) { CaptureButton.IsEnabled = false; PreviewCameraButton.IsEnabled = false; StopCameraButton.IsEnabled = false; DrawingButton.IsEnabled = false; }
    }
}
