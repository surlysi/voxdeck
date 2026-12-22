namespace Mixer;

/// <summary>In-place radix-2 FFT.</summary>
public sealed class Fft
{
    readonly int n; readonly float[] cos, sin; readonly int[] rev;
    public Fft(int size)
    {
        n = size; cos = new float[n / 2]; sin = new float[n / 2]; rev = new int[n];
        int bits = System.Numerics.BitOperations.Log2((uint)n);
        for (int i = 0; i < n / 2; i++) { cos[i] = (float)Math.Cos(2 * Math.PI * i / n); sin[i] = (float)Math.Sin(2 * Math.PI * i / n); }
        for (int i = 0; i < n; i++) { int r = 0; for (int b = 0; b < bits; b++) if ((i >> b & 1) != 0) r |= 1 << (bits - 1 - b); rev[i] = r; }
    }
    public void Run(float[] re, float[] im, bool inverse)
    {
        for (int i = 0; i < n; i++) if (rev[i] > i) { (re[i], re[rev[i]]) = (re[rev[i]], re[i]); (im[i], im[rev[i]]) = (im[rev[i]], im[i]); }
        for (int len = 2; len <= n; len <<= 1)
        {
            int half = len / 2, step = n / len;
            for (int s = 0; s < n; s += len)
                for (int k = 0; k < half; k++)
                {
                    float c = cos[k * step], d = inverse ? sin[k * step] : -sin[k * step];
                    int a = s + k, b = a + half;
                    float tr = re[b] * c - im[b] * d, ti = re[b] * d + im[b] * c;
                    re[b] = re[a] - tr; im[b] = im[a] - ti; re[a] += tr; im[a] += ti;
                }
        }
        if (inverse) for (int i = 0; i < n; i++) { re[i] /= n; im[i] /= n; }
    }
}

/// <summary>
/// Works on short overlapping spectra (1024 samples, 75% overlap). In order: an adaptive filter
/// that learns the speaker-to-mic path and subtracts it, a suppressor for what is left of that
/// echo, steady-noise reduction, and late-reverb reduction.
/// </summary>
public sealed class SpectralCleaner
{
    const int N = 1024, Hop = 256, Bins = N / 2 + 1, Taps = 36, Bands = 19, RevLag = 9;
    readonly Fft fft = new(N);
    readonly float[] win = new float[N], mic = new float[N], far = new float[N], ola = new float[N];
    readonly float[] re = new float[N], im = new float[N], fr = new float[N], fi = new float[N];
    // echo filter: background learns freely, foreground only takes over improvements
    readonly float[] xr = new float[Taps * Bins], xi = new float[Taps * Bins], pow = new float[Bins];
    readonly float[] br = new float[Taps * Bins], bi = new float[Taps * Bins], wr = new float[Taps * Bins], wi = new float[Taps * Bins];
    readonly float[] yr = new float[Bins], yi = new float[Bins], zr = new float[Bins], zi = new float[Bins], echoPow = new float[Bins];
    readonly double[] eF = new double[Bands], eB = new double[Bands], eD = new double[Bands];
    // noise and reverb
    readonly float[] noise = new float[Bins], pres = new float[Bins], prior = new float[Bins], smooth = new float[Bins];
    readonly float[][] past = Enumerable.Range(0, RevLag).Select(_ => new float[Bins]).ToArray();
    int fill, head, frame, quiet = 1000;

    public SpectralCleaner() { for (int i = 0; i < N; i++) win[i] = (float)Math.Sqrt(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / N)); }

    static int BandOf(int k) => Math.Min(Bands - 1, k < 32 ? k / 8 : 4 + (k - 32) / 32);

    /// <param name="x">Mic, replaced by the cleaned signal 1024 samples late.</param>
    /// <param name="r">What the speakers are playing.</param>
    public void Process(float[] x, float[] r, int n, float noiseAmt, float echoAmt, float roomAmt)
    {
        for (int i = 0; i < n; i++)
        {
            int p = N - Hop + fill;
            float o = ola[fill];
            mic[p] = x[i]; far[p] = r[i];
            x[i] = o;
            if (++fill < Hop) continue;
            fill = 0;
            Array.Copy(ola, Hop, ola, 0, N - Hop); Array.Clear(ola, N - Hop, Hop);
            Frame(noiseAmt, echoAmt, roomAmt);
            Array.Copy(mic, Hop, mic, 0, N - Hop); Array.Copy(far, Hop, far, 0, N - Hop);
        }
    }

    void Frame(float na, float ea, float ra)
    {
        float farPow = 0;
        for (int i = 0; i < N; i++) { re[i] = mic[i] * win[i]; fr[i] = far[i] * win[i]; im[i] = fi[i] = 0; farPow += fr[i] * fr[i]; }
        fft.Run(re, im, false);
        if (ea > 0) { quiet = farPow > 1e-5f ? 0 : quiet + 1; fft.Run(fr, fi, false); CancelEcho(ea); }

        var old = past[frame % RevLag];
        float noiseFloor = MathF.Pow(10, -16 * na / 20), roomFloor = MathF.Pow(10, -16 * ra / 20), echoFloor = MathF.Pow(10, -45 * ea / 20);
        for (int k = 0; k < Bins; k++)
        {
            float p = re[k] * re[k] + im[k] * im[k] + 1e-10f, g = 1;
            if (ea > 0 && echoPow[k] > 0) g *= Math.Max(echoFloor, MathF.Sqrt(Math.Max(0, 1 - ea * 0.5f * echoPow[k] / p)));

            // noise tracking (Gerkmann & Hendriks): follow the spectrum only where speech is unlikely
            if (frame < 12) noise[k] = frame == 0 ? p : noise[k] + (p - noise[k]) / (frame + 1);
            float post = p / noise[k];
            float prob = 1 / (1 + 32.6f * MathF.Exp(-Math.Min(post, 60) * 0.969f));
            pres[k] += (prob - pres[k]) * 0.04f;
            if (pres[k] > 0.99f) prob = Math.Min(prob, 0.99f);
            noise[k] = Math.Max(1e-10f, noise[k] + (1 - prob) * (p - noise[k]) * 0.07f);
            if (na > 0)
            {
                float xi_ = 0.97f * prior[k] + 0.03f * Math.Max(0, post - 1);
                float gn = xi_ / (1 + xi_);
                prior[k] = gn * gn * post;
                g *= Math.Max(noiseFloor, gn);
            }
            // reverb: what the room keeps ringing is predicted from ~50 ms earlier
            smooth[k] += (p - smooth[k]) * 0.35f;
            if (ra > 0) g *= Math.Max(roomFloor, MathF.Sqrt(Math.Max(0, 1 - ra * 0.55f * old[k] / p)));
            old[k] = smooth[k];
            re[k] *= g; im[k] *= g;
        }
        frame++;
        im[0] = im[N / 2] = 0;
        for (int k = 1; k < N / 2; k++) { re[N - k] = re[k]; im[N - k] = -im[k]; }
        fft.Run(re, im, true);
        for (int i = 0; i < N; i++) ola[i] += re[i] * win[i] * 0.5f;
    }

    void CancelEcho(float amount)
    {
        head = (head + Taps - 1) % Taps;
        int h = head * Bins;
        Array.Copy(fr, 0, xr, h, Bins); Array.Copy(fi, 0, xi, h, Bins);
        Array.Clear(yr); Array.Clear(yi); Array.Clear(zr); Array.Clear(zi); Array.Clear(pow);
        if (quiet > Taps + 8) { for (int k = 0; k < Bins; k++) echoPow[k] *= 0.8f; return; }
        for (int t = 0; t < Taps; t++)
        {
            int a = (head + t) % Taps * Bins, w = t * Bins;
            for (int k = 0; k < Bins; k++)
            {
                float r = xr[a + k], i = xi[a + k];
                yr[k] += wr[w + k] * r - wi[w + k] * i; yi[k] += wr[w + k] * i + wi[w + k] * r;
                zr[k] += br[w + k] * r - bi[w + k] * i; zi[k] += br[w + k] * i + bi[w + k] * r;
                pow[k] += r * r + i * i;
            }
        }
        Span<double> f = stackalloc double[Bands], b = stackalloc double[Bands], d = stackalloc double[Bands];
        f.Clear(); b.Clear(); d.Clear();
        for (int k = 0; k < Bins; k++)
        {
            int q = BandOf(k);
            d[q] += re[k] * re[k] + im[k] * im[k];
            float u = re[k] - yr[k], v = im[k] - yi[k]; f[q] += u * u + v * v;
            zr[k] = re[k] - zr[k]; zi[k] = im[k] - zi[k]; b[q] += zr[k] * zr[k] + zi[k] * zi[k];
        }
        for (int q = 0; q < Bands; q++) { eF[q] += (f[q] - eF[q]) * 0.06; eB[q] += (b[q] - eB[q]) * 0.06; eD[q] += (d[q] - eD[q]) * 0.06; }
        for (int t = 0; t < Taps; t++)
        {
            int a = (head + t) % Taps * Bins, w = t * Bins;
            for (int k = 0; k < Bins; k++)
            {
                float mu = 0.35f / (pow[k] + 1e-3f), r = xr[a + k], i = xi[a + k];
                br[w + k] += mu * (zr[k] * r + zi[k] * i); bi[w + k] += mu * (zi[k] * r - zr[k] * i);
            }
        }
        float linear = Math.Min(1, amount * 2);
        for (int k = 0; k < Bins; k++)
        {
            int q = BandOf(k);
            if (eB[q] < eF[q] * 0.9 && eB[q] < eD[q]) Copy(br, bi, wr, wi, k);
            else if (eB[q] > eF[q] * 2) Copy(wr, wi, br, bi, k); // confused by someone talking: go back
            float y = yr[k] * yr[k] + yi[k] * yi[k];
            echoPow[k] = Math.Max(y, echoPow[k] * 0.75f);
            if (eF[q] <= eD[q] * 1.05) { re[k] -= linear * yr[k]; im[k] -= linear * yi[k]; }
        }
        for (int q = 0; q < Bands; q++) if (eB[q] < eF[q] * 0.9 && eB[q] < eD[q]) eF[q] = eB[q]; else if (eB[q] > eF[q] * 2) eB[q] = eF[q];
    }

    static void Copy(float[] ar, float[] ai, float[] cr, float[] ci, int k)
    { for (int w = k; w < ar.Length; w += Bins) { cr[w] = ar[w]; ci[w] = ai[w]; } }
}
