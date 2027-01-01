using FretStudio.Music;

namespace FretStudio.Audio;

/// <summary>Advance on a stable target pitch, not on elapsed time. Repeated
/// pitches require a release so a sustained note can only count once.</summary>
public sealed class Follow
{
    readonly (int Bar, int Step, int Pitch, int Pass)[] targets;
    int cursor,
        matched,
        armAfter = -1;

    public Follow(Score song, int first, int last, int step = 0, int playsPerBar = 1)
    {
        var sequence = new List<(int, int, int, int)>();
        for (int i = Math.Max(0, first); i <= Math.Min(last, song.Bars.Count - 1); i++)
        for (int pass = 1; pass <= Math.Clamp(playsPerBar, 1, 4); pass++)
            foreach (var hit in song.Bars[i].Hits)
                if (i > first || pass > 1 || hit.Step >= step)
                    sequence.Add((i, hit.Step, hit.Notes.Max(t => hit.AttackPitch(t, song.Capo)), pass));
        targets = sequence.ToArray();
    }

    public int Count => targets.Length;
    public int Passed => cursor;
    public bool Finished => cursor >= targets.Length;
    public (int Bar, int Step, int Pitch, int Pass) Target => targets[cursor];

    public bool Update(PitchReading? pitch)
    {
        if (Finished)
            return false;
        if (pitch == null || pitch.Value.Midi != armAfter)
            armAfter = -1;
        if (
            pitch is not { Confidence: >= .8 } p
            || Math.Abs(p.Cents) > 42
            || p.Midi != Target.Pitch
            || p.Midi == armAfter
        )
        {
            matched = 0;
            return false;
        }
        if (++matched < 2)
            return false;
        armAfter = p.Midi;
        matched = 0;
        cursor++;
        return true;
    }
}
