
namespace Mixer;

/// <summary>One adjustable value. The advanced view is generated from these.</summary>
public sealed class Param(string id, string label, string group, double min, double max, double def, string unit, string tip) : Observable
{
    double v = def;
    public string Id { get; } = id;
    public string Label { get; } = label;
    public string Group { get; } = group;
    public double Min { get; } = min;
    public double Max { get; } = max;
    public double Default { get; } = def;
    public string Unit { get; } = unit;
    public string Tip { get; } = tip;
    public double Step => (Max - Min) / 100;
    public bool IsVoice => Group == VoiceParams.Changer || Group == VoiceParams.Effects;
    /// <summary>Echo depends on the room and speakers, so switching profiles leaves it alone.</summary>
    public bool InProfile => !IsVoice && Id != "Echo";

    public double Value
    {
        get => v;
        set
        {
            if (!double.IsFinite(value)) return;
            Set(ref v, Math.Clamp(Math.Round(value, 3), Min, Max));
            Raise(nameof(Text));
        }
    }
    public string Text => Unit switch
    {
        "x" => $"{v:0.00}x",
        "%" => $"{v:0}%",
        "dB" => $"{v:+0.0;-0.0;0} dB",
        ":1" => $"{v:0.0}:1",
        "st" => $"{v:+0.0;-0.0;0} st",
        "Hz" when v == 0 && Min == 0 => "Off",
        _ => $"{v:0} {Unit}"
    };
}

public sealed class VoiceParams
{
    public const string Changer = "Voice changer", Effects = "Voice effects";
    public List<Param> All { get; } = [];
    Param Add(string id, string label, string group, double min, double max, double def, string unit, string tip)
    { var p = new Param(id, label, group, min, max, def, unit, tip); All.Add(p); return p; }

    public Param Noise { get; }  public Param Echo { get; }  public Param Room { get; }  public Param Pauses { get; }  public Param Rumble { get; }
    public Param Gate { get; }  public Param GateHold { get; }  public Param GateRelease { get; }
    public Param Low { get; }  public Param LowFreq { get; }  public Param Mid { get; }  public Param MidFreq { get; }  public Param MidWidth { get; }
    public Param High { get; }  public Param HighFreq { get; }  public Param DeEss { get; }  public Param Warmth { get; }
    public Param AutoLevel { get; }  public Param Comp { get; }  public Param Ratio { get; }  public Param Attack { get; }  public Param Release { get; }  public Param Makeup { get; }
    public Param Target { get; }  public Param Pitch { get; }  public Param Formant { get; }  public Param Match { get; }  public Param Range { get; }
    public Param Breath { get; }  public Param Whisper { get; }  public Param Sub { get; }  public Param Rough { get; }  public Param Wobble { get; }  public Param WobbleRate { get; }
    public Param Bass { get; }  public Param Treble { get; }  public Param LowCut { get; }  public Param HighCut { get; }
    public Param Drive { get; }  public Param Ring { get; }  public Param RingFreq { get; }  public Param Chorus { get; }  public Param Delay { get; }  public Param Reverb { get; }

    public VoiceParams()
    {
        string g = "Clean-up";
        Noise = Add("Noise", "Noise cancel", g, 0, 100, 0, "%", "AI noise removal. Voices only: it damages music.");
        Echo = Add("Echo", "Echo cancel", g, 0, 100, 0, "%", "Removes sound from your speakers that leaks into the mic.");
        Room = Add("Room", "Room echo", g, 0, 100, 0, "%", "Dries up a boomy or hollow-sounding room.");
        Pauses = Add("Pauses", "Quiet pauses", g, 0, 100, 0, "%", "Turns the mic down whenever the AI hears no speech.");
        Rumble = Add("Rumble", "Rumble cut", g, 0, 200, 0, "Hz", "Removes everything below this pitch, such as desk thumps.");
        g = "Noise gate";
        Gate = Add("Gate", "Gate", g, 0, 60, 0, "", "Silences the mic below a set loudness. 0 is off; higher closes sooner.");
        GateHold = Add("GateHold", "Hold", g, 20, 800, 165, "ms", "How long the gate stays open after you stop.");
        GateRelease = Add("GateRelease", "Release", g, 10, 800, 120, "ms", "How slowly the gate closes.");
        g = "Tone";
        Low = Add("Low", "Bass", g, -12, 12, 0, "dB", "Bass level.");
        LowFreq = Add("LowFreq", "Bass point", g, 60, 400, 120, "Hz", "Bass control works below this pitch.");
        Mid = Add("Mid", "Mids", g, -12, 12, 0, "dB", "Middle level.");
        MidFreq = Add("MidFreq", "Mids point", g, 200, 6000, 1500, "Hz", "Centre of the mids control.");
        MidWidth = Add("MidWidth", "Mids focus", g, 0.3, 4, 0.8, "x", "Higher affects a narrower band.");
        High = Add("High", "Treble", g, -12, 12, 0, "dB", "Treble level.");
        HighFreq = Add("HighFreq", "Treble point", g, 2000, 12000, 7000, "Hz", "Treble control works above this pitch.");
        DeEss = Add("DeEss", "Soften S sounds", g, 0, 100, 0, "%", "Tames sharp S and T sounds.");
        Warmth = Add("Warmth", "Warmth", g, 0, 100, 0, "%", "Adds gentle harmonics for a fuller sound.");
        g = "Loudness";
        AutoLevel = Add("AutoLevel", "Auto level", g, 0, 100, 0, "%", "Slowly evens out near, far, quiet and loud speech.");
        Comp = Add("Comp", "Compressor", g, 0, 50, 0, "", "Tames loud moments. 0 is off; higher starts working at quieter levels.");
        Ratio = Add("Ratio", "Ratio", g, 1, 12, 3, ":1", "How firmly loud moments are pulled down.");
        Attack = Add("Attack", "Attack", g, 1, 50, 5, "ms", "How fast the compressor reacts.");
        Release = Add("Release", "Release", g, 30, 800, 120, "ms", "How fast the compressor lets go.");
        Makeup = Add("Makeup", "Make-up", g, 0, 18, 0, "dB", "Loudness added back after compressing.");
        g = Changer;
        Target = Add("Target", "Target pitch", g, 0, 450, 0, "Hz", "The average pitch to speak at. Off uses Pitch shift instead.");
        Pitch = Add("Pitch", "Pitch shift", g, -24, 24, 0, "st", "Moves pitch by a fixed amount when Target pitch is off.");
        Formant = Add("Formant", "Throat size", g, 0.6, 1.7, 1, "x", "Below 1 sounds bigger, above 1 sounds smaller. This is what makes a voice read as male or female.");
        Match = Add("Match", "Fit to my voice", g, 0, 100, 100, "%", "Adjusts throat size to suit how high your own voice is.");
        Range = Add("Range", "Expression", g, 0, 200, 100, "%", "How much the pitch moves as you talk. 0 is a flat robot.");
        Breath = Add("Breath", "Breathiness", g, 0, 100, 0, "%", "Adds air to the voice.");
        Whisper = Add("Whisper", "Whisper", g, 0, 100, 0, "%", "Replaces the tone of the voice with air.");
        Sub = Add("Sub", "Second low voice", g, 0, 100, 0, "%", "Adds a copy one octave down.");
        Rough = Add("Rough", "Gravel", g, 0, 100, 0, "%", "Makes the voice hoarse.");
        Wobble = Add("Wobble", "Wobble", g, 0, 100, 0, "%", "Shakes the pitch.");
        WobbleRate = Add("WobbleRate", "Wobble speed", g, 1, 15, 5, "Hz", "How fast it shakes.");
        g = Effects;
        Bass = Add("Bass", "Voice bass", g, -12, 12, 0, "dB", "Bass of the changed voice.");
        Treble = Add("Treble", "Voice treble", g, -12, 12, 0, "dB", "Treble of the changed voice.");
        LowCut = Add("LowCut", "Cut below", g, 0, 1000, 0, "Hz", "Removes lows, as on a phone.");
        HighCut = Add("HighCut", "Cut above", g, 500, 20000, 20000, "Hz", "Removes highs, as on a radio.");
        Drive = Add("Drive", "Distortion", g, 0, 100, 0, "%", "Overdrive.");
        Ring = Add("Ring", "Metal", g, 0, 100, 0, "%", "Metallic ringing.");
        RingFreq = Add("RingFreq", "Metal pitch", g, 20, 800, 60, "Hz", "Pitch of the metallic ringing.");
        Chorus = Add("Chorus", "Chorus", g, 0, 100, 0, "%", "Several voices at once.");
        Delay = Add("Delay", "Repeat", g, 0, 100, 0, "%", "Repeating echo effect.");
        Reverb = Add("Reverb", "Reverb", g, 0, 100, 0, "%", "Large space around the voice.");
    }

    public Dictionary<string, double> Read(Func<Param, bool> which) => All.Where(which).ToDictionary(p => p.Id, p => p.Value);
    /// <summary>Sets every selected value; anything missing from the dictionary goes back to its default.</summary>
    public void Apply(Dictionary<string, double> d, Func<Param, bool> which)
    { foreach (var p in All.Where(which)) p.Value = d.TryGetValue(p.Id, out var v) ? v : p.Default; }
    public bool Matches(Dictionary<string, double> d, Func<Param, bool> which) =>
        All.Where(which).All(p => Math.Abs(p.Value - (d.TryGetValue(p.Id, out var v) ? v : p.Default)) < 1e-6);
}

public sealed class Voice
{
    public string Name { get; set; } = "";
    public string Group { get; set; } = "My voices";
    public Dictionary<string, double> Settings { get; set; } = [];

    public override string ToString() => Name; // read out by screen readers
    [System.Text.Json.Serialization.JsonIgnore] public bool Custom => Array.IndexOf(BuiltIn, this) < 0;

    static Voice V(string group, string name, double target, double formant, double range = 100, params (string, double)[] more)
    {
        var v = new Voice { Group = group, Name = name, Settings = new() { ["Target"] = target, ["Formant"] = formant, ["Range"] = range } };
        foreach (var (k, x) in more) v.Settings[k] = x;
        return v;
    }

    public const string Off = "My own voice";
    public static readonly Voice[] BuiltIn =
    [
        new() { Name = Off, Group = "Off" },
        V("Women", "Woman", 205, 1.17, 125, ("Breath", 12), ("Bass", -3), ("Treble", 2)),
        V("Women", "Girl", 235, 1.20, 125, ("Breath", 12), ("Bass", -4), ("Treble", 3)),
        V("Women", "Soft woman", 190, 1.15, 105, ("Breath", 35), ("Bass", -2), ("Treble", 1)),
        V("Women", "Confident woman", 182, 1.13, 115, ("Breath", 5), ("Bass", -1), ("Treble", 2)),
        V("Women", "Anime girl", 285, 1.25, 140, ("Breath", 18), ("Bass", -6), ("Treble", 4)),
        V("Women", "Grandma", 185, 1.12, 120, ("Wobble", 30), ("WobbleRate", 5.5), ("Rough", 25), ("Breath", 15)),
        V("Men", "Man", 115, 1.0, 100, ("Bass", 1)),
        V("Men", "Young man", 138, 1.05, 110),
        V("Men", "Deep man", 88, 0.91, 95, ("Bass", 3)),
        V("Men", "Movie trailer", 74, 0.86, 80, ("Bass", 5), ("Rough", 15), ("Reverb", 12), ("Treble", 2)),
        V("Men", "Tough guy", 95, 0.93, 85, ("Rough", 40), ("Drive", 12), ("Bass", 2)),
        V("Men", "Grandpa", 122, 0.97, 110, ("Wobble", 28), ("WobbleRate", 5), ("Rough", 35), ("Breath", 15)),
        V("Kids", "Boy", 250, 1.24, 120, ("Bass", -4), ("Treble", 1)),
        V("Kids", "Little kid", 300, 1.33, 130, ("Bass", -6), ("Breath", 10)),
        V("Kids", "Chipmunk", 430, 1.6, 130, ("Bass", -6)),
        V("Characters", "Demon", 66, 0.8, 80, ("Sub", 45), ("Drive", 14), ("Rough", 12), ("Reverb", 14), ("Bass", 2), ("Treble", 4)),
        V("Characters", "Monster", 72, 0.77, 90, ("Sub", 30), ("Rough", 22), ("Drive", 12), ("Bass", 2), ("Treble", 4)),
        V("Characters", "Giant", 68, 0.78, 100, ("Bass", 2), ("Treble", 4), ("Reverb", 10)),
        V("Characters", "Villain", 80, 0.86, 65, ("Sub", 25), ("Reverb", 25), ("Bass", 3)),
        V("Characters", "Robot", 110, 1.0, 0, ("Ring", 35), ("RingFreq", 55), ("Chorus", 25), ("Treble", 3)),
        V("Characters", "Alien", 230, 1.38, 180, ("Ring", 40), ("RingFreq", 130), ("Wobble", 50), ("WobbleRate", 8), ("Chorus", 40)),
        V("Characters", "Ghost", 170, 1.08, 60, ("Whisper", 60), ("Reverb", 65), ("Wobble", 35), ("WobbleRate", 3), ("Delay", 30)),
        V("Characters", "Whisper", 0, 1.0, 100, ("Whisper", 100), ("Treble", 2)),
        V("Places", "Walkie-talkie", 0, 1.0, 100, ("LowCut", 450), ("HighCut", 2800), ("Drive", 45)),
        V("Places", "Old phone", 0, 1.0, 100, ("LowCut", 350), ("HighCut", 3300), ("Drive", 12)),
        V("Places", "Megaphone", 0, 1.0, 100, ("LowCut", 550), ("HighCut", 4500), ("Drive", 65), ("Delay", 15)),
        V("Places", "Cave", 0, 1.0, 100, ("Reverb", 75), ("Delay", 40)),
        V("Places", "Underwater", 0, 0.95, 100, ("HighCut", 650), ("Wobble", 25), ("WobbleRate", 2), ("Chorus", 60)),
        V("Places", "Crowd", 0, 1.0, 100, ("Chorus", 100), ("Reverb", 20)),
    ];
}
