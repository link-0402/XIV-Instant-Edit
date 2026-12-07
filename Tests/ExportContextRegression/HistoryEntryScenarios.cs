using InstantEdit.Models;
using InstantEdit.Services.History;
using InstantEdit.Services.TextureCompression;
using static InstantEdit.TestSupport.Assertions;

/// <summary> The history entries the writers add: one per save, named after its mods. </summary>
internal static class HistoryEntryScenarios
{
    public static void Run()
    {
        CheckPreview();
        CheckTexture();
        CheckModel();
        CheckCompression();
    }

    private static void CheckCompression()
    {
        var at = new DateTimeOffset(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
        var mods = Path.Combine(Path.GetTempPath(), "Mods");
        var run = Guid.Parse("3f7c1a92-5d4e-4b8a-9e21-c6d0b7a4f815");
        CompressedTexture Texture(string mod, string name, string relative, string before, string after) => new()
        {
            File = Path.Combine(mods, mod, relative.Replace('/', Path.DirectorySeparatorChar)), ModDirectory = mod, ModName = name, RelativePath = relative,
            Backup = Path.Combine(mods, "texture-backups", before + ".tex"), OriginalSha256 = before, CompressedSha256 = after, Run = run,
        };
        var ring = Texture("Ring Mod", "Ring Mod", "chara/a/ring_d.tex", "AA", "BB");
        var band = Texture("Ring Mod", "Ring Mod", "chara/a/band_n.tex", "CC", "DD");
        var entry = HistoryEntries.Compression(run, [ring, band], at);
        Require(entry is { Source: HistorySource.Compression, Label: "Compressed textures", ModDirectory: "Ring Mod", ModName: "Ring Mod", State: HistoryState.Done } &&
                entry.Record == run.ToString("N") && entry.At == at && entry.LastAt == at && entry.Files.Count == 2 &&
                entry.Files[0] is { BeforeHash: "AA", AfterHash: "BB", RelativePath: "chara/a/ring_d.tex", ModDirectory: "Ring Mod" } &&
                entry.Files[0].BackupPath == ring.Backup && entry.Files[1] is { BeforeHash: "CC", AfterHash: "DD" } && entry.Files[1].BackupPath == band.Backup &&
                string.Equals(entry.Files[0].FullPath, ring.File, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(entry.Files[1].FullPath, band.File, StringComparison.OrdinalIgnoreCase),
            "history entry: a compression run is one entry, keyed by its run, with one file per texture at the texture's own path");
        var other = Texture("Body Mod", "", "chara/b/body_d.tex", "EE", "FF");
        var two = HistoryEntries.Compression(run, [other, ring, band], at);
        Require(two.ModDirectory == "Body Mod" && two.ModName == "Body Mod and 1 more" && two.Files[0].ModName == "Body Mod",
            $"history entry: a run over two mods names the first (its folder when it has no name) and how many more ({two.ModName})");

        var refit = new RefitGroup
        {
            ModDirectory = "Hair Mod", ModName = "Hair Mod", Refit = at,
            Files =
            [
                new RefitFile { File = Path.Combine(mods, "Hair Mod", "chara", "hair.mdl"), RelativePath = "chara/hair.mdl", Backup = Path.Combine(mods, "m.mdl"),
                    OriginalSha256 = "A1", NewSha256 = "B1" },
                new RefitFile { File = Path.Combine(mods, "Hair Mod", "chara", "hair_n.tex"), RelativePath = "chara/hair_n.tex", Backup = Path.Combine(mods, "t.tex"),
                    OriginalSha256 = "A2", NewSha256 = "B2" },
            ],
        };
        var hair = HistoryEntries.Refit(refit, "Hair Mod", "Hair Mod");
        Require(hair is { Source: HistorySource.Refit, Label: "Refit", ModDirectory: "Hair Mod", ModName: "Hair Mod", State: HistoryState.Done } &&
                hair.Record == at.ToString("O") && hair.At == at && hair.Files.Count == 2 &&
                hair.Files[1] is { BeforeHash: "A2", AfterHash: "B2", RelativePath: "chara/hair_n.tex" } && hair.Files[1].BackupPath == refit.Files[1].Backup &&
                hair.Files.Select(file => file.FullPath).SequenceEqual(refit.Files.Select(file => file.File), StringComparer.OrdinalIgnoreCase),
            "history entry: a refit is one entry, keyed by its time, with each file it changed and its backup");
    }

    private static void CheckModel()
    {
        var at = new DateTimeOffset(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
        var large = File("Ring Mod", "Files/ring Large.mdl", "AA", "BB", "ring Large.mdl.1.bak");
        var small = File("Ring Mod", "Files/ring Small.mdl", "CC", "DD", "ring Small.mdl.1.bak");
        var sizes = HistoryEntries.Model(HistorySource.SizesExport, "Sizes export", [large, small], at);
        Require(sizes is { Source: HistorySource.SizesExport, Label: "Sizes export", ModDirectory: "Ring Mod", ModName: "Ring Mod", State: HistoryState.Done } &&
                sizes.At == at && sizes.LastAt == at && sizes.Files.SequenceEqual([large, small]) && sizes.Saves.Count == 0,
            "history entry: a model export is one entry with its files, named after the mod");
        var import = HistoryEntries.Model(HistorySource.ModelImport, "Imported from Blender", [large], at);
        Require(import is { Source: HistorySource.ModelImport, Label: "Imported from Blender" } &&
                HistoryEntry.KindOf(import.Source, ".mdl") == HistoryKind.Models,
            "history entry: a Blender import is listed under Models");
    }

    private static HistoryFile File(string mod, string relative, string before, string after, string backup) => new()
    {
        ModDirectory = mod, ModName = mod, ModRoot = Path.Combine("C:\\", "Mods"), RelativePath = relative,
        GamePath = relative, BeforeHash = before, AfterHash = after, BackupTargetId = "ab", BackupName = backup,
    };

    private static void CheckPreview()
    {
        var at = new DateTimeOffset(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
        var ring = File("Ring Mod", "chara/a/ring.mtrl", "AA", "BB", "ring.mtrl.bak");
        var band = File("Ring Mod", "chara/a/band.tex", "CC", "DD", "band.tex.bak");
        var entry = HistoryEntries.Preview(new HistoryNote(HistorySource.Material, "Saved material"), [ring, band], at);
        Require(entry.Source == HistorySource.Material && entry.Label == "Saved material" && entry.ModDirectory == "Ring Mod" &&
                entry.ModName == "Ring Mod" && entry.At == at && entry.LastAt == at && entry.State == HistoryState.Done && entry.Files.Count == 2 &&
                entry.Files[0].BeforeHash == "AA" && entry.Files[0].AfterHash == "BB" && entry.Files[0].BackupName == "ring.mtrl.bak" &&
                entry.Files[1].BeforeHash == "CC" && entry.Files[1].AfterHash == "DD" && entry.Files[1].BackupName == "band.tex.bak",
            "history entries: a preview save over two files of one mod is one entry with both files, their hashes and backups");

        var other = File("Body Mod", "chara/b/body.mtrl", "EE", "FF", "body.mtrl.bak");
        var two = HistoryEntries.Preview(new HistoryNote(HistorySource.SkinSeam, "Skin seam fix"), [ring, band, other], at);
        Require(two.ModDirectory == "Ring Mod" && two.ModName == "Ring Mod and 1 more" && two.Files.Count == 3 && two.Source == HistorySource.SkinSeam,
            $"history entries: a preview save over two mods names the first and how many more ({two.ModName})");
    }

    private static void CheckTexture()
    {
        var at = new DateTimeOffset(2026, 11, 21, 12, 0, 0, TimeSpan.Zero);
        var mods = Path.Combine("C:\\", "Mods");
        var s = new TextureEditSession
        {
            Id = Guid.Parse("6b2e9d41-7c3a-4f58-a0d6-2e8f1c4b9a73"), GamePath = "chara/a/ring_d.tex", ModDirectory = "Ring Mod",
            ModRoot = Path.Combine(mods, "Ring Mod"), RelativePath = "chara/a/ring_d.tex",
        };
        static (string TargetId, string Name) BackupOf(string path) => ("target", Path.GetFileName(path));
        string Backup(int n) => Path.Combine("D:\\", "Backups", "target", $"ring_d.tex.{n}.bak");
        var row = HistoryEntries.TextureSave(null, s, new TextureCommit("BB", Backup(1), "Texture saved"), "AA", false, at, BackupOf);
        row = HistoryEntries.TextureSave(row, s, new TextureCommit("CC", Backup(2), "Texture saved"), "BB", true, at.AddMinutes(1), BackupOf);
        row = HistoryEntries.TextureSave(row, s, new TextureCommit("DD", Backup(3), "Texture saved"), "CC", false, at.AddMinutes(2), BackupOf);
        Require(row.Source == HistorySource.TextureSession && row.Record == s.Id.ToString("N") && row.Label == "Texture edit" &&
                row.ModDirectory == "Ring Mod" && row.At == at && row.LastAt == at.AddMinutes(2) && row.State == HistoryState.Done && row.Files.Count == 1 &&
                row.Files[0].BeforeHash == "AA" && row.Files[0].AfterHash == "DD" && row.Files[0].BackupTargetId == "target" &&
                row.Files[0].BackupName == "ring_d.tex.1.bak" && row.Files[0].GamePath == s.GamePath &&
                string.Equals(row.Files[0].FullPath, s.TargetFile, StringComparison.OrdinalIgnoreCase),
            "history entries: a texture session's saves are one row, from the first save's before to the last save's after");
        Require(row.Saves.Count == 3 && row.Saves.Select(save => save.BeforeHash).SequenceEqual(["AA", "BB", "CC"]) &&
                row.Saves.Select(save => save.AfterHash).SequenceEqual(["BB", "CC", "DD"]) &&
                row.Saves.Select(save => save.BackupName).SequenceEqual(["ring_d.tex.1.bak", "ring_d.tex.2.bak", "ring_d.tex.3.bak"]) &&
                row.Saves.Select(save => save.Replaced).SequenceEqual([false, true, false]) && row.Saves[1].At == at.AddMinutes(1),
            "history entries: each texture save is listed with its hashes, its backup and whether a drop replaced the texture");

        Require(HistoryEntries.TextureCopy(s, new TextureCommit("BB", "", "Texture copy saved"), at, BackupOf) is null,
            "history entries: a texture save that made no copy adds no copy entry");
        const string material = "chara/a/mt_ring_a.mtrl";
        var copy = HistoryEntries.TextureCopy(s, new TextureCommit("BB", "", "Texture copy saved",
            Path.Combine("D:\\", "Backups", "m", "mt_ring_a.mtrl.1.bak"), material, "EE", "FF"), at, BackupOf);
        Require(copy is { Source: HistorySource.TextureCopy, Label: "Texture copy", ModDirectory: "Ring Mod", State: HistoryState.Done, Files.Count: 1 } &&
                copy.Record == s.Id.ToString("N") && copy.At == at && copy.LastAt == at && copy.Saves.Count == 0 &&
                copy.Files[0] is { RelativePath: material, BeforeHash: "EE", AfterHash: "FF", BackupTargetId: "target", BackupName: "mt_ring_a.mtrl.1.bak" } &&
                string.Equals(copy.Files[0].FullPath, Path.Combine(mods, "Ring Mod", "chara", "a", "mt_ring_a.mtrl"), StringComparison.OrdinalIgnoreCase),
            "history entries: a texture copy is one entry for the material it rewrote");

        var variant = new TextureVariantCommit("HH", Path.Combine("D:\\", "Backups", "v", "ring_d_Blue.tex.1.bak"), "chara/a/ring_d_Blue.tex",
            Guid.Empty, Guid.Empty, Guid.Empty, "");
        var blue = HistoryEntries.TextureVariantSave(s, variant, "Blue", "GG", at, BackupOf);
        Require(blue is { Source: HistorySource.TextureVariant, Label: "Texture variant", Files.Count: 1, Saves.Count: 0 } &&
                blue.Record == s.Id.ToString("N") + "/Blue" && blue.At == at && blue.LastAt == at &&
                blue.Files[0] is { RelativePath: "chara/a/ring_d_Blue.tex", BeforeHash: "GG", AfterHash: "HH", BackupName: "ring_d_Blue.tex.1.bak" },
            "history entries: a variant overwrite is its own entry, keyed by the session and the variant");
    }
}
