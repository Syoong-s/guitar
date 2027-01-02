using System.Globalization;
using System.Xml.Linq;
using FretStudio.Audio;
using FretStudio.Music;

namespace FretStudio.Formats;

// MusicXML 4.0 represents each leg by a relative interval in semitones.
// The release following a two-semitone bend therefore has alter -2.
internal sealed class WrittenBends
{
    readonly record struct Gesture(int Start, int Length, BendMotion[] Moves);

    readonly Dictionary<(int Step, int String), Gesture> notes = [];

    readonly record struct Technique(string Type, short[] Curve, string Text);

    readonly Dictionary<(int Step, int String), Technique> techniques = [];
    internal const string SlideType = "FretStudio.SlideCents",
        ArmType = "FretStudio.TremoloBarCents",
        BendType = "FretStudio.BendCents",
        VibratoType = "FretStudio.VibratoCents";
    readonly Gesture[] current = new Gesture[7];

    internal WrittenBends(PerformanceMap? performance)
    {
        if (performance == null)
            return;
        for (int i = 0; i < performance.Notes.Length; i++)
        {
            ref readonly var n = ref performance.Notes[i];
            if (n.Cents == null)
                continue;
            var key = (n.Written, n.String);
            var guide = performance.Guides[i];
            if (n.Slide)
            {
                string label = guide?.Action switch
                {
                    StringAction.HammerOn => "hammer-on",
                    StringAction.PullOff => "pull-off",
                    _ => "slide",
                };
                techniques[key] = new(SlideType, n.Cents, label);
                continue;
            }
            if (n.TremoloBar || guide?.Action == StringAction.Vibrato)
            {
                techniques[key] = n.TremoloBar
                    ? new(ArmType, n.Cents, "tremolo bar")
                    : new(VibratoType, n.Cents, "vibrato");
                continue;
            }
            var moves = Motions(n.Cents, guide is { Action: StringAction.Bend, Amount: 50 });
            if (moves.Length > 0)
            {
                notes[key] = new(n.Written, Math.Max(1, (int)Math.Round(n.End) - n.Written), moves);
                // Standard bend legs round to playable intervals. Preserve
                // the continuous motion too, including a vibrato at the top.
                techniques[key] = new(BendType, n.Cents, "");
            }
        }
    }

    internal static BendMotion[] Motions(short[] path, bool quarter)
    {
        var moves = BendMotion.Describe(path);
        if (moves.Length != 0 || !quarter || path.Max() < 48 || path[0] > 25)
            return moves;
        int top = Array.IndexOf(path, path.Max());
        double peak = top / (path.Length - 1d);
        BendMotion rise = new(0, peak, 0, 50);
        return path[^1] <= 18 ? [rise, new(peak, 1, 50, 0)] : [rise];
    }

    // A slide is a single sounding string. A second written attack or
    // a nine-semitone bend would give the player the wrong instruction.
    internal XElement? Play(int step, int line) =>
        techniques.TryGetValue((step, line), out var technique)
            ? new XElement(
                "play",
                new XElement(
                    "other-play",
                    new XAttribute("type", technique.Type),
                    string.Join(" ", technique.Curve.Select(x => x.ToString(CultureInfo.InvariantCulture)))
                )
            )
            : null;

    internal IEnumerable<XElement> At(int step, int length, int line, bool tied, int fret = 0)
    {
        if (!tied)
            current[line] = notes.GetValueOrDefault((step, line));
        if (!tied && techniques.TryGetValue((step, line), out var technique) && technique.Type != BendType)
        {
            string label = technique.Text;
            if (technique.Type == SlideType)
                label += " " + SlideRoute.Trace(technique.Curve, fret).Frets;
            yield return new XElement("other-technical", label);
            yield break;
        }
        var note = current[line];
        if (note.Length == 0)
            yield break;
        foreach (var move in note.Moves)
        {
            if (move.To == 0)
            {
                if (!tied)
                    yield return new XElement(
                        "bend",
                        new XElement("bend-alter", move.End / 100d),
                        new XElement("pre-bend")
                    );
                continue;
            }
            // Split the excursion across tied glyphs. Their intervals sum
            // to the intended bend, even when another string is re-picked.
            double first = note.Start + note.Length * move.From,
                last = note.Start + note.Length * move.To;
            double a = Math.Max(first, step),
                b = Math.Min(last, step + length);
            if (b <= a)
                continue;
            int Amount(double x) => (int)Math.Round((x - first) / (last - first) * (move.End - move.Start));
            int delta = Amount(b) - Amount(a);
            if (delta == 0)
                continue;
            yield return new XElement(
                "bend",
                new XAttribute("first-beat", Math.Round(100 * (a - step) / length, 2)),
                new XAttribute("last-beat", Math.Round(100 * (b - step) / length, 2)),
                new XElement("bend-alter", delta / 100d),
                delta < 0 ? new XElement("release") : null
            );
        }
    }
}

internal sealed class ImportedBends
{
    readonly record struct Motion(double At, double Until, int Delta);

    readonly Dictionary<(int Staff, int Step, int String), List<Motion>> notes = [];

    readonly Dictionary<(int Staff, int Step, int String), (string Type, short[] Cents)> techniques = [];

    internal void ReadTechnique(XElement item, int staff, int step, int line)
    {
        var data = item.Element("play")
            ?.Elements("other-play")
            .FirstOrDefault(p =>
                (string?)p.Attribute("type")
                    is WrittenBends.SlideType
                        or WrittenBends.ArmType
                        or WrittenBends.BendType
                        or WrittenBends.VibratoType
            );
        if (data == null)
            return;
        var raw = data.Value;
        string type = (string)data.Attribute("type")!;
        int limit = type == WrittenBends.SlideType ? PlayedTone.SlideLimit : 400;
        if (raw is not { Length: > 0 and <= 1536 })
            return;
        var fields = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length is < 2 or > 256)
            return;
        var contour = new short[fields.Length];
        for (int i = 0; i < fields.Length; i++)
            if (
                !short.TryParse(fields[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out contour[i])
                || Math.Abs((int)contour[i]) > limit
            )
                return;
        if (type is WrittenBends.VibratoType or WrittenBends.BendType || contour.Any(c => Math.Abs((int)c) >= 65))
            techniques[(staff, step, line)] = (type, contour);
    }

    static double Number(string? s, double fallback) =>
        double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
        && double.IsFinite(value)
            ? value
            : fallback;

    internal void Include(XElement technical, int staff, int step, int line, int offset, int length)
    {
        var key = (staff, step, line);
        if (technical.Element("bend") == null)
            return;
        var bends = technical.Elements("bend").Take(12).ToArray();
        for (int j = 0; j < bends.Length; j++)
        {
            var x = bends[j];
            double semitones = Number(x.Element("bend-alter")?.Value, 0);
            if (semitones == 0 || Math.Abs(semitones) > 8)
                continue;
            if (!notes.TryGetValue(key, out var moves))
                notes.Add(key, moves = []);
            if (moves.Count >= 32)
                break;
            bool pre = x.Element("pre-bend") != null;
            double first = pre ? 0 : Number((string?)x.Attribute("first-beat"), (100 * j + 25d) / bends.Length);
            double last = pre ? 0 : Number((string?)x.Attribute("last-beat"), (100 * j + 75d) / bends.Length);
            if (first < 0 || first > last || last > 100)
                continue;
            int change = (int)Math.Round(semitones * 100);
            if (pre)
                change = Math.Abs(change);
            else if (x.Element("release") != null)
                change = -Math.Abs(change);
            moves.Add(new(offset + length * first / 100, offset + length * last / 100, change));
        }
    }

    internal bool IsSlide(int staff, int step, int line) =>
        techniques.GetValueOrDefault((staff, step, line)).Type == WrittenBends.SlideType;

    internal bool UsesArm(int staff, int step, int line) =>
        techniques.GetValueOrDefault((staff, step, line)).Type == WrittenBends.ArmType;

    // A tied note can split one bend over several glyphs. If an editor
    // changed or removed a leg, honour the written score instead.
    static bool Matches(short[] path, List<Motion> moves, int length)
    {
        int i = 0;
        foreach (var leg in WrittenBends.Motions(path, true))
        {
            if (i == moves.Count || Math.Abs(moves[i].At - length * leg.From) > .01)
                return false;
            int remaining = leg.End - leg.Start;
            while (remaining != 0)
            {
                if (
                    i == moves.Count
                    || moves[i].Delta * remaining <= 0
                    || Math.Abs(moves[i].Delta) > Math.Abs(remaining)
                )
                    return false;
                remaining -= moves[i++].Delta;
            }
            if (Math.Abs(moves[i - 1].Until - length * leg.To) > .01)
                return false;
        }
        return i == moves.Count;
    }

    internal short[]? Curve(int staff, int step, int line, int length)
    {
        if (
            techniques.TryGetValue((staff, step, line), out var technique)
            && technique.Type != WrittenBends.BendType
        )
            return technique.Cents;
        if (!notes.TryGetValue((staff, step, line), out var moves) || moves.Count == 0)
            return null;
        if (technique.Type == WrittenBends.BendType && Matches(technique.Cents, moves, length))
            return technique.Cents;
        int count = Math.Clamp(length * 8 + 1, 17, 256);
        var values = new short[count];
        for (int k = 0; k < count; k++)
        {
            double time = k * length / (count - 1d);
            double sum = 0;
            foreach (var m in moves)
            {
                if (time < m.At)
                    continue;
                sum += time >= m.Until ? m.Delta : m.Delta * ((time - m.At) / (m.Until - m.At));
            }
            values[k] = (short)Math.Clamp(Math.Round(sum), -400, 400);
        }
        return values;
    }
}
