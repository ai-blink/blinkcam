using CaptureCommon;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading.Channels;

namespace BlinkCam;

// WASAPI packet QPC positions, rather than pipe arrival times, own the audio timeline.
internal sealed class WasapiPipeInput : IRecordingInput
{
    private readonly MMDevice endpoint;
    private readonly AudioClient client;
    private readonly WaveFormat format;
    private readonly WasapiOut keepAlive;
    private readonly NamedPipeServerStream pipe;
    private readonly CancellationTokenSource cancellation = new();
    private readonly Channel<(byte[] Data, long Position)> chunks = Channel.CreateBounded<(byte[], long)>(new BoundedChannelOptions(100)
    { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
    private Task pump = Task.CompletedTask, capture = Task.CompletedTask;
    private readonly string name = "blinkcam-audio-" + Guid.NewGuid().ToString("N");
    private int disposing, stopping;
    private long origin;
    public Task Completion => pump;
    public IEnumerable<string> Arguments { get; }

    public static (string Id, string Name)[] Enumerate()
    {
        using var enumerator = new MMDeviceEnumerator();
        return enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).Select(device =>
        {
            using (device) return (device.ID, device.FriendlyName);
        }).ToArray();
    }

    public WasapiPipeInput(string? endpointId)
    {
        using var enumerator = new MMDeviceEnumerator();
        endpoint = endpointId is null ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) : enumerator.GetDevice(endpointId);
        AudioClient? input = null;
        WasapiOut? playback = null;
        try
        {
            client = input = endpoint.AudioClient;
            format = client.MixFormat;
            var floating = format.Encoding == WaveFormatEncoding.IeeeFloat || format is WaveFormatExtensible extended && extended.SubFormat == new Guid("00000003-0000-0010-8000-00aa00389b71");
            var raw = floating && format.BitsPerSample == 32 ? "f32le" : !floating && format.BitsPerSample is 16 or 24 or 32 ? $"s{format.BitsPerSample}le" : throw new NotSupportedException("재생 장치의 PCM 형식을 지원하지 않습니다.");
            client.Initialize(AudioClientShareMode.Shared, AudioClientStreamFlags.Loopback, 1_000_000, 0, format, Guid.Empty);
            keepAlive = playback = new WasapiOut(endpoint, AudioClientShareMode.Shared, false, 20);
            playback.Init(new SilenceProvider(format));
            pipe = new NamedPipeServerStream(name, PipeDirection.Out, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            Arguments = new[] { "-thread_queue_size", "512", "-probesize", "32", "-analyzeduration", "0", "-f", raw, "-ar", format.SampleRate.ToString(), "-ac", format.Channels.ToString(), "-i", @"\\.\pipe\" + name };
        }
        catch { playback?.Dispose(); input?.Dispose(); endpoint.Dispose(); throw; }
    }

    public void Start(long originTimestamp)
    {
        origin = (long)(originTimestamp * (10_000_000d / Stopwatch.Frequency));
        pump = Pump();
    }

    private void CapturePackets()
    {
        Exception? failure = null;
        try
        {
            var reader = client.AudioCaptureClient;
            client.Start();
            while (Volatile.Read(ref stopping) == 0 && !cancellation.IsCancellationRequested)
            {
                while (reader.GetNextPacketSize() > 0)
                {
                    var buffer = reader.GetBuffer(out int frames, out AudioClientBufferFlags flags, out _, out long qpc);
                    try
                    {
                        if ((flags & AudioClientBufferFlags.TimestampError) != 0) throw new IOException("시스템 소리 장치에서 유효한 시각을 받지 못했습니다.");
                        var bytes = new byte[frames * format.BlockAlign];
                        if ((flags & AudioClientBufferFlags.Silent) == 0) Marshal.Copy(buffer, bytes, 0, bytes.Length);
                        var position = (long)Math.Round((qpc - origin) * (format.SampleRate / 10_000_000d));
                        if (!chunks.Writer.TryWrite((bytes, position)) && !cancellation.IsCancellationRequested)
                            throw new IOException("시스템 소리 전송 버퍼가 가득 찼습니다.");
                    }
                    finally { reader.ReleaseBuffer(frames); }
                }
                Thread.Sleep(5);
            }
        }
        catch (Exception ex) { failure = ex; }
        finally
        {
            try { client.Stop(); } catch (Exception ex) { failure ??= ex; }
            chunks.Writer.TryComplete(failure);
        }
    }

    private async Task Pump()
    {
        try
        {
            await pipe.WaitForConnectionAsync(cancellation.Token);
            keepAlive.Play();
            capture = Task.Run(CapturePackets);
            long writtenFrames = 0;
            var silence = new byte[format.SampleRate / 100 * format.BlockAlign];
            await foreach (var chunk in chunks.Reader.ReadAllAsync(cancellation.Token))
            {
                // Insert real timestamp gaps (including startup), and trim overlaps.
                // A 2-frame tolerance avoids jitter corrections on ordinary contiguous packets.
                var gap = chunk.Position - writtenFrames;
                if (Math.Abs(gap) <= 2) gap = 0;
                if (Math.Abs(gap) > format.SampleRate * (writtenFrames == 0 ? 20L : 5L)) throw new IOException("시스템 소리 장치의 시각이 허용 범위 밖으로 불연속입니다.");
                try
                {
                    while (gap > 0)
                    {
                        int frames = (int)Math.Min(gap, silence.Length / format.BlockAlign);
                        await pipe.WriteAsync(silence.AsMemory(0, frames * format.BlockAlign), cancellation.Token);
                        gap -= frames; writtenFrames += frames;
                    }
                    var skip = (int)Math.Min(Math.Max(0, -gap), chunk.Data.Length / format.BlockAlign) * format.BlockAlign;
                    await pipe.WriteAsync(chunk.Data.AsMemory(skip), cancellation.Token);
                    writtenFrames += (chunk.Data.Length - skip) / format.BlockAlign;
                }
                catch (IOException) { return; } // FFmpeg reached its duration/size limit.
            }
            pipe.Dispose();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally { pipe.Dispose(); }
    }

    public async Task StopAsync()
    {
        Interlocked.Exchange(ref stopping, 1);
        await capture.WaitAsync(TimeSpan.FromSeconds(5));
        // Also unblocks startup when Stop was requested before the pipe connected.
        if (!pipe.IsConnected) cancellation.Cancel();
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposing, 1) != 0) return;
        Interlocked.Exchange(ref stopping, 1);
        cancellation.Cancel();
        try { await capture.WaitAsync(TimeSpan.FromSeconds(5)); await pump; }
        finally { keepAlive.Dispose(); client.Dispose(); pipe.Dispose(); endpoint.Dispose(); cancellation.Dispose(); }
    }
}
