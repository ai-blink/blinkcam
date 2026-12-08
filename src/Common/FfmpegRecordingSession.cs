using System.Diagnostics;
using System.Globalization;
using System.IO;

namespace CaptureCommon;

internal enum RecordingState { Starting, Recording, Pausing, Paused, Stopping, Finalizing, Completed, Failed }

internal interface IRecordingInput : IAsyncDisposable
{
    IEnumerable<string> Arguments { get; }
    IEnumerable<string> ArgumentsFor(string marker) => Arguments;
    Task Completion { get; }
    void Start(long originTimestamp);
    Task StopAsync();
}

// Owns only the FFmpeg processes and files created for this recording.
// Pausing closes a valid segment; resuming starts a new media timeline.
internal sealed class FfmpegRecordingSession
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly string executable, output, directory, extension;
    private readonly string[] arguments;
    private readonly double? durationLimit;
    private readonly long? sizeLimit;
    private readonly List<string> segments = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Process? process;
    private Task<string>? errors;
    private Task? progress;
    private long currentMicroseconds, completedMicroseconds, completedBytes;
    private int state;
    private readonly Func<IRecordingInput>? inputFactory;
    private IRecordingInput? liveInput;
    private Stopwatch? liveClock;
    private Exception? inputFailure;

    public RecordingState State => (RecordingState)Volatile.Read(ref state);
    public Task Completion => completion.Task;
    public string RecoveryDirectory => directory;
    public bool CanPause => extension != ".gif";
    public TimeSpan Elapsed => TimeSpan.FromMicroseconds(Interlocked.Read(ref completedMicroseconds)) + (liveClock?.Elapsed ?? TimeSpan.FromMicroseconds(Interlocked.Read(ref currentMicroseconds)));
    private void SetState(RecordingState value) => Volatile.Write(ref state, (int)value);

    public FfmpegRecordingSession(ProcessStartInfo template) : this(template, null) { }

    public FfmpegRecordingSession(ProcessStartInfo template, Func<IRecordingInput>? inputFactory)
    {
        this.inputFactory = inputFactory;
        executable = template.FileName;
        var input = template.ArgumentList.ToArray();
        if (input.Length < 2) throw new ArgumentException("녹화 명령과 출력 파일이 필요합니다.");
        output = Path.GetFullPath(input[^1]);
        if (File.Exists(output)) throw new IOException("출력 파일이 이미 존재합니다.");
        extension = Path.GetExtension(output).ToLowerInvariant();
        directory = Path.Combine(Path.GetDirectoryName(output)!, ".blinkcam-session-" + Guid.NewGuid().ToString("N"));
        var options = new List<string>();
        for (int i = 0; i < input.Length - 1; i++)
        {
            if (input[i] == "-t") { durationLimit = double.Parse(input[++i], CultureInfo.InvariantCulture); continue; }
            if (input[i] == "-fs") { sizeLimit = long.Parse(input[++i], CultureInfo.InvariantCulture); continue; }
            options.Add(input[i]);
        }
        arguments = options.ToArray();
    }

    public void Start()
    {
        if (process is not null || segments.Count != 0 || completion.Task.IsCompleted) throw new InvalidOperationException("이미 시작한 녹화입니다.");
        Directory.CreateDirectory(directory);
        try { StartSegment(); }
        catch (Exception ex) { Fail(ex); throw; }
    }

    private void StartSegment()
    {
        SetState(RecordingState.Starting);
        var file = Path.Combine(directory, $"part-{segments.Count:0000}{extension}");
        var info = NewProcess();
        inputFailure = null;
        liveInput = inputFactory?.Invoke();
        var clockOrigin = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000d).ToString("0.000", CultureInfo.InvariantCulture);
        liveInput?.Start(Stopwatch.GetTimestamp());
        liveClock = liveInput is null ? null : Stopwatch.StartNew();
        foreach (var arg in new[] { "-progress", "pipe:1", "-stats_period", "0.1" }) info.ArgumentList.Add(arg);
        foreach (var arg in arguments)
        {
            if (arg is "__BLINKCAM_SYSTEM_AUDIO__" or "__BLINKCAM_CAMERA__" or "__BLINKCAM_DRAWING__")
            {
                if (liveInput is null) throw new InvalidOperationException("녹화 입력이 준비되지 않았습니다.");
                foreach (var option in liveInput.ArgumentsFor(arg)) info.ArgumentList.Add(option);
            }
            else info.ArgumentList.Add(arg.Replace("__BLINKCAM_CLOCK__", clockOrigin, StringComparison.Ordinal));
        }
        if (durationLimit is { } seconds)
        {
            info.ArgumentList.Add("-t");
            info.ArgumentList.Add(Math.Max(0.001, seconds - completedMicroseconds / 1_000_000d).ToString("0.000000", CultureInfo.InvariantCulture));
        }
        if (sizeLimit is { } bytes)
        {
            info.ArgumentList.Add("-fs"); info.ArgumentList.Add(Math.Max(1, bytes - completedBytes).ToString(CultureInfo.InvariantCulture));
        }
        info.ArgumentList.Add(file);
        Interlocked.Exchange(ref currentMicroseconds, 0);
        process = Process.Start(info) ?? throw new IOException("녹화 프로세스를 시작하지 못했습니다.");
        segments.Add(file);
        errors = ReadErrors(process);
        progress = ReadProgress(process);
        _ = ObserveExit(process);
        _ = ObserveStartup(process);
        if (liveInput is { } input) _ = ObserveInput(process, input);
    }

    private async Task ObserveInput(Process owned, IRecordingInput input)
    {
        try { await input.Completion; }
        catch (Exception ex)
        {
            inputFailure = ex;
            // Give FFmpeg a chance to write the container index for recoverable segments.
            try
            {
                if (!owned.HasExited)
                {
                    await owned.StandardInput.WriteLineAsync("q"); await owned.StandardInput.FlushAsync();
                    try { await owned.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)); }
                    catch (TimeoutException) { if (!owned.HasExited) owned.Kill(entireProcessTree: true); }
                }
            }
            catch (InvalidOperationException) { }
            catch (IOException) { try { if (!owned.HasExited) owned.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } }
        }
    }

    private async Task CloseInput()
    {
        var input = liveInput;
        liveInput = null;
        if (input is not null) await input.DisposeAsync();
    }

    private ProcessStartInfo NewProcess() => new(executable)
    {
        UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
        RedirectStandardError = true, CreateNoWindow = true
    };

    private async Task ReadProgress(Process owned)
    {
        string? line;
        while ((line = await owned.StandardOutput.ReadLineAsync()) is not null)
        {
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(12), out var value) && value > 0)
            {
                Interlocked.Exchange(ref currentMicroseconds, value);
                Interlocked.CompareExchange(ref state, (int)RecordingState.Recording, (int)RecordingState.Starting);
            }
        }
    }

    private static async Task<string> ReadErrors(Process owned)
    {
        // Drain all stderr but keep a bounded tail even for long device failures.
        var tail = new Queue<string>();
        string? line;
        while ((line = await owned.StandardError.ReadLineAsync()) is not null)
        { tail.Enqueue(line.Length > 2048 ? line[..2048] : line); if (tail.Count > 40) tail.Dequeue(); }
        return string.Join(Environment.NewLine, tail);
    }

    private async Task ObserveStartup(Process owned)
    {
        await Task.Delay(TimeSpan.FromSeconds(20));
        await gate.WaitAsync();
        try
        {
            if (process != owned || State != RecordingState.Starting) return;
            owned.Kill(entireProcessTree: true);
            await owned.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            process = null;
            owned.Dispose();
            await CloseInput();
            Fail(new TimeoutException("20초 동안 녹화 데이터를 받지 못했습니다."));
        }
        catch (Exception ex) { Fail(ex); }
        finally { gate.Release(); }
    }

    private async Task ObserveExit(Process owned)
    {
        try
        {
            await owned.WaitForExitAsync();
            await gate.WaitAsync();
            try
            {
                if (process != owned) return;
                await FinishSegment(false);
                await FinalizeOutput();
            }
            finally { gate.Release(); }
        }
        catch (Exception ex) { Fail(ex); }
    }

    public async Task PauseAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (!CanPause || State != RecordingState.Recording) throw new InvalidOperationException("녹화 데이터 수신 후 일시정지할 수 있습니다. GIF는 일시정지를 지원하지 않습니다.");
            SetState(RecordingState.Pausing);
            await FinishSegment(true);
            if (LimitReached()) await FinalizeOutput();
            else SetState(RecordingState.Paused);
        }
        catch (Exception ex) { if (State is RecordingState.Pausing or RecordingState.Finalizing) Fail(ex); throw; }
        finally { gate.Release(); }
    }

    public async Task ResumeAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (State != RecordingState.Paused) throw new InvalidOperationException("일시정지 상태가 아닙니다.");
            try { StartSegment(); }
            catch (Exception ex) { Fail(ex); throw; }
        }
        finally { gate.Release(); }
    }

    public async Task StopAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (completion.Task.IsCompleted) return;
            SetState(RecordingState.Stopping);
            if (process is not null) await FinishSegment(true);
            await FinalizeOutput();
        }
        catch (Exception ex) { Fail(ex); throw; }
        finally { gate.Release(); }
    }

    private bool LimitReached() => durationLimit is { } seconds && completedMicroseconds >= seconds * 1_000_000 - 1000
        || sizeLimit is { } bytes && completedBytes >= bytes;

    private async Task FinishSegment(bool requestStop)
    {
        var owned = process!;
        try
        {
            if (requestStop && !owned.HasExited)
            {
                try
                {
                    if (liveInput is not null) await liveInput.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    else { await owned.StandardInput.WriteLineAsync("q"); await owned.StandardInput.FlushAsync(); }
                }
                catch (IOException) when (owned.HasExited) { }
            }
            try { await owned.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
            catch (TimeoutException)
            {
                owned.Kill(entireProcessTree: true);
                await owned.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                throw new TimeoutException("녹화 프로세스가 15초 안에 중지되지 않았습니다.");
            }
            await progress!;
            var error = await errors!;
            if (inputFailure is { } failure) throw new IOException("녹화 입력이 중단되었습니다: " + failure.Message, failure);
            if (requestStop && Interlocked.Read(ref currentMicroseconds) <= 0)
            {
                // 재개 직후 곧바로 중지하면 이 구간에는 아직 데이터가 없다. 앞 구간까지 잃지 않도록 빈 꼬리 구간만 버린다.
                if (segments.Count > 1)
                {
                    var empty = segments[^1]; segments.RemoveAt(segments.Count - 1);
                    try { if (File.Exists(empty)) File.Delete(empty); } catch (IOException) { }
                    return;
                }
                throw new IOException("녹화 데이터를 받기 전에 중지되어 저장할 내용이 없습니다." + (error.Length > 0 ? " " + error : ""));
            }
            if (owned.ExitCode != 0 || !File.Exists(segments[^1]) || new FileInfo(segments[^1]).Length == 0 || Interlocked.Read(ref currentMicroseconds) <= 0)
                throw new IOException("녹화 구간 저장 실패: " + error);
            // With -copyts FFmpeg's live progress subtracts input startup time.
            // Read the saved media timeline before calculating the next segment's limit.
            if (liveInput is not null) Interlocked.Exchange(ref currentMicroseconds, await ReadMediaDuration(segments[^1]));
            Interlocked.Add(ref completedMicroseconds, Interlocked.Read(ref currentMicroseconds));
            completedBytes += new FileInfo(segments[^1]).Length;
            Interlocked.Exchange(ref currentMicroseconds, 0);
        }
        finally
        {
            try
            {
                if (!owned.HasExited)
                {
                    owned.Kill(entireProcessTree: true);
                    await owned.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                }
            }
            finally { process = null; owned.Dispose(); liveClock = null; await CloseInput(); }
        }
    }

    private async Task<long> ReadMediaDuration(string file)
    {
        var info = NewProcess();
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-progress", "pipe:1", "-i", file, "-map", "0", "-c", "copy", "-f", "null", "-" }) info.ArgumentList.Add(arg);
        using var reader = Process.Start(info) ?? throw new IOException("저장한 녹화 길이를 확인할 수 없습니다.");
        var error = ReadErrors(reader);
        var output = reader.StandardOutput.ReadToEndAsync();
        try { await reader.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
        catch { reader.Kill(entireProcessTree: true); await reader.WaitForExitAsync(); throw; }
        long duration = 0;
        foreach (var line in (await output).Split('\n'))
            if (line.StartsWith("out_time_us=", StringComparison.Ordinal) && long.TryParse(line.AsSpan(12), out var value)) duration = Math.Max(duration, value);
        if (reader.ExitCode != 0 || duration <= 0) throw new IOException("저장한 녹화 길이 확인 실패: " + await error);
        await error;
        return duration;
    }

    private async Task FinalizeOutput()
    {
        SetState(RecordingState.Finalizing);
        if (segments.Count == 1) File.Move(segments[0], output, overwrite: false);
        else
        {
            // Generated basenames only: no user path is inserted into ffconcat syntax.
            var manifest = Path.Combine(directory, "parts.ffconcat");
            await File.WriteAllLinesAsync(manifest, new[] { "ffconcat version 1.0" }.Concat(segments.Select(p => "file '" + Path.GetFileName(p) + "'")));
            var info = NewProcess();
            foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-f", "concat", "-safe", "1", "-i", manifest, "-c", "copy", "-n", output }) info.ArgumentList.Add(arg);
            using var merge = Process.Start(info) ?? throw new IOException("녹화 구간 연결을 시작할 수 없습니다.");
            var mergeErrors = ReadErrors(merge);
            var stdout = merge.StandardOutput.ReadToEndAsync();
            try { await merge.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(2)); }
            catch (TimeoutException) { merge.Kill(entireProcessTree: true); await merge.WaitForExitAsync(); throw; }
            await stdout;
            var error = await mergeErrors;
            if (merge.ExitCode != 0) throw new IOException("녹화 구간 연결 실패: " + error);
        }
        SetState(RecordingState.Completed);
        completion.TrySetResult();
    }

    private void Fail(Exception error)
    {
        SetState(RecordingState.Failed);
        liveClock = null;
        _ = CompleteFailure(error);
    }

    private async Task CompleteFailure(Exception error)
    {
        try { if (process is null) await CloseInput(); }
        catch (Exception cleanup) { error = new AggregateException(error, cleanup); }
        completion.TrySetException(new IOException(error.Message + Environment.NewLine + "복구할 구간: " + directory, error));
    }
}
