using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.PenumbraMods;
using Penumbra.Api.Enums;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// New vanilla mods are activated through <see cref="ModActivation.ApplyModToCollection"/> with
/// the redraw skipped; skipping the redraw must never skip enabling the mod.
/// </summary>
internal static class CollectionActivationScenarios
{
    public static void Run()
    {
        var enabled = 0;
        var prioritized = 0;
        var redrawn = 0;

        var withoutRedraw = ModActivation.ApplyModToCollection("Mod", "Collection",
            () => { enabled++; return PenumbraApiEc.Success; },
            () => { prioritized++; return PenumbraApiEc.Success; },
            redraw: null);
        Require(withoutRedraw.Success && enabled == 1 && prioritized == 1 && redrawn == 0 &&
                withoutRedraw.Code == ResultCode.ExportApplied,
            "skipping the redraw still enables and prioritizes the mod");

        var withoutPriority = ModActivation.ApplyModToCollection("Mod", "Collection",
            () => { enabled++; return PenumbraApiEc.NothingChanged; },
            setPriority: null,
            redraw: null);
        Require(withoutPriority.Success && enabled == 2 && prioritized == 1,
            "an already enabled mod counts as enabled and priority is skipped when not requested");

        var rejected = ModActivation.ApplyModToCollection("Mod", "Collection",
            () => PenumbraApiEc.ModMissing,
            () => { prioritized++; return PenumbraApiEc.Success; },
            () => { redrawn++; return null; });
        Require(!rejected.Success && prioritized == 1 && redrawn == 0 &&
                rejected.Message.Contains("ModMissing", StringComparison.Ordinal),
            "a rejected enable stops before priority and redraw");

        var priorityRejected = ModActivation.ApplyModToCollection("Mod", "Collection",
            () => PenumbraApiEc.Success,
            () => PenumbraApiEc.CollectionMissing,
            () => { redrawn++; return null; });
        Require(!priorityRejected.Success && redrawn == 0,
            "a rejected priority stops before the redraw");

        var logged = 0;
        var thrown = ModActivation.ApplyModToCollection("Mod", "Collection",
            () => throw new InvalidOperationException("ipc down"),
            null,
            null,
            (message, error) => { if (error.Message == "ipc down" && message.Length > 0) logged++; });
        Require(!thrown.Success && logged == 1 && thrown.Message.Contains("ipc down", StringComparison.Ordinal),
            "an enable exception is logged and becomes a failed result");

        var warned = ModActivation.ApplyModToCollection("Mod", "Collection",
            () => PenumbraApiEc.Success,
            null,
            () => { redrawn++; return "redraw skipped"; });
        Require(warned.Success && redrawn == 1 && warned.Code == ResultCode.ExportAppliedWithWarnings &&
                warned.WarningList.Count == 1 && warned.WarningList[0] == "redraw skipped",
            "a redraw warning is reported without failing the activation");

        var clean = ModActivation.ApplyModToCollection("Mod", "Collection",
            () => PenumbraApiEc.Success,
            null,
            () => { redrawn++; return null; });
        Require(clean.Success && redrawn == 2 && clean.Code == ResultCode.ExportApplied &&
                clean.Message == "Applied Mod to Collection.",
            "a clean redraw reports plain success");

        Require(ModActivation.NextPriority([]) == 1 && ModActivation.NextPriority([-5, 3, 7]) == 8 &&
                ModActivation.NextPriority([-5]) == 1,
            "a new mod goes one above the highest enabled mod, at least 1");
        Require(ModActivation.NextPriority([5, int.MaxValue]) == int.MaxValue,
            "a mod already at the maximum priority ties the new mod instead of failing it");

        static (int, Func<bool>) Mod(int priority, bool conflicts) => (priority, () => conflicts);
        Require(ModActivation.NextPriorityAboveConflicts([Mod(1, true), Mod(1000001, false)], true) == 2,
            "a new mod goes one above the highest conflicting mod, not above every enabled mod");
        Require(ModActivation.NextPriorityAboveConflicts([Mod(5, true), Mod(9, false), Mod(7, true)], true) == 8,
            "the highest of several conflicting mods sets the priority");
        Require(ModActivation.NextPriorityAboveConflicts([Mod(1000001, false)], true) == 1 &&
                ModActivation.NextPriorityAboveConflicts([], true) == 1,
            "a new mod that conflicts with nothing goes to 1");
        Require(ModActivation.NextPriorityAboveConflicts([Mod(5, false), Mod(9, false)], false) == 10,
            "a new mod whose paths are unknown goes above every enabled mod");
        var asked = new List<int>();
        Func<bool> Spy(int priority, bool conflicts) => () => { asked.Add(priority); return conflicts; };
        Require(ModActivation.NextPriorityAboveConflicts([(3, Spy(3, true)), (8, Spy(8, true)), (6, Spy(6, true))], true) == 9 &&
                asked.SequenceEqual([8]),
            "the mods are asked from the highest priority down, and only until one conflicts");

        NextPriorityReadsTheMods();
    }

    private const string Top  = "chara/equipment/e0279/model/c0201e0279_top.mdl";
    private const string Legs = "chara/equipment/e0279/model/c0201e0279_dwn.mdl";

    /// <summary><see cref="ModActivation.NextPriorityIn"/> against mod folders: what the new mod serves or carries, and what the enabled mods serve.</summary>
    private static void NextPriorityReadsTheMods()
    {
        var root = Path.Combine(Path.GetTempPath(), "InstantEditPriority", Guid.NewGuid().ToString("N"));
        try
        {
            static string Files(params string[] paths) => "{" + string.Join(",", paths.Select((p, i) => $"\"{p}\":\"files/{i}.mdl\"")) + "}";
            void Mod(string name, string defaultFiles, string groups = "[]", string manipulations = "[]")
            {
                var folder = Path.Combine(root, name);
                Directory.CreateDirectory(Path.Combine(folder, "files"));
                for (int i = 0; i < 2; i++)
                    File.WriteAllBytes(Path.Combine(folder, "files", $"{i}.mdl"), [1]);
                File.WriteAllText(Path.Combine(folder, "meta.json"),
                    $"{{\"FileVersion\":4,\"Name\":\"{name}\",\"DefaultData\":{{\"Files\":{defaultFiles},\"Manipulations\":{manipulations}}},\"Groups\":{groups}}}");
            }
            static IReadOnlyDictionary<string, IReadOnlyList<string>> Picked(string group, string option)
                => new Dictionary<string, IReadOnlyList<string>> { [group] = [option] };
            static ModActivation.EnabledMod Enabled(int priority, string name, IReadOnlyDictionary<string, IReadOnlyList<string>>? options = null)
                => new(priority, name, options ?? new Dictionary<string, IReadOnlyList<string>>());
            var warnings = new List<(Exception? Error, string Message)>();
            int Next(string mod, params ModActivation.EnabledMod[] enabled)
            {
                warnings.Clear();
                return ModActivation.NextPriorityIn(root, mod, enabled, (e, message) => warnings.Add((e, message)));
            }

            Mod("New Top", Files(Top));
            Mod("Top Mod", Files(Top));
            Mod("Legs Mod", Files(Legs));
            const string colours = "[{\"Name\":\"Colour\",\"Type\":\"Single\",\"DefaultSettings\":0,\"Options\":[{\"Name\":\"Red\",\"Files\":{}},{\"Name\":\"Blue\",\"Files\":{\"" + Top + "\":\"files/0.mdl\"}}]}]";
            Mod("Option Mod", "{}", colours);

            Require(Next("New Top", Enabled(5, "Top Mod"), Enabled(9, "Legs Mod")) == 6 && warnings.Count == 0,
                "a new mod goes one above the enabled mod serving its paths, not above one serving others");
            Require(Next("New Top", Enabled(5, "Top Mod"), Enabled(20, "Gone Mod")) == 6,
                "an enabled mod whose files can't be read is skipped");
            Require(Next("New Top", Enabled(5, "Top Mod"), Enabled(12, "Option Mod", Picked("Colour", "Red"))) == 6
                    && Next("New Top", Enabled(5, "Top Mod"), Enabled(12, "Option Mod", Picked("colour", "Blue"))) == 13
                    && Next("New Top", Enabled(5, "Top Mod"), Enabled(12, "Option Mod")) == 6,
                "an enabled mod serves a path only under the option picked for it (any case), or its group's default");

            Mod("New Meta", Files(Top), manipulations: "[{\"Type\":\"Imc\",\"Manipulation\":{}}]");
            Require(Next("New Meta", Enabled(5, "Top Mod"), Enabled(9, "Legs Mod")) == 10,
                "a new mod with meta manipulations goes above every enabled mod");
            Mod("New Option Meta", Files(Top),
                "[{\"Name\":\"Size\",\"Type\":\"Multi\",\"Options\":[{\"Name\":\"Small\",\"Files\":{},\"Manipulations\":[{\"Type\":\"Eqp\",\"Manipulation\":{}}]}]}]");
            Require(Next("New Option Meta", Enabled(5, "Top Mod"), Enabled(9, "Legs Mod")) == 10,
                "so does one with manipulations only in an option");

            Require(Next("Missing Mod", Enabled(5, "Top Mod"), Enabled(9, "Legs Mod")) == 10
                    && warnings.Count == 1 && warnings[0].Error != null,
                "a new mod that can't be read goes above every enabled mod, with a warning");

            Require(Next("New Top", Enabled(int.MaxValue, "Top Mod")) == int.MaxValue && warnings.Count == 1 && warnings[0].Error == null,
                "a tie at the highest priority is warned about");
            Require(Next("New Top", Enabled(int.MaxValue - 1, "Top Mod")) == int.MaxValue && warnings.Count == 0,
                "one below the highest is no tie");
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch (IOException) { }
        }
    }
}
