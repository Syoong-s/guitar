using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using FretStudio.Music;

namespace FretStudio.Data;

public static class Files
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        MaxDepth = 32,
    };

    public static T Load<T>(string path, int maxMb = 12)
        where T : class
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > maxMb * 1024 * 1024)
            throw new InvalidDataException($"文件过大，上限为 {maxMb} MB。");
        return JsonSerializer.Deserialize<T>(stream, Json) ?? throw new InvalidDataException("文件内容为空。");
    }

    public static Score ReadScore(string path)
    {
        // Per-note synthesis controls can exceed the general 12 MiB limit
        // on long professional imports. Keep a separate ceiling for scores.
        var s = Load<Score>(path, 48);
        s.Validate();
        return s;
    }

    public static void Save<T>(string file, T data) =>
        Write(file, s => JsonSerializer.Serialize(s, data, Json), true);

    public static void Write(
        string file,
        Action<Stream> write,
        bool backup = false,
        bool overwrite = true,
        CancellationToken cancel = default
    )
    {
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                write(stream);
                stream.Flush(true);
            }
            cancel.ThrowIfCancellationRequested();
            if (backup && File.Exists(file))
                File.Replace(temp, file, file + ".bak", true);
            else
                File.Move(temp, file, overwrite);
        }
        finally
        {
            if (File.Exists(temp))
                File.Delete(temp);
        }
    }
}

public sealed record Preferences
{
    public int DailyGoal { get; set; } = 15;
    public double Volume { get; set; } = .72;
    public bool LeftHanded { get; set; }
    public bool CountIn { get; set; }
    public bool Click { get; set; }
    public bool AutoPage { get; set; } = true;
    public bool ShowBoard { get; set; } = true;
    public int Notation { get; set; }
    public int Zoom { get; set; } = 100;
    public int BoardLabels { get; set; }
    public bool PreviewNext { get; set; } = true;
    public int BoardView { get; set; }
    public int BoardEffect { get; set; } = 1;
    public bool SmartFretboard { get; set; } = true;
    public int LookAhead { get; set; } = 1;
    public bool AutoLocate { get; set; } = true;
    public bool OverlapPages { get; set; } = true;
    public int InputSensitivity { get; set; } = 1;
    public string InputName { get; set; } = "";
    public bool Dark { get; set; }
    public bool Collapsed { get; set; }
}

public sealed record Entry
{
    public Guid Id { get; init; }
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Category { get; init; } = "";
    public int Artwork { get; init; }
    public int Bpm { get; init; }
    public string Meter { get; init; } = "";
    public int Bars { get; init; }
    public double Seconds { get; init; }
    public bool Starred { get; set; }
    public bool PlayTogether { get; set; }
    public int ResumeBar { get; set; }
    public double Speed { get; set; } = 1;
    public DateTime LastOpen { get; set; }
    public List<int> Marks { get; set; } = [];

    public static Entry From(Score s, Entry? previous = null) =>
        new()
        {
            Id = s.Id,
            Title = s.Title,
            Artist = s.Artist,
            Category = s.Category,
            Bpm = s.Bpm,
            Artwork = s.Artwork,
            Meter = s.Meter,
            Bars = s.Bars.Count,
            Seconds = s.Seconds,
            Starred = previous?.Starred ?? false,
            PlayTogether = s.CompanionId != null && previous?.PlayTogether == true,
            ResumeBar = Math.Clamp(previous?.ResumeBar ?? 0, 0, s.Bars.Count - 1),
            Speed = previous?.Speed ?? 1,
            LastOpen = previous?.LastOpen ?? DateTime.MinValue,
            Marks = previous?.Marks.Where(x => x >= 0 && x < s.Bars.Count).ToList() ?? [],
        };
}

public sealed record DayLog
{
    public DateOnly Day { get; init; }
    public Guid ScoreId { get; init; }
    public string Title { get; set; } = "";
    public double Seconds { get; set; }
    public int Rounds { get; set; }
}

public sealed class Catalog
{
    public int Version { get; init; } = 1;
    public List<Entry> Items { get; set; } = [];
    public Preferences Settings { get; set; } = new();
    public List<DayLog> History { get; set; } = [];
    public Guid Current { get; set; }

    [JsonIgnore]
    public double Today => History.Where(l => l.Day == DateOnly.FromDateTime(DateTime.Today)).Sum(l => l.Seconds);

    public void Account(Score song, double seconds, int loops = 0)
    {
        if (seconds <= 0 && loops <= 0)
            return;
        var date = DateOnly.FromDateTime(DateTime.Today);
        var log = History.LastOrDefault(l => l.Day == date && l.ScoreId == song.Id);
        if (log == null)
        {
            log = new DayLog { Day = date, ScoreId = song.Id };
            History.Add(log);
        }
        log.Title = song.Title;
        log.Seconds += Math.Max(0, seconds);
        log.Rounds += Math.Max(0, loops);
    }
}

public sealed class Library : IDisposable
{
    const string CatalogName = "FretStudio.library.json";
    readonly FileStream lease;
    public string Root { get; }
    public Catalog Data { get; private set; }
    public Preferences Settings => Data.Settings;
    public Entry? Current => Data.Items.Find(i => i.Id == Data.Current);
    public static string DefaultBase =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FretStudio");
    public static string DefaultRoot => Path.Combine(DefaultBase, "Library");
    public static string ConfigFile => Path.Combine(DefaultBase, "location.json");

    public string ScoreFile(Guid id) => Path.Combine(Root, "scores", id.ToString("N") + ".fret");

    public string? RecoveryMessage { get; private set; }

    public static bool Exists(string folder) =>
        File.Exists(Path.Combine(folder, CatalogName)) || File.Exists(Path.Combine(folder, CatalogName + ".bak"));

    public static string Locate(string file)
    {
        var location = File.Exists(file) ? Files.Load<Location>(file, 1).Directory : "Library";
        if (location == "Library")
            return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!, "Library");
        if (string.IsNullOrWhiteSpace(location) || !Path.IsPathFullyQualified(location))
            throw new InvalidDataException("保存位置无效，请重新选择曲谱库。");
        return location;
    }

    sealed record Location(string Directory);

    public Library(string folder, bool seed = true, bool requireExisting = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (requireExisting && !Exists(Root))
            throw new IOException("上次的曲谱库暂时不可用。请检查磁盘连接，或选择其他曲谱库。");
        Directory.CreateDirectory(Root);
        try
        {
            lease = new FileStream(
                Path.Combine(Root, ".fretstudio.lock"),
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                1,
                FileOptions.DeleteOnClose
            );
        }
        catch (IOException e)
        {
            throw new IOException("无法写入曲谱库。请检查目录权限，或关闭正在使用它的另一个窗口。", e);
        }
        try
        {
            Directory.CreateDirectory(Path.Combine(Root, "scores"));
            string index = Path.Combine(Root, CatalogName);
            if (Exists(Root))
            {
                try
                {
                    Data = ReadCatalog(index);
                }
                catch (Exception e)
                    when ((e is InvalidDataException or JsonException or FileNotFoundException)
                        && File.Exists(index + ".bak")
                    )
                {
                    Data = ReadCatalog(index + ".bak");
                    if (File.Exists(index))
                        File.Copy(index, index + $".{Guid.NewGuid():N}.damaged");
                    Files.Write(index, stream => JsonSerializer.Serialize(stream, Data, Files.Json));
                    RecoveryMessage = "目录索引损坏，已从备份恢复。原文件已单独保留。";
                }
            }
            else
            {
                if (Directory.EnumerateFiles(Path.Combine(Root, "scores"), "*.fret").Any())
                    throw new InvalidDataException(
                        "此目录已有曲谱文件但缺少索引。为避免覆盖，请选一个新目录并导入原文件。"
                    );
                Data = new();
                if (seed)
                {
                    foreach (var song in Studies.Create())
                    {
                        song.Validate();
                        Files.Save(ScoreFile(song.Id), song);
                        Data.Items.Add(Entry.From(song));
                    }
                    Data.Current = Data.Items[0].Id;
                    Flush();
                }
            }
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    static Catalog ReadCatalog(string file)
    {
        var d = Files.Load<Catalog>(file, 32);
        if (d.Version > 1)
            throw new NotSupportedException("曲谱库由更新版本创建，请升级弦页后再打开。");
        if (
            d.Version != 1
            || d.Items == null
            || d.Settings == null
            || d.History == null
            || d.Items.Any(i =>
                i == null
                || i.Id == Guid.Empty
                || i.Title == null
                || i.Artist == null
                || i.Category == null
                || i.Marks == null
                || i.Artwork is < 0 or > 7
                || i.Bars is < 1 or > Score.MaxBars
                || i.Meter == null
                || !double.IsFinite(i.Seconds)
                || i.Seconds < 0
            )
            || d.History.Any(h =>
                h == null || h.Title == null || !double.IsFinite(h.Seconds) || h.Seconds < 0 || h.Rounds < 0
            )
            || d.Items.DistinctBy(i => i.Id).Count() != d.Items.Count
        )
            throw new InvalidDataException("曲谱库索引不完整或版本过新。");
        d.Settings.Zoom = Math.Clamp(d.Settings.Zoom, 75, 150);
        d.Settings.DailyGoal = Math.Clamp(d.Settings.DailyGoal, 1, 180);
        d.Settings.Volume = Math.Clamp(d.Settings.Volume, 0, 1);
        d.Settings.BoardLabels = Math.Clamp(d.Settings.BoardLabels, 0, 3);
        d.Settings.BoardView = Math.Clamp(d.Settings.BoardView, 0, 3);
        d.Settings.BoardEffect = Math.Clamp(d.Settings.BoardEffect, 0, 2);
        d.Settings.LookAhead = Math.Clamp(d.Settings.LookAhead, 0, 2);
        d.Settings.InputSensitivity = Math.Clamp(d.Settings.InputSensitivity, 0, 2);
        if (d.Settings.InputName is null or { Length: > 200 })
            d.Settings.InputName = "";
        d.Settings.Notation = Math.Clamp(d.Settings.Notation, 0, 2);
        foreach (var item in d.Items)
        {
            item.ResumeBar = Math.Clamp(item.ResumeBar, 0, item.Bars - 1);
            item.Marks = item.Marks.Where(i => i >= 0 && i < item.Bars).Distinct().ToList();
            item.Speed = Math.Clamp(item.Speed, .25, 2);
        }
        return d;
    }

    public void Flush() => Files.Save(Path.Combine(Root, CatalogName), Data);

    public Score Read(Guid id)
    {
        var path = ScoreFile(id);
        Score song;
        try
        {
            song = Files.ReadScore(path);
            if (song.Id != id)
                throw new InvalidDataException("曲谱编号不匹配。");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException)
        {
            if (!File.Exists(path + ".bak"))
                throw;
            song = Files.ReadScore(path + ".bak");
            if (song.Id != id)
                throw new InvalidDataException("备份的曲谱编号不匹配。");
            if (File.Exists(path))
                File.Copy(path, path + $".{Guid.NewGuid():N}.damaged");
            Files.Write(path, stream => JsonSerializer.Serialize(stream, song, Files.Json));
            RecoveryMessage = "曲谱已从上一次备份恢复。损坏的文件已单独保留。";
        }
        int index = Data.Items.FindIndex(x => x.Id == id);
        if (index >= 0)
        {
            var item = Data.Items[index];
            if (
                item.Title != song.Title
                || item.Artist != song.Artist
                || item.Bars != song.Bars.Count
                || item.Bpm != song.Bpm
                || item.Meter != song.Meter
                || item.Artwork != song.Artwork
                || item.Category != song.Category
            )
                Data.Items[index] = Entry.From(song, item);
        }
        return song;
    }

    // A partner can be edited, archived or unavailable without making
    // the main score unplayable. Never follow an unreciprocated link.
    internal Score? Partner(Score score)
    {
        if (score.CompanionId is not Guid id || id == score.Id || !Data.Items.Any(i => i.Id == id))
            return null;
        try
        {
            var other = Read(id);
            return other.CompanionId == score.Id && score.SharesClock(other) ? other : null;
        }
        catch (Exception ex)
            when (ex is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    public Entry Store(Score score)
    {
        score.Validate();
        var path = ScoreFile(score.Id);
        int i = Data.Items.FindIndex(x => x.Id == score.Id);
        Entry? old = i < 0 ? null : Data.Items[i];
        if (i < 0 && File.Exists(path))
            throw new IOException("已存在同名曲谱文件，请另存副本。");
        var item = Entry.From(score, old);
        Files.Save(path, score);
        if (i < 0)
            Data.Items.Insert(0, item);
        else
            Data.Items[i] = item;
        try
        {
            Flush();
        }
        catch
        {
            if (i >= 0)
            {
                Data.Items[i] = old!;
                if (File.Exists(path + ".bak"))
                    File.Copy(path + ".bak", path, true);
            }
            else
            {
                Data.Items.Remove(item);
                File.Delete(path);
            }
            throw;
        }
        return item;
    }

    // Both entries are new imports. Publish the index once, after both
    // scores have been validated and written without replacing any files.
    internal void StorePair(Score lead, Score rhythm)
    {
        lead.Validate();
        rhythm.Validate();
        if (lead.Id == rhythm.Id || Data.Items.Any(e => e.Id == lead.Id || e.Id == rhythm.Id))
            throw new InvalidDataException("声部编号重复，请重新导入。");
        lead = lead with { CompanionId = rhythm.Id };
        rhythm = rhythm with { CompanionId = lead.Id };
        var items = new[] { Entry.From(lead), Entry.From(rhythm) };
        foreach (var item in items)
            item.PlayTogether = lead.SharesClock(rhythm);
        List<string> written = [];
        try
        {
            foreach (var score in new[] { lead, rhythm })
            {
                string path = ScoreFile(score.Id);
                Files.Write(path, stream => JsonSerializer.Serialize(stream, score, Files.Json), overwrite: false);
                written.Add(path);
            }
            Data.Items.InsertRange(0, items);
            Flush();
        }
        catch
        {
            Data.Items.RemoveAll(e => e.Id == lead.Id || e.Id == rhythm.Id);
            foreach (var path in written)
                File.Delete(path);
            throw;
        }
    }

    public string Archive(Entry item)
    {
        string source = ScoreFile(item.Id);
        int i = Data.Items.IndexOf(item);
        if (i < 0)
            throw new InvalidOperationException("曲谱已移除。");
        string folder = Path.Combine(Root, "archive");
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, $"{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.fret");
        if (File.Exists(source))
            File.Copy(source, path);
        else if (File.Exists(source + ".bak"))
            File.Copy(source + ".bak", path);
        var old = Data.Current;
        Data.Items.RemoveAt(i);
        if (Data.Current == item.Id)
            Data.Current = Data.Items.FirstOrDefault()?.Id ?? Guid.Empty;
        try
        {
            Flush();
        }
        catch
        {
            Data.Items.Insert(i, item);
            Data.Current = old;
            File.Delete(path);
            throw;
        }
        File.Delete(source);
        return path;
    }

    /// <summary>Copy validated score files or attach an existing catalog.
    /// Only switch the pointer once the new directory is usable. Never delete the old one.</summary>
    public Library Switch(string folder, string config)
    {
        Flush();
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (string.Equals(full, Root, StringComparison.OrdinalIgnoreCase))
            return this;
        bool attach = Exists(full);
        var other = new Library(full, false, attach);
        var created = new List<string>();
        void CopyNew(string source, string destination)
        {
            Files.Write(
                destination,
                output =>
                {
                    using var input = File.OpenRead(source);
                    input.CopyTo(output);
                },
                overwrite: false
            );
            created.Add(destination);
        }
        try
        {
            if (!attach)
            {
                // Validate each song before copying. Commit the index last. A
                // failed migration can be retried without touching pre-existing files.
                foreach (var id in Data.Items.Select(x => x.Id).ToArray())
                {
                    Read(id);
                    string source = ScoreFile(id);
                    CopyNew(source, other.ScoreFile(id));
                    if (File.Exists(source + ".bak"))
                        CopyNew(source + ".bak", other.ScoreFile(id) + ".bak");
                }
                string archive = Path.Combine(Root, "archive");
                if (Directory.Exists(archive))
                {
                    string target = Path.Combine(full, "archive");
                    Directory.CreateDirectory(target);
                    foreach (string file in Directory.EnumerateFiles(archive, "*.fret"))
                        CopyNew(file, Path.Combine(target, Path.GetFileName(file)));
                }
                Flush();
                string index = Path.Combine(Root, CatalogName);
                other.Data = ReadCatalog(index);
                CopyNew(index, Path.Combine(full, CatalogName));
            }
            if (other.Current != null)
                other.Read(other.Current.Id);
            SetLocation(config, other.Root);
            return other;
        }
        catch
        {
            try
            {
                for (int i = created.Count - 1; i >= 0; i--)
                    try
                    {
                        File.Delete(created[i]);
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            finally
            {
                other.Dispose();
            }
            throw;
        }
    }

    public static void SetLocation(string file, string folder)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        string local = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(file))!, "Library");
        Files.Save(
            file,
            new Location(string.Equals(folder, local, StringComparison.OrdinalIgnoreCase) ? "Library" : folder)
        );
    }

    public void Dispose() => lease.Dispose();
}
