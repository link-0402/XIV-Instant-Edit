using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Windows.Build;
using static InstantEdit.TestSupport.Assertions;

/// <summary>Marking several rows of the left pane with Ctrl or Shift and a click (<see cref="ContentsMarks"/>).</summary>
internal static class ContentsMarksScenarios
{
    public static void Run()
    {
        var session = new PortSession(null!, new DraftStore(new StudioSettings(), () => { }));
        var hats = session.AddGroup("Hats", multi: true);
        foreach (var name in new[] { "A", "B", "C", "D" })
            session.AddOption(hats, name);
        foreach (var id in new ushort[] { 101, 102 })
            session.Items.Add(new PortItem(new FeatureSubject(SubjectKind.Hair, new RaceGender(PlayerRace.Midlander, PlayerGender.Male), id)));

        List<ContentsRow> List() => ContentsRows.Draft(session.Items, session.Groups, session.PlaceOf, true, string.Empty, new ContentsFolding(), null);
        var rows = List();
        ContentsRow Option(string name) => rows.Single(r => r.Place?.Pack?.Name == name);
        var items = rows.Where(r => r.Kind == ContentsRowKind.Item).ToList();
        var marks = new ContentsMarks();
        marks.Show(rows);
        string Marked() => string.Join(", ", marks.Marked.Select(r => r.Item != null ? "item" : r.Place!.Name));

        Require(!marks.Click(Option("B"), ctrl: false, shift: false) && marks.Marked.Count == 0, "marks: a plain click opens a row and marks nothing");
        Require(marks.Click(Option("D"), ctrl: true, shift: false) && Marked() == "B, D", $"marks: Ctrl and a click marks a row with the one opened before ({Marked()})");
        marks.Click(Option("B"), ctrl: true, shift: false);
        Require(Marked() == "D", $"marks: again takes its mark back ({Marked()})");
        marks.Click(Option("A"), ctrl: false, shift: false);
        marks.Click(Option("C"), ctrl: false, shift: true);
        Require(Marked() == "A, B, C", $"marks: Shift marks every row from the last one clicked ({Marked()})");
        Require(marks.With(Option("B")).Count == 3 && marks.With(Option("D")) is [var alone] && alone == Option("D"),
            "marks: an action on a marked row covers them all, on another row only that one");

        marks.Click(items[0], ctrl: true, shift: false);
        Require(Marked() == "item", $"marks: items and options are never marked together ({Marked()})");
        Require(!marks.Click(rows.First(r => r.Kind == ContentsRowKind.Group), ctrl: true, shift: false) && marks.Marked.Count == 0, "marks: a group can't be marked");

        marks.Click(Option("A"), ctrl: true, shift: false);
        marks.Click(Option("B"), ctrl: true, shift: false);
        session.RemoveOption(hats, hats.Options[0]);
        rows = List();
        marks.Show(rows);
        Require(Marked() == "B", $"marks: a row no longer listed isn't marked ({Marked()})");
    }
}
