using System.Buffers.Binary;
using System.Runtime.InteropServices;
using NAudio.FileFormats.Mp3;
using NAudio.Wave;

namespace FretStudio.Services;

// A CBR "Info" frame can add a whole silent frame on top of the encoder
// delay in Media Foundation. Use a frame index only when a gapless tag
// and the decoded frame count agree. Never trim silence by amplitude.
internal sealed class TaggedMp3 : WaveStream
{
    // The Windows DMO already discards 528 of the 529 synthesis samples
    // after reset. NAudio supplies warm-up frames on a nonzero frame seek.
    const int DecoderDelay = 529,
        Discarded = 528;
    readonly Mp3FileReaderBase reader;
    readonly int frameSamples,
        leading;
    readonly byte[] scratch = new byte[8192];
    long position;
    public override WaveFormat WaveFormat => reader.WaveFormat;
    public override long Length { get; }

    TaggedMp3(Mp3FileReaderBase reader, int frameSamples, int delay, int padding)
    {
        this.reader = reader;
        this.frameSamples = frameSamples;
        leading = delay + DecoderDelay - Discarded;
        Length = reader.Length - (delay + padding) * WaveFormat.BlockAlign;
        Position = 0;
    }

    internal static (int Delay, int Padding)? Trim(ReadOnlySpan<byte> frame)
    {
        // MPEG-1/2, mono/stereo, with optional CRC before the side information.
        if (frame.Length < 48)
            return null;
        bool mono = (frame[3] & 192) == 192;
        int i = 4 + ((frame[1] & 1) == 0 ? 2 : 0);
        i +=
            (frame[1] & 24) == 24
                ? mono
                    ? 17
                    : 32
                : mono
                    ? 9
                    : 17;
        if (!frame[i..].StartsWith("Xing"u8) && !frame[i..].StartsWith("Info"u8))
            return null;
        uint flags = BinaryPrimitives.ReadUInt32BigEndian(frame[(i + 4)..]);
        if ((flags & 1) == 0 || flags > 15)
            return null;
        i += 12 + ((flags & 2) != 0 ? 4 : 0) + ((flags & 4) != 0 ? 100 : 0) + ((flags & 8) != 0 ? 4 : 0);
        if (i + 24 > frame.Length || !frame[i..].StartsWith("LAME"u8) && !frame[i..].StartsWith("Lavc"u8))
            return null;
        int delay = (frame[i + 21] << 4) | (frame[i + 22] >> 4);
        int padding = ((frame[i + 22] & 15) << 8) | frame[i + 23];
        return delay is > 0 and <= 3000 && padding is >= DecoderDelay and <= 3000 ? (delay, padding) : null;
    }

    internal static TaggedMp3? Open(string path)
    {
        Mp3FileReaderBase? decoder = null;
        try
        {
            // Limit work on unrecognized formats and large embedded artwork.
            using var input = File.OpenRead(path);
            if (input.Length > 80L * 1024 * 1024)
                return null;
            Span<byte> header = stackalloc byte[10];
            if (input.ReadAtLeast(header, header.Length, false) < header.Length)
                return null;
            long start = 0;
            if (header.StartsWith("ID3"u8))
            {
                foreach (byte value in header[6..])
                {
                    if (value > 127)
                        return null;
                    start = start * 128 + value;
                }
                start += 10;
                if (start > 8 * 1024 * 1024)
                    return null;
            }
            input.Position = start;
            byte[] first = new byte[2048];
            int got = input.ReadAtLeast(first, first.Length, false);
            if (got < 48 || first[0] != 255 || (first[1] & 224) != 224 || Trim(first.AsSpan(0, got)) == null)
                return null;
            decoder = new Mp3FileReaderBase(path, f => new DmoMp3FrameDecompressor(f));
            var tag = decoder.XingHeader;
            if (
                tag == null
                || Trim(tag.Mp3Frame.RawData) is not { } trim
                || decoder.Length != (long)tag.Frames * tag.Mp3Frame.SampleCount * decoder.WaveFormat.BlockAlign
                || decoder.Length / decoder.WaveFormat.BlockAlign <= trim.Delay + trim.Padding
            )
                return null;
            var result = new TaggedMp3(decoder, tag.Mp3Frame.SampleCount, trim.Delay, trim.Padding);
            decoder = null;
            return result;
        }
        catch (Exception e)
            when (e
                    is IOException
                        or InvalidOperationException
                        or ArgumentException
                        or FormatException
                        or NotSupportedException
                        or COMException
                        or IndexOutOfRangeException
                        or InvalidDataException
            )
        {
            return null;
        }
        finally
        {
            decoder?.Dispose();
        }
    }

    public override long Position
    {
        get => position;
        set
        {
            int size = WaveFormat.BlockAlign;
            long requested = Math.Clamp(value, 0, Length) / size;
            long target = requested + leading;
            // Seek to a full frame and discard the warm-up region, including
            // up to 3 frames of bit reservoir. Never seek into a partial frame.
            long start = (target / frameSamples - 6) * frameSamples;
            if (start < 4 * frameSamples)
                start = 0;
            reader.Position = start * size;
            long bytes = (target - start + (start > 0 ? Discarded : 0)) * size;
            while (bytes > 0)
            {
                int n = reader.Read(scratch, 0, (int)Math.Min(scratch.Length, bytes));
                if (n <= 0)
                    throw new EndOfStreamException();
                bytes -= n;
            }
            position = requested * size;
        }
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (position >= Length)
            return 0;
        int n = reader.Read(buffer, offset, (int)Math.Min(count, Length - position));
        position += n;
        return n;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            reader.Dispose();
        base.Dispose(disposing);
    }
}
