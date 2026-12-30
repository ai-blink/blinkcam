using System.IO;
using System.Text.Json;

namespace BlinkCam;

internal sealed record AppSettings(string RecordingFolder)
{
    public int FrameRateIndex { get; init; } = 1;
    public int QualityIndex { get; init; } = 1;
    public int FormatIndex { get; init; }
    public int ImageFormatIndex { get; init; }
    public int AudioFormatIndex { get; init; }
    public string? AudioDevice1 { get; init; }
    public string? AudioDevice2 { get; init; }
    public bool DrawCursor { get; init; } = true;
    public bool UseRegion { get; init; }
    public string RegionX { get; init; } = "0";
    public string RegionY { get; init; } = "0";
    public string RegionWidth { get; init; } = "1280";
    public string RegionHeight { get; init; } = "720";
    public bool UseTimeLimit { get; init; }
    public string TimeLimitSeconds { get; init; } = "60";
    public bool UseSizeLimit { get; init; }
    public string SizeLimitMiB { get; init; } = "100";
    public double AudioGain1 { get; init; } = 100;
    public double AudioGain2 { get; init; } = 100;
    public bool IncludeSystemAudio { get; init; } = true;
    public string? SystemAudioDevice { get; init; }
    public double SystemAudioGain { get; init; } = 100;
    public bool SystemAudioMute { get; init; }
    public bool AudioMute1 { get; init; }
    public bool AudioMute2 { get; init; }
    public bool IncludeCamera { get; init; }
    public string? CameraDevice { get; init; }
    public int CameraCorner { get; init; } = 3;
    public string CameraWidth { get; init; } = "320";
    public bool IncludeDrawing { get; init; }
    public int CameraProfile { get; init; } = 1;
    public double UiScale { get; init; } = 0.85;
    public int OutputSize { get; init; }
    public string? FfmpegPath { get; init; }
    // 자동 저장이 사용자 설정을 덮어쓰지 않도록 시험 프로세스는 자기 경로를 지정한다.
    internal static string? PathOverride { get; set; }
    private static string SettingsPath => PathOverride ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BlinkCam", "settings.json");

    public static AppSettings? Load(string? path = null)
    {
        path ??= SettingsPath;
        if (!File.Exists(path)) return null;
        var settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path));
        if (settings is null || string.IsNullOrWhiteSpace(settings.RecordingFolder) || !Path.IsPathFullyQualified(settings.RecordingFolder))
            throw new InvalidDataException("저장 위치 설정이 올바르지 않습니다.");
        return settings;
    }

    public void Save(string? path = null)
    {
        path ??= SettingsPath;
        var parent = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(parent);
        var temp = Path.Combine(parent, $"settings-{Guid.NewGuid():N}.tmp");
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this));
            File.Move(temp, path, true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
