using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Services;

internal enum Severity { Info, Warning, Error }

/// <summary>
/// One problem with the current set-up, pointing at the object that has it, and the fix it offers when its remedy is clear.
/// <paramref name="Summary"/> is said once for every issue of an item that shares it (the same problem on each race model).
/// </summary>
internal readonly record struct PortIssue(Severity Severity, Target Target, string Message, PortFix? Fix = null, string? Summary = null);

/// <summary>A problem's one-click remedy: what the Fix button's tooltip says it does, and doing it.</summary>
internal sealed record PortFix(string Tip, Action Apply);

/// <summary>
/// Checks every item in Build mode's modpack for everything the build would otherwise only discover
/// part-way through: missing files, empty variant folders, shaders the build has no template for,
/// two materials writing the same .mtrl, and two items overwriting each other. Severities mirror what
/// the build does — something it would skip is a warning, something it would fail on is an error.
///
/// Pure over the session; the main window re-runs it when the session changes and on a
/// slow timer (files on disk can appear or vanish without an edit).
/// </summary>
internal static class PortValidator
{
    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase) { ".png", ".jpg", ".jpeg", ".dds", ".tga", ".tex" };

    public static List<PortIssue> Validate(PortSession session, GameDataService gameData, MaterialTemplates templates,
        ModelFileCache models, ImageFileCache images, bool penumbraAvailable)
    {
        var issues = new List<PortIssue>();
        if (session.IsBlank)
            return issues;

        if (!penumbraAvailable)
            issues.Add(new(Severity.Error, new Target(TargetKind.Build), "Penumbra isn't available, so the mod folder can't be found."));

        // Place and game path → the item that writes it first, to catch two items overwriting each
        // other's files. Like the build, a file in one option and the same path in another are apart.
        var writtenBy = new Dictionary<string, PortItem>(StringComparer.OrdinalIgnoreCase);
        var writtenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Only gear items of one set and slot in one place write rows for one variant, and only an effect among them makes
        // those rows differ: their rows are worked out as the build's.
        var rowsBy = new Dictionary<string, (PortItem Item, JObject Row)>(StringComparer.Ordinal);
        var shareRows = session.Items.Where(i => i.Animation == null && i.Subject is GearSubject)
            .GroupBy(i => (session.PlaceOf(i), ((GearSubject)i.Subject).Item.Slot, ((GearSubject)i.Subject).Item.ModelId))
            .Where(same => same.Count() > 1 && same.Any(i => i.Meta.Effect != null)).SelectMany(same => same).ToHashSet();
        foreach (var item in session.Items)
        {
            ValidateItem(session, item, gameData, templates, models, images, writtenBy, writtenPaths, issues);
            if (shareRows.Contains(item) && session.ItemRequest(item) is { } request)
                ValidateImcAcrossItems(item, request.Option, request.ImcRows, rowsBy, issues);
        }
        ValidateSharedTextures(session, writtenPaths, gameData.Exists, issues);
        ValidateExtras(session, writtenBy.Keys, issues);
        ValidatePlaces(session, issues);
        ValidateNames(session.Groups, issues);
        var looks = !session.Groups.Exists(g => g.Imc != null) ? []
            : session.Items.Where(i => i.Animation == null && (i.Materials.Count > 0 || i.Meta.Effect != null)).Select(session.ItemRequest).OfType<ItemBuildRequest>().ToList();
        ValidateImcGroups(session.Groups, session.PartsGroups(), looks, r => session.Find(r.Option) != null, issues, group =>
        {
            if (PortSession.ImcOf(group) is { } imc)
                session.SetImc(group, imc, group.Imc!.AllVariants, onlyAttributes: true);
        });

        issues.Sort((a, b) => b.Severity.CompareTo(a.Severity));
        return issues;
    }

    /// <summary>
    /// The loose files and swaps of every place: a file no longer there, and one at a path an item writes there
    /// (<paramref name="written"/>, see <see cref="WrittenKey"/>), which the build leaves out.
    /// </summary>
    internal static void ValidateExtras(PortSession session, IReadOnlyCollection<string> written, List<PortIssue> issues)
    {
        var taken = written.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var place in session.Groups.SelectMany(g => g.Options.Select(o => PackPlace.Of(g.Id, o.Id))).Prepend(PackPlace.Default))
        {
            var extras = session.ExtrasOf(place);
            var target = Target.ForPackOption(place);
            foreach (var file in extras.Files.Where(f => BuildPaths.Missing(f.Source)))
                issues.Add(new(Severity.Error, target, $"{session.Label(place)}: {Path.GetFileName(file.Source)} not found."));
            foreach (var path in extras.Files.Select(f => f.GamePath).Concat(extras.Swaps.Select(s => s.GamePath)).Where(p => taken.Contains(WrittenKey(place, p))))
                issues.Add(new(Severity.Warning, target, $"{session.Label(place)}: an item already writes {Path.GetFileName(path)}, so the one added here is left out."));
        }
    }

    /// <summary>
    /// Where things go in the mod: a place that names an option no longer there falls back to what it
    /// belongs to; a variant file its group has no option for (a full multi-select group) is left out.
    /// </summary>
    internal static void ValidatePlaces(PortSession session, List<PortIssue> issues)
    {
        const string Gone = "uses a missing option, so it goes with its item instead. Pick another place in the inspector.";
        const string ItemGone = "uses a missing option, so it goes into the default files instead. Pick another place in the inspector.";
        foreach (var group in session.Groups)
            if (group.Imc == null && session.Items.Count > 0 && group.Options.All(o => !session.HasContents(PackPlace.Of(group.Id, o.Id))))
                issues.Add(new(Severity.Info, Target.ForPackGroup(group.Id),
                    $"Group {group.Name}: nothing is assigned to any of its options, so it will be left out of the build."));
        foreach (var item in session.Items)
        {
            var who = item.Subject.DisplayName;
            if (!session.Exists(item.Meta.Option))
                issues.Add(new(Severity.Warning, new Target(TargetKind.Item, item.Key), $"{who} {ItemGone}"));
            for (int i = 0; i < item.Models.Count; i++)
            {
                var model = item.Models[i];
                var target = new Target(TargetKind.Model, item.Key, i);
                if (model.Option != null && !session.Exists(model.Option))
                    issues.Add(new(Severity.Warning, target, $"{who} / {model.RaceGender.DisplayName}: the model {Gone}"));
                if (model.UseVariants && !model.UseDummy && session.VariantGroupOf(model) is { } group
                    && session.VariantFiles(model) is var files && session.VariantKeysOf(model) is var keys)
                    foreach (var file in files.Where(f => PortSession.OptionFor(group, keys[f]) == null && !group.IsLeftOut(keys[f])))
                        issues.Add(new(Severity.Warning, target, $"{who} / {model.RaceGender.DisplayName}: {Path.GetFileName(file)} has no option in {group.Name} and will be left out."));
            }
            for (int m = 0; m < item.Materials.Count; m++)
            {
                var material = item.Materials[m];
                if (material.Option != null && !session.Exists(material.Option))
                    issues.Add(new(Severity.Warning, new Target(TargetKind.Material, item.Key, m), $"{who} / {material.Name}: the material {Gone}"));
                for (int t = 0; t < material.Textures.Count; t++)
                {
                    var tex = material.Textures[t];
                    var target = new Target(TargetKind.Texture, item.Key, m, t);
                    var what = $"{who} / {material.Name} / {TextureTypeInfo.DisplayName(tex.Type)}";
                    if (tex.Option != null && !session.Exists(tex.Option))
                        issues.Add(new(Severity.Warning, target, $"{what}: the texture {Gone}"));
                    if (tex.UseVariants && !tex.UseWhiteDummy && !tex.IsShared && session.VariantGroupOf(tex) is { } group
                        && session.VariantFiles(tex) is var files && session.VariantKeysOf(tex) is var keys)
                        foreach (var file in files.Where(f => PortSession.OptionFor(group, keys[f]) == null && !group.IsLeftOut(keys[f])))
                            issues.Add(new(Severity.Warning, target, $"{what}: {Path.GetFileName(file)} has no option in {group.Name} and will be left out."));
                }
            }
        }
    }

    /// <summary>Whether <paramref name="name"/>, trimmed, is one of <paramref name="others"/> in any case.</summary>
    internal static bool NameTaken(IEnumerable<string> others, string name)
        => others.Any(other => string.Equals(other.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Two groups, or two options of one group, with one name in any case: Penumbra keeps a mod's picks by name, so it
    /// can't tell them apart. Each repeat after the first is an error.
    /// </summary>
    internal static void ValidateNames(IReadOnlyList<PackGroup> groups, List<PortIssue> issues)
    {
        foreach (var same in groups.GroupBy(g => g.Name.Trim(), StringComparer.OrdinalIgnoreCase).Where(s => s.Count() > 1))
            foreach (var group in same.Skip(1))
                issues.Add(new(Severity.Error, Target.ForPackGroup(group.Id), $"Group {group.Name}: another group has this name. Rename one of them."));
        foreach (var group in groups.Where(g => g.HasChoices))
        {
            if (group.Choices.Count == 0)
                issues.Add(new(Severity.Warning, Target.ForPackGroup(group.Id), $"Group {group.Name}: add an option for players to pick."));
            foreach (var same in group.Choices.GroupBy(c => c.Name.Trim(), StringComparer.OrdinalIgnoreCase).Where(s => s.Count() > 1))
                issues.Add(new(Severity.Error, Target.ForPackGroup(group.Id), $"{group.Name} / {same.First().Name}: another option in this group has this name. Rename one of them."));
        }
        foreach (var group in groups.Where(g => !g.HasChoices))
            foreach (var same in group.Options.GroupBy(o => o.Name.Trim(), StringComparer.OrdinalIgnoreCase).Where(s => s.Count() > 1))
                foreach (var option in same.Skip(1))
                    issues.Add(new(Severity.Error, Target.ForPackOption(PackPlace.Of(group.Id, option.Id)),
                        $"{group.Name} / {option.Name}: another option in this group has this name. Rename one of them."));
    }

    /// <summary>
    /// IMC groups made by hand: one about nothing Penumbra reads is an error; an option that switches nothing, and a group an
    /// item's own Parts group (written above every other) or another IMC group for the same item works against, are pointed out.
    /// So is one that hides the material and effects <paramref name="items"/> set up (<see cref="ImcGroupLook"/>).
    /// </summary>
    /// <param name="partsOnly">Turns "Parts only" on for a group, as a fix.</param>
    internal static void ValidateImcGroups(IReadOnlyList<PackGroup> groups, IReadOnlyList<PartsGroupView> parts, IReadOnlyList<ItemBuildRequest> items,
        Func<ItemBuildRequest, bool> inOption, List<PortIssue> issues, Action<PackGroup> partsOnly)
    {
        var seen = new List<(PackGroup Group, string About, int Variant)>();
        foreach (var group in groups.Where(g => g.Imc != null))
        {
            var target = Target.ForPackGroup(group.Id);
            if (PortSession.ImcOf(group) is not { } imc || MetaEntryForm.Problem(imc) != null)
            {
                issues.Add(new(Severity.Error, target, $"Group {group.Name}: pick the item it is about."));
                continue;
            }
            foreach (var choice in group.Choices.Where(c => c.Parts == 0))
                issues.Add(new(Severity.Warning, target, $"{group.Name} / {choice.Name}: pick the parts it switches."));
            if (group.Choices.Count == 0)
                continue;   // left out of the build
            if (MetaEntryForm.ItemSlot(imc) is { } slot && MetaEntryForm.ItemSet(imc) is var set
                && parts.FirstOrDefault(p => p.Slot == slot && p.SetId == set && PartsGroupViews.Made(p)) is { } own)
                issues.Add(new(Severity.Warning, target, $"Group {group.Name}: {own.Name} already switches this item's parts and wins."));
            else if (ImcGroupLook.For(group.Imc!, items, inOption) is { Problem: not ImcLookProblem.None } look)
                issues.Add(look.Problem switch
                {
                    ImcLookProblem.InOption       => new(Severity.Warning, target, $"Group {group.Name}: {look.Item} is in an option, so its materials and effects may not show."),
                    ImcLookProblem.VariantsDiffer => new(Severity.Warning, target, $"Group {group.Name}: {look.Item}'s variants differ, so its materials and effects may not show."),
                    _                             => new(Severity.Warning, target, $"Group {group.Name}: its material and effects replace {look.Item}'s.",
                                                         new PortFix("Turn on Parts only.", () => partsOnly(group))),
                });
            var (about, variant) = (ImcGroupLook.About(imc), ImcGroupLook.Variant(imc));
            if (seen.FirstOrDefault(s => s.About == about && (s.Variant == variant || s.Group.Imc!.AllVariants || group.Imc!.AllVariants)).Group is { } same)
                issues.Add(new(Severity.Warning, target, $"Group {group.Name}: {same.Name} switches the same item's parts."));
            seen.Add((group, about, variant));
        }
    }

    private static void ValidateItem(PortSession session, PortItem item, GameDataService gameData, MaterialTemplates templates,
        ModelFileCache models, ImageFileCache images, Dictionary<string, PortItem> writtenBy, HashSet<string> writtenPaths, List<PortIssue> issues)
    {
        var subject = item.Subject;
        var itemTarget = new Target(TargetKind.Item, item.Key);

        if (item.Animation is { } animation)
        {
            ValidateAnimation(session, item, animation, session.AnimationPlan(item, animation), gameData, itemTarget, issues);
            ValidateAcrossItems(item, WrittenFiles(session, item, gameData), writtenBy, writtenPaths, issues);
            return;
        }

        // A feature port replaces a vanilla file; an id the game does not have replaces nothing.
        if (subject is FeatureSubject feature && !gameData.GetNativeRaces(subject).Contains(feature.Race))
            issues.Add(new(Severity.Error, itemTarget,
                $"The game has no {subject.DisplayName} — there is nothing for this item to replace."));

        bool hasModels = item.Models.Any(m => !string.IsNullOrWhiteSpace(m.SourcePath) || m.UseVariants || m.UseDummy) || subject.MultiRace && item.Models.Count > 0;
        if (!hasModels && item.Materials.Count == 0)
        {
            // An effect alone is a set-up: the game's own model with the effect's file and rows. So is metadata alone.
            if (!item.HasWork)
                issues.Add(new(Severity.Info, itemTarget, $"{subject.DisplayName}: nothing set up yet — add a {(subject.MaterialsOnly ? "" : "race model or a ")}material."));
            ValidateEffect(session, item, issues, gameData.VanillaFiles.Exists);
            ValidateAcrossItems(item, EffectFiles(session, item).ToList(), writtenBy, writtenPaths, issues);
            return;
        }

        if (subject is WeaponSubject weapon && item.Materials.Count > 0 && WeaponNaming.ImcOwnerId(weapon.Model.Id) != weapon.Model.Id)
            issues.Add(new(Severity.Info, itemTarget,
                $"{subject.DisplayName}: this off hand shares its main hand's variants, so the main hand also loads its materials from v0001."));

        if (subject is CreatureSubject { UsesImc: false } && item.Materials.Count > 0)
            issues.Add(new(Severity.Info, itemTarget,
                $"{subject.DisplayName}: Penumbra does not support variant entries for this model, so other colours will keep their own materials."));

        if (item.Models.Count == 0 && !subject.MaterialsOnly && subject.Kind != SubjectKind.Face)
            issues.Add(new(Severity.Warning, itemTarget,
                $"{subject.DisplayName}: no race models — the mod will only replace this {subject.KindLabel.ToLowerInvariant()}'s materials and textures."));

        ValidateModels(session, item, gameData, models, issues);
        ValidateVanillaModelsKept(item, gameData, issues);
        ValidateMeta(session, item, gameData, issues);
        ValidateMaterials(item, gameData, templates, images, issues);
        ValidateTextureChanges(session, item, issues);
        ValidateWrittenMaterials(item, session, gameData, issues);
        ValidateEffect(session, item, issues, gameData.VanillaFiles.Exists);
        ValidateAcrossItems(item, WrittenFiles(session, item, gameData), writtenBy, writtenPaths, issues);
    }

    /// <summary>
    /// The effect set up for a gear item. A file that is gone, on disk or (by <paramref name="inGame"/>) from the game, is an
    /// error: nothing of the effect is written.
    /// Why it has no number, or why its place can't take one, is a warning: the item's other parts still save.
    /// </summary>
    internal static void ValidateEffect(PortSession session, PortItem item, List<PortIssue> issues, Func<string, bool>? inGame = null)
    {
        if (item.Meta.Effect is not { } effect || session.EffectNumber(item) is not { } number)
            return;
        var target = new Target(TargetKind.Effect, item.Key);
        var who = $"{item.Subject.DisplayName} / Effect";
        if ((number.Problem ?? session.EffectRefusal(item)) is { } problem)
            issues.Add(new(Severity.Warning, target, $"{who}: {problem}"));
        foreach (var file in effect.Files.Values.Prepend(effect.File).Where(f => !string.IsNullOrWhiteSpace(f)))
            if (!File.Exists(file))
                issues.Add(new(Severity.Error, target, $"{who}: {Path.GetFileName(file)} not found."));
        if (string.IsNullOrWhiteSpace(effect.File) && effect.GamePath.Length > 0 && inGame?.Invoke(effect.GamePath) == false)
            issues.Add(new(Severity.Error, target, $"{who}: {Path.GetFileName(effect.GamePath)} is not in the game."));
    }

    /// <summary>
    /// The file an item's effect writes, where the item goes: under the set's effect number. A library effect's
    /// other files are left out: two items using one effect copy the same files to the same paths.
    /// </summary>
    private static IEnumerable<(string Place, string Path, Target Target)> EffectFiles(PortSession session, PortItem item)
    {
        if (item.Meta.Effect != null && session.EffectNumber(item) is { Problem: null } number)
            yield return (session.PlaceOf(item), number.GamePath, new Target(TargetKind.Effect, item.Key));
    }

    /// <summary>An animation item: something to write, and every file it names is the kind its row takes.</summary>
    private static void ValidateAnimation(PortSession session, PortItem item, AnimationSetup animation, IReadOnlyList<Animation.AnimationFilePlan> plans,
        GameDataService gameData, Target itemTarget, List<PortIssue> issues)
    {
        if (!animation.HasWork)
        {
            issues.Add(new(Severity.Warning, itemTarget, $"{item.Subject.DisplayName}: add a .pap or .tmb file to at least one animation."));
            return;
        }
        foreach (var missing in Animation.AnimationPathPlanner.MissingFromGame(plans, gameData.Exists).DistinctBy(p => p.GamePath))
            issues.Add(new(Severity.Warning, itemTarget,
                $"{item.Subject.DisplayName}: the game has no file at {missing.GamePath}, so it may not load this file."));
        foreach (var shared in plans.Where(p => p.AlsoServes.Count > 0).DistinctBy(p => p.GamePath))
            issues.Add(new(Severity.Info, itemTarget,
                $"{item.Subject.DisplayName}: {string.Join(", ", shared.AlsoServes.Select(r => $"c{r}"))} share this file with the ticked races, so they will change too."));
        foreach (var timeline in animation.Timelines)
        {
            CheckFiles($"{item.Subject.DisplayName} / {timeline.Label}", timeline.PapSource, timeline.TmbSource);
            foreach (var change in timeline.Changes.Where(c => session.Exists(c.Place)))
                CheckFiles($"{item.Subject.DisplayName} / {timeline.Label} in {session.Label(change.Place)}", change.PapSource, change.TmbSource);
        }

        void CheckFiles(string what, string papSource, string tmbSource)
        {
            if (!string.IsNullOrWhiteSpace(papSource) && Animation.AnimationFileCheck.Problem(papSource, tmb: false) is { } pap)
                issues.Add(new(Severity.Error, itemTarget, $"{what} .pap: {pap}"));
            if (!string.IsNullOrWhiteSpace(tmbSource) && Animation.AnimationFileCheck.Problem(tmbSource, tmb: true) is { } tmb)
                issues.Add(new(Severity.Error, itemTarget, $"{what} .tmb: {tmb}"));
        }
    }

    private static void ValidateModels(PortSession session, PortItem item, GameDataService gameData, ModelFileCache models, List<PortIssue> issues)
    {
        var subject = item.Subject;
        // Hair ported to a race that has no vanilla hair of this id: the game may never ask for it.
        var native = subject.Kind == SubjectKind.Hair ? gameData.GetNativeRaces(subject) : null;
        var itemPlace = session.PlaceOf(item);

        for (int i = 0; i < item.Models.Count; i++)
        {
            var model = item.Models[i];
            var target = new Target(TargetKind.Model, item.Key, i);
            // A copy in an option is named with its option, so it reads apart from the item's own model.
            var place = session.PlaceOf(item, model);
            var name = subject.HasRaces ? $"{subject.DisplayName} / {model.RaceGender.DisplayName}" : subject.DisplayName;
            var who = place == itemPlace ? name : $"{name} in {session.Label(place)}";
            // Said the same for every model, so the item's copies can be told once.
            PortIssue Issue(Severity severity, string rest) => new(severity, target, $"{who}: {rest}", Summary: $"{subject.DisplayName}: {rest}");

            if (native != null && !native.Contains(model.RaceGender))
                issues.Add(Issue(Severity.Warning,
                    $"no vanilla {subject.KindLabel.ToLowerInvariant()} {((FeatureSubject)subject).Id}, so the game may not load this model — check in game."));

            if (model.UseDummy)
            {
                if (item.Materials.Count == 0)
                    issues.Add(Issue(Severity.Error,
                        "set to generate a model, but the item has no materials (each material becomes a mesh part)."));
                else
                    issues.Add(Issue(Severity.Info,
                        $"the build will generate this model ({DummyModelBuilder.MaterialNames(subject, item.Materials, model.RaceGender).Count} empty mesh part(s)) — model it in Blender before release."));
            }
            else if (model.UseVariants)
                ValidateModelVariants(session, item, model, gameData, models, target, who, issues);
            else if (string.IsNullOrWhiteSpace(model.SourcePath) && !subject.MultiRace)
                issues.Add(Issue(subject.Kind == SubjectKind.Face && item.Materials.Count > 0 ? Severity.Info : Severity.Warning,
                    "no model file set — only materials and textures will be replaced."));
            else if (string.IsNullOrWhiteSpace(model.SourcePath))
                issues.Add(Issue(Severity.Warning, "no model file set — this race will be skipped."));
            else if (!File.Exists(model.SourcePath))
                issues.Add(Issue(Severity.Error, "model file not found."));
            else if (!model.SourcePath.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                issues.Add(Issue(Severity.Warning, "source is not a .mdl file."));
            else
            {
                if (model.IsVanillaDummy)
                    issues.Add(Issue(Severity.Info, "still using the empty dummy model — model it in Blender before release."));
                ValidateModelMaterials(session, item, model, model.SourcePath, -1, gameData, models, target, who, issues);
            }
        }
    }

    /// <summary>
    /// Whether a model file's mesh parts end up on this item's materials. A model made anywhere else
    /// references the material names it was exported with, so a part left on one of those loads
    /// whatever the game already has at that name — never a .mtrl this mod writes.
    /// </summary>
    private static void ValidateModelMaterials(PortSession session, PortItem item, RaceModelEntry model, string path,
        int variant, GameDataService gameData, ModelFileCache models, Target target, string who, List<PortIssue> issues)
    {
        var facts = models.Read(path);
        var file = Path.GetFileName(path);

        if (!facts.Ok)
        {
            issues.Add(new(Severity.Warning, target,
                $"{who}: \"{file}\" is not a readable model ({facts.Error}). It will be copied unchanged, so its materials cannot be assigned."));
            return;
        }

        var links = model.LinksOf(variant);
        var written = ModelMaterialLinks.WrittenNames(item.Subject, item.Materials,
            gameData.MaterialRaceFor(item.Subject, model.RaceGender));
        if (facts.Materials.Count == 0)
            return;

        var kept = new List<string>();
        var keptNames = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var gone = new List<string>();
        for (int slot = 0; slot < facts.Materials.Count; slot++)
        {
            var referenced = facts.Materials[slot];
            var stored = ModelMaterialLinks.Stored(links, slot);
            if (stored == ModelMaterialLinks.Shared)
            {
                // Set to another item's material: the build writes a copy of it, if that material is still in the pack.
                if (model.SharedLink(variant, slot) is not { } shared || session.FindShared(item, shared.Item, shared.Material) == null)
                    gone.Add($"{slot} ({referenced.TrimStart('/')})");
                continue;
            }
            if (written.Count == 0)
                continue;
            if (ModelMaterialLinks.LeftOnPurpose(stored, referenced))
                continue;   // picked Keep, a shared body material (bibo, piercings) or the wearer's skin: not this item's to assign

            if (ModelMaterialLinks.Resolve(stored, slot, facts.Materials, written) < 0
                && ModelMaterialLinks.IndexOfName(written, referenced) < 0)
            {
                kept.Add($"{slot} ({referenced.TrimStart('/')})");
                keptNames.Add(referenced.TrimStart('/'));
            }
        }

        var name = item.Subject.DisplayName;
        if (kept.Count > 0)
            issues.Add(new(Severity.Warning, target,
                $"{who}: mesh(es) {string.Join(", ", kept)} of \"{file}\" use a material this mod doesn't write, " +
                "so the game loads its own. Assign one of this item's materials.",
                Summary: $"{name}: meshes on {string.Join(", ", keptNames)} use a material this mod doesn't write, " +
                         "so the game loads its own. Assign one of this item's materials."));
        if (gone.Count > 0)
            issues.Add(new(Severity.Warning, target,
                $"{who}: mesh(es) {string.Join(", ", gone)} of \"{file}\" use a material from another item that " +
                "is no longer in the pack. Pick a new material for them.",
                Summary: $"{name}: some meshes use a material from another item that is no longer in the pack. Pick a new material for them."));
    }

    /// <summary>The metadata overrides: EST skeletons per race. EQP and EST entries are meant to differ
    /// from the game's own — that is what setting one does — so a changed entry is not itself
    /// flagged here; only ones that would not actually work are.</summary>
    private static void ValidateMeta(PortSession session, PortItem item, GameDataService gameData, List<PortIssue> issues)
        => ValidateMeta(session, item, gameData.VanillaHairSkeleton, gameData.HasHairSkeleton, issues);

    /// <summary>
    /// As above, with the game's hair skeletons read through <paramref name="vanillaSkeleton"/> and <paramref name="hasSkeleton"/>.
    /// Each model is checked against the skeleton of its own place; a copy in an option loading what its race's model
    /// loads adds nothing.
    /// </summary>
    internal static void ValidateMeta(PortSession session, PortItem item, Func<RaceGender, ushort, ushort?> vanillaSkeleton,
        Func<RaceGender, ushort, bool> hasSkeleton, List<PortIssue> issues)
    {
        if (item.Subject is not FeatureSubject { Kind: SubjectKind.Hair } hair)
            return;

        var itemPlace = session.PlaceOf(item);
        var checkedRaces = new HashSet<(RaceGender Race, ushort? Skeleton)>();
        for (int i = 0; i < item.Models.Count; i++)
        {
            var race = item.Models[i].RaceGender;
            var modelTarget = new Target(TargetKind.Model, item.Key, i);
            var place = session.PlaceOf(item, item.Models[i]);
            var vanilla = vanillaSkeleton(race, hair.Id);
            var skeleton = PortSession.EffectiveHairSkeleton(item, race, place == itemPlace ? null : place, itemPlace, vanillaSkeleton, hasSkeleton);
            if (!checkedRaces.Add((race, skeleton)))
                continue;
            var who = place == itemPlace ? race.DisplayName : $"{race.DisplayName} in {session.Label(place)}";

            if (skeleton is { } id && !hasSkeleton(race, id) && !item.Meta.ShipsHairSkeleton(race, id))
                issues.Add(new(Severity.Warning, modelTarget,
                    $"{who}: skeleton h{id:D4} does not exist for this race. Pick an available skeleton, or leave it unset."));
            else if (skeleton == null)
                issues.Add(new(Severity.Info, modelTarget,
                    $"{who}: no skeleton entry for {hair.KindLabel.ToLowerInvariant()} {hair.Id}, so the game uses its default. Set " +
                    "one under Metadata if this model has its own bones."));
            else if (vanilla != skeleton)
                issues.Add(new(Severity.Info, modelTarget,
                    $"{who}: the mod sets skeleton h{skeleton:D4} for this {hair.KindLabel.ToLowerInvariant()}" +
                    (vanilla == null ? " — the game has no entry of its own." : $", where the game uses h{vanilla:D4}.")));
        }
    }

    /// <summary>
    /// Each texture change (see <see cref="TextureSlot.Changes"/>): an error when its file is missing, as the build would fail it,
    /// and a warning when its slot no longer writes a file of its own (shared, the dyeable diffuse, or made from it), so the
    /// option's file is left out.
    /// </summary>
    internal static void ValidateTextureChanges(PortSession session, PortItem item, List<PortIssue> issues)
    {
        for (int m = 0; m < item.Materials.Count; m++)
        {
            var mat = item.Materials[m];
            for (int t = 0; t < mat.Textures.Count; t++)
            {
                var tex = mat.Textures[t];
                var target = new Target(TargetKind.Texture, item.Key, m, t);
                var who = $"{mat.Name} / {TextureTypeInfo.DisplayName(tex.Type)}";
                bool unused = !WritesTexture(mat, tex) || DyeableSetup.MakesIndex(mat, tex) || DyeableSetup.ShadesMask(mat, tex)
                              || tex.UseVariants && !tex.UseWhiteDummy;   // its files are its group's options'
                foreach (var change in tex.Changes.Where(c => session.Exists(c.Place)))
                {
                    if (unused)
                    {
                        var place = change.Place;
                        issues.Add(new(Severity.Warning, target, $"{who}: {session.Label(place)}'s own file for this texture isn't used.",
                            new PortFix($"Remove {session.Label(place)}'s file for it.", () => session.UseUnderneath(target, place))));
                    }
                    else if (string.IsNullOrWhiteSpace(change.SourcePath) || !File.Exists(change.SourcePath))
                        issues.Add(new(Severity.Error, target, $"{who} in {session.Label(change.Place)}: file not found."));
                }
            }
        }
    }

    private static void ValidateModelVariants(PortSession session, PortItem item, RaceModelEntry model, GameDataService gameData,
        ModelFileCache models, Target target, string who, List<PortIssue> issues)
    {
        if (model.VariantPaths.Count == 0)
        {
            issues.Add(new(Severity.Warning, target, $"{who}: no variant files set — this race will be skipped.",
                Summary: $"{item.Subject.DisplayName}: no variant files set — this race will be skipped."));
            return;
        }

        for (int i = 0; i < model.VariantPaths.Count; i++)
        {
            var path = model.VariantPaths[i];
            if (!File.Exists(path))
                issues.Add(new(Severity.Error, target, $"{who}: variant file not found ({path})."));
            else if (!path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
                issues.Add(new(Severity.Warning, target, $"{who}: variant \"{Path.GetFileName(path)}\" is not a .mdl file."));
            else
                ValidateModelMaterials(session, item, model, path, i, gameData, models, target, who, issues);
        }
    }

    private static void ValidateMaterials(PortItem item, GameDataService gameData, MaterialTemplates templates,
        ImageFileCache images, List<PortIssue> issues)
    {
        var subject = item.Subject;
        var typed = new HashSet<string>(StringComparer.Ordinal);
        for (int m = 0; m < item.Materials.Count; m++)
        {
            var mat = item.Materials[m];
            var target = new Target(TargetKind.Material, item.Key, m);
            var who = string.IsNullOrWhiteSpace(mat.Name) ? $"Material {m + 1}" : mat.Name;

            if (string.IsNullOrWhiteSpace(mat.Name))
                issues.Add(new(Severity.Error, target, $"{who}: enter a material name so it has a file name."));
            else if (!mat.Name.StartsWith("mt_", StringComparison.Ordinal))
                issues.Add(new(Severity.Warning, target, $"{who}: game material names start with \"mt_\" — the model's material slots must match this name exactly."));

            // A typed texture path is what the other mod's material reads.
            for (int t = 0; t < mat.Textures.Count; t++)
            {
                var slot = mat.Textures[t];
                if (!WritesTexture(mat, slot) || slot.GamePath.Length == 0)
                    continue;
                var path = MaterialCopy.WrittenPath(subject, mat, slot);
                var slotTarget = new Target(TargetKind.Texture, item.Key, m, t);
                var slotWho = $"{who} / {TextureTypeInfo.DisplayName(slot.Type)}";
                if (!IsTexturePath(path))
                    issues.Add(new(Severity.Error, slotTarget, $"{slotWho}: the game path must end in .tex, like chara/folder/name.tex."));
                else if (!typed.Add($"{mat.Option}|{slot.Option}|{path}"))
                    issues.Add(new(Severity.Error, slotTarget, $"{slotWho}: another texture has this game path."));
            }

            bool fromFile = mat.SourcePath.Length > 0;
            if (fromFile && templates.Resolve(item, mat) == null)
                issues.Add(new(Severity.Error, target, $"{who}: {Path.GetFileName(mat.SourcePath)} is missing or can't be read. Pick the file again."));

            if (mat.Textures.Count == 0 && !fromFile && !mat.Provided)
                issues.Add(new(Severity.Warning, target, $"{who}: has no textures yet — add texture slots or apply a preset."));

            var configuredTypes = mat.Textures.Select(t => t.Type).ToHashSet();
            if (!fromFile && !mat.Provided && MaterialPresetLibrary.FindPresetPath(mat.ShaderType, configuredTypes) == null)
            {
                var what = subject.KindLabel.ToLowerInvariant();
                issues.Add(gameData.HasVanillaMaterial(subject)
                    ? new(Severity.Info, target,
                        $"{who}: no bundled {ShaderInfo.DisplayName(mat.ShaderType)} preset, so the {what}'s vanilla material will be cloned instead.")
                    : new(Severity.Error, target,
                        $"{who}: no bundled {ShaderInfo.DisplayName(mat.ShaderType)} preset, and this {what} has no vanilla material to clone."));
            }

            // What building will do with the template: textures it cannot take are written but never read.
            var plan = mat.Provided || MaterialFile.CopiedAsIs(mat) ? null : templates.Plan(item, mat);
            if (plan != null)
            {
                foreach (var entry in plan.Textures.Where(e => e.Wiring == TextureWiring.NotWired))
                {
                    int t = mat.Textures.FindIndex(x => x.Type == entry.Type);
                    issues.Add(new(Severity.Warning, t >= 0 ? new Target(TargetKind.Texture, item.Key, m, t) : target,
                        $"{who} / {TextureTypeInfo.DisplayName(entry.Type)}: cannot be linked to the material ({entry.Reason}) — it will be written, but the material will not use it."));
                }
            }

            var supported = ShaderInfo.SupportedTextures(mat.ShaderType);
            foreach (var type in configuredTypes.Where(t => !fromFile && !mat.Provided && !supported.Contains(t)))
            {
                if (plan != null && plan.NotWired.Contains(type)) continue;
                int t = mat.Textures.FindIndex(x => x.Type == type);
                issues.Add(new(Severity.Info, t >= 0 ? new Target(TargetKind.Texture, item.Key, m, t) : target,
                    $"{who} / {TextureTypeInfo.DisplayName(type)}: not a texture {ShaderInfo.DisplayName(mat.ShaderType)} normally uses" +
                    (type == TextureType.Specular && mat.ShaderType != ShaderType.CharacterLegacy ? " (since 7.0 the mask usually carries specular)" : "") +
                    " — it will be added to the material, but the shader may ignore it."));
            }

            foreach (var dup in mat.Textures.GroupBy(t => t.Type).Where(g => g.Count() > 1))
                issues.Add(new(Severity.Warning, target, $"{who}: more than one {TextureTypeInfo.DisplayName(dup.Key)} texture — only the last one will be used."));

            foreach (var dup in mat.Textures.GroupBy(t => t.Postfix, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
                issues.Add(new(Severity.Error, target, $"{who}: multiple textures use the postfix \"{dup.Key}\", so they will overwrite each other."));

            for (int t = 0; t < mat.Textures.Count; t++)
            {
                var texTarget = new Target(TargetKind.Texture, item.Key, m, t);
                var texWho = $"{who} / {TextureTypeInfo.DisplayName(mat.Textures[t].Type)}";
                if (UsesMatcapLibrary(mat, mat.Textures[t]))
                    issues.Add(new(Severity.Info, texTarget, $"{texWho}: {MatcapLibraryNote}"));
                else if (ReferenceEquals(mat.Textures[t], DyeableSetup.DiffuseOf(mat)) && !File.Exists(mat.Textures[t].SourcePath))
                    issues.Add(new(Severity.Error, texTarget, $"{texWho}: dyeable diffuse not found."));
                else if (KeepsGameTexture(mat, mat.Textures[t]))
                    issues.Add(new(Severity.Info, texTarget, $"{texWho}: no file, so the game's texture stays."));
                else
                    ValidateTexture(mat.Textures[t], images, texTarget, texWho, issues);
                if (ReferenceEquals(mat.Textures[t], DyeableSetup.DiffuseOf(mat)))
                    ValidateDyeableMasks(mat.Textures[t], texTarget, texWho, issues);
            }
        }
    }

    /// <summary>Whether a typed path can name a texture in a mod.</summary>
    internal static bool IsTexturePath(string path)
        => path.EndsWith(".tex", StringComparison.OrdinalIgnoreCase) && Project.PathNormalizer.LooksLikeGamePath(path)
           && Project.PathNormalizer.HasStorableSegments(path);

    /// <summary>An error for each region mask of a dyeable diffuse whose file is missing.</summary>
    internal static void ValidateDyeableMasks(TextureSlot diffuse, Target target, string who, List<PortIssue> issues)
    {
        foreach (var mask in diffuse.DyeableMasks.Where(m => !File.Exists(m.Path)))
            issues.Add(new(Severity.Error, target, $"{who}: dyeable mask not found ({Path.GetFileName(mask.Path)})."));
    }

    /// <summary>
    /// An empty matcap slot is not a missing texture: the Matcap preset then keeps its placeholder,
    /// which reads the MatCap Library mod's shared texture.
    /// </summary>
    internal static bool UsesMatcapLibrary(MaterialSetup mat, TextureSlot tex)
        => mat.ShaderType == ShaderType.CharacterReflection && tex.Type == TextureType.Reflection
           && !tex.UseWhiteDummy && !tex.IsShared && !tex.UseVariants && string.IsNullOrWhiteSpace(tex.SourcePath);

    /// <summary>
    /// An empty slot of a skin made from the game's material isn't missing either, once another slot has a texture
    /// (a material without any isn't written).
    /// </summary>
    internal static bool KeepsGameTexture(MaterialSetup mat, TextureSlot tex)
        => mat.GameTemplate != null && !Filled(tex) && mat.Textures.Exists(Filled);

    /// <summary>Whether a slot has a texture: a file, variants, a placeholder, a mask to make or another material's.</summary>
    internal static bool Filled(TextureSlot slot)
        => slot.UseWhiteDummy || slot.IsShared || slot.UseVariants || slot.UseMadeMask || !string.IsNullOrWhiteSpace(slot.SourcePath);

    internal const string MatcapLibraryNote =
        "no matcap image, so players need the MatCap Library mod (slot A). Pick an image to ship your own.";

    private static void ValidateTexture(TextureSlot tex, ImageFileCache images, Target target, string who, List<PortIssue> issues)
    {
        if (tex.UseWhiteDummy || tex.IsShared)
            return;   // a shared texture writes nothing itself; see ValidateSharedTextures

        if (tex.UseVariants)
        {
            if (tex.VariantPaths.Count > 0)
            {
                var missing = tex.VariantPaths.Where(p => !File.Exists(p)).Select(Path.GetFileName).ToList();
                if (missing.Count > 0)
                    issues.Add(new(Severity.Error, target, $"{who}: variant file(s) not found: {string.Join(", ", missing)}."));
                else
                    ValidateVariantSizes(tex, images, target, who, issues);
                return;
            }

            if (string.IsNullOrWhiteSpace(tex.SourcePath))
                issues.Add(new(Severity.Error, target, $"{who}: no variant files set — add or drop at least two images."));
            else if (!Directory.Exists(tex.SourcePath))
                issues.Add(new(Severity.Error, target, $"{who}: variant folder not found."));
            else if (TextureSources.VariantImages(tex).Count == 0)
                issues.Add(new(Severity.Error, target, $"{who}: variant folder has no images."));
            else
                ValidateVariantSizes(tex, images, target, who, issues);
            return;
        }

        if (tex.UseMadeMask && tex.Type == TextureType.Mask)
        {
            var maps = GameMask.Maps(tex);
            if (maps.Count == 0)
                issues.Add(new(Severity.Error, target, $"{who}: no maps set to make the mask from — pick one, or switch the source back to File."));
            foreach (var (role, path) in maps.Where(m => !File.Exists(m.Path)))
                issues.Add(new(Severity.Error, target, $"{who}: {role} map not found ({Path.GetFileName(path)})."));
            return;
        }

        if (string.IsNullOrWhiteSpace(tex.SourcePath))
            issues.Add(new(Severity.Warning, target, $"{who}: no source file — this texture will be skipped."));
        else if (!File.Exists(tex.SourcePath))
            issues.Add(new(Severity.Error, target, $"{who}: source file not found."));
        else if (!ImageExtensions.Contains(Path.GetExtension(tex.SourcePath)))
            issues.Add(new(Severity.Error, target, $"{who}: unsupported file type (use png, jpeg, tga, dds or .tex)."));
        else
            ValidateTextureSize(tex, images.Read(tex.SourcePath), target, who, issues);

        if (tex.UseDiffuseNormal && OpacityProblem(tex, images) is { } problem)
            issues.Add(new(Severity.Error, target, $"{who}: {problem}"));
        if (!tex.UseAlphaOverlay || tex.UseDiffuseNormal)
            return;
        if (string.IsNullOrWhiteSpace(tex.AlphaSourcePath))
            issues.Add(new(Severity.Error, target, $"{who}: no alpha map set — pick one, or switch the source back to File."));
        else if (!File.Exists(tex.AlphaSourcePath))
            issues.Add(new(Severity.Error, target, $"{who}: alpha map not found."));
        else if (!ImageExtensions.Contains(Path.GetExtension(tex.AlphaSourcePath)))
            issues.Add(new(Severity.Error, target, $"{who}: alpha map has an unsupported file type (use png, jpeg, tga, dds or .tex)."));
    }

    /// <summary>What is wrong with the alpha map of a normal made from a diffuse, null for nothing or none. A flat one is made at the map's size.</summary>
    internal static string? OpacityProblem(TextureSlot tex, ImageFileCache images)
        => string.IsNullOrWhiteSpace(tex.AlphaSourcePath) ? null
         : !File.Exists(tex.AlphaSourcePath) ? $"alpha map not found ({Path.GetFileName(tex.AlphaSourcePath)})."
         : !ImageExtensions.Contains(Path.GetExtension(tex.AlphaSourcePath)) ? "alpha map has an unsupported file type (use png, jpeg, tga, dds or .tex)."
         : tex.DiffuseNormalStrength == 0 && images.Read(tex.AlphaSourcePath) is { Ok: true } facts && TextureSources.SizeProblem(facts) is { Length: > 0 } size ? $"alpha map: {size}"
         : null;

    /// <summary>Each variant image whose size the game can't take, by name.</summary>
    private static void ValidateVariantSizes(TextureSlot tex, ImageFileCache images, Target target, string who, List<PortIssue> issues)
    {
        foreach (var image in TextureSources.VariantImages(tex))
            if (TextureSources.SizeProblem(images.Read(image)) is { Length: > 0 } size)
                issues.Add(new(Severity.Error, target, $"{who} / {Path.GetFileName(image)}: {size}"));
    }

    /// <summary>
    /// The size rule every texture follows (<see cref="TextureSources.SizeProblem"/>), then what a
    /// source image costs, which is the one thing about a texture that is easy to get wrong
    /// without noticing: an uncompressed 4096×4096 texture is 64 MiB the game carries around, and
    /// compressing that one with BC7 takes the better part of a minute the first time it is built.
    /// </summary>
    private static void ValidateTextureSize(TextureSlot tex, ImageFacts facts, Target target, string who, List<PortIssue> issues)
    {
        if (!facts.Ok)
            return;

        if (TextureSources.SizeProblem(facts) is { Length: > 0 } size)
            issues.Add(new(Severity.Error, target, $"{who}: {size}"));
        else if (tex.Compression == TextureCompression.None && facts.Pixels >= 1024 * 1024)
            issues.Add(new(Severity.Warning, target,
                $"{who}: {facts.Size} uncompressed uses {ImageFacts.Mib(facts.UncompressedBytes)} of memory in game. Compression cuts that to a quarter."));
        else if (tex.Compression == TextureCompression.Bc7 && facts.Pixels >= 4096 * 2048)
            issues.Add(new(Severity.Info, target,
                $"{who}: {facts.Size} takes about a minute to compress with BC7 the first time. BC3 is much faster."));
    }

    /// <summary>
    /// Gear races that keep their own vanilla model although they would otherwise fall back to a
    /// model this port writes (Miqo'te female next to a Midlander female model): they never see it.
    /// </summary>
    private static void ValidateVanillaModelsKept(PortItem item, GameDataService gameData, List<PortIssue> issues)
    {
        if (item.Subject is not GearSubject || item.Models.Count == 0)
            return;

        var native = gameData.GetNativeRaces(item.Subject);
        var kept = native
            .Where(rg => VanillaModels.CanTurnOff(item, rg) && !VanillaModels.IsOff(item, rg))
            .Where(rg => item.Models.Exists(m => m.RaceGender == VanillaModels.FallbackRace(item, rg, native)))
            .OrderBy(rg => rg.RaceCode, StringComparer.Ordinal)
            .ToList();
        if (kept.Count == 0)
            return;

        issues.Add(new(Severity.Info, new Target(TargetKind.Item, item.Key),
            $"{item.Subject.DisplayName}: {string.Join(", ", kept.Select(rg => rg.DisplayName))} keep{(kept.Count == 1 ? "s" : "")} " +
            "a vanilla model of their own, so your model does not show on them. Untick them under the item's races to switch it off."));
    }

    /// <summary>The .mtrl files an item writes: one per material, and per race copy for hair.</summary>
    private static void ValidateWrittenMaterials(PortItem item, PortSession session, GameDataService gameData, List<PortIssue> issues)
    {
        var subject = item.Subject;
        var races = gameData.MaterialRaces(subject, item.Models);
        var byPath = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int m = 0; m < item.Materials.Count; m++)
        {
            var name = item.Materials[m].Name;
            if (string.IsNullOrWhiteSpace(name) || item.Materials[m].Provided)
                continue;   // reported by ValidateMaterials
            var target = new Target(TargetKind.Material, item.Key, m);
            var place = session.PlaceOf(item, item.Materials[m]);

            // Each race copy of each material must land on its own file (in the option it goes into).
            foreach (var race in races)
            {
                var path = WrittenKey(place, subject.MaterialGamePath(subject.MaterialNameFor(name, race), race));
                if (byPath.TryGetValue(path, out var first) && first != m)
                {
                    issues.Add(new(Severity.Error, target,
                        $"{name} writes the same .mtrl as material {first + 1} ({item.Materials[first].Name}) — one will overwrite the other."));
                    break;
                }
                byPath[path] = m;
            }
        }
    }

    /// <summary>
    /// The files an item writes, each with the place it goes into, as the build places them: a
    /// model, material or texture into its own place (else the item's), a slot of variants into
    /// its variant group, and a texture change into its option. Materials go under the races the build writes them for (the shared race of
    /// a feature, see <see cref="GameDataService.MaterialRaces"/>).
    /// </summary>
    private static List<(string Place, string Path, Target Target)> WrittenFiles(PortSession session, PortItem item, GameDataService gameData)
    {
        var subject = item.Subject;
        var files = new List<(string Place, string Path, Target Target)>();

        if (item.Animation is { } animation)
        {
            foreach (var plan in session.AnimationPlan(item, animation))
                files.Add((plan.Place ?? session.PlaceOf(item), plan.GamePath, new Target(TargetKind.Item, item.Key)));
            return files;
        }

        for (int i = 0; i < item.Models.Count; i++)
        {
            var model = item.Models[i];
            var place = model.UseVariants && !model.UseDummy ? VariantPlace(session.VariantGroupOf(model), item) : session.PlaceOf(item, model);
            files.Add((place, subject.ModelGamePath(model.RaceGender), new Target(TargetKind.Model, item.Key, i)));
        }

        var races = gameData.MaterialRaces(subject, item.Models);
        for (int m = 0; m < item.Materials.Count; m++)
        {
            var mat = item.Materials[m];
            if (string.IsNullOrWhiteSpace(mat.Name)) continue;
            var materialPlace = session.PlaceOf(item, mat);
            foreach (var race in mat.Provided ? [] : races)
                files.Add((materialPlace, subject.MaterialGamePath(subject.MaterialNameFor(mat.Name, race), race), new Target(TargetKind.Material, item.Key, m)));
            for (int t = 0; t < mat.Textures.Count; t++)
            {
                var tex = mat.Textures[t];
                if (!WritesTexture(mat, tex)) continue;
                var place = tex.UseVariants && !tex.UseWhiteDummy ? VariantPlace(session.VariantGroupOf(tex), item) : session.PlaceOf(item, mat, tex);
                var texturePath = MaterialCopy.WrittenPath(subject, mat, tex);
                files.Add((place, texturePath, new Target(TargetKind.Texture, item.Key, m, t)));
                // Each option changing the texture writes its own file at the same path.
                bool madeFromDyeable = DyeableSetup.MakesIndex(mat, tex) || DyeableSetup.ShadesMask(mat, tex);
                bool variants = tex.UseVariants && !tex.UseWhiteDummy;
                foreach (var change in tex.Changes.Where(c => !madeFromDyeable && !variants && session.Exists(c.Place) && c.Place != place))
                    files.Add((change.Place, texturePath, new Target(TargetKind.Texture, item.Key, m, t)));
            }
        }
        files.AddRange(EffectFiles(session, item));
        return files;
    }

    /// <summary>
    /// Whether the build writes a file for this slot: not one that points at another material's file, nor the diffuse a
    /// material is made dyeable from.
    /// </summary>
    internal static bool WritesTexture(MaterialSetup mat, TextureSlot tex) => !tex.IsShared && !ReferenceEquals(tex, DyeableSetup.DiffuseOf(mat));

    /// <summary>Variant files go into the options of their group: two slots filling one group share those options.</summary>
    private static string VariantPlace(PackGroup? group, PortItem item)
        => group != null ? $"variants:{group.Id}" : $"variants:item:{item.Key}";

    /// <summary>A file's key: its place and its game path, the way the build tells files apart.</summary>
    internal static string WrittenKey(string place, string gamePath) => $"{place}|{gamePath}";

    /// <summary>Two items in the pack writing the same file into the same place (e.g. two gear items sharing a model id) overwrite each other.</summary>
    internal static void ValidateAcrossItems(PortItem item, IReadOnlyList<(string Place, string Path, Target Target)> files,
        Dictionary<string, PortItem> writtenBy, HashSet<string> writtenPaths, List<PortIssue> issues)
    {
        var subject = item.Subject;
        var reported = new HashSet<Target>();
        foreach (var (place, path, target) in files)
        {
            writtenPaths.Add(path);
            var key = WrittenKey(place, path);
            if (writtenBy.TryGetValue(key, out var owner))
            {
                if (owner != item && reported.Add(target))
                    issues.Add(new(Severity.Error, target,
                        $"{subject.DisplayName} and {owner.Subject.DisplayName} both write {path} — one will overwrite the other."));
                continue;
            }
            writtenBy[key] = item;
        }
    }

    /// <summary>
    /// Two items in the pack writing different IMC rows for one variant into the same place (two items of one set and slot,
    /// one with an effect): Penumbra keeps the first row it reads, so the other item's is lost. Rows that agree are fine.
    /// <paramref name="writtenBy"/> holds the first row of each place and identity, and the item that writes it.
    /// </summary>
    internal static void ValidateImcAcrossItems(PortItem item, string place, IReadOnlyList<ModImcOverride> rows,
        Dictionary<string, (PortItem Item, JObject Row)> writtenBy, List<PortIssue> issues)
    {
        foreach (var json in ModMetaWriter.ManipulationJsons([], rows, [], []))
        {
            var row = JObject.Parse(json);
            var key = $"{place}|{Project.PenumbraModMeta.IdentityOf(row)}";
            if (!writtenBy.TryGetValue(key, out var first))
            {
                writtenBy[key] = (item, row);
                continue;
            }
            if (first.Item == item || JToken.DeepEquals(first.Row, row))
                continue;
            issues.Add(new(Severity.Error, new Target(TargetKind.Item, item.Key),
                $"{item.Subject.DisplayName} and {first.Item.Subject.DisplayName} write different variant rows for {ModelName(item.Subject)}. Only one will apply."));
            return;
        }
    }

    /// <summary>The file name of a subject's model, as its IMC rows go with it.</summary>
    private static string ModelName(PortSubject subject) => Path.GetFileName(subject.ModelGamePath(RaceInfo.BaseFor(PlayerGender.Male)));

    /// <summary>Counts the lines (see <see cref="Lines"/>) of a severity whose target lives on a stage.</summary>
    public static int Count(IReadOnlyList<PortIssue> issues, StageId stage, Severity severity)
        => Lines(issues.Where(i => i.Target.Stage == stage && i.Severity == severity)).Count;

    /// <summary>Counts the lines of a severity, as the issue list shows them.</summary>
    public static int Count(IEnumerable<PortIssue> issues, Severity severity)
        => Lines(issues.Where(i => i.Severity == severity)).Count;

    /// <summary>
    /// The issues as lines to show, in order: issues of one severity sharing a summary (or, without one, a message) are said
    /// once, with how many models have it. An issue with a fix stays its own line, so its Fix button stays.
    /// </summary>
    public static List<(PortIssue First, string Text, int Count)> Lines(IEnumerable<PortIssue> issues)
    {
        var groups = new List<List<PortIssue>>();
        var at = new Dictionary<(Severity, string), int>();
        foreach (var issue in issues)
        {
            var key = (issue.Severity, issue.Summary ?? issue.Message);
            if (issue.Fix == null && at.TryGetValue(key, out var index))
            {
                groups[index].Add(issue);
                continue;
            }
            if (issue.Fix == null)
                at[key] = groups.Count;
            groups.Add([issue]);
        }
        return groups.Select(g => (g[0], TextOf(g), g.Count)).ToList();
    }

    /// <summary>A line's text: the issue's own message when it is alone, else its summary with how many models have it.</summary>
    private static string TextOf(List<PortIssue> group)
    {
        var first = group[0];
        if (group.Count == 1 || first.Summary is not { } summary)
            return first.Message;
        // A model's variant files each say it on the same model.
        int models = group.Select(i => i.Target).Distinct().Count();
        return models > 1 ? $"{summary} ({models} models)" : summary;
    }

    /// <summary>The lines of <paramref name="issues"/> as one tooltip, at most <paramref name="max"/> of them.</summary>
    public static string Describe(IEnumerable<PortIssue> issues, int max = 12)
    {
        var lines = Lines(issues);
        var text = string.Join("\n", lines.Take(max).Select(l => l.Text));
        return lines.Count > max ? $"{text}\nAnd {lines.Count - max} more." : text;
    }

    /// <summary>
    /// A shared texture only points at a game path; something in the pack must still write it,
    /// or the material falls back to whatever the game has there (usually nothing). A copy of a dyeable material drops
    /// its diffuse, which the original never writes (see <see cref="DyeableSetup.TakePasted"/>). One of the game's
    /// textures is there without the pack.
    /// </summary>
    internal static void ValidateSharedTextures(PortSession session, HashSet<string> writtenPaths, Func<string, bool> gameHas, List<PortIssue> issues)
    {
        var dyeableDiffuses = DyeableSetup.DiffusePaths(session.Items);
        foreach (var item in session.Items)
        {
            for (int m = 0; m < item.Materials.Count; m++)
            {
                var mat = item.Materials[m];
                bool dropsDiffuse = DyeableSetup.PastedFrom(mat, dyeableDiffuses) != null;
                for (int t = 0; t < mat.Textures.Count; t++)
                {
                    var tex = mat.Textures[t];
                    if (!tex.IsShared || writtenPaths.Contains(tex.SharedGamePath) || dropsDiffuse && tex.Type == TextureType.Diffuse) continue;
                    // The game's own texture, or the MatCap Library's.
                    if (tex.SharedFrom == null && (MaterialPatcher.IsMatcapLibraryTexture(tex.SharedGamePath) || gameHas(tex.SharedGamePath))) continue;
                    if (tex.SharedFrom == null && mat.SourcePath.Length > 0)
                    {
                        issues.Add(new(Severity.Warning, new Target(TargetKind.Texture, item.Key, m, t),
                            $"{mat.Name} / {TextureTypeInfo.DisplayName(tex.Type)}: {Path.GetFileName(mat.SourcePath)} uses {tex.SharedGamePath}, which is not in this modpack or the game. " +
                            "Make it separate and pick an image."));
                        continue;
                    }
                    issues.Add(new(Severity.Warning, new Target(TargetKind.Texture, item.Key, m, t),
                        $"{mat.Name} / {TextureTypeInfo.DisplayName(tex.Type)}: shares {tex.SharedGamePath}, but nothing in this modpack writes it. " +
                        "Make it separate, or copy the material again."));
                }
            }
        }
    }

    /// <summary>The most severe issue on this target or anything under it in the tree, if any.</summary>
    public static Severity? WorstUnder(IReadOnlyList<PortIssue> issues, Target node)
    {
        Severity? worst = null;
        foreach (var issue in issues)
            if (issue.Target.IsWithin(node) && (worst == null || issue.Severity > worst.Value))
                worst = issue.Severity;
        return worst;
    }

    /// <summary>The most severe issue on exactly this target, if any.</summary>
    public static PortIssue? Worst(IReadOnlyList<PortIssue> issues, Target target)
    {
        PortIssue? worst = null;
        foreach (var issue in issues)
            if (issue.Target == target && (worst == null || issue.Severity > worst.Value.Severity))
                worst = issue;
        return worst;
    }
}
