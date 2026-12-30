using BlinkCam;
using CaptureCommon;
using System.Text.Json;

var root = Path.Combine(AppContext.BaseDirectory, "settings-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var config = Path.Combine(root, "설정", "settings.json");
try
{
    var deviceOutput = "[dshow] \"마이크\" (audio)\n[dshow] Alternative name \"@device_one\"\n[dshow] \"마이크\" (audio)\n[dshow] Alternative name \"@device_two\"\n[dshow] \"카메라\" (video)\n[dshow] Alternative name \"@camera\"\n[dshow] \"대체 이름 없음\" (audio)\n";
    var devices = DirectShowDevices.Parse(deviceOutput);
    if (devices.Length != 4 || devices[0].Id != "@device_one" || devices[1].Id != "@device_two" || devices[2].Kind != "video" || devices[3].Id != "대체 이름 없음")
        throw new Exception("DirectShow 중복 이름 또는 대체 식별자 처리 실패");
    Console.WriteLine("DirectShow 중복 이름·식별자 파싱 사례 통과");
    if (!KoreanSearch.Matches("화면 녹화.mp4", "ㅎㅁ") || !KoreanSearch.Matches("화면 녹화.mp4", "ㄴㅎ") ||
        !KoreanSearch.Matches("Camera.MP4", "camera") || !KoreanSearch.Matches("화면.png", "") || KoreanSearch.Matches("화면.png", "ㅁㅎ"))
        throw new Exception("파일 이름 검색 사례 실패");
    Console.WriteLine("한글 초성·일반 파일 검색 사례 통과");
    var sortA = Path.Combine(root, "가.mp4"); var sortB = Path.Combine(root, "나.mp4");
    File.WriteAllText(sortA, "12345"); File.WriteAllText(sortB, "1");
    File.SetCreationTime(sortA, new DateTime(2025, 1, 1)); File.SetCreationTime(sortB, new DateTime(2025, 2, 1));
    var sortFiles = new[] { new FileInfo(sortA), new FileInfo(sortB) };
    foreach (var (order, expected) in new[] { (0, "나.mp4"), (1, "가.mp4"), (2, "가.mp4"), (3, "나.mp4"), (4, "나.mp4"), (5, "가.mp4") })
        if (RecordingSort.Apply(sortFiles, order)[0].Name != expected) throw new Exception($"파일 정렬 실패: {order}");
    Console.WriteLine("파일 이름·시간·크기 정렬 사례 통과");
    if (!RecordingSort.MatchesType(".MP4", 1) || !RecordingSort.MatchesType(".AVI", 1) || !RecordingSort.MatchesType(".MKV", 1) || RecordingSort.MatchesType(".wav", 1) ||
        !RecordingSort.MatchesType(".WAV", 2) || !RecordingSort.MatchesType(".MP3", 2) || RecordingSort.MatchesType(".png", 2) ||
        !RecordingSort.MatchesType(".PNG", 3) || !RecordingSort.MatchesType(".JPEG", 3) || !RecordingSort.MatchesType(".bmp", 3) || !RecordingSort.MatchesType(".gif", 0))
        throw new Exception("파일 종류 필터 실패");
    Console.WriteLine("영상·오디오·이미지 필터 사례 통과");
    if (AppSettings.Load(config) is not null) throw new Exception("없는 설정은 null이어야 합니다.");
    var first = Path.Combine(root, "녹화 폴더");
    new AppSettings(first).Save(config);
    if (AppSettings.Load(config)?.RecordingFolder != first) throw new Exception("한글 저장 경로가 복원되지 않았습니다.");
    var second = Path.Combine(root, "새 폴더");
    new AppSettings(second) { FrameRateIndex = 2, FormatIndex = 3, ImageFormatIndex = 1, AudioFormatIndex = 1, AudioDevice1 = "마이크 1", AudioDevice2 = "마이크 2", DrawCursor = false, UseRegion = true, RegionX = "-100", AudioGain2 = 45, UseSizeLimit = true, SizeLimitMiB = "256" }.Save(config);
    var restored = AppSettings.Load(config);
    if (restored?.RecordingFolder != second || restored.FrameRateIndex != 2 || restored.FormatIndex != 3 || restored.ImageFormatIndex != 1 || restored.AudioFormatIndex != 1 || restored.AudioDevice1 != "마이크 1" || restored.AudioDevice2 != "마이크 2" || restored.DrawCursor || !restored.UseRegion || restored.RegionX != "-100" || restored.AudioGain2 != 45 || !restored.UseSizeLimit || restored.SizeLimitMiB != "256")
        throw new Exception("수정된 설정이 복원되지 않았습니다.");
    File.WriteAllText(config, JsonSerializer.Serialize(new { RecordingFolder = first }));
    var old = AppSettings.Load(config);
    if (old?.RecordingFolder != first || old.FrameRateIndex != 1 || !old.DrawCursor || old.AudioGain1 != 100 || old.UseSizeLimit || old.SizeLimitMiB != "100")
        throw new Exception("기존 저장 위치 전용 설정이 호환되지 않습니다.");
    const string invalid = "{invalid json";
    File.WriteAllText(config, invalid);
    try { AppSettings.Load(config); throw new Exception("손상된 설정을 거부하지 않았습니다."); }
    catch (JsonException) { }
    if (File.ReadAllText(config) != invalid) throw new Exception("손상된 설정 원본이 변경됐습니다.");
    File.WriteAllText(config, "{\"RecordingFolder\":\"relative\"}");
    try { AppSettings.Load(config); throw new Exception("상대 경로를 거부하지 않았습니다."); }
    catch (InvalidDataException) { }
    Console.WriteLine("설정 저장·복원 사례 통과");
    new AppSettings(second) { IncludeSystemAudio = true, SystemAudioDevice = "endpoint-id", SystemAudioGain = 45, SystemAudioMute = true, AudioMute1 = true, AudioMute2 = true }.Save(config);
    var audioSettings = AppSettings.Load(config)!;
    if (!audioSettings.IncludeSystemAudio || audioSettings.SystemAudioDevice != "endpoint-id" || audioSettings.SystemAudioGain != 45 || !audioSettings.SystemAudioMute || !audioSettings.AudioMute1 || !audioSettings.AudioMute2)
        throw new Exception("시스템 소리 장치·게인·음소거 설정 복원 실패");
    if (!old!.IncludeSystemAudio || old.SystemAudioDevice is not null || old.SystemAudioGain != 100 || old.SystemAudioMute || old.AudioMute1 || old.AudioMute2)
        throw new Exception("이전 설정의 시스템 소리 기본값 호환 실패");
    Console.WriteLine("BlinkCam 시스템 소리 장치·게인·음소거 설정/이전 설정 호환 통과");
    new AppSettings(second) { IncludeCamera = true, CameraDevice = "카메라-id", CameraCorner = 1, CameraWidth = "420", CameraProfile = 2, IncludeDrawing = true, OutputSize = 3 }.Save(config);
    var visuals = AppSettings.Load(config)!;
    if (!visuals.IncludeCamera || visuals.CameraDevice != "카메라-id" || visuals.CameraCorner != 1 || visuals.CameraWidth != "420" || visuals.CameraProfile != 2 || !visuals.IncludeDrawing || visuals.OutputSize != 3)
        throw new Exception("카메라·그리기·출력 크기 설정 복원 실패");
    if (old!.IncludeCamera || old.CameraDevice is not null || old.CameraCorner != 3 || old.CameraWidth != "320" || old.CameraProfile != 1 || old.IncludeDrawing || old.OutputSize != 0)
        throw new Exception("기존 설정의 카메라·그리기 기본값 호환 실패");
    if (old.FfmpegPath is not null) throw new Exception("0.1.0 설정에는 고른 FFmpeg가 없어야 함");
    var chosenSetting = Path.Combine(root, "받은 파일", "ffmpeg.exe");
    new AppSettings(second) { FfmpegPath = chosenSetting }.Save(config);
    if (AppSettings.Load(config)!.FfmpegPath != chosenSetting) throw new Exception("고른 FFmpeg 위치 복원 실패");
    Console.WriteLine("카메라 장치·해상도·합성 위치/크기·그림·출력 크기 설정 및 이전 설정 호환 통과");
    var originalPath = Environment.GetEnvironmentVariable("PATH");
    try
    {
        var executableDirectory = AppContext.BaseDirectory;
        var localExecutable = Path.Combine(executableDirectory, "ffmpeg.exe");
        if (File.Exists(localExecutable)) throw new Exception("시험 출력 폴더에 이미 ffmpeg.exe가 있습니다.");
        var pathDirectory = Path.Combine(root, "경로에 있는 도구");
        Directory.CreateDirectory(pathDirectory);
        var pathExecutable = Path.Combine(pathDirectory, "ffmpeg.exe");
        File.WriteAllText(pathExecutable, "test");
        Environment.SetEnvironmentVariable("PATH", pathDirectory);
        if (FfmpegLocator.Find() != pathExecutable) throw new Exception("PATH의 FFmpeg를 찾지 못했습니다.");
        var chosenExecutable = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "고른 폴더")).FullName, "ffmpeg.exe");
        File.WriteAllText(chosenExecutable, "test");
        if (FfmpegLocator.Find(chosenExecutable) != chosenExecutable) throw new Exception("고른 FFmpeg가 PATH보다 우선되지 않았습니다.");
        if (FfmpegLocator.Find(chosenExecutable + ".없음") != pathExecutable) throw new Exception("고른 파일이 사라졌을 때 PATH를 보지 않았습니다.");
        File.WriteAllText(localExecutable, "test");
        try
        {
            if (!FfmpegLocator.Candidates(chosenExecutable).SequenceEqual([localExecutable, chosenExecutable, pathExecutable])) throw new Exception("앱 폴더, 고른 파일, PATH 순서가 아닙니다.");
            if (FfmpegLocator.Find() != localExecutable) throw new Exception("앱 폴더의 FFmpeg가 우선되지 않았습니다.");
        }
        finally { File.Delete(localExecutable); }
        // 앱 폴더와 PATH 말고 특정 PC에만 있는 폴더를 뒤지지 않는다.
        File.Delete(pathExecutable);
        if (FfmpegLocator.Find() is { } unexpected) throw new Exception("정해지지 않은 곳에서 FFmpeg를 찾음: " + unexpected);
        var originalDirectory = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = Path.GetDirectoryName(chosenExecutable)!;
            Environment.SetEnvironmentVariable("PATH", ".;;ffmpeg;\\");
            if (FfmpegLocator.Find("ffmpeg.exe") is not null) throw new Exception("현재 작업 폴더의 ffmpeg.exe를 찾았습니다.");
        }
        finally { Environment.CurrentDirectory = originalDirectory; }
        Console.WriteLine("FFmpeg 탐색 우선순위 통과");
    }
    finally { Environment.SetEnvironmentVariable("PATH", originalPath); }
}
finally
{
    var resolvedRoot = Path.GetFullPath(root);
    var basePath = Path.GetFullPath(AppContext.BaseDirectory);
    if (!resolvedRoot.StartsWith(basePath, StringComparison.OrdinalIgnoreCase)) throw new Exception("시험 폴더가 출력 경로 밖에 있습니다.");
    Directory.Delete(resolvedRoot, recursive: true);
}
