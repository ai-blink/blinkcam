using CaptureCommon;
using System.Diagnostics;
using System.IO;
using System.Windows.Controls;

namespace BlinkCam;

public partial class MainWindow
{
    private static readonly Dictionary<string, bool> ffmpegSupport = new(StringComparer.OrdinalIgnoreCase);

    private static bool HasGfxCapture(string ffmpeg) => Supports(ffmpeg, "-hide_banner -filters", " gfxcapture ");
    private static bool HasHybridFragments(string ffmpeg) => Supports(ffmpeg, "-hide_banner -h muxer=mp4", " hybrid_fragmented ");

    private static bool Supports(string ffmpeg, string query, string feature)
    {
        var key = ffmpeg + feature;
        if (ffmpegSupport.TryGetValue(key, out var known)) return known;
        var supported = false;
        var conclusive = false;
        try
        {
            var probe = new ProcessStartInfo(ffmpeg, query) { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
            using var process = Process.Start(probe)!;
            var read = process.StandardOutput.ReadToEndAsync();
            if (read.Wait(5000)) { supported = read.Result.Contains(feature, StringComparison.Ordinal); conclusive = true; }
            else process.Kill(entireProcessTree: true);
        }
        catch { }
        if (conclusive) ffmpegSupport[key] = supported;
        return supported;
    }

    private static string GfxWindowSource(WindowTarget window, string fps, string cursor, bool sharedClock = false) =>
        RecordingPlan.WindowSource($"gfxcapture=hwnd=0x{window.Handle.ToInt64():x}:max_framerate={fps}:capture_cursor={cursor}", fps, sharedClock);

    private string? recordingFfmpeg; // 지금 녹화에 쓰는 FFmpeg. 미리보기도 같은 것을 쓴다.
    private string? recordingNote; // 녹화 중 상태 문구 옆에 붙는 짧은 안내(예: 시스템 소리 없음).

    private async Task RecordAsync()
    {
        if (recorder is not null) return;
        if (targetNeedsConfirmation || VideoDevice.SelectedIndex < 0) { Status.Text = "녹화 대상을 다시 선택해 주세요."; return; }
        if (await ReadyFfmpegAsync() is not { } ffmpeg) return;
        var folder = RecordingFolder;
        var videoTag = (VideoDevice.SelectedItem as ComboBoxItem)?.Tag;
        var systemOnly = ReferenceEquals(videoTag, SystemAudioOnly);
        var audioOnly = ReferenceEquals(videoTag, AudioOnly) || systemOnly;
        var mp3 = audioOnly && !systemOnly && AudioFormat.SelectedIndex == 1;
        var wav = systemOnly || audioOnly && AudioFormat.SelectedIndex == 2;
        var gif = !audioOnly && OutputFormat.SelectedIndex == 1;
        var avi = !audioOnly && OutputFormat.SelectedIndex == 2;
        var mkv = !audioOnly && OutputFormat.SelectedIndex == 3;
        var audioName = ((AudioDevice.SelectedItem as ComboBoxItem)?.Tag as DirectShowDevice)?.Id;
        var audioName2 = ((AudioDevice2.SelectedItem as ComboBoxItem)?.Tag as DirectShowDevice)?.Id;
        // 재생 장치가 없거나 고른 장치가 빠졌으면 시스템 소리만 빼고 녹화하고, 그 이유를 알린다. 켜 둔 채로 시작하면 ffmpeg 앞단에서 0x80070490으로 실패한다.
        activeSystemDevices = ActiveSystemDevices();
        var systemChoice = RecordingPlan.ChooseSystemAudio(systemOnly || !gif && IncludeSystemAudio.IsChecked == true, SelectedSystemDevice, activeSystemDevices);
        if (systemOnly && !systemChoice.Use) { Status.Text = systemChoice.Notice; return; }
        var systemAudio = systemChoice.Use;
        var cameraOnly = videoTag is DirectShowDevice;
        var cameraOverlay = !audioOnly && !cameraOnly && IncludeCamera.IsChecked == true;
        var drawOverlay = !audioOnly && IncludeDrawing.IsChecked == true;
        var visualInput = cameraOnly || cameraOverlay || drawOverlay;
        var microphones = gif || systemOnly ? 0 : new[] { audioName, audioName2 }.Count(name => !string.IsNullOrEmpty(name));
        var clocked = RecordingPlan.NeedsSharedClock(systemAudio, visualInput, microphones, audioOnly);
        var region = audioOnly ? default : CurrentRegion();
        if (drawOverlay) PrepareDrawing(region);
        var cameraSize = cameraOverlay ? CameraOverlaySize(region.Width, region.Height) : default;
        if (audioOnly && !systemAudio && string.IsNullOrEmpty(audioName) && string.IsNullOrEmpty(audioName2)) { Status.Text = systemChoice.Notice ?? "오디오 입력 장치를 선택해 주세요."; return; }
        if (!gif && !systemOnly && !string.IsNullOrEmpty(audioName) && string.Equals(audioName, audioName2, StringComparison.OrdinalIgnoreCase))
        { Status.Text = "서로 다른 오디오 입력을 선택해 주세요."; return; }
        int seconds = 0;
        if (UseTimeLimit.IsChecked == true && (!int.TryParse(TimeLimitSeconds.Text, out seconds) || seconds < 1 || seconds > 86400))
        { Status.Text = "자동 종료 시간은 1초부터 86400초까지 입력해 주세요."; return; }
        int sizeMiB = 0;
        if (UseSizeLimit.IsChecked == true && (!int.TryParse(SizeLimitMiB.Text, out sizeMiB) || sizeMiB < 1 || sizeMiB > 1048576))
        { Status.Text = "자동 종료 크기는 1부터 1048576 MiB까지 입력해 주세요."; return; }
        if (wav && (UseSizeLimit.IsChecked != true || sizeMiB > 2047)) sizeMiB = 2047;
        var extension = audioOnly ? (mp3 ? "mp3" : wav ? "wav" : "m4a") : gif ? "gif" : avi ? "avi" : mkv ? "mkv" : "mp4";
        outputFile = UniqueOutputPath(folder, "녹화", extension);
        var info = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardError = true, CreateNoWindow = true };
        var fps = ((ComboBoxItem)FrameRate.SelectedItem).Content.ToString()!;
        var cursor = DrawCursor.IsChecked == true ? "1" : "0";
        var videoName = (videoTag as DirectShowDevice)?.Id;
        var targetWindow = videoTag as WindowTarget;
        if (targetWindow is not null && !WindowTargets.Enumerate().Any(window => window.Handle == targetWindow.Handle && window.ProcessId == targetWindow.ProcessId))
        { Status.Text = "선택한 창이 닫혔습니다. 창 목록을 다시 검색해 주세요."; return; }
        if (cameraOnly || cameraOverlay)
        {
            var camera = videoTag as DirectShowDevice ?? (CameraOverlayDevice.SelectedItem as ComboBoxItem)?.Tag as DirectShowDevice;
            if (camera is null) { Status.Text = "장치 검색 후 카메라를 선택해 주세요."; return; }
            await EnsureCameraAsync(camera);
        }
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error" }) info.ArgumentList.Add(arg);
        if (clocked) info.ArgumentList.Add("-copyts");
        // 창 녹화는 GPU로 그리는 창(브라우저·게임)이 gdigrab에서 검정이 되므로 Windows Graphics Capture(gfxcapture)를 쓴다. FFmpeg 8 이상 필요, 없으면 gdigrab으로 대체.
        var windowGfx = targetWindow is not null && HasGfxCapture(ffmpeg);
        if (clocked && !audioOnly && !cameraOnly && !windowGfx) foreach (var arg in new[] { "-thread_queue_size", "512", "-use_wallclock_as_timestamps", "1" }) info.ArgumentList.Add(arg);
        if (windowGfx)
        {
            foreach (var arg in new[] { "-f", "lavfi", "-i", GfxWindowSource(targetWindow!, fps, cursor, clocked) }) info.ArgumentList.Add(arg);
        }
        else if (!audioOnly && (string.IsNullOrEmpty(videoName) || targetWindow is not null))
        {
            foreach (var arg in new[] { "-f", "gdigrab", "-framerate", fps, "-draw_mouse", cursor }) info.ArgumentList.Add(arg);
            if (targetWindow is null)
            {
                if (region.Width < 2 || region.Height < 2 || region.Width % 2 != 0 || region.Height % 2 != 0)
                {
                    Status.Text = "영역 좌표와 짝수 크기를 입력해 주세요.";
                    return;
                }
                foreach (var arg in new[] { "-offset_x", region.X.ToString(), "-offset_y", region.Y.ToString(), "-video_size", $"{region.Width}x{region.Height}" }) info.ArgumentList.Add(arg);
            }
            info.ArgumentList.Add("-i"); info.ArgumentList.Add(targetWindow is null ? "desktop" : $"hwnd=0x{targetWindow.Handle.ToInt64():x}");
        }
        else if (!audioOnly)
            info.ArgumentList.Add("__BLINKCAM_CAMERA__");
        if (cameraOverlay) info.ArgumentList.Add("__BLINKCAM_CAMERA__");
        var selectedAudio = gif || systemOnly ? Array.Empty<(string? Name, double Gain)>() : new[] { (Name: audioName, Gain: AudioMute1.IsChecked == true ? 0 : AudioGain1.Value / 100), (Name: audioName2, Gain: AudioMute2.IsChecked == true ? 0 : AudioGain2.Value / 100) }.Where(item => !string.IsNullOrEmpty(item.Name)).ToArray();
        foreach (var input in selectedAudio)
        {
            if (clocked) foreach (var arg in new[] { "-thread_queue_size", "512", "-use_wallclock_as_timestamps", "1" }) info.ArgumentList.Add(arg);
            foreach (var arg in new[] { "-f", "dshow", "-audio_buffer_size", "20", "-i", "audio=" + input.Name }) info.ArgumentList.Add(arg);
        }
        if (systemAudio) info.ArgumentList.Add("__BLINKCAM_SYSTEM_AUDIO__");
        if (drawOverlay) info.ArgumentList.Add("__BLINKCAM_DRAWING__");
        var gains = selectedAudio.Select(input => input.Gain).ToList();
        if (systemAudio) gains.Add(SystemAudioMute.IsChecked == true ? 0 : SystemAudioGain.Value / 100);
        var filters = new List<string>();
        if (gains.Count > 0)
        {
            var firstAudio = (audioOnly ? 0 : 1) + (cameraOverlay ? 1 : 0);
            string Gain(int index) => gains[index].ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
            var filter = string.Join(";", Enumerable.Range(0, gains.Count).Select(i =>
            {
                var sync = clocked ? (i < selectedAudio.Length ? "asetpts=PTS-__BLINKCAM_CLOCK__/TB," : "") + "aresample=async=1000:first_pts=0," : "";
                return $"[{firstAudio + i}:a]{sync}volume={Gain(i)}[a{i}]";
            }));
            filter += ";" + string.Concat(Enumerable.Range(0, gains.Count).Select(i => $"[a{i}]")) + $"amix=inputs={gains.Count}:duration={(systemAudio ? "shortest" : "longest")}:normalize=0,alimiter=limit=0.95:level=0:latency=1[aout]";
            filters.Add(filter);
            info.ArgumentList.Add("-map"); info.ArgumentList.Add("[aout]");
        }
        if (gains.Count > 0) { info.ArgumentList.Add("-c:a"); info.ArgumentList.Add(mp3 ? "libmp3lame" : wav ? "pcm_s16le" : "aac"); if (mp3) { info.ArgumentList.Add("-b:a"); info.ArgumentList.Add("192k"); } }
        if (mp3 || wav) { info.ArgumentList.Add("-ac"); info.ArgumentList.Add("2"); }
        if (clocked)
        {
            info.ArgumentList.Add("-shortest");
            info.ArgumentList.Add("-shortest_buf_duration"); info.ArgumentList.Add("0.1");
            if (!audioOnly) foreach (var arg in new[] { "-enc_time_base:v", "1:" + fps, "-fps_mode", "vfr" }) info.ArgumentList.Add(arg);
            if (!audioOnly && !avi) foreach (var arg in new[] { "-tune", "zerolatency" }) info.ArgumentList.Add(arg);
        }
        if (!audioOnly)
        {
            filters.Add("[0:v]" + (clocked && !cameraOnly && !windowGfx ? "setpts=PTS-__BLINKCAM_CLOCK__/TB," : "") + "pad=ceil(iw/2)*2:ceil(ih/2)*2[base]");
            var last = "base";
            if (cameraOverlay)
            {
                filters.Add($"[1:v]scale={(int)cameraSize.Width}:{(int)cameraSize.Height}[camera]");
                var corner = CameraCorner.SelectedIndex;
                filters.Add($"[base][camera]overlay=x={(corner % 2 == 0 ? "16" : "W-w-16")}:y={(corner < 2 ? "16" : "H-h-16")}:eof_action=endall:shortest=1[camout]"); last = "camout";
            }
            if (drawOverlay)
            {
                var index = 1 + (cameraOverlay ? 1 : 0) + selectedAudio.Length + (systemAudio ? 1 : 0);
                filters.Add($"[{index}:v]scale={drawing.Width}:{drawing.Height}[ink]");
                filters.Add($"[{last}][ink]overlay=0:0:eof_action=endall:shortest=1[inkout]"); last = "inkout";
            }
            if (OutputPreset is { } outputSize)
            {
                filters.Add($"[{last}]scale={outputSize.Width}:{outputSize.Height}:force_original_aspect_ratio=decrease,pad={outputSize.Width}:{outputSize.Height}:(ow-iw)/2:(oh-ih)/2[resized]"); last = "resized";
            }
            info.ArgumentList.Add("-map"); info.ArgumentList.Add($"[{last}]");
        }
        if (filters.Count > 0) { info.ArgumentList.Add("-filter_complex"); info.ArgumentList.Add(string.Join(";", filters)); }
        if (!audioOnly)
            foreach (var arg in gif ? new[] { "-c:v", "gif", "-loop", "0" } : avi ? new[] { "-c:v", "mpeg4", "-vtag", "xvid", "-q:v", new[] { "2", "4", "8" }[VideoQuality.SelectedIndex], "-pix_fmt", "yuv420p" } : new[] { "-c:v", "libx264", "-preset", "ultrafast", "-crf", ((ComboBoxItem)VideoQuality.SelectedItem).Tag.ToString()!, "-pix_fmt", "yuv420p" }) info.ArgumentList.Add(arg);
        if (UseTimeLimit.IsChecked == true) { info.ArgumentList.Add("-t"); info.ArgumentList.Add(seconds.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        if (UseSizeLimit.IsChecked == true || wav) { info.ArgumentList.Add("-flush_packets"); info.ArgumentList.Add("1"); info.ArgumentList.Add("-fs"); info.ArgumentList.Add(((long)sizeMiB * 1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture)); }
        foreach (var arg in RecordingPlan.ContainerArguments(extension, HasHybridFragments(ffmpeg))) info.ArgumentList.Add(arg);
        info.ArgumentList.Add("-n"); info.ArgumentList.Add(outputFile);
        // 고른 형식과 입력에 필요한 기능이 이 FFmpeg에 있는지 시작 전에 본다. -stats_period는 녹화 세션이 붙인다.
        if (await ReadyFfmpegAsync(info.ArgumentList.Append("-stats_period").ToArray()) is null) return;
        WindowRefresher? windowRefresher = null;
        try
        {
            Directory.CreateDirectory(folder);
            if (RecordingSpace.Free(folder) is { } free && free < RecordingSpace.Minimum)
            { Status.Text = $"저장 공간이 부족합니다. {free / (1024 * 1024)}MB 남았습니다. 500MB 넘게 비운 뒤 다시 시작해 주세요."; return; }
            Func<IRecordingInput>? inputs = !systemAudio && !visualInput ? null : () =>
            {
                var group = new BlinkRecordingInputs();
                try
                {
                    if (cameraOnly || cameraOverlay) group.Add("__BLINKCAM_CAMERA__", new VideoPipeInput(cameraSource!.Width, cameraSource.Height, () => cameraSource!.Frame(), cameraSource.Fps));
                    if (systemAudio) group.Add("__BLINKCAM_SYSTEM_AUDIO__", new WasapiPipeInput(systemChoice.EndpointId));
                    if (drawOverlay) group.Add("__BLINKCAM_DRAWING__", new VideoPipeInput(drawing.RasterWidth, drawing.RasterHeight, () => Volatile.Read(ref drawingPixels)!));
                    return group;
                }
                catch { group.DisposeAsync().AsTask().GetAwaiter().GetResult(); throw; }
            };
            var session = new FfmpegRecordingSession(info, inputs);
            session.Start();
            recorder = session; recordingFfmpeg = ffmpeg;
            if (windowGfx) windowRefresher = new WindowRefresher(targetWindow!.Handle);
            RecordButton.IsEnabled = false; StopButton.IsEnabled = true; CaptureButton.IsEnabled = false; OutputFormat.IsEnabled = false; AudioFormat.IsEnabled = false; VideoQuality.IsEnabled = false; FrameRate.IsEnabled = false; DrawCursor.IsEnabled = false; RegionSettings.IsEnabled = false; AudioDevice.IsEnabled = false; AudioDevice2.IsEnabled = false; AudioGain1.IsEnabled = false; AudioGain2.IsEnabled = false; VideoDevice.IsEnabled = false; AudioRefreshButton.IsEnabled = false; WindowRefreshButton.IsEnabled = false; TimeSettings.IsEnabled = false; FolderButton.IsEnabled = false;
            var noAudio = !gif && gains.Count == 0;
            var audioNote = systemChoice.Notice is { } notice ? $" ({notice})" : noAudio ? " (소리 없음: 오디오 입력이 선택되지 않았습니다)" : "";
            recordingNote = noAudio ? "소리 없음" : systemChoice.ShortNotice;
            OutputPath.Text = outputFile;
            SystemAudioSettings.IsEnabled = false; AudioMute1.IsEnabled = false; AudioMute2.IsEnabled = false;
            VisualSettings.IsEnabled = false; IncludeDrawing.IsEnabled = false; PreviewCameraButton.IsEnabled = false; StopCameraButton.IsEnabled = false; DrawingButton.IsEnabled = drawOverlay;
            OutputSize.IsEnabled = false;
            StartElapsed(Stopwatch.StartNew());
            PauseButton.IsEnabled = session.CanPause && session.State == RecordingState.Recording;
            try
            {
                await session.Completion;
                Status.Text = (session.StoppedForSpace ? "저장 공간이 부족해 녹화를 마치고 저장했습니다."
                    : session.Salvaged ? "녹화가 중간에 끊겨 그때까지의 내용을 저장했습니다." : "녹화가 저장되었습니다.")
                    + (session.Interruption is { } reason ? $" ({reason})" : audioNote);
            }
            finally
            {
                windowRefresher?.Dispose();
                StopElapsed();
                recorder = null; recordingNote = null;
                PauseButton.IsEnabled = false; PauseButton.Content = "일시정지";
                RecordButton.IsEnabled = true; StopButton.IsEnabled = false; FrameRate.IsEnabled = true; DrawCursor.IsEnabled = true; RegionSettings.IsEnabled = true; AudioDevice.IsEnabled = true; VideoDevice.IsEnabled = true; AudioRefreshButton.IsEnabled = true; WindowRefreshButton.IsEnabled = true; TimeSettings.IsEnabled = true; FolderButton.IsEnabled = true;
                UpdateVideoMode();
                RefreshRecordings();
                HighlightRecording(outputFile);
                _ = CheckRecoverableAsync();
            }
        }
        catch (Exception ex) { windowRefresher?.Dispose(); StopElapsed(); Status.Text = "녹화 실패: " + ex.Message; RecordButton.IsEnabled = true; StopButton.IsEnabled = false; }
    }
}
