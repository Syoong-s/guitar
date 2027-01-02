using System.Buffers.Binary;
using System.Text;
using FretStudio.Audio;
using FretStudio.Music;

namespace FretStudio.Formats;

// Standard MIDI files, type 0 and type 1. Timing follows PPQ, not elapsed seconds.
internal static class Midi
{
    // Keep third-party multi-channel arrangements separate. Only the
    // explicitly marked tracks we write use one MIDI channel per string.
    static ReadOnlySpan<byte> StringMarker => "FretStudio.StringChannels.1"u8;
    static ReadOnlySpan<byte> SlideMarker => "FretStudio.Slide."u8;
    static ReadOnlySpan<byte> ArmMarker => "FretStudio.TremoloBar."u8;
    static ReadOnlySpan<byte> RhythmMarker => "FretStudio.StringChannels.Rhythm.1"u8;

    // Reserve General MIDI percussion (zero-based channel 9).
    static ReadOnlySpan<byte> RhythmChannels => [6, 7, 8, 10, 11, 12];

    sealed record Track(
        string Name,
        List<Attack> Notes,
        GuitarSound Sound,
        Dictionary<(int Step, int String), PlayedTone>? Performance,
        int End
    );

    sealed class Reader(byte[] data)
    {
        public int Position;
        public int Remaining => data.Length - Position;

        public int Byte() =>
            Position < data.Length ? data[Position++] : throw new InvalidDataException("MIDI 数据不完整。");

        public int Int16() => Byte() * 256 + Byte();

        public int Int32() => Int16() * 65536 + Int16();

        public int Var()
        {
            int value = 0;
            for (int j = 0; j < 4; j++)
            {
                int b = Byte();
                value = value * 128 + (b & 127);
                if (b < 128)
                    return value;
            }
            throw new InvalidDataException("MIDI 时值过长。");
        }
    }

    public static List<TrackChoice> Read(byte[] bytes, string title, CancellationToken cancel)
    {
        var reader = new Reader(bytes);
        if (reader.Int32() != 0x4D546864 || reader.Int32() != 6 || reader.Int16() > 1)
            throw new InvalidDataException("需要标准 MIDI 0 或 1 型文件。");
        int count = reader.Int16(),
            ppq = reader.Int16();
        if (ppq == 0 || ppq > 32767 || count > 256)
            throw new InvalidDataException("此 MIDI 的时基或音轨数不受支持。");
        int bpm = 0,
            beats = 4,
            unit = 4;
        var tracks = new List<Track>();
        Dictionary<int, double> tempos = [];
        for (int i = 0; i < count; i++)
        {
            if (reader.Int32() != 0x4D54726B)
                throw new InvalidDataException("找不到 MIDI 音轨。");
            int length = reader.Int32();
            if (length <= 0 || length > reader.Remaining)
                throw new InvalidDataException("音轨长度无效。");
            int end = reader.Position + length;
            int status = 0;
            long ticks = 0;
            string name = $"音轨 {i + 1}";
            Dictionary<int, (int Step, int Velocity, double Start)> live = [];
            var programs = new GuitarSound[16];
            Dictionary<(int, int), PlayedTone>? expression = null;
            bool second = false;
            List<short>?[] bends = new List<short>?[16];
            var slideAt = new long[6];
            Array.Fill(slideAt, -1L);
            var armAt = new long[6];
            Array.Fill(armAt, -1L);
            var ranges = new int[16];
            Array.Fill(ranges, 400);
            var rpn = new int[16];
            Array.Fill(rpn, 16383);
            List<byte>?[] levels = new List<byte>?[16];
            Dictionary<int, List<Attack>> channels = [];
            while (reader.Position < end)
            {
                cancel.ThrowIfCancellationRequested();
                ticks += reader.Var();
                double place = ticks * 4.0 / ppq;
                if (place > Score.MaxBars * 32 + 32)
                    throw new InvalidDataException("MIDI 文件过长，请分段导入。");
                int step = (int)Math.Round(place);
                int command = reader.Byte();
                if (command < 128)
                {
                    if (status == 0)
                        throw new InvalidDataException("MIDI 事件不完整。");
                    reader.Position--;
                    command = status;
                }
                if (command >= 0xF0)
                {
                    if (command is not (0xFF or 0xF0 or 0xF7))
                        throw new InvalidDataException("未知的 MIDI 系统消息。");
                    int type = command == 0xFF ? reader.Byte() : -1;
                    int len = reader.Var(),
                        at = reader.Position;
                    if (len > end - at)
                        throw new InvalidDataException("MIDI 标记损坏。");
                    if (type == 1 && ticks == 0 && bytes.AsSpan(at, len).SequenceEqual(StringMarker))
                        expression = [];
                    if (type == 1 && ticks == 0 && bytes.AsSpan(at, len).SequenceEqual(RhythmMarker))
                    {
                        expression = [];
                        second = true;
                    }
                    if (type == 1 && expression != null && len > 1)
                    {
                        int line = bytes[at + len - 1] - '1';
                        if ((uint)line < 6)
                        {
                            var tag = bytes.AsSpan(at, len - 1);
                            if (tag.SequenceEqual(SlideMarker))
                                slideAt[line] = ticks;
                            else if (tag.SequenceEqual(ArmMarker))
                                armAt[line] = ticks;
                        }
                    }
                    if (type == 3 && len > 0)
                        name = ScoreFiles.Trim(Encoding.UTF8.GetString(bytes, at, Math.Min(len, 200)), 60);
                    if (type == 0x51 && len == 3)
                    {
                        int us = bytes[at] * 65536 + bytes[at + 1] * 256 + bytes[at + 2];
                        if (us > 0)
                        {
                            tempos[step] = 60000000.0 / us;
                            if (bpm == 0)
                                bpm = (int)Math.Clamp(Math.Round(tempos[step]), 30, 260);
                        }
                    }
                    if (
                        type == 0x58
                        && len >= 2
                        && ticks == 0
                        && bytes[at] is >= 1 and <= 12
                        && bytes[at + 1] is 2 or 3
                    )
                    {
                        int den = 1 << bytes[at + 1];
                        if (bytes[at] * 16 / den <= 32)
                        {
                            beats = bytes[at];
                            unit = den;
                        }
                    }
                    reader.Position = at + len;
                    continue;
                }
                status = command;
                int kind = command >> 4,
                    channel = command & 15,
                    key = reader.Byte();
                int velocity = kind is 12 or 13 ? 0 : reader.Byte();
                if (second)
                {
                    channel = RhythmChannels.IndexOf((byte)channel);
                    if (channel < 0)
                        continue;
                }
                if (kind == 12)
                    programs[channel] = key switch
                    {
                        24 => GuitarSound.Nylon,
                        29 or 30 => GuitarSound.Overdrive,
                        _ => GuitarSound.Clean,
                    };
                // Our marked tracks configure RPN 0 before the first attack.
                // Restrict data entry to that parameter and our supported spans.
                if (kind == 11 && expression != null && ticks == 0)
                {
                    if (key == 101)
                        rpn[channel] = (rpn[channel] & 127) | (velocity << 7);
                    if (key == 100)
                        rpn[channel] = (rpn[channel] & 16256) | velocity;
                    if (key == 6 && rpn[channel] == 0 && velocity is 4 or 12)
                        ranges[channel] = velocity * 100;
                }
                if (kind == 14 && expression != null && bends[channel] is { Count: < 256 } contour)
                    contour.Add(
                        (short)
                            Math.Clamp(
                                Math.Round(((velocity << 7) + key - 8192) * ranges[channel] / 8192d),
                                -ranges[channel],
                                ranges[channel]
                            )
                    );
                if (kind == 11 && key == 11 && velocity <= 127 && levels[channel] is { Count: < 128 } amplitude)
                    amplitude.Add((byte)velocity);
                if (channel == 9 || kind is not (8 or 9) || key is < 40 or > 88)
                    continue;
                int slot = channel * 128 + key;
                if (live.Remove(slot, out var old))
                {
                    int track = expression == null ? channel : 0;
                    if (!channels.TryGetValue(track, out var notes))
                        channels[track] = notes = [];
                    if (notes.Count > 80000)
                        throw new InvalidDataException("音轨过长。");
                    Tone? preferred = null;
                    if (expression != null && channel < 6)
                    {
                        int str = channel + 1,
                            fret = key - Guitar.Open[str];
                        if (fret is >= 0 and <= 24 && place > old.Start)
                        {
                            preferred = new Tone(str, fret);
                            long startTick = (long)Math.Round(old.Start * ppq / 4);
                            // A rounded MIDI tick can land just outside the
                            // offset range. Keep the independent note-off.
                            double offset = Math.Clamp(old.Start - old.Step, -.49, .49);
                            expression[(old.Step, str)] = new PlayedTone(
                                str,
                                offset,
                                Math.Clamp(place - (old.Step + offset), 1d / 120, 128),
                                old.Velocity,
                                Expression: levels[channel] is { Count: >= 2 } volume ? [.. volume] : null
                            )
                            {
                                TremoloBar = armAt[channel] == startTick,
                            }.WithCurve(
                                bends[channel] is { Count: >= 2 } pitch ? [.. pitch] : null,
                                slideAt[channel] == startTick
                            );
                            slideAt[channel] = armAt[channel] = -1;
                        }
                        bends[channel] = null;
                        levels[channel] = null;
                    }
                    notes.Add(
                        new(
                            old.Step,
                            Math.Max(1, step - old.Step),
                            key,
                            old.Velocity,
                            old.Velocity / 127.0,
                            preferred
                        )
                    );
                }
                if (kind == 9 && velocity is >= 1 and <= 127)
                {
                    live[slot] = (step, velocity, place);
                    if (expression != null && channel < 6)
                    {
                        bends[channel] = [];
                        levels[channel] = [];
                    }
                }
            }
            foreach (var pair in channels)
                tracks.Add(
                    new(
                        channels.Count == 1 ? name : $"{name} · 通道 {pair.Key + 1}",
                        pair.Value,
                        programs[pair.Key],
                        expression,
                        (int)Math.Round(ticks * 4d / ppq)
                    )
                );
        }
        List<TrackChoice> result = [];
        foreach (var (name, notes, sound, expression, end) in tracks.Take(48))
        {
            int size = beats * 16 / unit;
            var s = new Score
            {
                Title = title,
                Artist = name,
                Category = "MIDI",
                Sound = sound,
                Artwork = 7,
                Bpm = bpm == 0 ? 120 : bpm,
                Numerator = beats,
                Denominator = unit,
                Bars = Fingering.Arrange(
                    notes,
                    size,
                    minimumBars: expression == null ? 1 : (end + size - 1) / size,
                    cancel: cancel
                ),
            };
            if (expression != null)
            {
                for (int bar = 0; bar < s.Bars.Count; bar++)
                {
                    var hits = s.Bars[bar].Hits;
                    for (int j = 0; j < hits.Count; j++)
                    {
                        var h = hits[j];
                        int written = bar * s.BarSize + h.Step;
                        hits[j] = h with
                        {
                            Performance = h
                                .Notes.Select(n =>
                                    expression.GetValueOrDefault((written, n.String))
                                    ?? new PlayedTone(n.String, 0, h.Length, h.Velocity)
                                )
                                .ToArray(),
                        };
                    }
                }
            }
            ScoreFiles.ApplyTempo(s, tempos);
            s.Validate();
            if (s.Count > 0)
                result.Add(new(name, s, expression == null ? "MIDI · 按标准调弦配指" : "MIDI · 分弦演奏"));
        }
        return result;
    }

    static void Var(Stream stream, int value)
    {
        int shift = 0;
        while ((value >> (shift + 7)) > 0)
            shift += 7;
        for (; shift > 0; shift -= 7)
            stream.WriteByte((byte)(128 | ((value >> shift) & 127)));
        stream.WriteByte((byte)(value & 127));
    }

    // At most six open notes. Flush their bends and releases progressively
    // so the memory cost does not grow with the length of the performance.
    static void WritePerformance(
        Stream stream,
        Score song,
        PerformanceMap map,
        int tempo,
        CancellationToken cancel,
        bool second = false,
        bool includeTempo = true
    )
    {
        int Channel(int index) => second ? RhythmChannels[index] : index;
        var marker = second ? RhythmMarker : StringMarker;
        stream.Write([0, 0xff, 1, (byte)marker.Length]);
        stream.Write(marker);
        byte range = map.Notes.Any(n => PlayedTone.Wide(n.Cents)) ? (byte)(PlayedTone.SlideLimit / 100) : (byte)4;
        for (int i = 0; i < 6; i++)
        {
            stream.Write([0, (byte)(0xC0 + Channel(i)), (byte)song.ProgramNumber]);
            // RPN 0 sets pitch bend sensitivity in semitones. Deselect
            // it again so an external controller cannot change the range.
            byte cc = (byte)(0xb0 + Channel(i));
            stream.Write([
                0,
                cc,
                101,
                0,
                0,
                cc,
                100,
                0,
                0,
                cc,
                6,
                range,
                0,
                cc,
                38,
                0,
                0,
                cc,
                101,
                127,
                0,
                cc,
                100,
                127,
            ]);
        }
        int cursor = 0,
            bar = 1;
        var pending = new PriorityQueue<(int Status, int A, int B), (int Time, int Order)>();
        void Move(int tick)
        {
            Var(stream, tick - cursor);
            cursor = tick;
        }
        void Flush(int through)
        {
            while (pending.TryPeek(out var msg, out var p) && p.Time <= through)
            {
                pending.Dequeue();
                Move(p.Time);
                stream.Write([(byte)msg.Status, (byte)msg.A, (byte)msg.B]);
            }
        }
        void Advance(int through)
        {
            while (includeTempo && bar < song.Bars.Count && bar * song.BarSize * 120 <= through)
            {
                int now = bar * song.BarSize * 120;
                int us = (int)(60000000 / song.BpmAt(bar++));
                if (us == tempo)
                    continue;
                Flush(now);
                Move(now);
                tempo = us;
                stream.Write([0xff, 0x51, 3, (byte)(us >> 16), (byte)(us >> 8), (byte)us]);
            }
            Flush(through);
        }
        foreach (var n in map.Notes)
        {
            cancel.ThrowIfCancellationRequested();
            int start = (int)Math.Round(120 * n.Start),
                end = Math.Max(start + 1, (int)Math.Round(120 * n.End));
            int c = Channel(n.String - 1);
            Advance(start);
            Move(start);
            // External players hear the standard pitch-wheel events. On
            // import distinguish slides and bridge dips from finger bends.
            if (n.Slide || n.TremoloBar)
            {
                var technique = n.Slide ? SlideMarker : ArmMarker;
                stream.Write([0xff, 1, (byte)(technique.Length + 1)]);
                stream.Write(technique);
                stream.Write([(byte)('0' + n.String), 0]);
            }
            stream.Write([(byte)(0x90 + c), (byte)n.Pitch, (byte)n.Velocity]);
            pending.Enqueue((0x80 + c, n.Pitch, 0), (end, 1));
            if (n.Expression is { } levels)
            {
                int samples = Math.Min(end - start, levels.Length);
                for (int j = 0; j < samples; j++)
                {
                    double fraction = j / (double)Math.Max(1, samples - 1);
                    int tick = start + (int)Math.Round(fraction * (end - start - 1));
                    int index = (int)Math.Round(fraction * (levels.Length - 1));
                    pending.Enqueue((0xb0 + c, 11, levels[index]), (tick, 0));
                }
                pending.Enqueue((0xb0 + c, 11, 127), (end, 2));
            }
            if (n.Cents is not { } curve)
                continue;
            int steps = Math.Min(end - start, curve.Length);
            for (int j = 0; j < steps; j++)
            {
                double portion = (double)j / Math.Max(1, steps - 1);
                int point = (int)Math.Round(portion * (curve.Length - 1));
                int when = start + (int)Math.Round(portion * (end - start - 1));
                int value = Math.Clamp(8192 + (int)Math.Round(curve[point] * (8192d / (range * 100))), 0, 16383);
                pending.Enqueue((0xe0 + c, value & 127, value >> 7), (when, 0));
            }
            pending.Enqueue((0xe0 + c, 0, 64), (end, 2));
        }
        int stop = song.TotalSteps * 120;
        Advance(stop);
        Move(stop);
    }

    public static void Write(Stream output, Score song, CancellationToken cancel = default)
    {
        using var track = new MemoryStream();
        int us = (int)(60000000 / song.BpmAt(0));
        track.Write([0, 0xFF, 0x51, 3, (byte)(us >> 16), (byte)(us >> 8), (byte)us]);
        track.Write([0, 0xFF, 0x58, 4, (byte)song.Numerator, (byte)(song.Denominator == 4 ? 2 : 3), 24, 8]);
        var name = Encoding.UTF8.GetBytes(song.Title);
        track.Write([0, 0xFF, 3]);
        Var(track, name.Length);
        track.Write(name);
        if (PerformanceMap.Build(song) is { } map)
            WritePerformance(track, song, map, us, cancel);
        else
        {
            track.Write([0, 0xC0, (byte)song.ProgramNumber]);
            int cursor = 0;
            for (int i = 0; i < song.Bars.Count; i++)
            {
                int tempo = (int)(60000000 / song.BpmAt(i));
                if (tempo != us)
                {
                    us = tempo;
                    int time = i * song.BarSize;
                    Var(track, (time - cursor) * 120);
                    cursor = time;
                    track.Write([0xFF, 0x51, 3, (byte)(us >> 16), (byte)(us >> 8), (byte)us]);
                }
                foreach (var hit in song.Bars[i].Hits)
                {
                    int at = i * song.BarSize + hit.Step;
                    foreach (int phase in new[] { 0, 1 })
                    foreach (var note in hit.Notes)
                    {
                        int t = at + phase * hit.Length;
                        Var(track, (t - cursor) * 120);
                        cursor = t;
                        track.Write([
                            (byte)(phase == 0 ? 0x90 : 0x80),
                            (byte)note.Pitch(song.Capo),
                            (byte)(phase == 0 ? hit.Velocity : 0),
                        ]);
                    }
                }
            }
            Var(track, (song.TotalSteps - cursor) * 120);
        }
        track.Write([0xFF, 0x2F, 0]);
        output.Write("MThd"u8);
        output.Write([0, 0, 0, 6, 0, 0, 0, 1, 1, 224]);
        WriteTrack(output, track);
    }

    internal static void WritePair(Stream output, Score lead, Score rhythm, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        output.Write("MThd"u8);
        output.Write([0, 0, 0, 6, 0, 1, 0, 3, 1, 224]);
        using (var clock = new MemoryStream())
        {
            clock.Write([0, 0xff, 0x58, 4, (byte)lead.Numerator, (byte)(lead.Denominator == 4 ? 2 : 3), 24, 8]);
            int last = 0,
                cursor = 0;
            for (int i = 0; i < lead.Bars.Count; i++)
            {
                int us = (int)(60000000 / lead.BpmAt(i));
                if (last == us)
                    continue;
                int tick = i * lead.BarSize * 120;
                Var(clock, tick - cursor);
                clock.Write([0xff, 0x51, 3, (byte)(us >> 16), (byte)(us >> 8), (byte)us]);
                cursor = tick;
                last = us;
            }
            Var(clock, lead.TotalSteps * 120 - cursor);
            clock.Write([0xff, 0x2f, 0]);
            WriteTrack(output, clock);
        }
        void Part(Score song, bool second)
        {
            using var track = new MemoryStream();
            var name = Encoding.UTF8.GetBytes(second ? "Rhythm Guitar" : "Lead Guitar");
            track.Write([0, 0xff, 3, (byte)name.Length]);
            track.Write(name);
            var map = PerformanceMap.Build(song) ?? throw new InvalidDataException("缺少分弦演奏数据。");
            WritePerformance(track, song, map, 0, cancel, second, false);
            track.Write([0xff, 0x2f, 0]);
            WriteTrack(output, track);
        }
        Part(lead, false);
        Part(rhythm, true);
    }

    static void WriteTrack(Stream output, MemoryStream track)
    {
        output.Write("MTrk"u8);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, (int)track.Length);
        output.Write(length);
        track.Position = 0;
        track.CopyTo(output);
    }
}
