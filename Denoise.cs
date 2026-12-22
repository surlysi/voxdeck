using System.Runtime.InteropServices;

namespace Mixer;

/// <summary>RNNoise: a small neural network that keeps speech and removes everything else, 10 ms at a time.</summary>
public sealed class Denoiser
{
    const int Frame = 480;
    [DllImport("rnnoise", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr rnnoise_create(IntPtr model);
    [DllImport("rnnoise", CallingConvention = CallingConvention.Cdecl)] static extern void rnnoise_destroy(IntPtr st);
    [DllImport("rnnoise", CallingConvention = CallingConvention.Cdecl)] static extern float rnnoise_process_frame(IntPtr st, float[] o, float[] i);

    readonly IntPtr state = rnnoise_create(IntPtr.Zero);
    readonly float[] input = new float[Frame], output = new float[Frame], dry = new float[Frame];
    int n, hold;
    float gain = 1;

    ~Denoiser() => rnnoise_destroy(state);

    /// <param name="amount">0..1. Below 1, some of the original stays in, limiting how far noise is pushed down.</param>
    /// <param name="pauses">0..1. How far to turn down when the network hears no speech.</param>
    public void Process(float[] x, int frames, float amount, float pauses)
    {
        float keep = amount >= 0.995f ? 0 : MathF.Pow(10, -amount * 50 / 20), quiet = MathF.Pow(10, -40 * pauses / 20);
        for (int i = 0; i < frames; i++)
        {
            float target = hold > 0 ? 1 : quiet;
            gain += (target - gain) * (target > gain ? 0.006f : 0.0003f);
            float v = float.IsFinite(x[i]) ? x[i] : 0;
            x[i] = (output[n] / 32767 * (1 - keep) + dry[n] * keep) * gain;
            // the network answers one frame late, so the original waits for it
            dry[n] = input[n] / 32767;
            input[n] = Math.Clamp(v, -1, 1) * 32767;
            if (++n < Frame) continue;
            n = 0;
            float speech = rnnoise_process_frame(state, output, input);
            hold = speech > 0.45f ? 28 : hold - 1;
        }
        GC.KeepAlive(this);
    }
}
