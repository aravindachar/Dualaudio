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
    /// <summary>After this long with nothing playing, all streams pause so the PC can sleep and headsets can power off.</summary>
    static readonly TimeSpan IdleAfter = TimeSpan.FromSeconds(90);

    WasapiLoopbackCapture capture;
    WasapiOut keepAlive;
    System.Threading.Timer idleTimer;
    readonly List<OutputSink> sinks = new();
    readonly object idleLock = new();
    long lastSoundTick;
    bool idle;

    /// <summary>Raised on a background thread when something fails. isSource is true when the source itself failed, which stops all mirroring.</summary>
    public event Action<string, bool> Problem;

    public bool Running { get; private set; }

    /// <summary>Outputs that could not be opened by the last Start, with the reason. The others still play.</summary>
    public IReadOnlyList<string> FailedOutputs { get; private set; } = Array.Empty<string>();

    public void Start(MMDevice source, IEnumerable<(MMDevice device, SinkSettings settings)> targets)
    {
        if (Running) throw new InvalidOperationException("Already running.");
        var failed = new List<string>();
        try
        {
            capture = new WasapiLoopbackCapture(source);
            var bufferFormat = PlainFormat(capture.WaveFormat);

            // One output that can't open (busy, exclusive mode, odd format) must not stop the others.
            foreach (var (device, settings) in targets)
            {
                try
                {
                    var sink = new OutputSink(device, settings, bufferFormat);
                    sink.Failed += msg => Problem?.Invoke($"{settings.Name} stopped: {msg}", false);
                    sinks.Add(sink);
                }
                catch (Exception ex)
                {
                    failed.Add($"{settings.Name}: {ex.Message}");
                }
            }
            FailedOutputs = failed;
            if (sinks.Count == 0)
                throw new InvalidOperationException(failed.Count > 0
                    ? "No output could be opened. " + string.Join("; ", failed)
                    : "Select at least one output to mirror to.");

            // Loopback capture gets no packets while nothing is playing, so the delay
            // buffers would drain and the sync would be lost. Playing silence on the
            // source keeps the packets coming.
            try
            {
                WaveFormat mix;
                using (var client = source.AudioClient) mix = client.MixFormat;
                keepAlive = new WasapiOut(source, AudioClientShareMode.Shared, true, 100);
                keepAlive.Init(new SilenceProvider(mix));
                keepAlive.Play();
            }
            catch { keepAlive?.Dispose(); keepAlive = null; }

            var feedList = sinks.ToArray();
            lastSoundTick = Environment.TickCount64;
            idle = false;
            capture.DataAvailable += (_, e) =>
            {
                if (e.BytesRecorded == 0) return;
                bool sound = HasSound(e.Buffer, e.BytesRecorded);
                lock (idleLock)
                {
                    if (idle)
                    {
                        if (!sound) return;
                        WakeUp(feedList);
                    }
                    if (sound) lastSoundTick = Environment.TickCount64;
                }
                foreach (var s in feedList) s.Feed(e.Buffer, e.BytesRecorded);
            };
            capture.RecordingStopped += (_, e) =>
            {
                if (e.Exception != null) Problem?.Invoke("Source device stopped: " + e.Exception.Message, true);
            };

            foreach (var s in sinks) s.Play();
            capture.StartRecording();
            idleTimer = new System.Threading.Timer(_ => CheckIdle(feedList), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
            Running = true;
        }
        catch
        {
            Stop();
            throw;
        }
    }

    void CheckIdle(OutputSink[] feedList)
    {
        lock (idleLock)
        {
            if (idle || Environment.TickCount64 - lastSoundTick < IdleAfter.TotalMilliseconds) return;
            idle = true;
            try { keepAlive?.Pause(); } catch { }
            foreach (var s in feedList) s.Pause();
        }
    }

    // Called under idleLock when real sound arrives after a quiet spell.
    void WakeUp(OutputSink[] feedList)
    {
        idle = false;
        foreach (var s in feedList) s.Resume();
        try { keepAlive?.Play(); } catch { }
    }

    static bool HasSound(byte[] data, int count)
    {
        // Digital silence is all zero bytes; anything else counts as sound.
        for (int i = 0; i < count; i++) if (data[i] != 0) return true;
        return false;
    }

    public void Stop()
    {
        Running = false;
        idleTimer?.Dispose(); idleTimer = null;
        try { capture?.StopRecording(); } catch { }
        capture?.Dispose(); capture = null;
        try { keepAlive?.Stop(); } catch { }
        keepAlive?.Dispose(); keepAlive = null;
        lock (idleLock)
        {
            foreach (var s in sinks) s.Dispose();
            sinks.Clear();
        }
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
    public const int MinDelayMs = 30;  // smaller and the buffer underruns (crackles)
    const double DriftWindowMs = 15;   // correct slow drift when the average is off by more than this
    const double JumpMs = 60;          // a bigger difference is a slider change: fix it in one step
    const int FadeMs = 6;              // crossfade length for every correction, so it doesn't click

    readonly SinkSettings settings;
    readonly BufferedWaveProvider buffer;
    readonly SmoothCorrector corrector;
    readonly VolumeSampleProvider volume;
    readonly WasapiOut output;
    readonly double bytesPerMs, framesPerMs;
    readonly int blockAlign;
    double avgDelayMs = -1;
    volatile bool dead, paused;

    public event Action<string> Failed;

    public OutputSink(MMDevice device, SinkSettings settings, WaveFormat bufferFormat)
    {
        this.settings = settings;
        bytesPerMs = bufferFormat.AverageBytesPerSecond / 1000.0;
        framesPerMs = bufferFormat.SampleRate / 1000.0;
        blockAlign = bufferFormat.BlockAlign;

        buffer = new BufferedWaveProvider(bufferFormat)
        {
            BufferDuration = TimeSpan.FromSeconds(3),
            DiscardOnBufferOverflow = true,
            ReadFully = true, // gives silence instead of stopping when it runs out
        };

        corrector = new SmoothCorrector(buffer.ToSampleProvider(), FadeMs);
        ISampleProvider chain = corrector;
        WaveFormat mix;
        using (var client = device.AudioClient) mix = client.MixFormat;
        if (mix.Channels != chain.WaveFormat.Channels) chain = new ChannelMatcher(chain, mix.Channels);
        if (mix.SampleRate != chain.WaveFormat.SampleRate) chain = new WdlResamplingSampleProvider(chain, mix.SampleRate);
        volume = new VolumeSampleProvider(chain) { Volume = settings.Volume };

        try
        {
            output = new WasapiOut(device, AudioClientShareMode.Shared, true, 40);
            output.Init(volume);
        }
        catch
        {
            output?.Dispose(); // don't leave the device open when Init fails
            throw;
        }
        output.PlaybackStopped += (_, e) =>
        {
            if (e.Exception != null) { dead = true; Failed?.Invoke(e.Exception.Message); }
        };

        FillSilence(TargetMs);
    }

    int TargetMs => Math.Max(settings.DelayMs, MinDelayMs);

    public void Play() => output.Play();

    public void Pause()
    {
        if (dead) return;
        paused = true;
        try { output.Pause(); } catch { }
    }

    public void Resume()
    {
        if (dead || !paused) return;
        // Start clean at the target delay rather than from whatever was left in the buffer.
        buffer.ClearBuffer();
        corrector.Reset();
        FillSilence(TargetMs);
        avgDelayMs = -1;
        paused = false;
        try { output.Play(); } catch { }
    }

    public void Feed(byte[] data, int count)
    {
        if (dead || paused) return;
        buffer.AddSamples(data, 0, count);
        volume.Volume = settings.Volume;

        // Keep the delay at the target. The delay is what's in the buffer plus any
        // correction not yet played out. This follows slider changes and also corrects
        // clock drift between devices over long sessions.
        double now = buffer.BufferedBytes / bytesPerMs + corrector.PendingFrames / framesPerMs;
        double target = TargetMs;
        avgDelayMs = avgDelayMs < 0 ? now : avgDelayMs * 0.9 + now * 0.1;

        double error = Math.Abs(now - target) > JumpMs ? now - target : avgDelayMs - target;
        if (Math.Abs(error) > DriftWindowMs)
        {
            corrector.Request((int)Math.Round(-error * framesPerMs));
            avgDelayMs = target; // the request is now counted in PendingFrames, so the measurement agrees
        }
    }

    // Only used before playback starts, so it can write straight into the buffer.
    void FillSilence(double ms)
    {
        int bytes = (int)(ms * bytesPerMs) / blockAlign * blockAlign;
        if (bytes > 0) buffer.AddSamples(new byte[bytes], 0, bytes);
    }

    public void Dispose()
    {
        dead = true;
        try { output.Stop(); } catch { }
        output.Dispose();
    }
}

/// <summary>
/// Applies delay corrections on the playback side, each with a short crossfade so it doesn't click.
/// A positive request adds that many frames of delay (fade out, silence, fade in); a negative one
/// skips audio (the end of the current block crossfades into the audio after the skipped part).
/// </summary>
sealed class SmoothCorrector : ISampleProvider
{
    readonly ISampleProvider source;
    readonly int ch, fadeFrames;
    int requested;      // set by the capture thread, taken by the playback thread
    int silenceLeft;    // frames of inserted silence still to play
    int fadeInLeft;
    float[] scratch = Array.Empty<float>();

    public SmoothCorrector(ISampleProvider source, int fadeMs)
    {
        this.source = source;
        ch = source.WaveFormat.Channels;
        fadeFrames = Math.Max(1, source.WaveFormat.SampleRate * fadeMs / 1000);
    }

    public WaveFormat WaveFormat => source.WaveFormat;

    /// <summary>Delay change requested or still being played out, in frames (positive = more delay).</summary>
    public int PendingFrames => Volatile.Read(ref requested) + Volatile.Read(ref silenceLeft);

    public void Request(int frames) => Interlocked.Add(ref requested, frames);

    public void Reset()
    {
        Volatile.Write(ref requested, 0);
        Volatile.Write(ref silenceLeft, 0);
        fadeInLeft = 0;
    }

    public int Read(float[] buf, int offset, int count)
    {
        int frames = count / ch;
        int done = 0;

        int silence = Volatile.Read(ref silenceLeft);
        if (silence > 0)
        {
            int n = Math.Min(silence, frames);
            Array.Clear(buf, offset, n * ch);
            done = n;
            Volatile.Write(ref silenceLeft, silence - n);
            if (silence - n == 0) fadeInLeft = fadeFrames;
        }
        if (done == frames) return done * ch;

        int start = done;
        done += source.Read(buf, offset + done * ch, (frames - done) * ch) / ch;

        // Fade back in after inserted silence.
        for (int f = start; f < done && fadeInLeft > 0; f++, fadeInLeft--)
            Scale(buf, offset + f * ch, 1f - (float)fadeInLeft / fadeFrames);

        // Start a new correction at the end of this block, when there's room for the fade.
        if (Volatile.Read(ref silenceLeft) == 0 && fadeInLeft == 0 && done - start >= fadeFrames)
        {
            int req = Interlocked.Exchange(ref requested, 0);
            int fadeStart = offset + (done - fadeFrames) * ch;
            if (req > 0)
            {
                for (int k = 0; k < fadeFrames; k++)
                    Scale(buf, fadeStart + k * ch, 1f - (k + 1f) / fadeFrames);
                Volatile.Write(ref silenceLeft, req);
            }
            else if (req < 0)
            {
                Discard(-req);
                int need = fadeFrames * ch;
                if (scratch.Length < need) scratch = new float[need];
                source.Read(scratch, 0, need);
                for (int k = 0; k < fadeFrames; k++)
                {
                    float t = (k + 1f) / fadeFrames;
                    for (int c = 0; c < ch; c++)
                    {
                        int i = fadeStart + k * ch + c;
                        buf[i] = buf[i] * (1 - t) + scratch[k * ch + c] * t;
                    }
                }
            }
        }
        return done * ch;
    }

    void Discard(int frames)
    {
        int chunk = Math.Max(fadeFrames, 4096);
        if (scratch.Length < chunk * ch) scratch = new float[chunk * ch];
        while (frames > 0)
        {
            int n = Math.Min(frames, chunk);
            source.Read(scratch, 0, n * ch);
            frames -= n;
        }
    }

    void Scale(float[] buf, int i, float g)
    {
        for (int c = 0; c < ch; c++) buf[i + c] *= g;
    }
}

/// <summary>
/// Converts between channel counts. Surround to stereo is a proper downmix (centre and
/// surrounds folded into left/right, LFE left out), so dialogue on the centre channel isn't lost.
/// </summary>
sealed class ChannelMatcher : ISampleProvider
{
    const float Minus3dB = 0.7071f;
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
            if (outCh <= 2 && inCh > 2)
            {
                StereoDownmix(temp, i, out float l, out float r);
                if (outCh == 2) { buf[o] = l; buf[o + 1] = r; }
                else buf[o] = (l + r) * 0.5f;
            }
            else if (outCh == 1)
                buf[o] = inCh >= 2 ? (temp[i] + temp[i + 1]) * 0.5f : temp[i];
            else
                for (int c = 0; c < outCh; c++) buf[o + c] = temp[i + (c < inCh ? c : c % inCh)];
        }
        return got * outCh;
    }

    // Standard WAVEFORMATEXTENSIBLE channel order:
    // quad: FL FR BL BR | 5.1: FL FR C LFE (BL BR or SL SR) | 7.1: FL FR C LFE BL BR SL SR
    void StereoDownmix(float[] s, int i, out float l, out float r)
    {
        float fl = s[i], fr = s[i + 1];
        if (inCh == 3) { l = fl + Minus3dB * s[i + 2]; r = fr + Minus3dB * s[i + 2]; Normalize(ref l, ref r, 1 + Minus3dB); return; }
        if (inCh == 4) { l = fl + Minus3dB * s[i + 2]; r = fr + Minus3dB * s[i + 3]; Normalize(ref l, ref r, 1 + Minus3dB); return; }

        float c = s[i + 2];
        float sl = 0, sr = 0;
        int pairs = 0;
        for (int p = 4; p + 1 < inCh; p += 2) { sl += s[i + p]; sr += s[i + p + 1]; pairs++; }
        float surroundGain = pairs > 0 ? Minus3dB / pairs : 0;
        l = fl + Minus3dB * c + surroundGain * sl;
        r = fr + Minus3dB * c + surroundGain * sr;
        Normalize(ref l, ref r, 1 + Minus3dB);
    }

    // Scale down enough to keep dialogue at a normal level, and clamp the rare peaks
    // where every channel is loud at once instead of quieting the whole mix for them.
    static void Normalize(ref float l, ref float r, float total)
    {
        l = Math.Clamp(l / total, -1f, 1f);
        r = Math.Clamp(r / total, -1f, 1f);
    }
}
