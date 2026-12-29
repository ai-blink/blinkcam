using CaptureCommon;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Threading.Channels;

// 화면·소리 장치 없이 FFmpeg 합성 입력(lavfi)만으로 녹화 저장을 시험한다.
// FFmpeg는 BLINKCAM_FFMPEG 환경 변수, 없으면 앱과 같은 규칙으로 찾는다.
var ffmpeg = Environment.GetEnvironmentVariable("BLINKCAM_FFMPEG") ?? FfmpegLocator.Find() ?? throw new Exception("ffmpeg.exe가 필요합니다.");
var root = Path.Combine(AppContext.BaseDirectory, "recording-test-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
int passed = 0, failed = 0;
var filter = args.FirstOrDefault();

async Task Case(string name, Func<string, Task> body)
{
    if (filter is not null && !name.Contains(filter, StringComparison.Ordinal)) return;
    var folder = Path.Combine(root, "녹화 " + Guid.NewGuid().ToString("N")[..6]);
    Directory.CreateDirectory(folder);
    try { await body(folder); Interlocked.Increment(ref passed); Console.WriteLine("통과  " + name); }
    catch (Exception ex) { Interlocked.Increment(ref failed); Console.WriteLine("실패  " + name + " — " + ex.Message); }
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
Process Child(FfmpegRecordingSession session) =>
    (Process)typeof(FfmpegRecordingSession).GetField("process", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(session)!;
async Task<double> Seconds(string file) => await SegmentFiles.MeasureAsync(ffmpeg, file) / 1_000_000d;
async Task WaitFor(FfmpegRecordingSession session, double seconds)
{
    var clock = Stopwatch.StartNew();
    while (session.State != RecordingState.Recording && clock.Elapsed.TotalSeconds < 15) await Task.Delay(20);
    Check(session.State == RecordingState.Recording, "녹화가 시작되지 않음: " + session.State);
    await Task.Delay(TimeSpan.FromSeconds(seconds));
}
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
    foreach (var (shared, low, high) in new[] { (true, 1.5, 8.0), (false, 0.0, 0.0) })
    {
        var file = Path.Combine(folder, shared + ".mkv");
        var source = RecordingPlan.WindowSource("testsrc=s=64x64:r=30", "30", shared).Replace("__BLINKCAM_CLOCK__", clock).Replace("hwdownload,format=bgra", "format=bgra");
        await Run("-hide_banner", "-v", "error", "-copyts", "-f", "lavfi", "-i", source, "-frames:v", "10", "-c:v", "libx264", "-preset", "ultrafast", file);
        var first = await FirstVideo(file);
        Check(first >= low && first <= high, $"기준 시각 공유 {shared}: 첫 화면 {first}초");
    }
}));
foreach (var (extension, hybrid) in new[] { ("mp4", true), ("mp4", false), ("m4a", true) })
    cases.Add(Case($"강제 종료: {extension}(hybrid={hybrid})를 도중에 죽여도 그때까지 저장된다", async folder =>
    {
        var output = Path.Combine(folder, "녹화." + extension);
        var session = new FfmpegRecordingSession(Template(output, hybrid)); session.Start();
        await WaitFor(session, 4.5);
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
    var session = new FfmpegRecordingSession(Template(output)); session.Start();
    await WaitFor(session, 2); await session.PauseAsync(); Check(session.State == RecordingState.Paused, "일시정지");
    await session.ResumeAsync(); await WaitFor(session, 2); await session.StopAsync(); await session.Completion;
    var seconds = await Seconds(output); Check(seconds is > 3.5 and < 12, $"길이 {seconds}초");
    Check(!session.Salvaged && session.Interruption is null, "정상 녹화를 끊김으로 표시");
    await Decodes(output); Check(Folders(folder).Length == 0, "임시 폴더가 남음");
}));
cases.Add(Case("정상: 끝낸 MP4는 조각이 아닌 일반 형식이고 첫 화면 시각이 그대로다", async folder =>
{
    var output = Path.Combine(folder, "녹화.mp4");
    var session = new FfmpegRecordingSession(Template(output)); session.Start(); await WaitFor(session, 2.5); await session.StopAsync();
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
    var session = new FfmpegRecordingSession(Template(output)); session.Start();
    await WaitFor(session, 3); await session.PauseAsync(); var before = session.Elapsed.TotalSeconds;
    await session.ResumeAsync(); await WaitFor(session, 3); Child(session).Kill(); await session.Completion;
    var seconds = await Seconds(output); Check(session.Salvaged && seconds > before + 1, $"앞 구간 {before}초, 결과 {seconds}초");
    await Decodes(output); Check(Folders(folder).Length == 0, "임시 폴더가 남음");
}));
cases.Add(Case("일부 실패: 재개하지 못하면 앞 구간을 저장한다", async folder =>
{
    var output = Path.Combine(folder, "녹화.mp4"); var calls = 0;
    var session = new FfmpegRecordingSession(Template(output), () => ++calls == 1 ? null! : throw new IOException("장치 없음")); session.Start();
    await WaitFor(session, 2); await session.PauseAsync(); await session.ResumeAsync(); await session.Completion;
    Check(session.Salvaged && session.Interruption!.Contains("장치 없음") && await Seconds(output) > 1.5, "앞 구간 저장"); Check(Folders(folder).Length == 0, "임시 폴더가 남음");
}));
cases.Add(Case("공간 부족: 가득 차기 전에 정상 중지한다", async folder =>
{
    var output = Path.Combine(folder, "녹화.mp4"); var clock = Stopwatch.StartNew();
    var session = new FfmpegRecordingSession(Template(output), null, _ => clock.Elapsed.TotalSeconds < 4 ? long.MaxValue : RecordingSpace.Minimum - 1, TimeSpan.FromMilliseconds(200)); session.Start();
    await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
    Check(session.StoppedForSpace && !session.Salvaged && await Seconds(output) > 1.5, "정상 중지"); await Decodes(output);
}));
cases.Add(Case("자동 종료: 시간·크기 제한이 그대로 동작한다", async folder =>
{
    var timed = Path.Combine(folder, "시간.mp4"); var session = new FfmpegRecordingSession(Template(timed, true, "-t", "2")); session.Start(); await session.Completion.WaitAsync(TimeSpan.FromSeconds(20));
    var seconds = await Seconds(timed); Check(Math.Abs(seconds - 2) < 0.2, $"시간 제한 {seconds}초");
    var sized = Path.Combine(folder, "크기.mp4"); session = new FfmpegRecordingSession(Template(sized, true, "-fs", "60000")); session.Start(); await session.Completion.WaitAsync(TimeSpan.FromSeconds(30));
    Check(new FileInfo(sized).Length is > 20000 and < 200000, "크기 제한 " + new FileInfo(sized).Length); await Decodes(sized);
}));
cases.Add(Case("시작 실패: 빈 임시 폴더를 남기지 않는다", async folder =>
{
    var info = Template(Path.Combine(folder, "녹화.mp4")); info.ArgumentList[info.ArgumentList.IndexOf("libx264")] = "없는코덱";
    var session = new FfmpegRecordingSession(info); session.Start();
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

Console.WriteLine($"통과 {passed}, 실패 {failed}");
if (Path.GetFullPath(root).StartsWith(Path.GetFullPath(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase)) Directory.Delete(root, recursive: true);
return failed == 0 ? 0 : 1;
