using System.Buffers.Binary;
using NAudio.Dsp;

namespace FretStudio.Services;

// Some USB interfaces only expose stereo or a fixed sample rate. Keep the
// chosen endpoint, convert its interleaved PCM and maintain phase between
// packets. Native 22.05 kHz mono avoids the resampler entirely.
internal sealed class InputPcm
{
    readonly float[] mono = new float[1024];
    readonly int channels;
    readonly WdlResampler? sampler;
    readonly Microphone.StreamSamples send;

    public InputPcm(int rate, int channels, Microphone.StreamSamples receive)
    {
        if (channels is not (1 or 2) || rate is not (ScoreFollower.Rate or 44100 or 48000))
            throw new InvalidDataException("不支持此输入格式。");
        this.channels = channels;
        send = receive;
        if (rate == ScoreFollower.Rate)
            return;
        sampler = new WdlResampler();
        sampler.SetMode(true, 2, false);
        sampler.SetFilterParms();
        sampler.SetFeedMode(true);
        sampler.SetRates(rate, ScoreFollower.Rate);
    }

    public void Push(ReadOnlySpan<byte> pcm)
    {
        int stride = channels * 2;
        while (pcm.Length >= stride)
        {
            int n = Math.Min(mono.Length, pcm.Length / stride);
            int offset = 0;
            var target = mono;
            if (sampler != null)
                n = sampler.ResamplePrepare(n, 1, out target, out offset);
            if (n <= 0)
                throw new InvalidDataException("无法转换麦克风音频。");
            for (int i = 0; i < n; i++)
            {
                float value = BinaryPrimitives.ReadInt16LittleEndian(pcm);
                if (channels == 2)
                    value = (value + BinaryPrimitives.ReadInt16LittleEndian(pcm[2..])) * .5f;
                target[offset + i] = value / 32768f;
                pcm = pcm[stride..];
            }
            int used = sampler?.ResampleOut(mono, 0, n, mono.Length, 1) ?? n;
            if (used > 0)
                send(mono.AsSpan(0, used));
        }
    }
}
