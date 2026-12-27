using System.Globalization;
using FretStudio.Music;

internal static class GridReference
{
    // Optional independent reference. First line: nominal BPM and meter.
    // Remaining lines: sixteenth index, real onset in seconds, MIDI pitches.
    // Only the nominal score is passed to the listener. Timestamps are held
    // separately for evaluating expressive timing and unmetered starts.
    internal static Score Read(string file, Dictionary<int, double> stamps)
    {
        var lines = File.ReadLines(file).Where(x => !string.IsNullOrWhiteSpace(x) && !x.StartsWith('#')).ToArray();
        if (lines.Length < 2)
            throw new InvalidDataException($"Empty reference in {file}");
        var header = lines[0]
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(x => int.Parse(x, CultureInfo.InvariantCulture))
            .ToArray();
        if (header.Length != 3 || header[2] is not (4 or 8) || header[1] is < 1 or > 12)
            throw new InvalidDataException($"Expected BPM, numerator, denominator in {file}");
        var song = new Score
        {
            Title = Path.GetFileNameWithoutExtension(file),
            Bpm = header[0],
            Numerator = header[1],
            Denominator = header[2],
        };
        var attacks = new List<Attack>();
        int previous = -1;
        double lastTime = -1;
        foreach (var row in lines.Skip(1))
        {
            var fields = row.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length is < 3 or > 8)
                throw new InvalidDataException($"Expected a step, a timestamp and one to six pitches in {file}");
            int step = int.Parse(fields[0], CultureInfo.InvariantCulture);
            double t = double.Parse(fields[1], CultureInfo.InvariantCulture);
            if (step <= previous || t <= lastTime || !double.IsFinite(t) || t < 0)
                throw new InvalidDataException(file);
            stamps.Add(step, t);
            foreach (string value in fields.Skip(2))
            {
                int pitch = int.Parse(value, CultureInfo.InvariantCulture);
                if (pitch is < 40 or > 88)
                    throw new InvalidDataException($"Pitch outside guitar range in {file}");
                attacks.Add(new(step, 1, pitch));
            }
            previous = step;
            lastTime = t;
        }
        song.Bars = Fingering.Arrange(attacks, song.BarSize);
        song.Validate();
        if (song.Bars.Sum(b => b.Hits.Count) != stamps.Count)
            throw new InvalidDataException($"An attack is missing from the arranged reference in {file}");
        return song;
    }
}
