using CaptureCommon;
using System.Diagnostics;
using System.IO;
using System.Windows;

namespace BlinkCam;

// FFmpeg는 앱에 들어 있지 않다. 없거나 쓸 수 없으면 받는 쪽을 열고 파일을 고르는 줄을 보여 준다.
public partial class MainWindow
{
    private string? chosenFfmpeg; // 사용자가 고른 ffmpeg.exe. 설정에 저장한다.
    private bool choosingFfmpeg;

    /// <summary>이 명령을 실행할 수 있는 FFmpeg의 경로. 없으면 안내 줄을 보여 주고 null을 돌려준다.</summary>
    private async Task<string?> ReadyFfmpegAsync(params string[] arguments)
    {
        var tool = await FfmpegTool.FindAsync(chosenFfmpeg);
        var guide = tool.Guide(arguments, chosenFfmpeg);
        ShowFfmpegGuide(guide);
        return guide is null ? tool.Path : null;
    }

    private void ShowFfmpegGuide(string? guide)
    {
        FfmpegBar.Visibility = guide is null ? Visibility.Collapsed : Visibility.Visible;
        if (guide is null) return;
        FfmpegText.Text = guide;
        Status.Text = "FFmpeg가 필요합니다. 위 안내를 봐 주세요.";
    }

    private void DownloadFfmpeg_Click(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(FfmpegTool.DownloadPage) { UseShellExecute = true }); Status.Text = "브라우저에서 내려받기 쪽을 열었습니다."; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { Status.Text = "브라우저를 열지 못했습니다. 주소: " + FfmpegTool.DownloadPage; }
    }

    private async void ChooseFfmpeg_Click(object sender, RoutedEventArgs e)
    {
        if (choosingFfmpeg || preparingRecording || captureBusy || recovering || recorder is not null) return;
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "압축을 푼 폴더의 bin 안에서 ffmpeg.exe 고르기", Filter = "FFmpeg (ffmpeg.exe)|ffmpeg.exe", CheckFileExists = true };
        if (Directory.Exists(downloads)) dialog.InitialDirectory = downloads;
        if (dialog.ShowDialog(this) != true) return;
        choosingFfmpeg = true; FfmpegChooseButton.IsEnabled = false;
        Status.Text = "고른 FFmpeg를 확인하는 중입니다.";
        try
        {
            var picked = await FfmpegTool.InspectAsync(dialog.FileName);
            if (picked.Guide(Array.Empty<string>()) is { } problem) { ShowFfmpegGuide(problem); return; }
            chosenFfmpeg = picked.Path;
            AutoSaveSettings();
            await RefreshDevicesAsync();
            await CheckRecoverableAsync();
            var tool = await FfmpegTool.FindAsync(chosenFfmpeg);
            if (FfmpegBar.Visibility != Visibility.Visible)
                Status.Text = tool.Limits() is { } limits ? "FFmpeg를 찾았지만 쓸 수 없는 기능이 있습니다: " + limits
                    : settingsLoadFailed ? "FFmpeg를 찾았습니다. 설정 파일을 읽지 못해 이번에만 씁니다." : "FFmpeg를 찾았습니다. 이제 녹화할 수 있습니다.";
        }
        catch (Exception ex) { Status.Text = "FFmpeg를 확인하지 못했습니다: " + ex.Message; }
        finally { choosingFfmpeg = false; FfmpegChooseButton.IsEnabled = true; }
    }
}
