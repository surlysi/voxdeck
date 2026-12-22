namespace Mixer;

/// <summary>
/// Voice changer core. Cuts the voice into single glottal pulses and lays them down again at a new
/// spacing (pitch), with each pulse stretched or squeezed (throat size), so the two move independently
/// as they do between real people. Output is Latency samples behind the input.
/// </summary>
public sealed class VoiceShifter(int rate)
{
    const int Size = 1 << 15, Mask = Size - 1, Hop = 256, Dec = 4, PitchWin = 360;
    public const int Latency = 2048;
    readonly float[] x = new float[Size], main = new float[Size], sub = new float[Size], air = new float[Size];
    readonly float[] low = new float[Size / Dec], hist = new float[Size / Hop];
    readonly Biquad lp1 = Lp(rate), lp2 = Lp(rate);
    readonly Mark[] marks = new Mark[512];
    readonly float[] nsdf = new float[400];
    readonly Random rnd = new(7);
    record struct Mark(long Pos, int Period, bool Voiced);
    long w; int markCount; double tsMain, tsSub, tsAir, lfo;
    double logAvg; int heard; float p1, p2;
    int MaxT => rate / 65;

    /// <summary>The speaker's own average pitch, learned while they talk. 0 until known.</summary>
    public double OwnPitch => heard == 0 ? 0 : Math.Exp(logAvg);

    static Biquad Lp(int rate) { var b = new Biquad(); b.Pass(rate, 1000, 0.7, false); return b; }

    public void Process(float[] io, int n, VoiceParams p)
    {
        for (int i = 0; i < n; i++)
        {
            int k = (int)(w & Mask);
            x[k] = io[i];
            float d = lp2.Run(lp1.Run(io[i], 0), 0);
            if (w % Dec == 0) low[(w / Dec) & (Size / Dec - 1)] = d;
            w++;
            if (w % Hop == 0) { hist[(w / Hop) & (Size / Hop - 1)] = FindPitch(); Place(p); }
            int o = (int)((w - 1 - Latency) & Mask);
            io[i] = w > Latency ? main[o] + sub[o] + air[o] : 0;
            main[o] = sub[o] = air[o] = 0;
        }
    }

    // Normalised autocorrelation; returns the period in samples, or 0 when there is no clear pitch.
    float FindPitch()
    {
        int lo = rate / Dec / 500, hi = rate / Dec / 65; long e = w / Dec;
        int m = Size / Dec - 1; float energy = 0;
        for (int i = 1; i <= PitchWin; i++) { float v = low[(e - i) & m]; energy += v * v; }
        float raw = 0;
        if (e > PitchWin + hi + 2 && energy / PitchWin > 1e-7f)
        {
            float best = 0;
            for (int lag = lo - 1; lag <= hi + 1; lag++)
            {
                float ac = 0, nr = 0;
                for (int i = 1; i <= PitchWin; i++) { float a = low[(e - i) & m], b = low[(e - i - lag) & m]; ac += a * b; nr += a * a + b * b; }
                nsdf[lag] = nr > 0 ? 2 * ac / nr : 0;
                if (lag >= lo && lag <= hi) best = Math.Max(best, nsdf[lag]);
            }
            if (best > 0.55f)
                for (int lag = lo; lag <= hi; lag++)
                    if (nsdf[lag] > best * 0.88f && nsdf[lag] >= nsdf[lag - 1] && nsdf[lag] > nsdf[lag + 1])
                    {
                        float a = nsdf[lag - 1], b = nsdf[lag], c = nsdf[lag + 1], q = a - 2 * b + c;
                        raw = (lag + (q < 0 ? 0.5f * (a - c) / q : 0)) * Dec;
                        break;
                    }
        }
        float med = Math.Max(Math.Min(raw, p1), Math.Min(Math.Max(raw, p1), p2)); // median of 3 removes octave slips
        p2 = p1; p1 = raw;
        if (med > 0)
        {
            heard = Math.Min(heard + 1, 2500);
            logAvg += (Math.Log(rate / med) - logAvg) / heard;
        }
        return med;
    }

    // hist entries describe the sound about 24 ms (window centre plus median delay) before they were made
    float PeriodAt(long t)
    {
        long h = Math.Min(w / Hop, (t + (PitchWin / 2 + 90) * Dec / 1 + Hop) / Hop);
        return hist[h & (Size / Hop - 1)];
    }

    float At(double t)
    {
        long i = (long)Math.Floor(t); float f = (float)(t - i);
        float a = x[(i - 1) & Mask], b = x[i & Mask], c = x[(i + 1) & Mask], d = x[(i + 2) & Mask];
        return b + 0.5f * f * (c - a + f * (2 * a - 5 * b + 4 * c - d + f * (3 * (b - c) + d - a)));
    }

    void FindMarks()
    {
        while (true)
        {
            var last = markCount == 0 ? new Mark(Math.Max(0, w - Latency), rate / 200, false) : marks[(markCount - 1) % marks.Length];
            if (last.Pos < w - Latency * 3) last = new Mark(w - Latency, rate / 200, false);
            float per = PeriodAt(last.Pos + last.Period);
            Mark next;
            if (per > 0)
            {
                int T = Math.Clamp((int)per, rate / 500, MaxT);
                if (last.Pos + T + T / 4 + T / 2 + 2 > w) return;
                long at = last.Pos + T; double score = double.MinValue;
                int span = last.Voiced ? T / 7 : T / 2;
                for (int s = -span; s <= span; s++)
                {
                    long c = last.Pos + T + s; double v;
                    if (last.Voiced)
                    {
                        double ab = 0, aa = 1e-9, bb = 1e-9;
                        for (int j = -T / 2; j < T / 2; j += 2) { float a = x[(last.Pos + j) & Mask], b = x[(c + j) & Mask]; ab += a * b; aa += a * a; bb += b * b; }
                        v = ab / Math.Sqrt(aa * bb) + 0.12 * Math.Abs(x[c & Mask]) / Math.Sqrt(bb / (T / 2));
                    }
                    else v = Math.Abs(x[c & Mask]);
                    if (v > score) { score = v; at = c; }
                }
                next = new(at, T, true);
            }
            else
            {
                int T = rate / 200;
                if (last.Pos + 3 * T > w) return;
                next = new(last.Pos + T, T, false);
            }
            marks[markCount++ % marks.Length] = next;
        }
    }

    Mark Nearest(double t)
    {
        var best = marks[(markCount - 1) % marks.Length];
        for (int i = markCount - 2; i >= Math.Max(0, markCount - marks.Length + 1); i--)
        {
            var m = marks[i % marks.Length];
            if (Math.Abs(m.Pos - t) > Math.Abs(best.Pos - t)) break;
            best = m;
        }
        return best;
    }

    void Place(VoiceParams p)
    {
        FindMarks();
        if (markCount == 0) return;
        double own = heard < 8 ? 120 : OwnPitch;
        // throat size relative to a typical 115 Hz man (1.0) and 210 Hz woman (1.17)
        double ownSize = 1 + 0.17 * Math.Clamp(Math.Log2(own / 115) / 0.869, -0.3, 1.6);
        double F = Math.Clamp(p.Formant.Value / (p.Target.Value > 0 ? 1 + (ownSize - 1) * p.Match.Value / 100 : 1), 0.6, 1.8);
        double range = p.Range.Value / 100, whisper = p.Whisper.Value / 100, rough = p.Rough.Value / 100;
        lfo += 2 * Math.PI * p.WobbleRate.Value * Hop / rate;
        double wob = Math.Pow(2, Math.Sin(lfo) * p.Wobble.Value / 100 * 2.5 / 12);

        double Out(double f0)
        {
            double c = p.Target.Value > 0 ? p.Target.Value : own * Math.Pow(2, p.Pitch.Value / 12);
            return Math.Clamp(c * Math.Pow(f0 / own, range) * wob, 45, 700);
        }
        void Lay(float[] dst, ref double ts, double ratio, double amp, int mode)
        {
            if (ts < w - Latency) ts = w - Latency + 64;
            while (true)
            {
                var m = Nearest(ts);
                double T = m.Period, half = m.Voiced ? T / F : T;
                if (ts > w - 1 - Math.Max(T, T * F) - 4 || ts > w - Latency + Hop + MaxT / 0.6) return;
                double step = m.Voiced ? rate / (Out(rate / T) * ratio) : T, g = amp;
                if (mode == 2) { step = rate / 420.0 * (0.4 + 1.2 * rnd.NextDouble()); g *= (rnd.Next(2) * 2 - 1) * 0.8; }
                else if (m.Voiced)
                {
                    if (rough > 0) { step *= 1 + rough * 0.16 * (rnd.NextDouble() * 2 - 1); g *= 1 - rough * 0.55 * rnd.NextDouble(); }
                    g *= Math.Clamp(Math.Sqrt(step / half), 0.4, 1.5);
                }
                if (amp > 0)
                {
                    long a = Math.Max((long)Math.Ceiling(ts - half), w - Latency), b = (long)Math.Floor(ts + half);
                    for (long i = a; i <= b; i++)
                    {
                        double u = i - ts;
                        dst[i & Mask] += (float)(g * (0.5 + 0.5 * Math.Cos(Math.PI * u / half))) * At(m.Pos + u * F);
                    }
                }
                ts += step;
            }
        }
        Lay(main, ref tsMain, 1, 1 - whisper, 0);
        Lay(sub, ref tsSub, 0.5, p.Sub.Value / 100 * (1 - whisper), 1);
        Lay(air, ref tsAir, 1, whisper, 2);
    }
}

/// <summary>Shifter plus the effects that turn it into a character.</summary>
public sealed class VoiceChanger(int rate)
{
    readonly VoiceShifter shift = new(rate);
    readonly Biquad bass = new(), treble = new(), hp1 = new(), hp2 = new(), lpa = new(), lpb = new(), airHp = new(), noHum = new();
    readonly float[] chorus = new float[8192], delay = new float[rate], combBuf = new float[4 * 4096], apBuf = new float[2 * 1024], combLp = new float[4];
    static readonly int[] Comb = [1687, 1931, 2053, 2251], Ap = [556, 341];
    readonly Random rnd = new(3);
    (double, double, double, double) key; long t; double ring, lfo; float envIn = 1e-4f, envOut = 1e-4f, breathEnv, match = 1;
    public double OwnPitch => shift.OwnPitch;

    public void Process(float[] x, int n, VoiceParams p)
    {
        var k = (p.Bass.Value, p.Treble.Value, p.LowCut.Value, p.HighCut.Value);
        if (k != key || t == 0)
        {
            key = k;
            bass.Shelf(rate, 220, k.Item1, false); treble.Shelf(rate, 4000, k.Item2, true);
            hp1.Pass(rate, Math.Max(20, k.Item3), 0.6, true); hp2.Pass(rate, Math.Max(20, k.Item3), 1.1, true);
            lpa.Pass(rate, Math.Min(k.Item4, rate * 0.45), 0.6, false); lpb.Pass(rate, Math.Min(k.Item4, rate * 0.45), 1.1, false);
            airHp.Pass(rate, 3500, 0.7, true); noHum.Pass(rate, 25, 0.7, true);
        }
        float slow = 1 - StripDsp.Coef(rate, 0.25), fast = 1 - StripDsp.Coef(rate, 0.012);
        for (int i = 0; i < n; i++) envIn += (x[i] * x[i] - envIn) * slow;
        shift.Process(x, n, p);

        float br = (float)p.Breath.Value / 100, dr = (float)p.Drive.Value / 100, rg = (float)p.Ring.Value / 100, ch = (float)p.Chorus.Value / 100,
              dl = (float)p.Delay.Value / 100, rv = (float)p.Reverb.Value / 100;
        bool lc = k.Item3 > 20, hc = k.Item4 < 19000;
        int dLen = (int)(rate * 0.27);
        for (int i = 0; i < n; i++, t++)
        {
            float v = noHum.Run(x[i], 0);
            breathEnv += (Math.Abs(v) - breathEnv) * fast;
            if (br > 0) v = v * (1 - br * 0.25f) + airHp.Run((float)rnd.NextDouble() * 2 - 1, 0) * breathEnv * br * 0.55f;
            if (rg > 0) { ring += 2 * Math.PI * p.RingFreq.Value / rate; if (ring > 6.2832) ring -= 2 * Math.PI; v = v * (1 - rg) + v * (float)Math.Sin(ring) * 1.4f * rg; }
            v = treble.Run(bass.Run(v, 0), 0);
            if (lc) v = hp2.Run(hp1.Run(v, 0), 0);
            if (dr > 0) { float d = 1 + dr * dr * 40; v = v * (1 - dr) + MathF.Tanh(v * d) / MathF.Pow(d, 0.72f) * dr; }
            if (hc) v = lpb.Run(lpa.Run(v, 0), 0);
            // keep the changed voice as loud as the original
            envOut += (v * v - envOut) * slow;
            float want = Math.Clamp(MathF.Sqrt((envIn + 1e-8f) / (envOut + 1e-8f)), 0.2f, 4);
            match += (want - match) * slow; v *= match;
            if (ch > 0)
            {
                chorus[t & 8191] = v; lfo += 2 * Math.PI * 0.7 / rate; float c = 0;
                for (int j = 0; j < 3; j++)
                {
                    double back = rate * (0.017 + 0.007 * j + 0.0035 * Math.Sin(lfo * (1 + 0.23 * j) + j * 2.1)); long b = (long)back; float f = (float)(back - b);
                    c += chorus[(t - b) & 8191] * (1 - f) + chorus[(t - b - 1) & 8191] * f;
                }
                v = v * (1 - 0.35f * ch) + c * 0.42f * ch;
            }
            if (dl > 0) { int q = (int)(t % dLen); float old = delay[q]; delay[q] = v + old * 0.45f * dl; v += old * 0.6f * dl; }
            if (rv > 0)
            {
                float wet = 0;
                for (int j = 0; j < 4; j++)
                {
                    int at = j * 4096 + (int)(t % Comb[j]); float o = combBuf[at];
                    combLp[j] += (o - combLp[j]) * 0.45f;
                    combBuf[at] = v * 0.3f + combLp[j] * (0.7f + 0.22f * rv); wet += o;
                }
                for (int j = 0; j < 2; j++) { int at = j * 1024 + (int)(t % Ap[j]); float o = apBuf[at]; apBuf[at] = wet + o * 0.5f; wet = o - wet * 0.5f; }
                v = v * (1 - 0.35f * rv) + wet * rv * 0.7f;
            }
            x[i] = float.IsFinite(v) ? v : 0;
        }
    }
}
