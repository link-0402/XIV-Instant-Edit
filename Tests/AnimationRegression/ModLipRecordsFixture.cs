using InstantEdit.Services.Animations.Timeline;

/// <summary>The lip records a mod keeps for the lips its own face pack holds, each with the timeline it was saved for.</summary>
internal static class ModLipRecordsFixture
{
    private const string A = "chara/human/c0801/animation/a0001/bt_common/emote/dance_a.pap";
    private const string B = "chara/human/c0801/animation/a0001/bt_common/emote/dance_b.pap";

    private static GeneratedLip Lip(string name) => new(name, "sound/voice_lines/line_" + name + ".scd", 0, null, "hash-" + name, 0.8f, "0:1");

    public static async Task Run(Action<bool, string> check)
    {
        var temp = Path.Combine(Path.GetTempPath(), "ie-mod-lip-records-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temp);
        try
        {
            check(ModLipRecords.Read(temp) is { IsDefault: false, Length: 0 }, "a mod without the file has no lip records");

            ModLipRecord[] records = [new(A, Lip("cfxl_line_1")), new(A, Lip("cfxl_line_2")), new(B, Lip("cfxl_line_3"))];
            check(await ModLipRecords.ReplaceAsync(temp, [A, B], records, []) && ModLipRecords.Read(temp).SequenceEqual(records),
                "RoundTrip: the records read back as written");

            ModLipRecord[] replaced = [new(A, Lip("cfxl_line_4"))];
            check(await ModLipRecords.ReplaceAsync(temp, [A.ToUpperInvariant()], replaced, []) &&
                  ModLipRecords.Read(temp).SequenceEqual([records[2], replaced[0]]),
                "ReplaceKeepsOthers: replacing one timeline's records keeps the other timeline's");

            var path = Path.Combine(temp, ModLipRecords.FileName);
            var written = File.GetLastWriteTimeUtc(path);
            File.SetLastWriteTimeUtc(path, written.AddMinutes(-5));
            check(await ModLipRecords.ReplaceAsync(temp, [A], replaced, []) && File.GetLastWriteTimeUtc(path) == written.AddMinutes(-5),
                "records the file holds already are not written again");

            // Held open by another program: the replace waits and tries again.
            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                check(!await ModLipRecords.ReplaceAsync(temp, [A], records[..1], [TimeSpan.FromMilliseconds(1)]), "a file that stays held is left as it was");
                check(!ModLipRecords.TryRead(temp, out var none) && none.IsEmpty, "TryRead says a held file couldn't be read");
            }
            check(ModLipRecords.Read(temp).SequenceEqual([records[2], replaced[0]]), "the held file kept its records");
            check(ModLipRecords.TryRead(temp, out var again) && again.SequenceEqual([records[2], replaced[0]]), "TryRead reads a free file");

            // Records named for a timeline the replace isn't for are not added.
            check(await ModLipRecords.ReplaceAsync(temp, [A], [new(A, Lip("cfxl_line_4")), new(B, Lip("cfxl_line_9"))], []) &&
                  ModLipRecords.Read(temp).SequenceEqual([records[2], replaced[0]]),
                "a record for another timeline than those replaced is left out, not added twice");

            // Well past what the old 64 KB cap held: no record is ever trimmed.
            var many = Enumerable.Range(0, 2000).Select(i => new ModLipRecord(B, Lip("cfxl_line_" + i))).ToArray();
            check(await ModLipRecords.ReplaceAsync(temp, [B], many, []) && new FileInfo(path).Length > 64 * 1024 &&
                  ModLipRecords.Read(temp).SequenceEqual([replaced[0], .. many]),
                "a large file keeps every record and stays readable");
            ModLipRecord[] newer = [new(A, Lip("cfxl_line_5"))];
            check(await ModLipRecords.ReplaceAsync(temp, [A], newer, []) && ModLipRecords.Read(temp).SequenceEqual([.. many, newer[0]]),
                "replacing one timeline's records in a large file keeps every record of the other timeline");

            foreach (var (text, what) in new[] { ("{", "bad JSON"), ("null", "null"), ("{}", "an object"), ("""[{"Timeline":null,"Lip":null}]""", "empty records") })
            {
                File.WriteAllText(path, text);
                check(ModLipRecords.Read(temp) is { IsDefault: false, Length: 0 }, $"UnreadableIsEmpty: a file with {what} holds no records");
            }
            // A valid file padded past 1 MB: its record would read back if the cap weren't there.
            var valid = System.Text.Json.JsonSerializer.Serialize(new[] { new ModLipRecord(B, Lip("cfxl_line_7")) });
            var big = valid[..^1] + new string(' ', 1024 * 1024) + "]";
            File.WriteAllText(path, big);
            check(ModLipRecords.Read(temp) is { IsDefault: false, Length: 0 } && !ModLipRecords.TryRead(temp, out _), "a file over 1 MB is not read");
            var stamp = File.GetLastWriteTimeUtc(path);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            check(!await ModLipRecords.ReplaceAsync(temp, [A], [new(A, Lip("cfxl_line_8"))], [TimeSpan.FromSeconds(5)]) && clock.Elapsed < TimeSpan.FromSeconds(4) &&
                  File.ReadAllText(path) == big && File.GetLastWriteTimeUtc(path) == stamp,
                "a replace into a file over 1 MB is refused at once and leaves the file as it was");
            File.WriteAllText(path, valid);
            check(ModLipRecords.Read(temp).Length == 1, "the same records under the cap read back (the case above can fail)");
        }
        finally { Directory.Delete(temp, true); }

        DropsOnlyOwnUnused(check);
    }

    private static void DropsOnlyOwnUnused(Action<bool, string> check)
    {
        ModLipRecord[] held = [new(A, Lip("lip1")), new(A, Lip("lip2")), new(B, Lip("lip2"))];
        check(ModLipRecords.Drops([.. held], [A], new HashSet<string> { "lip1" }).Count == 0,
            "a lip another timeline's record names is never dropped");
        check(ModLipRecords.Drops([.. held[..2]], [A], new HashSet<string>()).SetEquals(["lip1", "lip2"]),
            "lips recorded for this timeline that it no longer plays are dropped");
        check(ModLipRecords.Drops([.. held], [A.ToUpperInvariant()], new HashSet<string>()).SetEquals(["lip1"]),
            "the timeline is matched whatever its case");
    }
}
