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
    /// <summary>녹화를 끝내지는 않았지만 알려야 할 문제(예: 재생 장치가 끊겨 무음으로 채움).</summary>
    string? Interruption => null;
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
    private bool assembling;
    private string? interruption;
    private FileStream? folderLock;
    private readonly Func<string, long?> freeSpace;
    private readonly TimeSpan spaceInterval;

    public RecordingState State => (RecordingState)Volatile.Read(ref state);
    public Task Completion => completion.Task;
    public string RecoveryDirectory => directory;
    /// <summary>녹화는 저장됐지만 도중에 끊긴 입력이 있거나 남은 구간만 살린 이유. 정상이면 null이다.</summary>
    public string? Interruption => Volatile.Read(ref interruption) ?? liveInput?.Interruption;
    /// <summary>중간에 끊겨 그때까지의 구간만 저장했는지.</summary>
    public bool Salvaged { get; private set; }
    public bool StoppedForSpace { get; private set; }
    public bool CanPause => extension != ".gif";
    public TimeSpan Elapsed => TimeSpan.FromMicroseconds(Interlocked.Read(ref completedMicroseconds)) + (liveClock?.Elapsed ?? TimeSpan.FromMicroseconds(Interlocked.Read(ref currentMicroseconds)));
    private void SetState(RecordingState value) => Volatile.Write(ref state, (int)value);

    public FfmpegRecordingSession(ProcessStartInfo template) : this(template, null) { }

    public FfmpegRecordingSession(ProcessStartInfo template, Func<IRecordingInput>? inputFactory, Func<string, long?>? freeSpace = null, TimeSpan? spaceInterval = null)
    {
        this.freeSpace = freeSpace ?? RecordingSpace.Free;
        this.spaceInterval = spaceInterval ?? TimeSpan.FromSeconds(1);
        this.inputFactory = inputFactory;
        executable = template.FileName;
        var input = template.ArgumentList.ToArray();
        if (input.Length < 2) throw new ArgumentException("녹화 명령과 출력 파일이 필요합니다.");
        output = Path.GetFullPath(input[^1]);
        if (File.Exists(output)) throw new IOException("출력 파일이 이미 존재합니다.");
        extension = Path.GetExtension(output).ToLowerInvariant();
        directory = Path.Combine(Path.GetDirectoryName(output)!, SegmentFiles.FolderPrefix + Guid.NewGuid().ToString("N"));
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
        try { folderLock = SegmentFiles.Lock(directory); StartSegment(); }
        catch (Exception ex) { _ = FailAsync(ex); throw; }
        _ = WatchSpace();
    }

    /// <summary>디스크가 가득 차 파일이 깨지기 전에 정상 중지한다.</summary>
    private async Task WatchSpace()
    {
        while (true)
        {
            await Task.WhenAny(Task.Delay(spaceInterval), completion.Task);
            if (completion.Task.IsCompleted) return;
            await gate.WaitAsync();
            try
            {
                if (State is not (RecordingState.Recording or RecordingState.Paused)) continue;
                var sizes = segments.Select(file => File.Exists(file) ? new FileInfo(file).Length : 0).ToArray();
                if (freeSpace(directory) is not { } free || free >= RecordingSpace.Required(sizes)) continue;
                StoppedForSpace = true;
            }
            finally { gate.Release(); }
            try { await StopAsync(); } catch { /* 결과는 Completion으로 전달된다. */ }
            return;
        }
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
        ChildProcesses.EndWithApp(process);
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
        if (input?.Interruption is { } reason) Volatile.Write(ref interruption, reason);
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
            await ChildProcesses.WaitForExitAsync(owned, TimeSpan.FromSeconds(5));
            process = null;
            owned.Dispose();
            await CloseInput();
            await FailAsync(new TimeoutException("20초 동안 녹화 데이터를 받지 못했습니다."));
        }
        catch (Exception ex) { await FailAsync(ex); }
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
                try { await FinishSegment(false); await FinalizeOutput(); }
                catch (Exception ex) { await FailAsync(ex); }
            }
            finally { gate.Release(); }
        }
        catch (Exception ex) { await FailAsync(ex); }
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
        catch (Exception ex) { if (State is RecordingState.Pausing or RecordingState.Finalizing) await FailAsync(ex); if (!Salvaged) throw; }
        finally { gate.Release(); }
    }

    public async Task ResumeAsync()
    {
        await gate.WaitAsync();
        try
        {
            if (State != RecordingState.Paused) throw new InvalidOperationException("일시정지 상태가 아닙니다.");
            try { StartSegment(); }
            catch (Exception ex) { await FailAsync(ex); if (!Salvaged) throw; }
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
        catch (Exception ex) { await FailAsync(ex); if (!Salvaged) throw; }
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
            try { await ChildProcesses.WaitForExitAsync(owned, TimeSpan.FromSeconds(15)); }
            catch (TimeoutException)
            {
                owned.Kill(entireProcessTree: true);
                await ChildProcesses.WaitForExitAsync(owned, TimeSpan.FromSeconds(5));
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
            if (arguments.Contains("-copyts"))
            {
                // 길이를 못 읽어도 저장된 구간은 멀쩡하므로 진행 시각을 그대로 쓴다.
                long saved = 0;
                try { saved = await SegmentFiles.MeasureAsync(executable, segments[^1]); } catch (Exception ex) when (ex is IOException or TimeoutException) { }
                if (saved > 0) Interlocked.Exchange(ref currentMicroseconds, saved);
            }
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
                    await ChildProcesses.WaitForExitAsync(owned, TimeSpan.FromSeconds(5));
                }
            }
            finally { process = null; owned.Dispose(); liveClock = null; await CloseInput(); }
        }
    }

    private async Task FinalizeOutput()
    {
        SetState(RecordingState.Finalizing);
        assembling = true;
        await SegmentFiles.AssembleAsync(executable, directory, segments, output);
        Complete();
    }

    private void Complete()
    {
        ReleaseFolder();
        SetState(RecordingState.Completed);
        completion.TrySetResult();
    }

    private void ReleaseFolder()
    {
        folderLock?.Dispose(); folderLock = null;
        // 쓰지 못한 구간이 남아 있으면 지워지지 않는다.
        SegmentFiles.DeleteIfEmpty(directory);
    }

    private async Task FailAsync(Exception error)
    {
        if (completion.Task.IsCompleted) return;
        liveClock = null;
        try { if (process is null) await CloseInput(); }
        catch (Exception cleanup) { error = new AggregateException(error, cleanup); }
        try
        {
            if (await SalvageAsync())
            {
                Salvaged = true;
                Volatile.Write(ref interruption, error.Message);
                Complete();
                return;
            }
        }
        catch (Exception salvage) { error = new AggregateException(error.Message, error, salvage); }
        ReleaseFolder();
        SetState(RecordingState.Failed);
        completion.TrySetException(new IOException(error.Message + (Directory.Exists(directory) ? Environment.NewLine + "복구할 구간: " + directory : ""), error));
    }

    /// <summary>마지막 구간이 실패해도 앞에서 저장된 구간과, 끊긴 구간 중 읽히는 부분을 완성 파일로 만든다.</summary>
    private async Task<bool> SalvageAsync()
    {
        // 연결 자체가 실패했으면 같은 일을 반복하지 않고 구간을 모두 남긴다.
        if (assembling || process is not null || segments.Count == 0 || File.Exists(output)) return false;
        SetState(RecordingState.Finalizing);
        var usable = await SegmentFiles.UsableAsync(executable, segments);
        if (usable.Count == 0) return false;
        await SegmentFiles.AssembleAsync(executable, directory, usable, output);
        return true;
    }
}
