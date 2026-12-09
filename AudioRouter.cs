using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace DualAudio;

/// <summary>
/// Captures everything playing on a source device (WASAPI loopback) and plays a
/// copy on each target device, with its own delay and volume, like a macOS
/// Multi-Output Device.
/// </summary>
public sealed class AudioRouter : IDisposable
{
    WasapiLoopbackCapture capture;
    WasapiOut keepAlive;
    readonly List<OutputSink> sinks = new();

    /// <summary>Raised on a background thread when something fails. isSource is true when the source itself failed, which stops all mirroring.</summary>
    public event Action<string, bool> Problem;

    public bool Running { get; private set; }

    public void Start(MMDevice source, IEnumerable<(MMDevice device, SinkSettings settings)> targets)
    {
        if (Running) throw new InvalidOperationException("Already running.");
        try
        {
            capture = new WasapiLoopbackCapture(source);
            var bufferFormat = PlainFormat(capture.WaveFormat);

            foreach (var (device, settings) in targets)
            {
                var sink = new OutputSink(device, settings, bufferFormat);
                sink.Failed += msg => Problem?.Invoke($"{settings.Name} stopped: {msg}", false);
                sinks.Add(sink);
            }
            if (sinks.Count == 0) throw new InvalidOperationException("Select at least one output to mirror to.");

            // Loopback capture gets no packets while nothing is playing, so the delay
            // buffers would drain and the sync would be lost. Playing silence on the
            // source keeps the packets coming.
            try
            {
                keepAlive = new WasapiOut(source, AudioClientShareMode.Shared, true, 100);
                keepAlive.Init(new SilenceProvider(source.AudioClient.MixFormat));
                keepAlive.Play();
            }
            catch { keepAlive?.Dispose(); keepAlive = null; }

            var feedList = sinks.ToArray();
            capture.DataAvailable += (_, e) =>
            {
                if (e.BytesRecorded == 0) return;
                foreach (var s in feedList) s.Feed(e.Buffer, e.BytesRecorded);
            };
            capture.RecordingStopped += (_, e) =>
            {
                if (e.Exception != null) Problem?.Invoke("Source device stopped: " + e.Exception.Message, true);
            };

            foreach (var s in sinks) s.Play();
            capture.StartRecording();
            Running = true;
        }
        catch
        {
            Stop();
            throw;
        }
    }

    public void Stop()
    {
        Running = false;
        try { capture?.StopRecording(); } catch { }
        capture?.Dispose(); capture = null;
        try { keepAlive?.Stop(); } catch { }
        keepAlive?.Dispose(); keepAlive = null;
        foreach (var s in sinks) s.Dispose();
        sinks.Clear();
    }

    public void Dispose() => Stop();

    static readonly Guid IeeeFloatSubtype = new("00000003-0000-0010-8000-00aa00389b71");

    /// <summary>Turns the capture's WAVEFORMATEXTENSIBLE into a plain format that sample providers accept.</summary>
    static WaveFormat PlainFormat(WaveFormat f)
    {
        bool isFloat = f.Encoding == WaveFormatEncoding.IeeeFloat ||
                       (f is WaveFormatExtensible ext && ext.SubFormat == IeeeFloatSubtype);
        return isFloat
            ? WaveFormat.CreateIeeeFloatWaveFormat(f.SampleRate, f.Channels)
            : new WaveFormat(f.SampleRate, f.BitsPerSample, f.Channels);
    }
}

/// <summary>One mirrored output: a delay buffer feeding a WASAPI output.</summary>
sealed class OutputSink : IDisposable
{
    const int MinDelayMs = 30;      // smaller and the buffer underruns (crackles)
    const double DriftWindowMs = 15; // correct when the average buffer is off by more than this

    readonly SinkSettings settings;
    readonly BufferedWaveProvider buffer;
    readonly VolumeSampleProvider volume;
    readonly WasapiOut output;
    readonly double bytesPerMs;
    readonly int blockAlign;
    readonly byte[] scratch = new byte[1 << 16];
    double avgBufferedMs = -1;
    volatile bool dead;

    public event Action<string> Failed;

    public OutputSink(MMDevice device, SinkSettings settings, WaveFormat bufferFormat)
    {
        this.settings = settings;
        bytesPerMs = bufferFormat.AverageBytesPerSecond / 1000.0;
        blockAlign = bufferFormat.BlockAlign;

        buffer = new BufferedWaveProvider(bufferFormat)
        {
            BufferDuration = TimeSpan.FromSeconds(3),
            DiscardOnBufferOverflow = true,
            ReadFully = true, // gives silence instead of stopping when it runs out
        };

        ISampleProvider chain = buffer.ToSampleProvider();
        var mix = device.AudioClient.MixFormat;
        if (mix.Channels != chain.WaveFormat.Channels) chain = new ChannelMatcher(chain, mix.Channels);
        if (mix.SampleRate != chain.WaveFormat.SampleRate) chain = new WdlResamplingSampleProvider(chain, mix.SampleRate);
        volume = new VolumeSampleProvider(chain) { Volume = settings.Volume };

        output = new WasapiOut(device, AudioClientShareMode.Shared, true, 40);
        output.Init(volume);
        output.PlaybackStopped += (_, e) =>
        {
            if (e.Exception != null) { dead = true; Failed?.Invoke(e.Exception.Message); }
        };

        Pad(TargetMs);
    }

    int TargetMs => Math.Max(settings.DelayMs, MinDelayMs);

    public void Play() => output.Play();

    public void Feed(byte[] data, int count)
    {
        if (dead) return;
        buffer.AddSamples(data, 0, count);
        volume.Volume = settings.Volume;

        // Keep the buffer at the target delay. This follows slider changes and
        // also corrects clock drift between the two devices over long sessions.
        double now = buffer.BufferedBytes / bytesPerMs;
        avgBufferedMs = avgBufferedMs < 0 ? now : avgBufferedMs * 0.9 + now * 0.1;
        double error = avgBufferedMs - TargetMs;
        if (Math.Abs(error) > DriftWindowMs)
        {
            if (error > 0) Drop(error); else Pad(-error);
            avgBufferedMs = TargetMs;
        }
    }

    void Pad(double ms)
    {
        int bytes = Align(ms * bytesPerMs);
        while (bytes > 0)
        {
            int n = Math.Min(bytes, scratch.Length - scratch.Length % blockAlign);
            Array.Clear(scratch, 0, n);
            buffer.AddSamples(scratch, 0, n);
            bytes -= n;
        }
    }

    void Drop(double ms)
    {
        int bytes = Math.Min(Align(ms * bytesPerMs), buffer.BufferedBytes - buffer.BufferedBytes % blockAlign);
        while (bytes > 0)
        {
            int n = buffer.Read(scratch, 0, Math.Min(bytes, scratch.Length - scratch.Length % blockAlign));
            if (n <= 0) break;
            bytes -= n;
        }
    }

    int Align(double bytes) => (int)bytes / blockAlign * blockAlign;

    public void Dispose()
    {
        dead = true;
        try { output.Stop(); } catch { }
        output.Dispose();
    }
}

/// <summary>Converts between channel counts (for example 8-channel HDMI to stereo Bluetooth, or stereo to mono).</summary>
sealed class ChannelMatcher : ISampleProvider
{
    readonly ISampleProvider source;
    readonly int inCh, outCh;
    float[] temp = Array.Empty<float>();

    public ChannelMatcher(ISampleProvider source, int outChannels)
    {
        this.source = source;
        inCh = source.WaveFormat.Channels;
        outCh = outChannels;
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, outCh);
    }

    public WaveFormat WaveFormat { get; }

    public int Read(float[] buf, int offset, int count)
    {
        int frames = count / outCh;
        int need = frames * inCh;
        if (temp.Length < need) temp = new float[need];
        int got = source.Read(temp, 0, need) / inCh;

        for (int f = 0; f < got; f++)
        {
            int i = f * inCh, o = offset + f * outCh;
            if (outCh == 1)
                buf[o] = inCh >= 2 ? (temp[i] + temp[i + 1]) * 0.5f : temp[i];
            else
                for (int c = 0; c < outCh; c++) buf[o + c] = temp[i + (c < inCh ? c : c % inCh)];
        }
        return got * outCh;
    }
}
