using System.Diagnostics;
using System.IO;

namespace BlinkCam;

// A single DirectShow handle feeds both the preview and the recording pipe.
internal sealed class CameraPreviewSource : IAsyncDisposable
{
    public int Width { get; }
    public int Height { get; }
    public int Fps { get; }
    private readonly Process process;
    private readonly Task<string> errors;
    private readonly Task reader;
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private byte[]? latest;
    private long lastFrame;
    private int stopping;
    public string DeviceId { get; }
    public Task Completion => reader;

    public CameraPreviewSource(string ffmpeg, string deviceId, int width, int height, int fps)
        : this(Command(ffmpeg, deviceId, width, height, fps), deviceId, width, height, fps) { }

    private static ProcessStartInfo Command(string ffmpeg, string deviceId, int width, int height, int fps)
    {
        var info = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-f", "dshow", "-i", "video=" + deviceId,
            "-an", "-vf", $"scale={width}:{height}:force_original_aspect_ratio=decrease,pad={width}:{height}:(ow-iw)/2:(oh-ih)/2,fps={fps}",
            "-pix_fmt", "bgra", "-f", "rawvideo", "pipe:1" }) info.ArgumentList.Add(arg);
        return info;
    }

    internal CameraPreviewSource(ProcessStartInfo info, string deviceId, int width, int height, int fps)
    {
        DeviceId = deviceId; Width = width; Height = height; Fps = fps;
        process = Process.Start(info) ?? throw new IOException("카메라를 열 수 없습니다.");
        errors = DrainErrors();
        reader = ReadFrames();
    }

    private async Task<string> DrainErrors()
    {
        var tail = new Queue<string>(); string? line;
        while ((line = await process.StandardError.ReadLineAsync().ConfigureAwait(false)) is not null)
        { tail.Enqueue(line.Length > 2048 ? line[..2048] : line); if (tail.Count > 20) tail.Dequeue(); }
        return string.Join(Environment.NewLine, tail);
    }

    private async Task ReadFrames()
    {
        try
        {
            while (true)
            {
                var frame = new byte[Width * Height * 4];
                try { await process.StandardOutput.BaseStream.ReadExactlyAsync(frame).ConfigureAwait(false); }
                catch (EndOfStreamException) { break; }
                Volatile.Write(ref latest, frame);
                Interlocked.Exchange(ref lastFrame, Stopwatch.GetTimestamp());
                ready.TrySetResult();
            }
            await process.WaitForExitAsync().ConfigureAwait(false);
            if (Volatile.Read(ref stopping) == 0) throw new IOException("카메라 입력이 중단되었습니다: " + await errors.ConfigureAwait(false));
        }
        catch (Exception ex) { ready.TrySetException(ex); throw; }
    }

    public Task WaitReadyAsync() => ready.Task.WaitAsync(TimeSpan.FromSeconds(15));

    public byte[] Frame()
    {
        if (reader.IsFaulted) throw new IOException("카메라 연결을 확인해 주세요.", reader.Exception);
        var frame = Volatile.Read(ref latest) ?? throw new IOException("카메라 영상을 아직 받지 못했습니다.");
        if (Stopwatch.GetElapsedTime(Interlocked.Read(ref lastFrame)).TotalSeconds > 3) throw new IOException("카메라 영상이 3초 동안 갱신되지 않았습니다.");
        return frame;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref stopping, 1) != 0) return;
        try
        {
            if (!process.HasExited)
            {
                try { await process.StandardInput.WriteLineAsync("q"); await process.StandardInput.FlushAsync(); } catch (IOException) { }
                try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)); }
                catch (TimeoutException) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(); }
            }
            try { await reader; } catch (IOException) { }
            await errors;
        }
        finally { process.Dispose(); }
    }
}
