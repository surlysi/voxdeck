namespace Mixer;

public static class Db
{
    public static float ToLinear(double db) => db <= -60 ? 0f : (float)Math.Pow(10, db / 20);
    public static double FromLinear(double v) => v <= 1e-6 ? -120 : 20 * Math.Log10(v);
}

/// <summary>Stereo biquad filter (RBJ cookbook formulas).</summary>
public sealed class Biquad
{
    double b0 = 1, b1, b2, a1, a2;
    readonly double[] z1 = new double[2], z2 = new double[2];

    void Set(double B0, double B1, double B2, double A0, double A1, double A2)
    { b0 = B0 / A0; b1 = B1 / A0; b2 = B2 / A0; a1 = A1 / A0; a2 = A2 / A0; }

    public void Peak(double rate, double f, double db, double q)
    {
        double A = Math.Pow(10, db / 40), w = 2 * Math.PI * f / rate, al = Math.Sin(w) / (2 * q), c = Math.Cos(w);
        Set(1 + al * A, -2 * c, 1 - al * A, 1 + al / A, -2 * c, 1 - al / A);
    }

    public void Shelf(double rate, double f, double db, bool high)
    {
        double A = Math.Pow(10, db / 40), w = 2 * Math.PI * Math.Min(f, rate * 0.45) / rate, c = Math.Cos(w);
        double k = 2 * Math.Sqrt(A) * Math.Sin(w) / 2 * Math.Sqrt(2);
        double s = high ? -1 : 1; // the high shelf is the low shelf with cos negated
        Set(A * ((A + 1) - s * (A - 1) * c + k), s * 2 * A * ((A - 1) - s * (A + 1) * c), A * ((A + 1) - s * (A - 1) * c - k),
            (A + 1) + s * (A - 1) * c + k, -s * 2 * ((A - 1) + s * (A + 1) * c), (A + 1) + s * (A - 1) * c - k);
    }

    /// <summary>Low-pass or high-pass.</summary>
    public void Pass(double rate, double f, double q, bool high)
    {
        double w = 2 * Math.PI * Math.Min(f, rate * 0.45) / rate, c = Math.Cos(w), al = Math.Sin(w) / (2 * q), s = high ? 1 + c : 1 - c;
        Set(s / 2, high ? -s : s, s / 2, 1 + al, -2 * c, 1 - al);
    }

    public float Run(float x, int ch)
    {
        double y = b0 * x + z1[ch];
        z1[ch] = b1 * x - a1 * y + z2[ch];
        z2[ch] = b2 * x - a2 * y;
        return (float)y;
    }
}

/// <summary>Per-input processing: clean-up, gate, voice changer, tone, loudness, fader, pan.</summary>
public sealed class StripDsp
{
    readonly Biquad low = new(), mid = new(), high = new(), rumble = new(), rumble2 = new(), ess = new();
    (int, double, double, double, double, double, double, double, double) eqKey;
    float gateEnv, gateGain = 1, compEnv, gL, gR, essEnv, fullEnv, level, agc = 1;
    int hold, micPos;
    SpectralCleaner? cleaner; Denoiser? denoiser; VoiceChanger? changer; int changerRate;
    float[] mono = [], far = [], farStereo = []; readonly float[] micDelay = new float[960];
    /// <summary>Speaker sound for the echo canceller, written by the engine.</summary>
    public Route EchoFeed { get; } = new();
    public double OwnPitch => changer?.OwnPitch ?? 0;

    public void Process(float[] x, int frames, int rate, Strip s, bool audible)
    {
        var p = s.P;
        Voice(x, frames, rate, s);

        var key = (rate, p.Low.Value, p.LowFreq.Value, p.Mid.Value, p.MidFreq.Value, p.MidWidth.Value, p.High.Value, p.HighFreq.Value, p.Rumble.Value);
        if (key != eqKey)
        {
            eqKey = key;
            low.Shelf(rate, p.LowFreq.Value, p.Low.Value, false);
            mid.Peak(rate, p.MidFreq.Value, p.Mid.Value, p.MidWidth.Value);
            high.Shelf(rate, p.HighFreq.Value, p.High.Value, true);
            ess.Pass(rate, 5500, 0.7, true);
        }
        bool eq = p.Low.Value != 0 || p.Mid.Value != 0 || p.High.Value != 0;
        float de = (float)p.DeEss.Value / 100, warm = (float)p.Warmth.Value / 100, al = (float)p.AutoLevel.Value / 100;
        float thr = -(float)p.Comp.Value, slope = 1 - 1 / (float)p.Ratio.Value, makeup = (float)Math.Pow(10, p.Makeup.Value / 20);
        float att = 1 - Coef(rate, p.Attack.Value / 1000), rel = 1 - Coef(rate, p.Release.Value / 1000), ramp = 1 - Coef(rate, 0.008);
        float quick = 1 - Coef(rate, 0.002), mids = 1 - Coef(rate, 0.03), lev = 1 - Coef(rate, 0.3), agcUp = 1 - Coef(rate, 1.2), agcDown = 1 - Coef(rate, 0.25);
        float g = audible && !s.Mute ? Db.ToLinear(s.Gain) : 0;
        float tL = g * (float)Math.Min(1, 1 - s.Pan), tR = g * (float)Math.Min(1, 1 + s.Pan);

        for (int i = 0; i < frames; i++)
        {
            float l = x[2 * i], r = x[2 * i + 1];
            if (eq)
            {
                l = high.Run(mid.Run(low.Run(l, 0), 0), 0);
                r = high.Run(mid.Run(low.Run(r, 1), 1), 1);
            }
            if (de > 0)
            {
                float hl = ess.Run(l, 0), hr = ess.Run(r, 1);
                essEnv += (Math.Max(Math.Abs(hl), Math.Abs(hr)) - essEnv) * quick;
                fullEnv += (Math.Max(Math.Abs(l), Math.Abs(r)) - fullEnv) * mids;
                float limit = fullEnv * (0.9f - 0.65f * de) + 1e-4f, cut = essEnv > limit ? 1 - limit / essEnv : 0;
                l -= hl * cut; r -= hr * cut;
            }
            if (warm > 0)
            {
                float d = 1 + 4 * warm;
                l += (MathF.Tanh(d * l + 0.15f) - 0.1489f - d * 0.978f * l) / d * warm + 0; r += (MathF.Tanh(d * r + 0.15f) - 0.1489f - d * 0.978f * r) / d * warm;
            }
            if (al > 0)
            {
                float e = (l * l + r * r) * 0.5f;
                level += (e - level) * lev;
                if (level > 3e-6f && e > level * 0.05f) // only learn from speech, never from silence
                {
                    float want = Math.Clamp(MathF.Pow(0.01f / level, 0.5f * al), 0.2f, 8); // aims at -20 dB
                    agc += (want - agc) * (want > agc ? agcUp : agcDown);
                }
                l *= agc; r *= agc;
            }
            else agc = 1;
            if (thr < 0)
            {
                float pk = Math.Max(Math.Abs(l), Math.Abs(r));
                compEnv += (pk - compEnv) * (pk > compEnv ? att : rel);
                float over = 20 * MathF.Log10(compEnv + 1e-6f) - thr;
                float cg = (over > 0 ? MathF.Pow(10, -over * slope / 20) : 1) * makeup;
                l *= cg; r *= cg;
            }
            gL += (tL - gL) * ramp; gR += (tR - gR) * ramp;
            x[2 * i] = l * gL; x[2 * i + 1] = r * gR;
        }
    }

    // Stages that treat the input as a voice. Clean-up and the voice changer work in mono.
    void Voice(float[] x, int frames, int rate, Strip s)
    {
        var p = s.P;
        float noise = (float)p.Noise.Value / 100, echo = (float)p.Echo.Value / 100, room = (float)p.Room.Value / 100, pauses = (float)p.Pauses.Value / 100;
        bool spectral = noise > 0 || echo > 0 || room > 0, neural = noise > 0 || pauses > 0, change = s.VoiceOn;
        for (int i = 0; i < frames * 2; i++) if (!float.IsFinite(x[i])) x[i] = 0;
        if (s.Mono || spectral || neural || change || p.Rumble.Value > 0)
        {
            if (mono.Length < frames) { mono = new float[frames]; far = new float[frames]; farStereo = new float[frames * 2]; }
            for (int i = 0; i < frames; i++) mono[i] = (x[2 * i] + x[2 * i + 1]) * 0.5f;
            if (p.Rumble.Value > 0)
            {
                if (eqKey.Item9 != p.Rumble.Value || eqKey.Item1 != rate) { rumble.Pass(rate, p.Rumble.Value, 0.54, true); rumble2.Pass(rate, p.Rumble.Value, 1.31, true); }
                for (int i = 0; i < frames; i++) mono[i] = rumble2.Run(rumble.Run(mono[i], 0), 0);
            }
            if (echo > 0)
            {
                Array.Clear(farStereo, 0, frames * 2);
                EchoFeed.MixInto(farStereo, frames, rate, 15, true);
                for (int i = 0; i < frames; i++)
                {
                    far[i] = (farStereo[2 * i] + farStereo[2 * i + 1]) * 0.5f;
                    (mono[i], micDelay[micPos]) = (micDelay[micPos], mono[i]); // 20 ms, so the speaker feed always arrives first
                    micPos = (micPos + 1) % micDelay.Length;
                }
            }
            else Array.Clear(far, 0, frames);
            if (spectral) (cleaner ??= new()).Process(mono, far, frames, noise, echo, room); else cleaner = null;
            if (neural) (denoiser ??= new()).Process(mono, frames, noise, pauses); else denoiser = null;
            for (int i = 0; i < frames; i++) x[2 * i] = x[2 * i + 1] = mono[i];
        }
        else { cleaner = null; denoiser = null; }

        double gate = p.Gate.Value;
        if (gate > 0 || gateGain < 0.999f)
        {
            float thr = gate > 0 ? (float)Math.Pow(10, (gate - 80) / 20) : 0;
            float decay = Coef(rate, 0.05), open = 1 - Coef(rate, 0.002), close = 1 - Coef(rate, p.GateRelease.Value / 1000);
            int keep = (int)(rate * p.GateHold.Value / 1000);
            for (int i = 0; i < frames; i++)
            {
                gateEnv = Math.Max(Math.Max(Math.Abs(x[2 * i]), Math.Abs(x[2 * i + 1])), gateEnv * decay);
                if (gateEnv >= thr) hold = keep; else if (hold > 0) hold--;
                gateGain += hold > 0 ? (1 - gateGain) * open : -gateGain * close;
                x[2 * i] *= gateGain; x[2 * i + 1] *= gateGain;
            }
        }
        if (!change) { changer = null; return; }
        if (changer == null || changerRate != rate) { changer = new(rate); changerRate = rate; }
        for (int i = 0; i < frames; i++) mono[i] = x[2 * i];
        changer.Process(mono, frames, p);
        for (int i = 0; i < frames; i++) x[2 * i] = x[2 * i + 1] = mono[i];
    }

    public static float Coef(int rate, double sec) => (float)Math.Exp(-1 / (rate * sec));
}

/// <summary>
/// Carries one input to one output. The two devices run on separate clocks, so the reader
/// resamples and steers its speed very slightly to hold the buffer at its target size.
/// </summary>
public sealed class Route
{
    const int Cap = 1 << 16, Mask = Cap - 1;
    readonly float[] buf = new float[Cap * 2];
    long written;
    volatile int srcRate = 48000;
    double pos, fill;
    bool primed;
    float g, lastL, lastR;
    public int Underruns { get; private set; }

    public void Write(float[] x, int frames, int rate)
    {
        srcRate = rate;
        long w = written;
        for (int i = 0; i < frames; i++, w++)
        {
            int k = (int)(w & Mask) * 2;
            buf[k] = x[2 * i]; buf[k + 1] = x[2 * i + 1];
        }
        Volatile.Write(ref written, w);
    }

    public void MixInto(float[] dst, int frames, int dstRate, int bufferMs, bool on)
    {
        long w = Volatile.Read(ref written);
        double ratio = (double)srcRate / dstRate;
        double target = Math.Max(srcRate * bufferMs / 1000.0, frames * ratio + srcRate / 100.0);
        if (!on && g < 1e-4f) { primed = false; g = 0; lastL = lastR = 0; return; }

        double avail = w - pos;
        if (primed && (avail > target * 4 || avail > Cap / 2)) primed = false; // far behind: jump forward
        if (!primed && w >= target + 4 && (avail >= target || avail < 0))
        {
            pos = w - target; fill = target; primed = true; g = 0;
        }
        float ramp = 1 - StripDsp.Coef(dstRate, 0.004), tail = StripDsp.Coef(dstRate, 0.002);
        int n = 0;
        if (primed)
        {
            fill += (w - pos - fill) * 0.02;
            double step = ratio * (1 + Math.Clamp((fill - target) / target * 0.01, -0.004, 0.004));
            float t = on ? 1 : 0;
            for (; n < frames; n++)
            {
                long i = (long)pos;
                if (i + 2 >= w) { primed = false; Underruns++; break; }
                float f = (float)(pos - i);
                g += (t - g) * ramp;
                lastL = Cubic(i, 0, f) * g; lastR = Cubic(i, 1, f) * g;
                dst[2 * n] += lastL; dst[2 * n + 1] += lastR;
                pos += step;
            }
        }
        for (; n < frames; n++) // source stopped: fade out rather than click
        {
            lastL *= tail; lastR *= tail;
            dst[2 * n] += lastL; dst[2 * n + 1] += lastR;
        }
    }

    float Cubic(long i, int ch, float f)
    {
        float a = buf[(int)((i - 1) & Mask) * 2 + ch], b = buf[(int)(i & Mask) * 2 + ch],
              c = buf[(int)((i + 1) & Mask) * 2 + ch], d = buf[(int)((i + 2) & Mask) * 2 + ch];
        return b + 0.5f * f * (c - a + f * (2 * a - 5 * b + 4 * c - d + f * (3 * (b - c) + d - a)));
    }
}

/// <summary>Per-output processing: fader, mono, peak limiter.</summary>
public sealed class BusDsp
{
    public const float Ceiling = 0.966f; // -0.3 dB
    float g, lim = 1;

    public void Process(float[] x, int frames, int rate, Bus b)
    {
        float t = b.Mute ? 0 : Db.ToLinear(b.Gain), ramp = 1 - StripDsp.Coef(rate, 0.008), rel = 1 - StripDsp.Coef(rate, 0.15);
        bool mono = b.Mono;
        for (int i = 0; i < frames; i++)
        {
            g += (t - g) * ramp;
            float l = x[2 * i] * g, r = x[2 * i + 1] * g;
            if (mono) l = r = (l + r) * 0.5f;
            float pk = Math.Max(Math.Abs(l), Math.Abs(r));
            lim += (1 - lim) * rel;
            if (pk * lim > Ceiling) lim = Ceiling / pk;
            x[2 * i] = l * lim; x[2 * i + 1] = r * lim;
        }
    }
}
