using FretStudio.Analysis;
using FretStudio.Data;
using FretStudio.Formats;

internal static partial class Program
{
    // Invoke the actual menu and save in the test library only.
    static void ShortNeck(string path)
    {
        const string action = "适配 22 品吉他";
        SetSize(844, 580);
        var song = Files.ReadScore(path);
        var plan = NeckFit.Arrange(song);
        Check(plan.Bar >= 0, "supply a score that uses frets above 22");
        w.Store.Store(song);
        w.OpenSong(song.Id);
        var before = w.Store.Data.Items.Count;
        string dialog = plan.Copy == null ? "保留原谱" : "保存 22 品指法";
        void Open(bool first)
        {
            w.SongDialog();
            Pump();
            if (first)
                Capture("fit-menu", 844, 580, true);
            Click(action);
            WaitUntil(() => w.ModalTitle == dialog, "22-fret plan");
            Capture(first ? "fit-preview" : "fit-dark", 844, 580, true);
        }
        Open(true);
        Click("取消");
        Check(w.Song!.Id == song.Id && w.Store.Data.Items.Count == before, "cancel alternative");
        w.ChangeTheme(true);
        Open(false);
        if (plan.Copy == null)
        {
            Click("查看小节");
            Check(w.Store.Data.Items.Count == before && w.Song.Id == song.Id, "never save a partial version");
        }
        else
        {
            Click("保存并练习");
            Check(w.Store.Data.Items.Count == before + 1 && w.Song.Id != song.Id, "save as a new score");
            var read = w.Store.Read(w.Song.Id);
            Check(
                read.Count == song.Count
                    && read.SharesClock(song)
                    && !NeckFit.Needed(read)
                    && read.CompanionId == null
                    && NeckFit.Needed(w.Store.Read(song.Id)),
                "independent 22-fret score"
            );
            foreach (string suffix in new[] { ".fret", ".wav", ".mid", ".musicxml" })
            {
                using var stream = File.Create(Path.Combine(destination, "copy" + suffix));
                ScoreFiles.Write(read, stream, suffix);
            }
        }
        Check((int)w.Engine!.State.Step / song.BarSize == plan.Bar, "jump to changed or blocked bar");
        w.RefreshPractice(true);
        Capture("fit-board", 1270, 840);
        w.ChangeTheme(false);
        Capture("fit-tab", 1270, 840);
        Console.WriteLine($"PASS 22 frets, bar {plan.Bar + 1}, copy {plan.Copy != null}, {song.Count} notes");
    }
}
