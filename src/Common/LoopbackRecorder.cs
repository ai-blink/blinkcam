using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using NAudio.CoreAudioApi;

namespace CaptureCommon;

internal sealed class LoopbackRecorder
{
    private readonly WasapiLoopbackCapture capture;
    private readonly WaveFileWriter writer;
    private readonly WasapiOut silentPlayback;
    private readonly TaskCompletionSource<long> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Exception? writeError;
    private long bytesWritten;
    private int stopRequested;
    private readonly object gate = new();
    private bool paused;

    public Task<long> Completion => completion.Task;
    public long BytesWritten => Interlocked.Read(ref bytesWritten);
    public bool IsPaused { get { lock (gate) return paused; } }

    public void SetPaused(bool value) { lock (gate) paused = value; }

    public LoopbackRecorder(string path)
    {
        capture = new WasapiLoopbackCapture();
        try { writer = new WaveFileWriter(path, capture.WaveFormat); }
        catch { capture.Dispose(); throw; }
        WasapiOut? playback = null;
        try
        {
            playback = new WasapiOut(AudioClientShareMode.Shared, false, 100);
            playback.Init(new SignalGenerator(capture.WaveFormat.SampleRate, capture.WaveFormat.Channels) { Gain = 0.00001, Frequency = 1 }.ToWaveProvider());
            silentPlayback = playback;
        }
        catch { playback?.Dispose(); writer.Dispose(); capture.Dispose(); throw; }
        capture.DataAvailable += (_, e) =>
        {
            try { lock (gate) { if (!paused) { writer.Write(e.Buffer, 0, e.BytesRecorded); Interlocked.Add(ref bytesWritten, e.BytesRecorded); } } }
            catch (Exception ex) { writeError = ex; try { Stop(); } catch { } }
        };
        capture.RecordingStopped += (_, e) =>
        {
            Exception? error = writeError ?? e.Exception;
            try { silentPlayback.Stop(); silentPlayback.Dispose(); } catch (Exception ex) { error ??= ex; }
            try { writer.Dispose(); } catch (Exception ex) { error ??= ex; }
            try { capture.Dispose(); } catch (Exception ex) { error ??= ex; }
            if (error is null) completion.TrySetResult(BytesWritten);
            else completion.TrySetException(error);
        };
    }

    public void Start()
    {
        try { silentPlayback.Play(); capture.StartRecording(); }
        catch { silentPlayback.Dispose(); writer.Dispose(); capture.Dispose(); throw; }
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref stopRequested, 1) != 0) return;
        try { capture.StopRecording(); }
        catch { Interlocked.Exchange(ref stopRequested, 0); throw; }
    }
}
