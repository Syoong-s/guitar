namespace FretStudio.Audio;

// Produce early reflections only from the notes being played. All-pass
// sections vary the phase of the side signal without adding another
// pitch. L+R cancels it, including on devices with a single speaker.
internal sealed class GuitarImage
{
    sealed class AllPass(int delay, float feedback)
    {
        readonly float[] buffer = new float[delay];
        int index;

        internal void Clear()
        {
            Array.Clear(buffer);
            index = 0;
        }

        internal float Next(float input)
        {
            float output = buffer[index] - feedback * input;
            buffer[index] = input + feedback * output;
            if (++index == delay)
                index = 0;
            return output;
        }
    }

    readonly AllPass a = new(173, .41f),
        b = new(337, -.52f),
        c = new(641, .38f);
    int left;

    internal void Reset()
    {
        if (left == 0)
            return;
        left = 0;
        a.Clear();
        b.Clear();
        c.Clear();
    }

    internal float Next(float input)
    {
        if (input != 0)
            left = Player.Rate / 4;
        else if (left <= 1)
        {
            Reset();
            return 0;
        }
        else
            left--;
        return a.Next(b.Next(c.Next(input)));
    }
}
