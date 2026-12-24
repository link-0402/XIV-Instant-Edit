using System.Text;
using InstantEdit.Services.Support;
using InstantEdit.Ui;
using static InstantEdit.TestSupport.Assertions;

/// <summary>The support report (which log lines it takes, what it leaves out, reading the end of an open log) and the words /ie takes.</summary>
internal static class SupportScenarios
{
    public static void Run(string testRoot)
    {
        CheckEntries();
        CheckEntryLimit();
        CheckReadEnd(testRoot);
        CheckClean();
        CheckBuild();
        CheckCommands();
    }

    private static string Line(int second, string level, string rest) => $"2026-01-02 03:04:{second:00}.123 +01:00 [{level}] {rest}";

    private static void CheckEntries()
    {
        var entries = SupportReport.Entries(
        [
            "   at Lost.Start()",
            Line(1, "INF", "[OtherPlugin] Loaded"),
            "   at OtherPlugin.InstantEditLookalike()",
            Line(2, "INF", "[InstantEdit] Loaded"),
            Line(3, "WRN", "[InstantEdit] Failed"),
            "System.IO.IOException: gone",
            "",
            "   at InstantEdit.Save()",
            Line(4, "ERR", "[OtherPlugin] Failed"),
            "   at OtherPlugin.Save()",
            Line(5, "WRN", "[HITCH] Long InstantEdit.Ui.TimelineWindow::OnUpdate detected"),
        ], []);
        Check(entries.Count == 3, "Support report: takes the entries that name the plugin, not another plugin's or a cut first one");
        Check(entries[1].Split(Environment.NewLine).Length == 3 && entries[1].EndsWith("at InstantEdit.Save()", StringComparison.Ordinal),
            "Support report: an entry keeps its stack trace and stops at the next entry");
        Check(entries[2].Contains("[HITCH]", StringComparison.Ordinal), "Support report: Dalamud's hitch lines about the plugin are taken");
        var deep = SupportReport.Entries([Line(1, "ERR", "[InstantEdit] " + new string('x', 5000)), .. Enumerable.Repeat("   at Frame()", 400)], []);
        Check(deep.Count == 1 && deep[0].Split(Environment.NewLine).Length == SupportReport.MaxEntryLines && deep[0].Length < 2000,
            "Support report: a long line and a long stack trace are cut");
        var start = Line(1, "ERR", "[InstantEdit] ");
        var across = SupportReport.Entries([start + new string('x', SupportReport.MaxLineLength - start.Length - 7) + " Tester Name left"], [("Tester Name", "<character>")]);
        Check(across.Count == 1 && !across[0].Contains("Tester", StringComparison.Ordinal), "Support report: a name where a long line is cut goes whole");
    }

    private static void CheckEntryLimit()
    {
        var lines = new List<string> { Line(0, "ERR", "[InstantEdit] first problem") };
        for (var i = 0; i < SupportReport.MaxEntries * 2; i++)
            lines.Add(Line(i % 60, "INF", $"[InstantEdit] info {i}"));
        var entries = SupportReport.Entries(lines, []);
        Check(entries.Count == SupportReport.MaxEntries && entries[0].Contains("first problem", StringComparison.Ordinal)
              && entries[^1].EndsWith($"info {SupportReport.MaxEntries * 2 - 1}", StringComparison.Ordinal),
            "Support report: an old problem outlives newer information, which keeps its newest");
        lines.Clear();
        for (var i = 0; i < SupportReport.MaxEntries + 5; i++)
            lines.Add(Line(i % 60, "WRN", $"[InstantEdit] problem {i}"));
        lines.Add(Line(1, "INF", "[InstantEdit] info"));
        entries = SupportReport.Entries(lines, []);
        Check(entries.Count == SupportReport.MaxEntries && entries[0].EndsWith("problem 5", StringComparison.Ordinal), "Support report: too many problems keep the newest");
    }

    private static void CheckReadEnd(string testRoot)
    {
        var path = Path.Combine(testRoot, "support.log");
        using (var held = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
        {
            held.Write(Encoding.UTF8.GetBytes("first line é\r\nsecond line\r\nthird line\r\n"));
            held.Flush();
            Check(SupportReport.ReadEnd(path) is ["first line é", "second line", "third line"], "Support report: reads a log another program holds open");
            Check(SupportReport.ReadEnd(path, 20) is ["third line"], "Support report: reads only the end, without the line it starts in");
        }
        Check(SupportReport.ReadEnd(Path.Combine(testRoot, "no-support.log")) == null, "Support report: a missing log is no error");
    }

    private static void CheckClean()
    {
        (string, string)[] hidden = [(@"X:\Mods\", "<mods>"), (@"X:\Mods\Cache", "<cache>"), ("Tester Name", "<character>"), ("", "<nothing>"), ("a", "<letter>")];
        Check(SupportReport.Clean(@"X:\Mods\Ring Mod\a.mdl", hidden) == @"<mods>\Ring Mod\a.mdl", "Support report: a folder gets its stand-in");
        Check(SupportReport.Clean(@"x:/mods/cache/a.tex", hidden) == "<cache>/a.tex", "Support report: the inner folder's stand-in, in any case and slash");
        Check(SupportReport.Clean(@"{""p"":""X:\\Mods\\a""}", hidden) == @"{""p"":""<mods>\\a""}", "Support report: a folder written as JSON");
        Check(SupportReport.Clean("sent TESTER NAME", hidden) == "sent <character>", "Support report: the character's name goes");
        foreach (var (line, cleaned) in new[]
        {
            (@"warnings for D:\Some One\My Things\hair.package: 2", @"warnings for <folder>\hair.package: 2"),
            (@"moved D:\some one\things to E:\other\b", "moved <folder><folder>"),
            (@"at Save() in C:\Users\Some One\repo\Save.cs:line 12", @"at Save() in <folder>\Save.cs:line 12"),
            (@"moved D:/users/other/b.tex to E:/other one/c.tex", "moved <folder>/b.tex to <folder>/c.tex"),
            (@"{""p"":""C:\\Users\\third\\c.mdl""}", @"{""p"":""<folder>\\c.mdl""}"),
            (@"could not open '\\server\share\a.png'", @"could not open '<folder>\a.png'"),
            (@"D:\Some One is gone", "<folder>"),
            (@"D:\Some.One", "<folder>"),
            (@"see https://example.com/a/b and 12:30:01", "see https://example.com/a/b and 12:30:01"),
            ("chara/human/c0101/obj/face/f0001/model/a.mdl", "chara/human/c0101/obj/face/f0001/model/a.mdl"),
        })
        {
            var actual = SupportReport.Clean(line, hidden);
            Check(actual == cleaned && SupportReport.Clean(actual, hidden) == actual, $"Support report: {cleaned} (got {actual})");
        }
        (string, string)[] own = [(@"C:\Users\Some One", "<user>")];
        Check(SupportReport.Clean(@"C:\Users\Some One\AppData\Roaming\a.json and C:\Users\Some One\Desktop\Other One\b.png", own) ==
              @"<user>\AppData\Roaming\a.json and <folder>\b.png", "Support report: of your own profile only AppData's folders stay");
    }

    private static void CheckBuild()
    {
        var facts = new SupportFacts([("Instant Edit", "1.2.3")], [("Animations", null), ("Sounds", @"X:\Mods is gone")], [("Blender port", "1")], [(@"X:\Mods", "<mods>")]);
        var now = new DateTimeOffset(2026, 1, 2, 3, 4, 0, TimeSpan.Zero);
        var text = SupportReport.Build(facts, [@"a line in X:\Mods\b"], now);
        Check(text.Contains("1.2.3", StringComparison.Ordinal) && text.Contains("<mods> is gone", StringComparison.Ordinal)
              && !text.Contains("Animations", StringComparison.Ordinal) && text.Contains("Blender port", StringComparison.Ordinal)
              && text.Contains(@"a line in <mods>\b", StringComparison.Ordinal) && !text.Contains(@"X:\Mods", StringComparison.Ordinal),
            "Support report: versions, only the features that don't work, settings and the log, all cleaned");
    }

    private static void CheckCommands()
    {
        Check(IeCommand.Parse("") == IeAction.Toggle && IeCommand.Parse("  ") == IeAction.Toggle, "/ie alone toggles the main window");
        Check(IeCommand.Parse(" Timeline ") == IeAction.Timeline && IeCommand.Parse("CAM") == IeAction.Camera, "/ie takes a word in any case, with spaces");
        Check(IeCommand.Parse("time line") == null && IeCommand.Parse("nothing") == null, "/ie doesn't guess a word it doesn't know");
    }
}
