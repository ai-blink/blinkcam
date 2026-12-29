using System.IO;
using System.Threading.Channels;

namespace CaptureCommon;

/// <summary>소리 조각을 시각에 맞춰 이어 쓴다. 녹음 도중 장치가 끊기면 멈추지 않고 무음으로 채워 화면 녹화를 지킨다.</summary>
internal sealed class AudioTimeline(Stream output, int sampleRate, int blockAlign, Func<long> nowFrames, Func<bool> stopping)
{
    private readonly byte[] silence = new byte[sampleRate / 100 * blockAlign];
    private long writtenFrames;
    private string? interruption;

    /// <summary>소리가 끊긴 이유. 정상이면 null이다.</summary>
    public string? Interruption => Volatile.Read(ref interruption);

    public async Task RunAsync(ChannelReader<(byte[] Data, long Position)> chunks, CancellationToken cancellation)
    {
        var received = false;
        try
        {
            await foreach (var chunk in chunks.ReadAllAsync(cancellation))
            {
                // Insert real timestamp gaps (including startup), and trim overlaps.
                // A 2-frame tolerance avoids jitter corrections on ordinary contiguous packets.
                var gap = chunk.Position - writtenFrames;
                if (Math.Abs(gap) <= 2) gap = 0;
                if (Math.Abs(gap) > sampleRate * (writtenFrames == 0 ? 20L : 5L)) throw new InvalidDataException("시스템 소리 장치의 시각이 허용 범위 밖으로 불연속입니다.");
                if (!await WriteSilence(gap, cancellation)) return;
                var skip = (int)Math.Min(Math.Max(0, -gap), chunk.Data.Length / blockAlign) * blockAlign;
                try { await output.WriteAsync(chunk.Data.AsMemory(skip), cancellation); }
                catch (IOException) { return; } // FFmpeg reached its duration/size limit.
                writtenFrames += (chunk.Data.Length - skip) / blockAlign;
                received = true;
            }
            return;
        }
        // 한 번도 소리를 받지 못했으면 시작 실패이므로 그대로 알린다.
        catch (Exception ex) when (received && ex is not OperationCanceledException) { Volatile.Write(ref interruption, ex.Message); }

        var lag = sampleRate / 10;
        while (!stopping())
        {
            if (!await WriteSilence(nowFrames() - lag - writtenFrames, cancellation)) return;
            await Task.Delay(20, cancellation);
        }
        await WriteSilence(nowFrames() - writtenFrames, cancellation);
    }

    private async Task<bool> WriteSilence(long gap, CancellationToken cancellation)
    {
        while (gap > 0)
        {
            int frames = (int)Math.Min(gap, silence.Length / blockAlign);
            try { await output.WriteAsync(silence.AsMemory(0, frames * blockAlign), cancellation); }
            catch (IOException) { return false; }
            gap -= frames; writtenFrames += frames;
        }
        return true;
    }
}
