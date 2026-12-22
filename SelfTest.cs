using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Mixer;

/// <summary>VoxDeck.exe --selftest [output device name]  (the device test plays a tone on that device)</summary>
static class SelfTest
{
    static int failed;
    static void Check(string name, bool ok, string detail = "")
    { if (!ok) failed++; Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}  {detail}"); }

    static float[] Sine(double f, int rate, int frames, double amp, long start = 0)
    {
        var x = new float[frames * 2];
        for (int i = 0; i < frames; i++) x[2 * i] = x[2 * i + 1] = (float)(amp * Math.Sin(2 * Math.PI * f * (start + i) / rate));
        return x;
    }
    static double Rms(IReadOnlyList<float> x, int from = 0)
    { double s = 0; for (int i = from; i < x.Count; i++) s += x[i] * x[i]; return Math.Sqrt(s / (x.Count - from)); }

    public static int Run(string? device)
    {
        Drift(44100, 48000, 300); Drift(48000, 48000, -300); Drift(96000, 44100, 100);

        double Level(Action<Strip> set, double amp, double f = 1000, bool audible = true)
        {
            var s = new Strip(); set(s);
            var d = new StripDsp(); var x = Sine(f, 48000, 48000, amp); d.Process(x, 48000, 48000, s, audible);
            return Db.FromLinear(Rms(x, 48000) / (amp / Math.Sqrt(2)));
        }
        void Near(string n, double got, double want, double tol) => Check(n, Math.Abs(got - want) <= tol, $"{got:0.0} dB, expected {want:0.0}");
        Near("Flat strip is unchanged", Level(_ => { }, 0.5), 0, 0.1);
        Near("Fader -12", Level(s => s.Gain = -12, 0.5), -12, 0.1);
        Check("Mute", Level(s => s.Mute = true, 0.5) < -90);
        Check("Silenced by another solo", Level(_ => { }, 0.5, audible: false) < -90);
        Near("Low +12 at 40 Hz", Level(s => s.P.Low.Value = 12, 0.1, 40), 12, 1);
        Near("Low +12 leaves 5 kHz", Level(s => s.P.Low.Value = 12, 0.1, 5000), 0, 0.3);
        Near("High -12 at 16 kHz", Level(s => s.P.High.Value = -12, 0.1, 16000), -12, 1);
        Near("High -12 leaves 200 Hz", Level(s => s.P.High.Value = -12, 0.1, 200), 0, 0.3);
        Near("Mid +12 at 1.5 kHz", Level(s => s.P.Mid.Value = 12, 0.1, 1500), 12, 0.3);
        Check("Gate closes on quiet noise", Level(s => s.P.Gate.Value = 41, 0.003) < -30);
        Near("Gate passes speech level", Level(s => s.P.Gate.Value = 41, 0.2), 0, 0.1);
        double range = Level(s => { s.P.Comp.Value = 21; s.P.Ratio.Value = 4; }, 0.8) - Level(s => { s.P.Comp.Value = 21; s.P.Ratio.Value = 4; }, 0.02);
        Check("Compressor narrows range", range < -8, $"{range:0.0} dB");

        var bus = new Bus { Gain = 12 };
        var loud = Sine(300, 48000, 48000, 2); new BusDsp().Process(loud, 48000, 48000, bus);
        Check("Limiter never exceeds ceiling", loud.Max(Math.Abs) <= BusDsp.Ceiling + 1e-4, $"peak {loud.Max(Math.Abs):0.000}");

        Loops();
        EchoTest();
        VoiceTest();
        Migration();
        if (device != null) Device(device);
        Console.WriteLine(failed == 0 ? "ALL PASSED" : $"{failed} FAILED");
        return failed;
    }

    // Two unsynchronised clocks for 60 simulated seconds: must not drop out or distort.
    static void Drift(int src, int dst, double ppm)
    {
        var r = new Route(); long fed = 0; var o = new List<float>(); double t = 0;
        double inPeriod = 0.01 * (1 + ppm * 1e-6), nextIn = 0; int inN = src / 100, outN = dst / 100; int k = 0;
        while (t < 60)
        {
            while (nextIn <= t) { r.Write(Sine(1000, src, inN, 0.5, fed), inN, src); fed += inN; nextIn += inPeriod; }
            var b = new float[outN * 2]; r.MixInto(b, outN, dst, 30, true);
            if (t > 30) for (int i = 0; i < outN; i++) o.Add(b[2 * i]);
            t = ++k * 0.01;
        }
        // x[n-1]+x[n+1] = 2cos(w)x[n] for a clean sine, so the residual exposes clicks and noise
        double w = 2 * Math.PI * 1000 / dst / (1 + ppm * 1e-6), worst = 0;
        for (int i = 1; i < o.Count - 1; i++) worst = Math.Max(worst, Math.Abs(o[i - 1] + o[i + 1] - 2 * Math.Cos(w) * o[i]));
        Check($"Drift {src}->{dst} at {ppm} ppm", r.Underruns == 0 && worst < 0.002 && Math.Abs(Rms(o) - 0.3536) < 0.003,
            $"dropouts {r.Underruns}, worst glitch {worst:0.00000}, rms {Rms(o):0.000}");
    }

    // Speech-like test signal: a glottal pulse train through two resonances, with syllables.
    static float[] Talk(int n, double f0, int seed, double formant = 1)
    {
        var x = new float[n]; var rnd = new Random(seed); double ph = 0; var a = new Biquad(); var b = new Biquad(); var lp = new Biquad();
        a.Peak(48000, 600 * formant, 24, 4); b.Peak(48000, 1500 * formant, 20, 5); lp.Pass(48000, 3500, 0.7, false);
        double env = 0, want = 0, f = f0;
        for (int i = 0; i < n; i++)
        {
            if (i % 9600 == 0) { want = rnd.NextDouble() < 0.25 ? 0 : 0.5 + rnd.NextDouble() / 2; f = f0 * (0.88 + 0.24 * rnd.NextDouble()); }
            env += (want - env) * 0.0008; ph += f / 48000; float p = 0;
            if (ph >= 1) { ph -= 1; p = 1; }
            x[i] = lp.Run(b.Run(a.Run(p, 0), 0), 0) * (float)env;
        }
        float top = x.Max(Math.Abs);
        for (int i = 0; i < n; i++) x[i] *= 0.4f / top;
        return x;
    }

    // Speaker sound reaches the mic through a delay and a decaying room; then someone talks over it.
    static void EchoTest()
    {
        int n = 48000 * 12, talk = 48000 * 8; var rnd = new Random(5);
        var far = Talk(n, 190, 11); for (int i = 0; i < n; i++) far[i] += (float)(rnd.NextDouble() - 0.5) * 0.02f * (i / 4800 % 7 < 5 ? 1 : 0);
        var ir = new float[4800]; for (int i = 0; i < 40; i++) ir[1500 + rnd.Next(3000)] += (float)((rnd.NextDouble() - 0.5) * Math.Exp(-i / 12.0));
        ir[1440] = 0.5f;
        var taps = Enumerable.Range(0, ir.Length).Where(i => ir[i] != 0).ToArray();
        var near = Talk(n, 110, 23); var mic = new float[n];
        for (int i = 0; i < n; i++) { double v = (rnd.NextDouble() - 0.5) * 0.0005 + (i >= talk ? near[i] : 0); foreach (int t in taps) if (i >= t) v += far[i - t] * ir[t] * 0.6; mic[i] = (float)v; }
        double Seg(float[] x, int a, int b) => Db.FromLinear(Rms(x[a..b]));
        foreach (float amt in new[] { 0.5f, 1f })
        {
            var x = (float[])mic.Clone(); var c = new SpectralCleaner(); var a = new float[480]; var b = new float[480];
            for (int i = 0; i + 480 <= n; i += 480) { Array.Copy(x, i, a, 0, 480); Array.Copy(far, i, b, 0, 480); c.Process(a, b, 480, 0, amt, 0); Array.Copy(a, 0, x, i, 480); }
            double cut = Seg(mic, 48000 * 5, talk) - Seg(x, 48000 * 5, talk), keep = Seg(x, talk + 2048, n) - Seg(near, talk, n - 2048);
            Check($"Echo cancel {amt:P0}", cut > (amt < 1 ? 12 : 25) && Math.Abs(keep) < 3, $"echo down {cut:0.0} dB, talking over it changed by {keep:0.0} dB");
        }
    }

    public static double MedianPitch(float[] x, int rate)
    {
        var p = new List<double>(); int win = rate / 25, lo = rate / 600, hi = rate / 45;
        for (int s = 0; s + win + hi < x.Length; s += win / 2)
        {
            double best = 0; var r = new double[hi + 1]; double e = 0; for (int i = 0; i < win; i++) e += x[s + i] * x[s + i];
            if (e / win < 1e-5) continue;
            for (int l = lo; l <= hi; l++) { double ac = 0, nr = 0; for (int i = 0; i < win; i += 2) { ac += x[s + i] * x[s + i + l]; nr += x[s + i] * x[s + i] + x[s + i + l] * x[s + i + l]; } r[l] = 2 * ac / (nr + 1e-9); best = Math.Max(best, r[l]); }
            if (best < 0.5) continue;
            for (int l = lo + 1; l < hi; l++) if (r[l] > best * 0.88 && r[l] >= r[l - 1] && r[l] >= r[l + 1]) { p.Add((double)rate / l); break; }
        }
        p.Sort(); return p.Count == 0 ? 0 : p[p.Count / 2];
    }

    static float[] Through(float[] mono, int rate, Strip s)
    {
        var d = new StripDsp(); int n = mono.Length / 480 * 480; var o = new float[n]; var b = new float[960];
        for (int i = 0; i < n; i += 480)
        {
            for (int j = 0; j < 480; j++) b[2 * j] = b[2 * j + 1] = mono[i + j];
            d.Process(b, 480, rate, s, true);
            for (int j = 0; j < 480; j++) o[i + j] = b[2 * j];
        }
        return o;
    }

    static void VoiceTest()
    {
        foreach (double own in new[] { 105.0, 200.0 })
        {
            var x = Talk(48000 * 6, own, 4, own > 150 ? 1.17 : 1);
            foreach (string name in new[] { "Woman", "Girl", "Man", "Deep man" })
            {
                var v = Voice.BuiltIn.First(z => z.Name == name); var s = new Strip { VoiceName = name }; s.P.Apply(v.Settings, p => p.IsVoice);
                double got = MedianPitch(Through(x, 48000, s)[96000..], 48000), want = v.Settings["Target"];
                Check($"{own:0} Hz speaker as {name}", Math.Abs(got / want - 1) < 0.1, $"{got:0} Hz, aiming for {want:0}");
            }
        }
        var y = Talk(48000 * 3, 120, 9);
        foreach (var v in Voice.BuiltIn)
        {
            var s = new Strip { VoiceName = v.Name }; s.P.Apply(v.Settings, p => p.IsVoice); var o = Through(y, 48000, s);
            double diff = Db.FromLinear(Rms(o[48000..])) - Db.FromLinear(Rms(y[48000..]));
            Check($"Voice {v.Name}", o.All(float.IsFinite) && o.Max(Math.Abs) < 1.5 && Math.Abs(diff) < 6, $"loudness {diff:+0.0;-0.0} dB, peak {o.Max(Math.Abs):0.00}");
        }
        var all = new Strip { VoiceName = "Demon" }; all.P.Apply(Voice.BuiltIn.First(v => v.Name == "Demon").Settings, p => p.IsVoice); all.P.Apply(Profile.Studio, p => p.InProfile); all.P.Echo.Value = 100;
        var t = System.Diagnostics.Stopwatch.StartNew(); Through(y, 48000, all);
        Check("Everything on at once keeps up", t.Elapsed.TotalSeconds < 0.6, $"{t.Elapsed.TotalSeconds / 3:P0} of one core");
    }

    static void Migration()
    {
        var a = new Strip(); a.P.Echo.Value = 40; a.P.Target.Value = 200; var p = Profile.Defaults()[1]; p.ApplyTo(a);
        Check("Profile leaves echo and voice alone", a.P.Echo.Value == 40 && a.P.Target.Value == 200 && p.Matches(a));
        a.P.High.Value = 7; Check("Edited profile is noticed", !p.Matches(a)); p.ReadFrom(a); Check("Saved profile matches", p.Matches(a));
    }

    /// <summary>VoxDeck.exe --render in.wav out.wav profile voice</summary>
    public static int Render(string[] a)
    {
        var x = new List<float>(); int rate, n; var buf = new float[9600];
        using (var rd = new WaveFileReader(a[1])) { rate = rd.WaveFormat.SampleRate; var sp = rd.ToSampleProvider().ToMono(); while ((n = sp.Read(buf, 0, buf.Length)) > 0) x.AddRange(buf.Take(n)); }
        var s = new Strip { Mono = true, VoiceName = a[4] };
        Profile.Defaults().First(p => p.Name == a[3]).ApplyTo(s);
        s.P.Apply(Voice.BuiltIn.First(v => v.Name == a[4]).Settings, p => p.IsVoice);
        x.AddRange(new float[rate / 4]);
        var o = Through([.. x], rate, s);
        var bus = o.SelectMany(v => new[] { v, v }).ToArray(); new BusDsp().Process(bus, o.Length, rate, new Bus());
        using (var w = new WaveFileWriter(a[2], new WaveFormat(rate, 16, 1))) for (int i = 0; i < o.Length; i++) w.WriteSample(bus[2 * i]);
        Console.WriteLine($"{a[4],-18} pitch {MedianPitch([.. x], rate):0} -> {MedianPitch(o, rate):0} Hz");
        return 0;
    }

    static void Loops()
    {
        var c = Config.Default(); using var e = new Engine(c);
        c.Strips[2].DeviceId = "out:X"; c.Buses[0].DeviceId = "X"; c.Buses[1].DeviceId = "Y";
        c.Strips[2].Sends[1].On = true; c.Strips[3].DeviceId = "out:Y";
        e.UpdateRoutes();
        Check("Direct feedback blocked", c.Strips[2].Sends[0].Blocked);
        Check("Normal send allowed", !c.Strips[2].Sends[1].Blocked);
        Check("Two-step feedback blocked", c.Strips[3].Sends[0].Blocked);
        c.Strips[0].DeviceId = "cap"; c.Strips[0].DeviceName = "CABLE Output (VB-Audio Virtual Cable)";
        c.Buses[2].DeviceId = "ren"; c.Buses[2].DeviceName = "CABLE Input (VB-Audio Virtual Cable)";
        e.UpdateRoutes();
        Check("Virtual cable feedback blocked", c.Strips[0].Sends[2].Blocked);
    }

    // Real hardware: tone -> device -> loopback capture -> B2 -> WAV
    static void Device(string name)
    {
        using var en = new MMDeviceEnumerator();
        var dev = en.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active).First(d => d.FriendlyName.Contains(name));
        using var tone = new WasapiOut(dev, AudioClientShareMode.Shared, true, 50);
        int rate = dev.AudioClient.MixFormat.SampleRate;
        tone.Init(new SignalGenerator(rate, 2) { Frequency = 1000, Gain = 0.25, Type = SignalGeneratorType.Sin });
        tone.Play();
        var c = Config.Default(); using var e = new Engine(c);
        c.Strips[2].DeviceId = Engine.LoopPrefix + dev.ID; c.Strips[2].Sends[3].On = true;
        e.Sync(); Thread.Sleep(1500);
        string path = Path.Combine(Path.GetTempPath(), "mixer-selftest.wav");
        e.StartRecording(c.Buses[3], path); Thread.Sleep(8000);
        var quiet = c.Buses[2].TakePeaks().L;
        e.StopRecording(c.Buses[3]);
        var x = new List<float>(); var buf = new float[9600]; int n;
        using (var rd = new WaveFileReader(path)) { var sp = rd.ToSampleProvider(); while ((n = sp.Read(buf, 0, buf.Length)) > 0) x.AddRange(buf.Take(n)); }
        File.Delete(path);
        int cross = 0; for (int i = 2; i < x.Count; i += 2) if (x[i - 2] < 0 && x[i] >= 0) cross++;
        double sec = x.Count / 2 / 48000.0, vol = dev.AudioEndpointVolume.MasterVolumeLevelScalar;
        Check("Device capture has no error", c.Strips[2].Status == "", c.Strips[2].Status);
        Check("Recorded length", Math.Abs(sec - 8) < 0.2, $"{sec:0.00}s");
        Check("Recorded pitch", Math.Abs(cross / sec - 1000) < 2, $"{cross / sec:0.0} Hz");
        Check("Recorded level", Rms(x) > 0.01, $"rms {Rms(x):0.000}, device volume {vol:P0}");
        Check("No dropouts", c.Strips[2].Routes[3].Underruns == 0, $"{c.Strips[2].Routes[3].Underruns}");
        Check("Output without a send stays silent", quiet == 0);
    }
}
