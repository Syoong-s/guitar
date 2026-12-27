using System.Buffers.Binary;
using System.Text;
using FretStudio.Music;

namespace FretStudio.Formats;

// Standard MIDI files, type 0 and type 1. Timing follows PPQ, not elapsed seconds.
internal static class Midi
{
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
        var tracks = new List<(string Label, List<Attack> Notes)>();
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
            Dictionary<int, (int Step, int Velocity)> live = [];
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
                    if (type == 3 && len > 0)
                        name = ScoreFiles.Trim(Encoding.UTF8.GetString(bytes, at, Math.Min(len, 200)), 60);
                    if (type == 0x51 && len == 3 && bpm == 0)
                    {
                        int us = bytes[at] * 65536 + bytes[at + 1] * 256 + bytes[at + 2];
                        if (us > 0)
                            bpm = (int)Math.Clamp(Math.Round(60000000.0 / us), 30, 260);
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
                if (channel == 9 || kind is not (8 or 9) || key is < 40 or > 88)
                    continue;
                int slot = channel * 128 + key;
                if (live.Remove(slot, out var old))
                {
                    if (!channels.TryGetValue(channel, out var notes))
                        channels[channel] = notes = [];
                    if (notes.Count > 80000)
                        throw new InvalidDataException("音轨过长。");
                    notes.Add(new(old.Step, Math.Max(1, step - old.Step), key, old.Velocity, old.Velocity / 127.0));
                }
                if (kind == 9 && velocity is >= 1 and <= 127)
                    live[slot] = (step, velocity);
            }
            foreach (var pair in channels)
                tracks.Add((channels.Count == 1 ? name : $"{name} · 通道 {pair.Key + 1}", pair.Value));
        }
        List<TrackChoice> result = [];
        foreach (var (name, notes) in tracks.Take(48))
        {
            var s = new Score
            {
                Title = title,
                Artist = name,
                Category = "MIDI",
                Artwork = 7,
                Bpm = bpm == 0 ? 120 : bpm,
                Numerator = beats,
                Denominator = unit,
                Bars = Fingering.Arrange(notes, beats * 16 / unit, cancel: cancel),
            };
            s.Validate();
            if (s.Count > 0)
                result.Add(new(name, s, "MIDI · 按标准调弦配指"));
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

    public static void Write(Stream output, Score song)
    {
        using var track = new MemoryStream();
        int us = 60000000 / song.Bpm;
        track.Write([0, 0xFF, 0x51, 3, (byte)(us >> 16), (byte)(us >> 8), (byte)us]);
        track.Write([0, 0xFF, 0x58, 4, (byte)song.Numerator, (byte)(song.Denominator == 4 ? 2 : 3), 24, 8]);
        var name = Encoding.UTF8.GetBytes(song.Title);
        track.Write([0, 0xFF, 3]);
        Var(track, name.Length);
        track.Write(name);
        track.Write([0, 0xC0, 24]);
        int cursor = 0;
        for (int i = 0; i < song.Bars.Count; i++)
        {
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
        track.Write([0xFF, 0x2F, 0]);
        output.Write("MThd"u8);
        output.Write([0, 0, 0, 6, 0, 0, 0, 1, 1, 224]);
        output.Write("MTrk"u8);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(length, (int)track.Length);
        output.Write(length);
        track.Position = 0;
        track.CopyTo(output);
    }
}
