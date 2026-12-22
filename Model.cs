using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Mixer;

public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Raise(string? name) => PropertyChanged?.Invoke(this, new(name));
    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        Raise(name);
    }
}

/// <summary>An on/off button sending one input to one output.</summary>
public sealed class Send : Observable
{
    bool on, blocked;
    public bool On { get => on; set => Set(ref on, value); }
    /// <summary>True when switching this on would feed an output back into itself.</summary>
    [JsonIgnore] public bool Blocked { get => blocked; set { Set(ref blocked, value); Raise(nameof(Tip)); } }
    [JsonIgnore] public string BusName { get; set; } = "";
    [JsonIgnore] public string Tip => Blocked
        ? $"Held off: sending this to {BusName} would loop the sound back into itself. Choose a different device."
        : $"Send this input to {BusName}";
}

public abstract class Channel : Observable
{
    string name = "", status = ""; string? deviceId, deviceName; double gain; bool mute, mono;
    public string Name { get => name; set => Set(ref name, value); }
    public string? DeviceId { get => deviceId; set => Set(ref deviceId, value); }
    public string? DeviceName { get => deviceName; set => Set(ref deviceName, value); }
    public double Gain { get => gain; set => Set(ref gain, value); }
    public bool Mute { get => mute; set => Set(ref mute, value); }
    public bool Mono { get => mono; set => Set(ref mono, value); }
    [JsonIgnore] public string Status { get => status; set => Set(ref status, value); }

    float peakL, peakR;
    internal volatile bool Failed;
    internal string? RunningKey;

    internal void Meter(float[] x, int frames)
    {
        float l = 0, r = 0;
        for (int i = 0; i < frames; i++)
        {
            l = Math.Max(l, Math.Abs(x[2 * i])); r = Math.Max(r, Math.Abs(x[2 * i + 1]));
        }
        if (l > peakL) peakL = l;
        if (r > peakR) peakR = r;
    }
    public (float L, float R) TakePeaks() { var p = (peakL, peakR); peakL = peakR = 0; return p; }
}

public sealed class Strip : Channel
{
    double pan; bool solo; string voiceName = Voice.Off;
    public Strip() { foreach (var p in P.All) p.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(Param.Value)) Raise(nameof(P)); }; }

    [JsonIgnore] public VoiceParams P { get; } = new();
    public Dictionary<string, double> Settings { get => P.Read(p => p.Value != p.Default); set => P.Apply(value, _ => true); }
    public double Pan { get => pan; set => Set(ref pan, value); }
    public bool Solo { get => solo; set => Set(ref solo, value); }
    public string VoiceName { get => voiceName; set { Set(ref voiceName, value); Raise(nameof(VoiceOn)); } }
    [JsonIgnore] public bool VoiceOn => voiceName != Voice.Off;
    public List<Send> Sends { get; set; } = [];

    internal readonly object TapLock = new();
    internal Recorder? Tap;
    internal volatile int Rate = 48000;
    internal readonly StripDsp Dsp = new();
    internal readonly Route[] Routes = Enumerable.Range(0, Config.BusCount).Select(_ => new Route()).ToArray();
    internal NAudio.Wave.IWaveIn? Capture;
}

/// <summary>A named mic setup. Devices, routing, echo cancel and the voice changer are left alone.</summary>
public sealed class Profile
{
    public string Name { get; set; } = "";
    public double Gain { get; set; }
    public bool Mono { get; set; } = true;
    public Dictionary<string, double> Settings { get; set; } = [];

    public void ApplyTo(Strip s) { s.P.Apply(Settings, p => p.InProfile); s.Gain = Gain; s.Mono = Mono; }
    public void ReadFrom(Strip s) { Settings = s.P.Read(p => p.InProfile && p.Value != p.Default); Gain = s.Gain; Mono = s.Mono; }
    public bool Matches(Strip s) => s.P.Matches(Settings, p => p.InProfile) && Math.Abs(Gain - s.Gain) < 0.001 && Mono == s.Mono;

    public static Dictionary<string, double> Studio => new()
    {
        ["Noise"] = 100, ["Room"] = 60, ["Pauses"] = 70, ["Rumble"] = 75, ["DeEss"] = 40, ["Warmth"] = 25, ["AutoLevel"] = 85,
        ["Low"] = 1.5, ["Mid"] = -1, ["High"] = 3, ["Comp"] = 24, ["Ratio"] = 4, ["Attack"] = 4, ["Release"] = 140, ["Makeup"] = 5
    };
    public static List<Profile> Defaults() =>
    [
        new() { Name = "Natural", Gain = 2, Settings = new() { ["Low"] = -3, ["Mid"] = 1, ["High"] = 2, ["Gate"] = 37, ["Comp"] = 15.8, ["Ratio"] = 2.8, ["Makeup"] = 4 } },
        new() { Name = "Podcast Studio", Settings = Studio },
        new() { Name = "Off", Settings = [] }
    ];
}

/// <summary>The output device whose sound the echo canceller listens for.</summary>
public sealed class EchoTap : Channel { internal NAudio.Wave.IWaveIn? Capture; }

public sealed class Bus : Channel
{
    bool recording;
    [JsonIgnore] public bool Recording { get => recording; set => Set(ref recording, value); }
    public string Hint { get; set; } = "";

    internal readonly BusDsp Dsp = new();
    internal readonly object Gate = new();
    internal NAudio.Wave.WasapiOut? Output;
    internal Recorder? Recorder;
    internal volatile int Rate = 48000;
    internal long ClockFrames;
}

public sealed class Config
{
    public const int BusCount = 4;
    public int BufferMs { get; set; } = 30;
    public List<Strip> Strips { get; set; } = [];
    public List<Bus> Buses { get; set; } = [];

    public List<Profile> Profiles { get; set; } = [];
    public string? ActiveProfile { get; set; }

    public List<Voice> CustomVoices { get; set; } = [];
    public bool Advanced { get; set; }
    /// <summary>Null follows the Windows default output.</summary>
    public string? EchoDeviceId { get; set; }

    // VOXDECK_SETTINGS lets tests run without touching the real settings
    static readonly string FilePath = Environment.GetEnvironmentVariable("VOXDECK_SETTINGS") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "VoxDeck", "settings.json");
    static readonly string LegacyPath = Path.Combine(AppContext.BaseDirectory, "mixer-settings.json");

    public static Config Default()
    {
        var c = new Config
        {
            Strips = [new() { Name = "Mic", Mono = true }, new() { Name = "Mic 2", Mono = true }, new() { Name = "Desktop" },
                      new() { Name = "Game" }, new() { Name = "Music" }],
            Buses = [new() { Name = "A1", Hint = "Headphones" }, new() { Name = "A2", Hint = "Speakers" },
                     new() { Name = "B1", Hint = "Virtual mic" }, new() { Name = "B2", Hint = "Recording" }]
        };
        return c.Wire();
    }

    Config Wire()
    {
        if (Profiles.Count == 0) Profiles = Profile.Defaults();
        foreach (var s in Strips)
        {
            while (s.Sends.Count < BusCount) s.Sends.Add(new());
            for (int b = 0; b < BusCount; b++) s.Sends[b].BusName = Buses[b].Name;
        }
        return this;
    }

    public static Config Load() => Read(FilePath) ?? Read(LegacyPath) ?? Default();

    static Config? Read(string path)
    {
        try
        {
            var root = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            foreach (var o in new[] { "Strips", "Profiles" }.SelectMany(k => root[k]?.AsArray() ?? [])) Upgrade(o!.AsObject());
            var c = root.Deserialize<Config>();
            if (c is { Strips.Count: > 0, Buses.Count: BusCount }) return c.Wire();
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException or InvalidOperationException) { }
        return null;
    }

    // The first version stored a handful of 0-10 knobs; turn them into the same sound in today's units.
    static void Upgrade(JsonObject o)
    {
        if (o.ContainsKey("Settings")) return;
        double Get(string k) => o[k]?.GetValue<double>() ?? 0;
        var d = new Dictionary<string, double> { ["Low"] = Get("Low"), ["Mid"] = Get("Mid"), ["High"] = Get("High") };
        if (Get("Gate") is > 0 and var g) d["Gate"] = 21 + g * 4;
        if (Get("Comp") is > 0 and var k)
        { d["Comp"] = 8 + k * 2.6; d["Ratio"] = 1 + k * 0.6; d["Makeup"] = (8 + k * 2.6) * (1 - 1 / (1 + k * 0.6)) * 0.4; }
        if (o["Denoise"]?.GetValue<bool>() == true) { d = Profile.Studio; o["Gain"] = 0; } // the old AI profile becomes the studio one
        o["Settings"] = JsonSerializer.SerializeToNode(d);
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, FilePath, true); // a crash mid-write can never leave half a file
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }
}
