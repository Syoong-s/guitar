namespace FretStudio.Audio;

// Short, diffuse cabinet reflections for the synthesized guitar only.
// Use four mutually prime delays and a loss-filtered orthogonal feedback
// matrix. The click, tuner and original recording never enter this network.
internal sealed class GuitarRoom
{
    sealed class Delay(int length)
    {
        readonly float[] data = new float[length];
        int cursor;
        float damped;

        internal void Reset()
        {
            Array.Clear(data);
            cursor = 0;
            damped = 0;
        }

        internal float Read()
        {
            damped += .6f * (data[cursor] - damped);
            return damped;
        }

        internal void Write(float sample)
        {
            data[cursor] = sample;
            if (++cursor == data.Length)
                cursor = 0;
        }
    }

    readonly Delay a = new(1091),
        b = new(1481),
        c = new(1997),
        d = new(2617);
    readonly float[] early = new float[1024];
    float energy,
        recent;
    int index,
        remaining;
    internal bool Active => remaining > 0;

    internal void Reset()
    {
        if (!Active)
            return;
        energy = recent = 0;
        a.Reset();
        b.Reset();
        c.Reset();
        d.Reset();
        Array.Clear(early);
        index = remaining = 0;
    }

    internal float Next(float input)
    {
        if (input != 0)
            remaining = Player.Rate / 3;
        else if (remaining <= 0)
            return 0;
        else if (remaining == 1)
        {
            Reset();
            return 0;
        }
        else
            remaining--;
        float first =
            early[(index - 263) & 1023] - .72f * early[(index - 577) & 1023] + .69f * early[(index - 881) & 1023];
        early[index] = input;
        index = (index + 1) & 1023;
        float x = a.Read(),
            y = b.Read(),
            z = c.Read(),
            w = d.Read();
        float mix = .5f * (x + y + z + w);
        float feed = input + .38f * first;
        a.Write(feed + .67f * (mix - x));
        b.Write(-feed + .66f * (mix - y));
        c.Write(feed + .62f * (mix - z));
        d.Write(feed + .6f * (mix - w));
        float wet = .024f * first + .045f * (mix - y - z);
        // Compare the last few ms with the preceding phrase. Keep the
        // reflections behind a fresh attack and let them emerge as the
        // player releases the string. Feedback stays below unity.
        float power = input * input;
        energy += .00019f * (power - energy);
        recent += .0051f * (power - recent);
        float tail = Math.Clamp((energy - recent) / (energy + .000007f), 0, 1);
        return .991f * input + wet * (1 + tail * tail * 5.3f) * Math.Min(1, remaining / 660f);
    }
}
