using NAudio.Wave;

namespace FretStudio.Services;

// Both ears advance inside a single output callback. There is no second
// device clock, no re-decoding of the file, and no full-length render.
internal sealed class ComparisonSource : ISampleProvider
{
    const int Block = 2048;
    readonly float[] right = new float[Block];
    readonly float[] stereo = new float[Block + 4];
    readonly Player player;
    readonly GuitarPreview stem;
    readonly float gain;
    int position,
        remaining;
    public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(Player.Rate, 2);

    internal ComparisonSource(Score score, int cue, GuitarPreview clip, double origin)
    {
        stem = clip;
        double time = score.TimeAt(cue);
        position = (int)Math.Round((time + origin) * Player.Rate);
        remaining = Math.Min(2 * clip.Samples - position, (int)Math.Ceiling((score.Seconds - time) * Player.Rate));
        if (remaining <= 0)
            throw new InvalidDataException("这个位置已超出吉他音轨，请选择较早的小节。");
        player = new Player(score) { Volume = .86 };
        player.Seek(cue);
        player.Play();
        // A single bounded gain for the audition preserves dynamics and
        // avoids amplifying the noise floor during a pause.
        double sum = 0;
        int samples = 0;
        for (int i = 0; i < 12; i++)
        {
            int start = (position + i * Player.Rate / 3) / 2;
            int n = clip.ReadStereo(start, stereo);
            if (n <= 0)
                break;
            for (int j = 0; j < n * 2; j++)
                sum += stereo[j] * stereo[j];
            samples += 2 * n;
        }
        gain = (float)Math.Clamp(.064 / Math.Sqrt(sum / Math.Max(1, samples) + 1e-7), .4, 3.6);
    }

    public int Read(float[] buffer, int offset, int count)
    {
        int total = Math.Min(remaining, count / 2),
            written = 0;
        while (written < total)
        {
            int n = Math.Min(total - written, Block);
            player.Render(right.AsSpan(0, n));
            int read = stem.ReadStereo(position / 2, stereo);
            int phase = position & 1;
            for (int i = 0; i < n; i++)
            {
                int a = (phase + i) & ~1;
                int b = Math.Min(a + 2, 2 * read - 2);
                float x = (stereo[a] + stereo[a + 1]) * .5f;
                if (((phase + i) & 1) != 0)
                    x = .5f * x + .25f * (stereo[b] + stereo[b + 1]);
                buffer[offset++] = Math.Clamp(x * gain, -1, 1);
                buffer[offset++] = right[i];
            }
            position += n;
            written += n;
        }
        remaining -= written;
        return written * 2;
    }
}
