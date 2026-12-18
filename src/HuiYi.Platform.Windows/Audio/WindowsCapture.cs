using HuiYi.Localization;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace HuiYi.Audio;

/// NAudio <see cref="WaveFormat"/> conversion helpers for Windows capture and decoding.
public static class WaveFormatExtensions
{
    public static float[] ToMonoFloat(this WaveFormat format, byte[] buffer, int bytes) =>
        Resampler.ToMonoFloat(buffer.AsSpan(0, bytes), format.Channels, format.BitsPerSample, IsFloat(format));

    public static bool IsFloat(WaveFormat format) =>
        format.Encoding == WaveFormatEncoding.IeeeFloat
        || (format is WaveFormatExtensible { SubFormat: var sf } && sf == NAudio.MediaFoundation.AudioSubtypes.MFAudioFormat_Float);
}

/// What the PC plays: WASAPI loopback on the default output device. Follows the default device
/// when it changes by restarting. Windows ends a capture only when its device goes away: when
/// headphones merely become the default, the old capture runs on in silence, so the default is
/// also looked up every second and a half.
public sealed class LoopbackSource : IAudioSource
{
    public event Action<float[]>? Samples;
    public event Action<string>? Failed;
    private const int MaxQuietFailures = 4;
    private readonly object gate = new();
    private WasapiLoopbackCapture? capture;
    private string? deviceId;
    private Timer? watch;
    private int failures;
    private volatile bool running;

    public void Start()
    {
        lock (gate)
        {
            running = true;
            failures = 0;
            if (!Open()) failures = MaxQuietFailures + 1; // already reported
            watch = new Timer(_ => FollowDefault(), null, 1500, 1500);
        }
    }

    /// Under the gate.
    private bool Open(bool quiet = false)
    {
        WasapiLoopbackCapture? opened = null;
        try
        {
            using var devices = new MMDeviceEnumerator();
            var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            var mine = opened = new WasapiLoopbackCapture(device);
            var format = mine.WaveFormat;
            var resampler = new Resampler(format.SampleRate);
            Log.Debug($"loopback: {format.SampleRate} Hz {format.Channels} ch {format.Encoding} on {device.FriendlyName}");
            mine.DataAvailable += (_, e) =>
            {
                if (e.BytesRecorded == 0 || !ReferenceEquals(capture, mine)) return;
                Samples?.Invoke(resampler.Process(format.ToMonoFloat(e.Buffer, e.BytesRecorded)));
            };
            mine.RecordingStopped += (_, e) =>
            {
                if (e.Exception != null) Log.Debug($"loopback: stopped {e.Exception.Message}");
                // The device went away or failed: the next look opens the default one. A capture
                // already replaced has nothing more to say.
                if (ReferenceEquals(capture, mine)) deviceId = null;
            };
            capture = mine;
            deviceId = device.ID;
            mine.StartRecording();
            failures = 0;
            return true;
        }
        catch (Exception e)
        {
            Log.Debug($"loopback: start failed {e.Message}");
            capture = null;
            deviceId = null;
            try { opened?.Dispose(); } catch { }
            if (!quiet) Failed?.Invoke(L.T("无法采集系统声音：") + e.Message);
            return false;
        }
    }

    private void FollowDefault()
    {
        // A look still busy opening a device is enough; don't queue up behind it.
        if (!Monitor.TryEnter(gate)) return;
        WasapiLoopbackCapture? old;
        try
        {
            if (!running) return;
            string? now = null;
            try
            {
                using var devices = new MMDeviceEnumerator();
                if (devices.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia))
                {
                    using var device = devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                    now = device.ID;
                }
            }
            catch (Exception e) { Log.Debug($"loopback: no default device ({e.GetType().Name})"); }
            if (now == null || now == deviceId) return;
            if (deviceId != null) Log.Debug("loopback: the default output changed, following it");
            old = capture;
            capture = null;
            // A device just plugged in can refuse for a moment: say so only if it keeps failing.
            if (!Open(quiet: failures != MaxQuietFailures)) failures++;
        }
        finally { Monitor.Exit(gate); }
        Close(old);
    }

    /// Outside the gate: disposing waits for the capture thread.
    private static void Close(WasapiLoopbackCapture? capture)
    {
        try { capture?.Dispose(); } catch { }
    }

    public void Stop()
    {
        WasapiLoopbackCapture? old;
        lock (gate)
        {
            running = false;
            watch?.Dispose();
            watch = null;
            old = capture;
            capture = null;
            deviceId = null;
        }
        Close(old);
    }

    public void Dispose() => Stop();
}

/// The microphone (default capture device, or one chosen by endpoint id). The device is picked
/// again whenever capture drops (a USB conference mic unplugged and back), like LoopbackSource.
public sealed class MicSource : IAudioSource
{
    public event Action<float[]>? Samples;
    public event Action<string>? Failed;
    private readonly Func<string?> pick;
    private WasapiCapture? capture;
    private volatile bool running;

    public MicSource(string? deviceId = null) : this(() => deviceId) { }
    public MicSource(Func<string?> pick) => this.pick = pick;

    public void Start()
    {
        running = true;
        Open();
    }

    private void Open()
    {
        try
        {
            var en = new MMDeviceEnumerator();
            var id = pick();
            var device = (id == null ? null
                : en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).FirstOrDefault(d => d.ID == id))
                ?? en.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
            capture = new WasapiCapture(device, true, 20);
            var format = capture.WaveFormat;
            var resampler = new Resampler(format.SampleRate);
            Log.Debug($"mic: {format.SampleRate} Hz {format.Channels} ch on {device.FriendlyName}");
            capture.DataAvailable += (_, e) =>
            {
                if (e.BytesRecorded == 0) return;
                Samples?.Invoke(resampler.Process(format.ToMonoFloat(e.Buffer, e.BytesRecorded)));
            };
            capture.RecordingStopped += (_, e) =>
            {
                if (e.Exception != null) Log.Debug($"mic: stopped {e.Exception.Message}");
                if (running) Task.Delay(1000).ContinueWith(_ => { if (running) Reopen(); });
            };
            capture.StartRecording();
        }
        catch (Exception e)
        {
            Log.Debug($"mic: start failed {e.Message}");
            Failed?.Invoke(L.T("无法打开麦克风：") + e.Message);
        }
    }

    private void Reopen()
    {
        try { capture?.Dispose(); } catch { }
        Open();
    }

    public void Stop()
    {
        running = false;
        try { capture?.StopRecording(); } catch { }
    }

    public void Dispose()
    {
        Stop();
        capture?.Dispose();
    }
}

/// An audio file played through the pipeline at real speed (tests and the self-check), or as fast
/// as possible.
public sealed class FileSource(string path, bool realTime = true) : IFiniteAudioSource
{
    public bool CanWait => !realTime;
    public event Action<float[]>? Samples;
    public event Action<string>? Failed;
    public event Action? Finished;
    private CancellationTokenSource? cts;
    internal Func<WaveStream>? OpenReader { get; init; }
    internal bool DetectDecoderFailure { get; init; }
    internal bool DecoderFailed { get; private set; }
    internal bool AudioSubmitted { get; private set; }
    internal Task Completion { get; private set; } = Task.CompletedTask;

    public void Start()
    {
        cts = new CancellationTokenSource();
        var token = cts.Token;
        Completion = Task.Run(async () =>
        {
            try
            {
                using var reader = Decode(() => OpenReader?.Invoke() ?? new MediaFoundationReader(path));
                var format = reader.WaveFormat;
                var resampler = new Resampler(format.SampleRate);
                var chunk = new byte[format.AverageBytesPerSecond / 10 / format.BlockAlign * format.BlockAlign];
                int n;
                var clock = System.Diagnostics.Stopwatch.StartNew();
                double fed = 0;
                while (!token.IsCancellationRequested && (n = Decode(() => reader.Read(chunk, 0, chunk.Length))) > 0)
                {
                    var mono = Decode(() => format.ToMonoFloat(chunk, n));
                    var output = resampler.Process(mono);
                    if (output.Length > 0 && Samples is { } submit)
                    {
                        AudioSubmitted = true;
                        submit(output);
                    }
                    fed += (double)mono.Length / format.SampleRate;
                    if (realTime)
                    {
                        var ahead = fed - clock.Elapsed.TotalSeconds;
                        if (ahead > 0) await Task.Delay(TimeSpan.FromSeconds(ahead), token);
                    }
                }
                if (!AudioSubmitted && DetectDecoderFailure && !token.IsCancellationRequested)
                {
                    DecoderFailed = true;
                    throw new InvalidDataException(L.T("文件没有可识别的音轨"));
                }
                // A little silence so the last sentence ends.
                for (var i = 0; i < 20 && !token.IsCancellationRequested; i++)
                {
                    Samples?.Invoke(new float[1600]);
                    if (realTime) await Task.Delay(100, token);
                }
                Finished?.Invoke();
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                Failed?.Invoke(e.Message);
            }
        });
    }

    private T Decode<T>(Func<T> action)
    {
        try { return action(); }
        catch (Exception error) when (DetectDecoderFailure && HuiYi.Speech.WindowsMediaImport.IsDecoderError(error))
        {
            DecoderFailed = true;
            throw;
        }
    }

    public void Stop() => cts?.Cancel();
    public void Dispose() => Stop();
}
