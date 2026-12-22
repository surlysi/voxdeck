using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace Mixer;

/// <summary>Name is Windows' full name; Label puts the distinctive part first so it survives a narrow menu.</summary>
public sealed record DeviceItem(string? Id, string Name)
{
    public string Label
    {
        get
        {
            bool loop = Id?.StartsWith(Engine.LoopPrefix) == true;
            int p = Name.IndexOf('(');
            string text = p > 0 && Name.EndsWith(')') ? $"{Name[(p + 1)..^1]} ({Name[..p].Trim()})" : Name;
            return loop ? "\u266A " + text : text;
        }
    }
    public string Tip => Id?.StartsWith(Engine.LoopPrefix) == true ? "Everything playing on " + Name : Name;
}

/// <summary>Notes when Windows adds, removes or changes an audio device, because listing them is slow.</summary>
sealed class DeviceWatcher : IMMNotificationClient, IDisposable
{
    readonly MMDeviceEnumerator en = new();
    int changed;
    public DeviceWatcher() => en.RegisterEndpointNotificationCallback(this);
    public bool TakeChanged() => Interlocked.Exchange(ref changed, 0) == 1;
    public void OnDeviceStateChanged(string id, DeviceState state) => changed = 1;
    public void OnDeviceAdded(string id) => changed = 1;
    public void OnDeviceRemoved(string id) => changed = 1;
    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string id) { }
    public void OnPropertyValueChanged(string id, PropertyKey key) { }
    public void Dispose() { en.UnregisterEndpointNotificationCallback(this); en.Dispose(); }
}

/// <summary>Captures what another output device is playing.</summary>
sealed class LoopbackCapture(MMDevice d, int ms) : WasapiCapture(d, true, ms)
{
    protected override AudioClientStreamFlags GetAudioClientStreamFlags() =>
        AudioClientStreamFlags.Loopback | base.GetAudioClientStreamFlags();
}

/// <summary>Writes a WAV on its own thread so disk stalls never reach the audio thread.</summary>
public sealed class Recorder
{
    readonly BlockingCollection<float[]> queue = new();
    readonly Task writer;
    public string FilePath { get; }

    public Recorder(string path, int rate)
    {
        FilePath = path;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var file = new WaveFileWriter(path, new WaveFormat(rate, 16, 2));
        writer = Task.Factory.StartNew(() =>
        {
            using (file)
                foreach (var block in queue.GetConsumingEnumerable()) file.WriteSamples(block, 0, block.Length);
        }, TaskCreationOptions.LongRunning);
    }
    public void Add(float[] x, int frames) => queue.Add(x.AsSpan(0, frames * 2).ToArray());
    public void Finish() { queue.CompleteAdding(); writer.Wait(); }
}

public sealed class Engine : IDisposable
{
    public const string LoopPrefix = "out:";
    public Config Config { get; }
    readonly object sync = new();
    readonly Thread clock;
    volatile bool running = true;
    volatile bool anySolo;
    public EchoTap Echo { get; } = new();

    public Engine(Config config)
    {
        Config = config;
        clock = new Thread(ClockLoop) { IsBackground = true, Priority = ThreadPriority.Highest, Name = "Mixer clock" };
        clock.Start();
    }

    // ---- devices -------------------------------------------------------------------------

    public static (List<DeviceItem> Inputs, List<DeviceItem> Outputs) ListDevices()
    {
        List<DeviceItem> ins = [new(null, "None")], outs = [new(null, "None")];
        using var en = new MMDeviceEnumerator();
        foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)) using (d) ins.Add(new(d.ID, d.FriendlyName));
        foreach (var d in en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            using (d) { string n = d.FriendlyName; ins.Add(new(LoopPrefix + d.ID, n)); outs.Add(new(d.ID, n)); }
        return (ins, outs);
    }

    public static string? DefaultDevice(DataFlow flow)
    {
        using var en = new MMDeviceEnumerator();
        if (!en.HasDefaultAudioEndpoint(flow, Role.Multimedia)) return null;
        using var d = en.GetDefaultAudioEndpoint(flow, Role.Multimedia);
        return d.ID;
    }

    /// <summary>Starts, stops or retries devices until they match the settings. Call off the UI thread.</summary>
    public void Sync()
    {
        lock (sync)
        {
            if (!running) return;
            UpdateRoutes();
            foreach (var s in Config.Strips) Apply(s, StartStrip, StopStrip);
            bool wanted = Config.Strips.Any(s => s.P.Echo.Value > 0 && s.DeviceId != null);
            Echo.DeviceId = wanted ? Config.EchoDeviceId ?? DefaultDevice(DataFlow.Render) : null;
            Apply(Echo, StartEcho, StopEcho);
            foreach (var b in Config.Buses) Apply(b, StartBus, StopBus);
        }
    }

    void Apply<T>(T c, Action<T, MMDevice> start, Action<T> stop) where T : Channel
    {
        string? key = string.IsNullOrEmpty(c.DeviceId) ? null : $"{c.DeviceId}|{Config.BufferMs}";
        if (key == c.RunningKey && !c.Failed) return;
        stop(c);
        c.Failed = false; c.RunningKey = key;
        if (key == null) { c.Status = ""; return; }
        try
        {
            using var en = new MMDeviceEnumerator();
            string id = c.DeviceId!;
            start(c, en.GetDevice(id.StartsWith(LoopPrefix) ? id[LoopPrefix.Length..] : id));
            c.Status = "";
        }
        catch (Exception e)
        {
            stop(c);
            c.Failed = true;
            c.Status = (uint)e.HResult switch
            {
                0x8889000A => "In use by another app",
                0x80070005 => "Blocked by Windows privacy settings",
                0x88890004 or 0x80070490 => "Disconnected",
                _ => "Can't open device"
            };
        }
    }

    void StartStrip(Strip s, MMDevice dev)
    {
        WasapiCapture cap = s.DeviceId!.StartsWith(LoopPrefix) ? new LoopbackCapture(dev, 20) : new WasapiCapture(dev, true, 20);
        s.Capture = cap;
        float[] tmp = new float[8192];
        bool raised = false;
        cap.DataAvailable += (_, e) =>
        {
            if (!raised) { raised = true; Thread.CurrentThread.Priority = ThreadPriority.Highest; }
            var f = cap.WaveFormat;
            int frames = e.BytesRecorded / f.BlockAlign;
            if (frames == 0) return;
            if (tmp.Length < frames * 2) tmp = new float[frames * 2];
            ToStereo(e.Buffer, frames, f, tmp);
            Feed(s, tmp, frames, f.SampleRate);
        };
        cap.RecordingStopped += (_, e) => { if (e.Exception != null && s.Capture == cap) { s.Failed = true; s.Status = "Disconnected"; } };
        cap.StartRecording();
    }

    void StartEcho(EchoTap t, MMDevice dev)
    {
        var cap = new LoopbackCapture(dev, 20);
        t.Capture = cap;
        float[] tmp = new float[8192];
        cap.DataAvailable += (_, e) =>
        {
            var f = cap.WaveFormat; int frames = e.BytesRecorded / f.BlockAlign;
            if (frames == 0) return;
            if (tmp.Length < frames * 2) tmp = new float[frames * 2];
            ToStereo(e.Buffer, frames, f, tmp);
            foreach (var s in Config.Strips) if (s.P.Echo.Value > 0) s.Dsp.EchoFeed.Write(tmp, frames, f.SampleRate);
        };
        cap.RecordingStopped += (_, e) => { if (e.Exception != null && t.Capture == cap) t.Failed = true; };
        cap.StartRecording();
    }
    static void StopEcho(EchoTap t) { var c = t.Capture; t.Capture = null; c?.Dispose(); }

    static void StopStrip(Strip s) { var c = s.Capture; s.Capture = null; c?.Dispose(); }

    void StartBus(Bus b, MMDevice dev)
    {
        int rate = dev.AudioClient.MixFormat.SampleRate;
        var o = new WasapiOut(dev, AudioClientShareMode.Shared, true, Math.Max(20, Config.BufferMs));
        o.PlaybackStopped += (_, e) => { if (e.Exception != null && b.Output == o) { b.Failed = true; b.Status = "Disconnected"; } };
        if (b.Rate != rate) StopRecording(b); // a WAV has one sample rate
        lock (b.Gate) { b.Output = o; b.Rate = rate; }
        o.Init(new BusProvider(this, b, rate));
        o.Play();
    }

    static void StopBus(Bus b)
    {
        var o = b.Output;
        o?.Dispose();
        lock (b.Gate) { b.Output = null; b.ClockFrames = -1; }
    }

    static void ToStereo(byte[] src, int frames, WaveFormat f, float[] dst)
    {
        int ch = f.Channels, bytes = f.BitsPerSample / 8;
        bool isFloat = f.Encoding == WaveFormatEncoding.IeeeFloat;
        float At(int i) => isFloat ? BitConverter.ToSingle(src, i) : bytes switch
        {
            2 => BitConverter.ToInt16(src, i) / 32768f,
            3 => ((src[i] << 8 | src[i + 1] << 16 | src[i + 2] << 24) >> 8) / 8388608f,
            _ => BitConverter.ToInt32(src, i) / 2147483648f
        };
        for (int n = 0; n < frames; n++)
        {
            int p = n * f.BlockAlign;
            float l = At(p), r = ch > 1 ? At(p + bytes) : l;
            if (ch >= 6) // FL FR FC LFE then left/right pairs
            {
                float c = At(p + 2 * bytes) * 0.707f;
                l += c; r += c;
                for (int k = 4; k + 1 < ch; k += 2) { l += At(p + k * bytes) * 0.707f; r += At(p + (k + 1) * bytes) * 0.707f; }
            }
            dst[2 * n] = l; dst[2 * n + 1] = r;
        }
    }

    // ---- mixing --------------------------------------------------------------------------

    internal void Feed(Strip s, float[] x, int frames, int rate)
    {
        s.Dsp.Process(x, frames, rate, s, !anySolo || s.Solo);
        s.Meter(x, frames);
        s.Rate = rate;
        lock (s.TapLock) s.Tap?.Add(x, frames);
        foreach (var r in s.Routes) r.Write(x, frames, rate);
    }

    internal void Render(Bus b, float[] x, int frames, int rate)
    {
        lock (b.Gate)
        {
            Array.Clear(x, 0, frames * 2);
            int k = Config.Buses.IndexOf(b);
            foreach (var s in Config.Strips)
            {
                var send = s.Sends[k];
                s.Routes[k].MixInto(x, frames, rate, Config.BufferMs, send.On && !send.Blocked);
            }
            b.Dsp.Process(x, frames, rate, b);
            b.Meter(x, frames);
            b.Recorder?.Add(x, frames);
        }
    }

    /// <summary>Drives outputs with no device, so they still meter and record.</summary>
    void ClockLoop()
    {
        var sw = Stopwatch.StartNew();
        var x = new float[960];
        while (running)
        {
            Thread.Sleep(5);
            foreach (var b in Config.Buses)
            {
                lock (b.Gate)
                {
                    if (b.Output != null) continue;
                    long due = sw.ElapsedTicks * b.Rate / Stopwatch.Frequency;
                    if (b.ClockFrames < 0 || due - b.ClockFrames > b.Rate / 4) b.ClockFrames = due;
                    while (due - b.ClockFrames >= 480) { Render(b, x, 480, b.Rate); b.ClockFrames += 480; }
                }
            }
        }
    }

    /// <summary>Refreshes solo state and holds off any send that would create a feedback loop.</summary>
    public void UpdateRoutes()
    {
        anySolo = Config.Strips.Any(s => s.Solo);
        var edges = new List<(string From, string To)>();
        bool Reaches(string a, string z, HashSet<string> seen) =>
            a == z || seen.Add(a) && edges.Any(e => e.From == a && Reaches(e.To, z, seen));
        foreach (var s in Config.Strips)
            for (int k = 0; k < Config.Buses.Count; k++)
            {
                string? from = Node(s), to = Node(Config.Buses[k]);
                bool loop = from != null && to != null && Reaches(to, from, []);
                s.Sends[k].Blocked = loop;
                if (!loop && s.Sends[k].On && from != null && to != null) edges.Add((from, to));
            }
    }

    // Both ends of a virtual cable count as one device: what goes in one side comes out of the other.
    static string? Node(Channel c)
    {
        if (string.IsNullOrEmpty(c.DeviceId)) return null;
        string n = c.DeviceName ?? "";
        int p = n.LastIndexOf('(');
        if (n.Contains("VB-Audio") && p >= 0) return n[p..];
        return c.DeviceId.StartsWith(LoopPrefix) ? c.DeviceId[LoopPrefix.Length..] : c.DeviceId;
    }

    // ---- recording -----------------------------------------------------------------------

    /// <summary>Records just this input, after all processing.</summary>
    public static void StartTap(Strip s, string path) { lock (s.TapLock) s.Tap ??= new Recorder(path, s.Rate); }
    public static string? StopTap(Strip s)
    {
        Recorder? r;
        lock (s.TapLock) { r = s.Tap; s.Tap = null; }
        r?.Finish();
        return r?.FilePath;
    }

    public static string RecordingFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyMusic), "VoxDeck Recordings");

    public void StartRecording(Bus b, string? path = null)
    {
        path ??= Path.Combine(RecordingFolder, $"{b.Name} {DateTime.Now:yyyy-MM-dd HH-mm-ss}.wav");
        lock (b.Gate) b.Recorder ??= new Recorder(path, b.Rate);
        b.Recording = true;
    }

    public string? StopRecording(Bus b)
    {
        Recorder? r;
        lock (b.Gate) { r = b.Recorder; b.Recorder = null; }
        r?.Finish();
        b.Recording = false;
        return r?.FilePath;
    }

    public void Dispose()
    {
        lock (sync)
        {
            running = false;
            foreach (var s in Config.Strips) StopStrip(s);
            StopEcho(Echo);
            foreach (var b in Config.Buses) { StopBus(b); StopRecording(b); }
        }
        clock.Join(500);
    }

    sealed class BusProvider(Engine e, Bus b, int rate) : IWaveProvider
    {
        float[] x = new float[8192];
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(rate, 2);
        public int Read(byte[] buffer, int offset, int count)
        {
            int frames = count / 8;
            if (x.Length < frames * 2) x = new float[frames * 2];
            e.Render(b, x, frames, rate);
            Buffer.BlockCopy(x, 0, buffer, offset, frames * 8);
            return frames * 8;
        }
    }
}
