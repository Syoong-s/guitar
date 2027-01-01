using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using FretStudio.Data;
using FretStudio.Services;
using NAudio.Wave;

internal static partial class Program
{
    // Exercise cue selection and replay against the samples reached by a
    // linear decode. Cross both the initial preview cache and the ring wrap.
    static void VerifySource(string path, string[] seconds)
    {
        using var stream = AudioFiles.Open(path);
        var linear = stream.ToSampleProvider();
        int rate = linear.WaveFormat.SampleRate;
        int channels = linear.WaveFormat.Channels;
        int size = (rate * 9 / 4) * channels;
        var reference = new float[size];
        var actual = new float[size + 2];
        var results = new List<object>();
        long frame = 0;
        int retained = 0;
        RecordingSource.Start? last = null;

        int Read(ISampleProvider input, float[] data, int offset, int count)
        {
            int n = 0;
            while (n < count)
            {
                int got = input.Read(data, offset + n, Math.Min(count - n, 1031 * channels));
                if (got == 0)
                    break;
                Check(got > 0 && got % channels == 0, "partial source frame");
                n += got;
            }
            return n;
        }

        // Input positions may be close enough that their reference windows overlap.
        foreach (double t in seconds.Select(x => double.Parse(x, CultureInfo.InvariantCulture)).Order())
        {
            long start = checked((long)Math.Round(t * rate));
            Check(start >= frame, "invalid source time");
            long advance = (start - frame) * channels;
            int discard = (int)Math.Min(advance, retained);
            retained -= discard;
            if (retained != 0)
                Array.Copy(reference, discard, reference, 0, retained);
            for (advance -= discard; advance > 0; )
            {
                int n = Read(linear, actual, 0, (int)Math.Min(advance, size));
                Check(n > 0, "source time past end");
                advance -= n;
            }
            retained += Read(linear, reference, retained, size - retained);
            Check(retained > 0, "source time at end");
            frame = start;

            // Some system decoders accept a seek but ignore it. Test that
            // route separately so the result can be compared on this PC.
            bool? direct = null;
            string? issue = null;
            if (stream is MediaFoundationReader)
            {
                using var test = AudioFiles.Open(path);
                if (t >= test.TotalTime.TotalSeconds)
                {
                    direct = false;
                    issue = "pastReportedEnd";
                }
                else
                {
                    try
                    {
                        test.CurrentTime = TimeSpan.FromSeconds(t);
                        int take = Math.Min(channels * (rate / 4), retained);
                        direct =
                            Read(test.ToSampleProvider(), actual, 0, take) == take
                            && reference.AsSpan(0, take).SequenceEqual(actual.AsSpan(0, take));
                    }
                    catch (COMException ex)
                    {
                        issue = ex.HResult.ToString("X8");
                        direct = false;
                    }
                }
            }
            var times = new double[2];
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var timer = Stopwatch.StartNew();
                using var source = new RecordingSource(path, t, last);
                source.Ready.GetAwaiter().GetResult();
                times[attempt] = Math.Round(timer.Elapsed.TotalMilliseconds, 2);
                Check(
                    source.WaveFormat.SampleRate == rate && source.WaveFormat.Channels == channels,
                    "source format"
                );
                if (attempt == 1 && last != null)
                    Check(ReferenceEquals(source.Prefix, last), "repeat cue did not reuse the prefix");
                last = source.Prefix;
                Array.Fill(actual, float.NaN);
                int n = Read(source, actual, 1, size);
                Check(n == retained && source.Error == null, $"short preview at {t:0.000}s: {source.Error}");
                Check(float.IsNaN(actual[0]) && float.IsNaN(actual[n + 1]), "preview wrote outside request");
                Check(
                    actual.AsSpan(1, n).SequenceEqual(reference.AsSpan(0, n)),
                    $"preview differs from sequential audio at {t:0.000}s, attempt {attempt + 1}"
                );
            }
            var bytes = MemoryMarshal.AsBytes(reference.AsSpan(0, retained));
            results.Add(
                new
                {
                    Seconds = t,
                    Frame = start,
                    Frames = retained / channels,
                    DirectSeekMatched = direct,
                    DirectSeekIssue = issue,
                    ReadyMs = times,
                    CachedFrames = (last?.Samples.Length ?? 0) / channels,
                    FloatHash = Convert.ToHexStringLower(SHA256.HashData(bytes)),
                }
            );
        }
        var report = new
        {
            SampleRate = rate,
            Channels = channels,
            Positions = results,
        };
        File.WriteAllText(
            Path.Combine(destination, "source-check.json"),
            JsonSerializer.Serialize(report, Files.Json)
        );
        Console.WriteLine($"PASS source playback at {results.Count} positions, including repeat cues");
    }
}
