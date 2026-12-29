using CaptureCommon;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;

namespace BlinkCam;

internal sealed class VideoPipeInput : IRecordingInput
{
    private readonly NamedPipeServerStream pipe;
    private readonly Func<byte[]> frame;
    private readonly byte[] blank;
    private readonly CancellationTokenSource cancellation = new();
    private readonly TaskCompletionSource stop = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task pump = Task.CompletedTask;
    private int stopping, disposed;
    private readonly int fps;
    public Task Completion => pump;
    public IEnumerable<string> Arguments { get; }

    public VideoPipeInput(int width, int height, Func<byte[]> frame, int fps = 15)
    {
        this.fps = fps;
        this.frame = frame;
        blank = new byte[checked(width * height * 4)];
        var name = "blinkcam-video-" + Guid.NewGuid().ToString("N");
        pipe = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        Arguments = new[] { "-thread_queue_size", "32", "-use_wallclock_as_timestamps", "0", "-f", "rawvideo", "-pixel_format", "bgra", "-video_size", $"{width}x{height}", "-framerate", fps.ToString(), "-i", @"\\.\pipe\" + name };
    }

    public void Start(long originTimestamp) => pump = Pump(originTimestamp);

    private async Task Pump(long origin)
    {
        try
        {
            await pipe.WaitForConnectionAsync(cancellation.Token).ConfigureAwait(false);
            // Preserve startup time instead of moving a newly drawn frame back to time zero.
            var prefix = (long)(Stopwatch.GetElapsedTime(origin).TotalSeconds * fps);
            long index = 0;
            while (Volatile.Read(ref stopping) == 0)
            {
                var data = index < prefix ? blank : frame();
                if (data.Length != blank.Length) throw new IOException("합성 영상의 크기가 바뀌었습니다. 녹화를 중지한 뒤 대상을 다시 선택해 주세요.");
                try { await pipe.WriteAsync(data, cancellation.Token).ConfigureAwait(false); }
                catch (IOException) { return; }
                index++;
                var delay = TimeSpan.FromSeconds(index / (double)fps) - Stopwatch.GetElapsedTime(origin);
                if (delay > TimeSpan.Zero) await Task.WhenAny(Task.Delay(delay, cancellation.Token), stop.Task).ConfigureAwait(false);
            }
            pipe.Dispose();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally { pipe.Dispose(); }
    }

    public Task StopAsync() { Interlocked.Exchange(ref stopping, 1); stop.TrySetResult(); return Task.CompletedTask; }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        await StopAsync(); cancellation.Cancel();
        try { await pump; } finally { pipe.Dispose(); cancellation.Dispose(); }
    }
}

internal sealed class BlinkRecordingInputs : IRecordingInput
{
    private readonly Dictionary<string, IRecordingInput> inputs = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public IEnumerable<string> Arguments => throw new NotSupportedException();
    public IEnumerable<string> ArgumentsFor(string marker) => inputs[marker].Arguments;
    public Task Completion => completion.Task;
    public string? Interruption => inputs.Values.Select(input => input.Interruption).FirstOrDefault(reason => reason is not null);
    public void Add(string marker, IRecordingInput input) => inputs.Add(marker, input);
    public void Start(long originTimestamp)
    {
        foreach (var input in inputs.Values) { input.Start(originTimestamp); _ = Observe(input); }
    }
    private async Task Observe(IRecordingInput input)
    {
        try { await input.Completion; if (inputs.Values.All(item => item.Completion.IsCompletedSuccessfully)) completion.TrySetResult(); }
        catch (Exception ex) { completion.TrySetException(ex); }
    }
    public async Task StopAsync() { foreach (var input in inputs.Values) await input.StopAsync(); }
    public async ValueTask DisposeAsync()
    {
        List<Exception> errors = new();
        foreach (var input in inputs.Values) { try { await input.DisposeAsync(); } catch (Exception ex) { errors.Add(ex); } }
        if (errors.Count > 0) throw new AggregateException(errors);
    }
}
