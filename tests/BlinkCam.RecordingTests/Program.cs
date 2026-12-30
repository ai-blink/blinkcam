using CaptureCommon;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Threading.Channels;

if (Path.GetFileName(Environment.ProcessPath)!.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
{
    // 기능이 빠진 FFmpeg를 흉내 낸다. 옆에 있는 fake.txt의 첫 줄이 버전, 나머지가 기능이다.
    var fake = File.ReadAllLines(Path.Combine(Path.GetDirectoryName(Environment.ProcessPath)!, "fake.txt"));
    if (args.Contains("-version")) Console.WriteLine(fake[0]);
    foreach (var feature in fake.Skip(1)) if (args.Contains("-h") == feature.StartsWith('-')) Console.WriteLine(feature.StartsWith('-') ? feature + "  설명" : $" V..... {feature}  설명");
    return 0;
}
// 화면·소리 장치 없이 FFmpeg 합성 입력(lavfi)만으로 녹화 저장을 시험한다.
// FFmpeg는 BLINKCAM_FFMPEG 환경 변수, 없으면 앱과 같은 규칙으로 찾는다.
// 컴퓨터가 바쁘면 모든 것이 늦어진다. 그래서 «몇 초 안»이 아니라 FFmpeg가 실제로 기록한 길이와 실제로 산 시간으로 판정한다.
var ffmpeg = Environment.GetEnvironmentVariable("BLINKCAM_FFMPEG") ?? FfmpegLocator.Find() ?? throw new Exception("ffmpeg.exe가 필요합니다.");
if (args is ["--crash", var crashOutput])
{
    // 앱이 갑자기 죽는 시험의 상대역. 녹화를 시작한 뒤 밖에서 죽일 때까지 기다린다.
    var session = new FfmpegRecordingSession(Template(crashOutput)); session.Start(); await Recorded(session, 4.5);
    Console.WriteLine(Child(session).Id); await Task.Delay(Timeout.Infinite);
}
// 녹화 하나가 FFmpeg 출력을 읽느라 스레드 둘을 잡는다. 여러 녹화를 함께 시험하므로 모자라지 않게 늘린다.
ThreadPool.SetMinThreads(64, 64);
var hang = TimeSpan.FromMinutes(2);
var sessions = new ConcurrentBag<(string Folder, FfmpegRecordingSession Session)>();
var turns = new SemaphoreSlim(4);
var root = Path.Combine(AppContext.BaseDirectory, "recording-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
int passed = 0, failed = 0;
var filter = args.FirstOrDefault();

async Task Case(string name, Func<string, Task> body)
{
    if (filter is not null && !name.Contains(filter, StringComparison.Ordinal)) return;
    await turns.WaitAsync();
    var folder = Path.Combine(root, "녹화 " + Guid.NewGuid().ToString("N")[..6]);
    Directory.CreateDirectory(folder);
    string? problem = null;
    try { await body(folder); }
    catch (Exception ex) { problem = ex.Message; }
    try
    {
        // 시험이 먼저 실패해도 이 시험이 띄운 FFmpeg는 남기지 않는다.
        foreach (var session in sessions.Where(item => item.Folder == folder).Select(item => item.Session)) await Abandon(session);
        // 녹화가 끝났는데 누가 파일을 잡고 있으면 여기서 실패한다.
        Directory.Delete(folder, recursive: true);
    }
    catch (Exception ex) { problem = (problem is null ? "" : problem + " / ") + "정리 실패: " + ex.Message; }
    turns.Release();
    if (problem is null) { Interlocked.Increment(ref passed); Console.WriteLine("통과  " + name); }
    else { Interlocked.Increment(ref failed); Console.WriteLine("실패  " + name + " — " + problem); }
}
async Task Abandon(FfmpegRecordingSession session)
{
    if (session.Completion.IsCompleted) return;
    try { Child(session).Kill(); } catch (Exception ex) when (ex is InvalidOperationException or NullReferenceException) { }
    try { await session.Completion.WaitAsync(hang); } catch (IOException) { }
}
FfmpegRecordingSession Record(string output, ProcessStartInfo info, Func<IRecordingInput>? input = null, Func<string, long?>? freeSpace = null, TimeSpan? spaceInterval = null)
{
    var session = new FfmpegRecordingSession(info, input, freeSpace, spaceInterval);
    sessions.Add((Path.GetDirectoryName(output)!, session)); session.Start();
    return session;
}
static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }
string[] Folders(string folder) => Directory.GetDirectories(folder, SegmentFiles.FolderPrefix + "*");

// 앱이 만드는 명령과 같은 모양: 화면은 0.5초 늦게 시작하고 소리는 0초부터 있다.
ProcessStartInfo Template(string output, bool hybrid = true, params string[] limits)
{
    var extension = Path.GetExtension(output).TrimStart('.');
    var info = new ProcessStartInfo(ffmpeg);
    var arguments = new List<string> { "-hide_banner", "-loglevel", "error", "-copyts" };
    if (extension != "m4a") arguments.AddRange(["-re", "-f", "lavfi", "-i", "testsrc=s=320x240:r=30,setpts=PTS+0.5/TB"]);
    arguments.AddRange(["-re", "-f", "lavfi", "-i", "sine=r=48000"]);
    if (extension != "m4a") arguments.AddRange(["-c:v", "libx264", "-preset", "ultrafast", "-tune", "zerolatency", "-pix_fmt", "yuv420p"]);
    arguments.AddRange(["-c:a", "aac", .. limits, .. RecordingPlan.ContainerArguments(extension, hybrid), "-n", output]);
    foreach (var argument in arguments) info.ArgumentList.Add(argument);
    return info;
}
static Process Child(FfmpegRecordingSession session) =>
    (Process)typeof(FfmpegRecordingSession).GetField("process", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(session)!;
async Task<double> Seconds(string file) => await SegmentFiles.MeasureAsync(ffmpeg, file) / 1_000_000d;
// 녹화 전체가 이 길이만큼 기록될 때까지 기다리고, 그때의 길이를 돌려준다.
static async Task<double> Recorded(FfmpegRecordingSession session, double seconds)
{
    var clock = Stopwatch.StartNew();
    while (session.State != RecordingState.Recording || session.Elapsed.TotalSeconds < seconds)
    {
        if (session.Completion.IsFaulted) await session.Completion;
        Check(!session.Completion.IsCompleted, "녹화가 먼저 끝남: " + session.Interruption);
        Check(clock.Elapsed < TimeSpan.FromMinutes(2), "녹화가 진행되지 않음: " + session.State);
        await Task.Delay(20);
    }
    return session.Elapsed.TotalSeconds;
}
// 이 구간을 맡은 FFmpeg가 산 시간. 구간이 이보다 길면 없던 시간이 들어간 것이다.
Process Watch(FfmpegRecordingSession session) { var process = Process.GetProcessById(Child(session).Id); _ = process.SafeHandle; return process; }
static double Lived(Process process) { Check(process.HasExited, "녹화가 끝났는데 FFmpeg가 남음"); return (process.ExitTime - process.StartTime).TotalSeconds; }
static double[] Times(string text, string key) => text.Split(key).Skip(1).Select(part => double.Parse(part.TrimStart().Split([' ', '\r', '\n', '|'])[0], CultureInfo.InvariantCulture)).ToArray();
async Task<string> Run(params string[] arguments)
{
    var info = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardInput = true };
    foreach (var argument in arguments) info.ArgumentList.Add(argument);
    using var process = Process.Start(info)!;
    var error = await process.StandardError.ReadToEndAsync(); await process.WaitForExitAsync();
    return error;
}
async Task<double> FirstVideo(string file)
{
    var line = (await Run("-hide_banner", "-copyts", "-i", file, "-map", "0:v", "-frames:v", "1", "-vf", "showinfo", "-f", "null", "-")).Split("pts_time:")[1];
    return double.Parse(line.Split(' ')[0], CultureInfo.InvariantCulture);
}
async Task Decodes(string file) { var error = await Run("-hide_banner", "-v", "error", "-i", file, "-f", "null", "-"); Check(error.Length == 0, "디코드 오류: " + error); }

// ---- 판단 규칙
await Case("규칙: 소리와 다른 입력이 함께면 같은 기준 시각을 쓴다", _ =>
{
    Check(RecordingPlan.NeedsSharedClock(true, false, 0, false), "시스템 소리 + 화면");
    Check(RecordingPlan.NeedsSharedClock(false, false, 1, false), "마이크 + 화면");
    Check(RecordingPlan.NeedsSharedClock(false, false, 2, true), "마이크 둘");
    Check(!RecordingPlan.NeedsSharedClock(false, false, 1, true) && !RecordingPlan.NeedsSharedClock(false, false, 0, false), "입력 하나는 필요 없음");
    return Task.CompletedTask;
});
await Case("규칙: 시스템 소리를 못 담으면 이유를 말한다", _ =>
{
    Check(RecordingPlan.ChooseSystemAudio(true, null, ["a"]) is { Use: true, EndpointId: null, Notice: null }, "기본 장치");
    Check(RecordingPlan.ChooseSystemAudio(true, "a", ["a"]) is { Use: true, EndpointId: "a" }, "고른 장치");
    Check(RecordingPlan.ChooseSystemAudio(true, null, []) is { Use: false, Notice: not null, ShortNotice: not null }, "장치 없음");
    Check(RecordingPlan.ChooseSystemAudio(true, "gone", ["a"]) is { Use: false, Notice: not null }, "고른 장치가 빠짐");
    Check(RecordingPlan.ChooseSystemAudio(true, "gone", []) is { Use: false }, "고른 장치도 다른 장치도 없음");
    Check(RecordingPlan.ChooseSystemAudio(false, "gone", []) is { Use: false, Notice: null }, "끈 상태는 안내하지 않음");
    return Task.CompletedTask;
});
await Case("규칙: 창 고르기에서 취소 단추가 아래 창보다 먼저다", _ =>
{
    Check(RecordingPlan.Classify(true, true) == PickerClick.Cancel && RecordingPlan.Classify(true, false) == PickerClick.Cancel, "취소");
    Check(RecordingPlan.Classify(false, true) == PickerClick.Select && RecordingPlan.Classify(false, false) == PickerClick.Ignore, "선택·빈 곳");
    return Task.CompletedTask;
});
await Case("규칙: 구간을 이을 공간까지 남긴다", _ =>
{
    Check(RecordingSpace.Required([]) == RecordingSpace.Minimum && RecordingSpace.Required([700]) == RecordingSpace.Minimum && RecordingSpace.Required([700, 300]) == RecordingSpace.Minimum + 1000, "필요 공간");
    Check(RecordingSpace.Free(root) > 0 && RecordingSpace.Free(Path.Combine(root, "없는 폴더")) is null, "남은 공간 조회");
    return Task.CompletedTask;
});

// ---- 사용자가 따로 받은 FFmpeg
var features = new[] { "gdigrab", "dshow", "libx264", "gif", "mpeg4", "png", "aac", "libmp3lame", "pcm_s16le", "pad", "scale", "overlay", "setpts", "volume", "amix", "alimiter", "aresample", "asetpts",
    "-stats_period", "-fps_mode[:<stream_spec>]", "-enc_time_base[:<stream_spec>] <ratio>", "-shortest_buf_duration" };
string Fake(string folder, string name, string version, IEnumerable<string> supported)
{
    var directory = Directory.CreateDirectory(Path.Combine(folder, name)).FullName; var program = "BlinkCam.RecordingTests";
    foreach (var file in new[] { ".dll", ".runtimeconfig.json", ".deps.json" }) File.Copy(Path.Combine(AppContext.BaseDirectory, program + file), Path.Combine(directory, program + file));
    File.Copy(Path.Combine(AppContext.BaseDirectory, program + ".exe"), Path.Combine(directory, "ffmpeg.exe"));
    File.WriteAllLines(Path.Combine(directory, "fake.txt"), supported.Prepend(version));
    return Path.Combine(directory, "ffmpeg.exe");
}
async Task WithPath(string value, Func<Task> body)
{
    var original = Environment.GetEnvironmentVariable("PATH");
    try { Environment.SetEnvironmentVariable("PATH", value); await body(); } finally { Environment.SetEnvironmentVariable("PATH", original); }
}
await Case("FFmpeg: 실제 FFmpeg에서 앱이 쓰는 기능을 모두 알아본다", async folder =>
{
    var tool = await FfmpegTool.InspectAsync(ffmpeg);
    Check(tool.Problem == FfmpegProblem.None && tool.Limits() is null, $"{tool.Problem} {tool.Limits()}");
    Check(tool.Guide(Template(Path.Combine(folder, "녹화.mp4")).ArgumentList) is null, "쓸 수 있는데 막음");
});
await Case("FFmpeg: 없으면 받는 방법을, 고른 파일이 사라졌으면 다시 고르라고 알린다", folder => WithPath("", async () =>
{
    var none = await FfmpegTool.FindAsync(null);
    Check(none is { Problem: FfmpegProblem.NotFound, Path: null } && none.Guide([])!.Contains("내려받아"), "없음");
    var gone = Path.Combine(folder, "ffmpeg.exe");
    Check((await FfmpegTool.FindAsync(gone)).Guide([], gone)!.Contains("다시 골라"), "사라짐");
}));
await Case("FFmpeg: 잘못된 파일을 고르면 이유를 알리고, 다른 이름의 파일은 실행하지 않는다", async folder =>
{
    var other = Path.ChangeExtension(Fake(folder, "다른 이름", "ffmpeg version 9", features), null) + "-설치.exe"; File.Move(Path.Combine(Path.GetDirectoryName(other)!, "ffmpeg.exe"), other);
    Check((await FfmpegTool.InspectAsync(other)).Problem == FfmpegProblem.WrongName, "이름이 다름");
    var broken = Path.Combine(folder, "ffmpeg.exe"); await File.WriteAllTextAsync(broken, "실행 파일이 아님");
    var tool = await FfmpegTool.InspectAsync(broken); Check(tool.Problem == FfmpegProblem.CannotRun && tool.Guide([])!.Contains("실행되지 않습니다"), "깨진 파일");
    Check((await FfmpegTool.InspectAsync(Fake(folder, "다른 프로그램", "안녕하세요", features))).Problem == FfmpegProblem.CannotRun, "FFmpeg가 아닌 프로그램");
});
await Case("FFmpeg: 지금 할 일에 필요한 기능이 빠졌을 때만 막는다", async folder =>
{
    var limited = await FfmpegTool.InspectAsync(Fake(folder, "일부", "ffmpeg version 9", features.Where(use => use is not ("libx264" or "-shortest_buf_duration"))));
    var recording = limited.Guide(["-filter_complex", "[0:v]pad=2:2[base];[a0]amix=inputs=1,alimiter=limit=1[aout]", "-shortest_buf_duration", "0.1", "-c:v", "libx264"]);
    Check(recording!.Contains("MP4·MKV 녹화") && recording.Contains("libx264") && recording.Contains("-shortest_buf_duration") && !recording.Contains("alimiter"), recording);
    Check(limited.Guide(["-c:v", "gif"]) is null && limited.Guide(["-f", "dshow"]) is null && limited.Limits() is not null, "필요 없는 기능 때문에 막음");
    Check((await FfmpegTool.InspectAsync(Fake(folder, "필터", "ffmpeg version 9", features.Except(["alimiter", "dshow"])))).Missing(["-f", "dshow", "-filter_complex", "[0:a]volume=1[a0];[a0]amix=inputs=1,alimiter=limit=1[aout]"]).Order().SequenceEqual(["alimiter", "dshow"]), "필터·장치");
});
await Case("FFmpeg: 새로 고른 파일이 기능이 빠진 옛 파일에 가려지지 않는다", async folder =>
{
    var full = Fake(folder, "전체", "ffmpeg version 9", features); var limited = Fake(folder, "일부", "ffmpeg version 4", features.Except(["libx264"]));
    await WithPath(Path.GetDirectoryName(full)!, async () => Check((await FfmpegTool.FindAsync(limited)).Path == full, "기능이 더 많은 PATH의 파일을 써야 함"));
    await WithPath(Path.GetDirectoryName(limited)!, async () => Check((await FfmpegTool.FindAsync(full)).Path == full, "고른 파일을 써야 함"));
    await WithPath("", async () => Check((await FfmpegTool.FindAsync(limited)).Path == limited, "하나뿐이면 그것을 써야 함"));
});

// ---- 소리 장치 끊김
await Case("소리: 장치가 끊기면 멈추지 않고 무음으로 채운다", async _ =>
{
    var output = new MemoryStream(); long now = 0; var stopping = false;
    var timeline = new AudioTimeline(output, 1000, 2, () => Volatile.Read(ref now), () => Volatile.Read(ref stopping));
    var chunks = Channel.CreateUnbounded<(byte[], long)>();
    chunks.Writer.TryWrite((Enumerable.Repeat((byte)7, 200).ToArray(), 50));
    chunks.Writer.Complete(new InvalidOperationException("장치 분리"));
    var run = timeline.RunAsync(chunks.Reader, CancellationToken.None);
    Volatile.Write(ref now, 1000); await Task.Delay(100); Check(!run.IsCompleted, "끊긴 뒤 바로 끝남");
    Volatile.Write(ref stopping, true); await run;
    var data = output.ToArray();
    Check(data.Length == 2000, "길이 " + data.Length);
    Check(data.Take(100).All(b => b == 0) && data.Skip(100).Take(200).All(b => b == 7) && data.Skip(300).All(b => b == 0), "내용");
    Check(timeline.Interruption == "장치 분리", "끊긴 이유");
});
await Case("소리: 한 번도 받지 못했으면 실패로 알린다", async _ =>
{
    var chunks = Channel.CreateUnbounded<(byte[], long)>(); chunks.Writer.Complete(new InvalidOperationException("열기 실패"));
    try { await new AudioTimeline(new MemoryStream(), 1000, 2, () => 0, () => false).RunAsync(chunks.Reader, CancellationToken.None); }
    catch (InvalidOperationException) { return; }
    throw new Exception("실패를 숨김");
});

// ---- 실제 FFmpeg: 서로 독립이라 함께 돌린다.
var cases = new List<Task>();
cases.Add(Case("시각: 창 입력의 첫 화면이 실제로 나온 시각에 놓인다", async folder =>
{
    // gfxcapture 대신 같은 자리에 합성 화면을 넣는다. 둘 다 첫 프레임이 0초다.
    var origin = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d;
    await Task.Delay(1500);
    var clock = origin.ToString("0.000", CultureInfo.InvariantCulture);
    foreach (var shared in new[] { true, false })
    {
        var file = Path.Combine(folder, shared + ".mkv");
        var source = RecordingPlan.WindowSource("testsrc=s=64x64:r=30", "30", shared).Replace("__BLINKCAM_CLOCK__", clock).Replace("hwdownload,format=bgra", "format=bgra");
        double Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d - origin;
        var low = shared ? Now() : 0;
        await Run("-hide_banner", "-v", "error", "-copyts", "-f", "lavfi", "-i", source, "-frames:v", "10", "-c:v", "libx264", "-preset", "ultrafast", file);
        var high = shared ? Now() : 0;
        // 화면은 1/30초 칸에 맞춰진다.
        var first = await FirstVideo(file);
        Check(first >= low - 0.035 && first <= high + 0.035, $"기준 시각 공유 {shared}: 첫 화면 {first}초, 실제로 돈 때 {low:0.00}~{high:0.00}초");
    }
}));
foreach (var (extension, hybrid) in new[] { ("mp4", true), ("mp4", false), ("m4a", true) })
    cases.Add(Case($"강제 종료: {extension}(hybrid={hybrid})를 도중에 죽여도 그때까지 저장된다", async folder =>
    {
        var output = Path.Combine(folder, "녹화." + extension);
        var session = Record(output, Template(output, hybrid));
        await Recorded(session, 4.5);
        Child(session).Kill();
        await session.Completion;
        Check(session.Salvaged && session.Interruption is not null, "살린 녹화로 표시되지 않음");
        var seconds = await Seconds(output); Check(seconds > 2.5, $"남은 길이 {seconds}초");
        await Decodes(output);
        if (extension == "mp4") { var first = await FirstVideo(output); Check(Math.Abs(first - 0.5) < 0.05, $"첫 화면 {first}초"); }
        Check(Folders(folder).Length == 0, "임시 폴더가 남음");
    }));
cases.Add(Case("정상: 일시정지·재개·중지 뒤 파일 하나만 남는다", async folder =>
{
    var output = Path.Combine(folder, "녹화.mp4");
    var session = Record(output, Template(output));
    var shown = await Recorded(session, 2); using var first = Watch(session);
    await session.PauseAsync(); Check(session.State == RecordingState.Paused, "일시정지");
    var one = session.Elapsed.TotalSeconds;
    await Task.Delay(1500); Check(session.Elapsed.TotalSeconds == one, "일시정지 중에 시간이 감");
    await session.ResumeAsync(); var shownAgain = await Recorded(session, one + 2); using var second = Watch(session);
    await session.StopAsync(); await session.Completion;
    var both = session.Elapsed.TotalSeconds; var seconds = await Seconds(output);
    // 화면이 0.5초 앞서고 FFmpeg가 처음 0.5초를 한꺼번에 읽으므로 산 시간보다 1초까지 길 수 있다.
    Check(one >= shown - 0.1 && one <= Lived(first) + 1.05, $"첫 구간 {one}초, 멈추기 전 {shown}초, FFmpeg가 산 시간 {Lived(first):0.00}초");
    Check(both >= shownAgain - 0.1 && both - one <= Lived(second) + 1.05, $"둘째 구간 {both - one}초, 멈추기 전 {shownAgain - one}초, FFmpeg가 산 시간 {Lived(second):0.00}초");
    Check(Math.Abs(seconds - both) < 0.1, $"완성 파일 {seconds}초, 구간 합 {both}초");
    Check(!session.Salvaged && session.Interruption is null, "정상 녹화를 끊김으로 표시");
    await Decodes(output); Check(Folders(folder).Length == 0, "임시 폴더가 남음");
}));
cases.Add(Case("정상: 일시정지한 뒤에도 화면과 소리가 같은 시각에 나온다", async folder =>
{
    // 매초 0.7초에 화면이 번쩍이고 같은 때 소리가 난다.
    var output = Path.Combine(folder, "녹화.mp4"); var info = Template(output);
    info.ArgumentList[info.ArgumentList.IndexOf("testsrc=s=320x240:r=30,setpts=PTS+0.5/TB")] = "color=black:s=320x240:r=30,setpts=PTS+0.5/TB,drawbox=c=white:t=fill:enable='between(mod(t,1),0.699,0.9)'";
    info.ArgumentList[info.ArgumentList.IndexOf("sine=r=48000")] = "aevalsrc='if(between(mod(t,1),0.7,0.9),0.5*sin(2*PI*1000*t),0)':s=48000";
    var session = Record(output, info);
    await Recorded(session, 3); await session.PauseAsync(); var one = session.Elapsed.TotalSeconds;
    await session.ResumeAsync(); await Recorded(session, one + 3); await session.StopAsync();
    var report = await Run("-hide_banner", "-i", output, "-vf", "blackdetect=d=0.1:pix_th=0.2", "-af", "silencedetect=n=-30dB:d=0.1", "-f", "null", "-");
    var flashes = Times(report, "black_end:"); var beeps = Times(report, "silence_end:");
    Check(beeps.Count(at => at < one) >= 2 && beeps.Count(at => at > one) >= 2, $"소리 표식 {string.Join(" ", beeps)}");
    foreach (var beep in beeps.Where(at => at < both(session) - 0.3))
        Check(flashes.Any(flash => Math.Abs(flash - beep) < 0.05), $"소리 {beep}초에 맞는 화면이 없음. 화면 {string.Join(" ", flashes)}, 소리 {string.Join(" ", beeps)}, 이음 {one}초");
    static double both(FfmpegRecordingSession ended) => ended.Elapsed.TotalSeconds;
}));
cases.Add(Case("앱이 죽음: FFmpeg도 함께 끝나고 그때까지의 녹화를 살릴 수 있다", async folder =>
{
    var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "BlinkCam.RecordingTests.exe")) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
    info.ArgumentList.Add("--crash"); info.ArgumentList.Add(Path.Combine(folder, "녹화.mp4")); info.Environment["BLINKCAM_FFMPEG"] = ffmpeg;
    using var app = Process.Start(info)!;
    try
    {
        using var recorder = Process.GetProcessById(int.Parse((await app.StandardOutput.ReadLineAsync().WaitAsync(hang))!, CultureInfo.InvariantCulture)); _ = recorder.SafeHandle;
        app.Kill(); await ChildProcesses.WaitForExitAsync(app, hang);
        try { await ChildProcesses.WaitForExitAsync(recorder, TimeSpan.FromSeconds(30)); }
        catch (TimeoutException) { recorder.Kill(); await ChildProcesses.WaitForExitAsync(recorder, hang); throw new Exception("앱이 죽은 뒤에도 FFmpeg가 계속 녹화함"); }
    }
    finally { if (!app.HasExited) { app.Kill(entireProcessTree: true); await ChildProcesses.WaitForExitAsync(app, hang); } }
    var left = await SegmentFiles.FindRecoverableAsync(ffmpeg, folder); Check(left.Length == 1, "살릴 녹화를 찾지 못함");
    var output = Path.Combine(folder, "살림.mp4"); await SegmentFiles.RecoverAsync(ffmpeg, left[0], _ => output);
    var seconds = await Seconds(output); Check(seconds > 2.5, $"살린 길이 {seconds}초"); await Decodes(output); Check(Folders(folder).Length == 0, "임시 폴더가 남음");
}));
cases.Add(Case("정상: 끝낸 MP4는 조각이 아닌 일반 형식이고 첫 화면 시각이 그대로다", async folder =>
{
    var output = Path.Combine(folder, "녹화.mp4");
    var session = Record(output, Template(output)); await Recorded(session, 2.5); await session.StopAsync();
    Check(Math.Abs(await FirstVideo(output) - 0.5) < 0.05, "첫 화면 시각");
    var data = await File.ReadAllBytesAsync(output); var boxes = new List<string>();
    for (long at = 0; at + 8 <= data.Length;)
    {
        long size = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan((int)at));
        boxes.Add(System.Text.Encoding.ASCII.GetString(data, (int)at + 4, 4));
        if (size == 1) size = (long)System.Buffers.Binary.BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan((int)at + 8));
        if (size < 8) break; at += size;
    }
    Check(boxes.Contains("moov") && !boxes.Contains("moof"), string.Join(",", boxes)); Check(Folders(folder).Length == 0, "임시 폴더가 남음");
}));
cases.Add(Case("일부 실패: 둘째 구간이 죽어도 앞 구간과 합쳐진다", async folder =>
{
    var output = Path.Combine(folder, "녹화.mp4");
    var session = Record(output, Template(output));
    await Recorded(session, 3); await session.PauseAsync(); var before = session.Elapsed.TotalSeconds;
    await session.ResumeAsync(); await Recorded(session, before + 3); Child(session).Kill(); await session.Completion;
    var seconds = await Seconds(output); Check(session.Salvaged && seconds > before + 1, $"앞 구간 {before}초, 결과 {seconds}초");
    await Decodes(output); Check(Folders(folder).Length == 0, "임시 폴더가 남음");
}));
cases.Add(Case("일부 실패: 재개하지 못하면 앞 구간을 저장한다", async folder =>
{
    var output = Path.Combine(folder, "녹화.mp4"); var calls = 0;
    var session = Record(output, Template(output), () => ++calls == 1 ? null! : throw new IOException("장치 없음"));
    await Recorded(session, 2); await session.PauseAsync(); await session.ResumeAsync(); await session.Completion;
    Check(session.Salvaged && session.Interruption!.Contains("장치 없음") && await Seconds(output) > 1.5, "앞 구간 저장"); Check(Folders(folder).Length == 0, "임시 폴더가 남음");
}));
cases.Add(Case("공간 부족: 가득 차기 전에 정상 중지한다", async folder =>
{
    var output = Path.Combine(folder, "녹화.mp4"); var full = false;
    var session = Record(output, Template(output), null, _ => Volatile.Read(ref full) ? RecordingSpace.Minimum - 1 : long.MaxValue, TimeSpan.FromMilliseconds(200));
    await Recorded(session, 2); Volatile.Write(ref full, true); await session.Completion.WaitAsync(hang);
    Check(session.StoppedForSpace && !session.Salvaged && await Seconds(output) > 1.5, "정상 중지"); await Decodes(output);
}));
cases.Add(Case("자동 종료: 시간·크기 제한이 그대로 동작한다", async folder =>
{
    var timed = Path.Combine(folder, "시간.mp4"); var session = Record(timed, Template(timed, true, "-t", "2")); await session.Completion.WaitAsync(hang);
    var seconds = await Seconds(timed); Check(Math.Abs(seconds - 2) < 0.2, $"시간 제한 {seconds}초");
    var sized = Path.Combine(folder, "크기.mp4"); session = Record(sized, Template(sized, true, "-fs", "60000")); await session.Completion.WaitAsync(hang);
    Check(new FileInfo(sized).Length is > 20000 and < 200000, "크기 제한 " + new FileInfo(sized).Length); await Decodes(sized);
}));
cases.Add(Case("시작 실패: 빈 임시 폴더를 남기지 않는다", async folder =>
{
    var output = Path.Combine(folder, "녹화.mp4"); var info = Template(output); info.ArgumentList[info.ArgumentList.IndexOf("libx264")] = "없는코덱";
    var session = Record(output, info);
    try { await session.Completion; } catch (IOException) { Check(Folders(folder).Length == 0, "임시 폴더가 남음"); return; }
    throw new Exception("실패를 알리지 않음");
}));
cases.Add(Case("복구: 남은 구간을 살리고, 못 읽는 구간은 지우지 않는다", async folder =>
{
    async Task<string> Orphan(string name, bool broken)
    {
        var directory = Directory.CreateDirectory(Path.Combine(folder, SegmentFiles.FolderPrefix + name)).FullName;
        foreach (var index in new[] { 0, 1 })
            await Run("-hide_banner", "-v", "error", "-f", "lavfi", "-i", "testsrc=s=64x64:r=30:d=2", "-c:v", "libx264", "-preset", "ultrafast", Path.Combine(directory, $"part-{index:0000}.mp4"));
        if (broken) await File.WriteAllTextAsync(Path.Combine(directory, "part-0002.mp4"), "깨진 구간");
        return directory;
    }
    var good = await Orphan("a", false); var broken = await Orphan("b", true); var active = await Orphan("c", false);
    var unreadable = Directory.CreateDirectory(Path.Combine(folder, SegmentFiles.FolderPrefix + "d")).FullName; await File.WriteAllTextAsync(Path.Combine(unreadable, "part-0000.mp4"), "깨진 구간");
    using (SegmentFiles.Lock(active))
        Check((await SegmentFiles.FindRecoverableAsync(ffmpeg, folder)).SequenceEqual([good, broken]), "녹화 중인 폴더와 읽을 수 없는 폴더는 빼야 함");
    var first = Path.Combine(folder, "하나.mp4"); var second = Path.Combine(folder, "둘.mp4");
    await SegmentFiles.RecoverAsync(ffmpeg, good, extension => { Check(extension == ".mp4", extension); return first; });
    await SegmentFiles.RecoverAsync(ffmpeg, broken, _ => second);
    Check(Math.Abs(await Seconds(first) - 4) < 0.2 && Math.Abs(await Seconds(second) - 4) < 0.2, "살린 길이");
    Check(!Directory.Exists(good), "다 쓴 폴더는 지움"); Check(File.Exists(Path.Combine(broken, "part-0002.mp4")), "못 읽는 구간을 지움");
    // 결과 파일을 만들 수 없으면 구간을 모두 남긴다.
    try { await SegmentFiles.RecoverAsync(ffmpeg, active, _ => first); throw new Exception("덮어쓰기를 막지 못함"); } catch (IOException) { }
    Check(Directory.GetFiles(active, "part-*").Length == 2, "실패한 복구가 구간을 지움");
    try { await SegmentFiles.RecoverAsync(ffmpeg, unreadable, _ => first); throw new Exception("읽을 수 없는 구간을 성공으로 처리"); } catch (IOException) { }
    Check(File.Exists(Path.Combine(unreadable, "part-0000.mp4")), "읽지 못한 구간을 지움");
}));
await Task.WhenAll(cases);

// 시험마다 제 폴더를 지웠으므로 비어 있어야 한다.
SegmentFiles.DeleteIfEmpty(root);
if (Directory.Exists(root)) { failed++; Console.WriteLine("실패  시험 폴더가 남음: " + root); }
Console.WriteLine($"통과 {passed}, 실패 {failed}");
return failed == 0 ? 0 : 1;
