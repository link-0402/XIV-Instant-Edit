using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Models.Project;
using InstantEdit.Studio.Services.Project;
using Newtonsoft.Json.Linq;

namespace InstantEdit.Studio.Services.Live;

/// <summary>
/// A manipulation an item asks for, in the option it goes into; <see cref="Identity"/> is
/// <see cref="PenumbraModMeta.IdentityOf"/> of <see cref="Json"/>. <see cref="Removes"/> takes the
/// mod's entry out instead; <see cref="Label"/> names the item in a conflict.
/// </summary>
internal sealed record LiveManipulation(OptionRef Option, string Identity, JObject Json, bool Removes = false, string Label = "");

/// <summary>What one item makes, as the recipes the mod editor writes.</summary>
internal sealed class LiveCompile
{
    /// <summary>The item's name, for the conflict label of what it writes into meta.json.</summary>
    public string Label { get; init; } = string.Empty;

    /// <summary>One recipe per file, by <see cref="WriteConflict.KeyFor"/> of its option and game path.</summary>
    public Dictionary<string, ResourceReplacement> Files { get; } = new(StringComparer.Ordinal);

    /// <summary>The part of the item's set-up each file is made from, by the same key as <see cref="Files"/>.</summary>
    public Dictionary<string, Target> Parts { get; } = new(StringComparer.Ordinal);

    public List<LiveManipulation> Manipulations { get; } = new();

    /// <summary>Groups the item owns (its part toggles).</summary>
    public List<ModGroupOut> Groups { get; } = new();

    /// <summary>The game paths of parts whose place has no option in the mod yet: they make no recipe.</summary>
    public List<string> Unplaced { get; } = new();

    /// <summary>Why parts are held back: the first message of each held part, in order.</summary>
    public List<string> Held { get; } = new();

    /// <summary>The game paths of held parts: the mod keeps whatever it has there.</summary>
    public HashSet<string> HeldPaths { get; } = new(StringComparer.Ordinal);

    /// <summary>The whole item is held back: nothing of it is saved.</summary>
    public bool HeldWhole { get; set; }

    /// <summary>
    /// The item's set-up asks for its Parts group and the group can't be made (see <see cref="PartsProblem"/>): the window keeps the
    /// item as the user has it until that changes, so the tick isn't lost to the next read.
    /// </summary>
    public bool PartsRefused { get; set; }
}

/// <summary>What the compile looks up outside the item's request.</summary>
internal sealed class LiveCompileInputs
{
    /// <summary>The mod's option for a place of the request (see <see cref="PackPlace"/>); null when the mod has none.</summary>
    public required Func<string?, OptionRef?> OptionOf { get; init; }

    /// <summary>The bundled preset a material is made from, null for none.</summary>
    public required Func<MaterialSetup, string?> PresetPath { get; init; }

    /// <summary>The bundled preset a material is made from, read; null for none, or one that can't be read.</summary>
    public Func<MaterialSetup, MtrlInfo?> PresetTemplate { get; init; } = _ => null;

    /// <summary>What a material's opacity in the normal's blue is multiplied by (see PresetChecks.OpacityScale).</summary>
    public Func<MaterialSetup, float> OpacityScale { get; init; } = _ => 1f;

    /// <summary>The mod's groups, for the option a new item's variant file goes into.</summary>
    public IReadOnlyList<PackGroup> Groups { get; init; } = Array.Empty<PackGroup>();

    /// <summary>The option the reader found each variant file in, by its disk path (<see cref="ModItems.VariantOptions"/>).</summary>
    public IReadOnlyDictionary<string, OptionRef> VariantOptions { get; init; } = new Dictionary<string, OptionRef>();

    /// <summary>
    /// The parts with a problem that keeps them from being saved, with the problem's message (see
    /// <see cref="LiveCompiler.HeldParts"/> for what else that holds back): they make no recipe.
    /// </summary>
    public IReadOnlyDictionary<Target, string> Held { get; init; } = new Dictionary<Target, string>();

    /// <summary>The priority a part toggle group the mod doesn't have yet is made with: above the mod's groups, so its mask wins.</summary>
    public int GroupPriority { get; init; } = 1;

    /// <summary>The mod's own part toggle group of each item, by item key (<see cref="ModItems.PartToggles"/>).</summary>
    public IReadOnlyDictionary<uint, string> PartToggles { get; init; } = new Dictionary<uint, string>();

    /// <summary>The names of the mod's other groups a part toggle group can't take, besides <see cref="Groups"/>' (its Imc and Combining groups).</summary>
    public IReadOnlyCollection<string> TakenNames { get; init; } = Array.Empty<string>();
}

/// <summary>
/// Plans what <see cref="ModBuilder"/> plans for one item, at the same paths and in the same places,
/// as recipes for the mod editor: a model with its materials renamed, a dummy model, each texture slot,
/// and each material per mesh slot and race, pointed at those textures; an effect's file; for an
/// animation, its files. A part the reader took from the mod keeps the path the mod has it at.
/// </summary>
internal static class LiveCompiler
{
    public static LiveCompile Compile(ItemBuildRequest item, LiveCompileInputs inputs)
    {
        var subject = item.Subject;
        var compile = new LiveCompile { Label = subject.DisplayName };
        var held = HeldParts(item, inputs.Held);
        if (held.TryGetValue(new Target(TargetKind.Item, subject.Key), out var whole))
        {
            compile.HeldWhole = true;
            compile.Held.Add(whole);
            return compile;
        }

        // An animation's files are copied as they are to each path planned for them, as AnimationFileWriter does.
        if (subject is AnimationSubject)
        {
            foreach (var plan in item.AnimationFiles ?? [])
                Put(inputs.OptionOf(plan.Place ?? item.Option), plan.GamePath, new ResourceReplacement { SourcePath = plan.Source }, new Target(TargetKind.Item, subject.Key));
            return compile;
        }

        // A held part makes no recipe; the mod keeps what it has at its game path.
        void Hold(Target part, string gamePath)
        {
            compile.HeldPaths.Add(PathNormalizer.GamePath(gamePath));
            if (!compile.Held.Contains(held[part]))
                compile.Held.Add(held[part]);
        }

        bool Put(OptionRef? option, string gamePath, ResourceReplacement recipe, Target part)
        {
            gamePath = PathNormalizer.GamePath(gamePath);
            if (option is not { } where)
            {
                if (!compile.Unplaced.Contains(gamePath))
                    compile.Unplaced.Add(gamePath);
                return false;
            }
            recipe.GamePath = gamePath;
            recipe.Option   = where.Serialize();
            var key = WriteConflict.KeyFor(where, gamePath);
            if (compile.Files.TryAdd(key, recipe))
                compile.Parts[key] = part;
            return true;
        }

        // What the item claims in the Eqdp tables, per place and race, as a build claims it: the model
        // bit for each race a model is made for that the game has none for, the material bit for each
        // race a material copy is made for.
        var claims = new Dictionary<string, Dictionary<RaceGender, ushort>>(StringComparer.OrdinalIgnoreCase);
        void Claim(string? place, RaceGender race, ushort bits)
        {
            if (subject is not GearSubject || place == null || inputs.OptionOf(place) == null)
                return;
            if (!claims.TryGetValue(place, out var placeClaims))
                claims[place] = placeClaims = new Dictionary<RaceGender, ushort>();
            placeClaims[race] = (ushort)(placeClaims.GetValueOrDefault(race) | bits);
        }

        // ── Models ───────────────────────────────────────────────────────
        bool namesMaterials = false;   // a model recipe is made, so the item's material names are what it asks for
        for (int i = 0; i < item.Models.Count; i++)
        {
            var model = item.Models[i];
            var gamePath = subject.ModelGamePath(model.RaceGender);
            var modelTarget = new Target(TargetKind.Model, subject.Key, i);
            if (held.ContainsKey(modelTarget))
            {
                Hold(modelTarget, gamePath);
                continue;
            }
            var materialRace = item.MaterialRaceByModel.TryGetValue(model.RaceGender.RaceCode, out var race) ? race : model.RaceGender;
            bool made = false;
            var place = model.Option;

            if (model.UseDummy)
            {
                if (item.Materials.Count == 0 || !item.DummyBasePaths.TryGetValue(model.RaceGender.RaceCode, out var basePath))
                    continue;
                made = Put(inputs.OptionOf(model.Option), gamePath, new ResourceReplacement
                {
                    Generated = new GeneratedFile
                    {
                        Kind          = GeneratedKind.DummyModel,
                        BaseModelPath = basePath,
                        WrittenNames  = DummyModelBuilder.MaterialNames(subject, item.Materials, materialRace),
                    },
                }, modelTarget);
            }
            else if (model.UseVariants)
            {
                var files = model.VariantPaths.Select((path, index) => (Path: path, Index: index)).Where(v => !string.IsNullOrWhiteSpace(v.Path)).ToList();
                var placeOf = VariantPlaceOf(inputs, model.VariantGroup, files.Select(f => f.Path).ToList(), model.VariantNames);
                foreach (var (path, index) in files)
                    made |= Put(placeOf(path), gamePath, ModelRecipe(item, path, model.VariantLinks(index), materialRace), modelTarget);
                place = item.Option;   // some option of the group is always picked, so the claim goes where the item goes
            }
            else if (!string.IsNullOrWhiteSpace(model.SourcePath))
            {
                made = Put(inputs.OptionOf(model.Option), gamePath, ModelRecipe(item, model.SourcePath, model.MaterialLinks, materialRace), modelTarget);
            }

            if (made && subject is GearSubject gear && !item.NativeRaces.Contains(model.RaceGender))
                Claim(place, model.RaceGender, EqdpInfo.Model(gear.Item.Slot));
            namesMaterials |= made;
        }

        // ── Textures, once per material: what each slot's material points at ──
        // A material made dyeable writes no diffuse: its index and mask are made from it, its normal takes its alpha.
        var points = new Dictionary<int, Dictionary<int, string>>();
        var dyeables = new Dictionary<int, DyeableBuildSource>();
        for (int m = 0; m < item.Materials.Count; m++)
        {
            var mat = item.Materials[m];
            var pointed = points[m] = new Dictionary<int, string>();
            var dyeable = DyeableSetup.SourceFor(item, m);
            if (dyeable != null)
                dyeables[m] = dyeable;
            var dyeableDiffuse = DyeableSetup.DiffuseOf(mat);
            for (int t = 0; t < mat.Textures.Count; t++)
            {
                var tex = mat.Textures[t];
                if (DyeableSetup.DropsSharedDiffuse(dyeable, tex))
                    continue;   // a copy of a dyeable material: the original writes no diffuse to point at
                if (tex.IsShared)
                {
                    pointed[t] = PathNormalizer.GamePath(tex.SharedGamePath);   // another material writes it
                    continue;
                }

                var gamePath = TexturePath(subject, mat, tex);
                var texTarget = new Target(TargetKind.Texture, subject.Key, m, t);
                bool texHeld = held.ContainsKey(texTarget);
                if (texHeld)
                    Hold(texTarget, gamePath);
                if (ReferenceEquals(tex, dyeableDiffuse))
                    continue;   // made dyeable: the material points at no diffuse, so it stays in the Default texture mode
                bool makesIndex = DyeableSetup.MakesIndex(dyeable, tex), shadesMask = DyeableSetup.ShadesMask(dyeable, tex);
                bool takesOpacity = DyeableSetup.TakesOpacity(mat, tex);
                if (tex.UseVariants && !makesIndex && !shadesMask)   // made from the dyeable diffuse wins over variants
                {
                    var images = TextureSources.VariantImages(tex);
                    if (images.Count == 0)
                        continue;
                    pointed[t] = gamePath;
                    if (texHeld)
                        continue;
                    var placeOf = VariantPlaceOf(inputs, tex.VariantGroup, images, tex.VariantNames);
                    foreach (var image in images)
                        Put(placeOf(image), gamePath, new ResourceReplacement
                        {
                            SourcePath  = image,
                            Compression = tex.Compression,
                            Reading     = ReadingOf(mat, tex, !TextureSources.IsTex(image), inputs),
                        }, texTarget);
                }
                else if (tex.UseWhiteDummy || tex.UseMadeMask && tex.Type == TextureType.Mask || !string.IsNullOrWhiteSpace(tex.SourcePath)
                         || makesIndex || shadesMask)
                {
                    pointed[t] = gamePath;
                    if (texHeld)
                        continue;
                    ResourceReplacement Recipe(TextureSlot slot)
                    {
                        // A normal taking the diffuse's alpha reads the shader's opacity, whatever its file.
                        bool shaderMatters = ShaderMatters(slot) || takesOpacity;
                        var made = slot.Clone();
                        made.Changes.Clear();   // each option's change is a recipe of its own, so adding one leaves this one as it was
                        made.VariantNames.Clear();   // no variants: they name nothing here
                        return new ResourceReplacement
                        {
                            SourcePath  = slot.SourcePath,
                            Compression = slot.Compression,
                            // An index or mask made from the dyeable diffuse is written as made.
                            Reading     = makesIndex || shadesMask ? null : ReadingOf(mat, slot, FromImage(slot) || takesOpacity, inputs),
                            Generated   = new GeneratedFile
                            {
                                Kind         = GeneratedKind.Texture,
                                Slot         = made,
                                Shader       = shaderMatters ? mat.ShaderType : default,
                                OpacityScale = shaderMatters && slot.Type == TextureType.Normal ? inputs.OpacityScale(mat) : 1f,
                                Dyeable      = makesIndex || shadesMask ? dyeable : null,
                                OpacityFrom  = takesOpacity ? dyeableDiffuse!.SourcePath : string.Empty,
                            },
                        };
                    }
                    Put(inputs.OptionOf(tex.Option), gamePath, Recipe(tex), texTarget);
                    // Each option writing its own file here, as a build does (ModBuilder): none for a slot made from the dyeable
                    // diffuse, which reads no file, nor where the slot itself goes.
                    if (makesIndex || shadesMask)
                        continue;
                    foreach (var change in tex.Changes)
                        if (!string.Equals(change.Place, tex.Option ?? mat.Option ?? item.Option, StringComparison.OrdinalIgnoreCase))
                            Put(inputs.OptionOf(change.Place), gamePath, Recipe(tex.WithChange(change)), texTarget);
                }
            }
        }

        // ── Materials: one per mesh slot and race ────────────────────────
        for (int s = 0; s < item.ModelMaterialSlots.Count && item.Materials.Count > 0; s++)
        {
            var slot = item.ModelMaterialSlots[s];
            int m = Math.Clamp(slot.MaterialIndex, 0, item.Materials.Count - 1);
            var mat = item.Materials[m];
            if (points[m].Count == 0 && mat.SourcePath.Length == 0 && !mat.Provided)
                continue;   // a material with no texture made is not written, as in a build
            var materialTarget = new Target(TargetKind.Material, subject.Key, m);
            bool materialHeld = held.ContainsKey(materialTarget);
            bool overridden = !string.IsNullOrWhiteSpace(slot.NameOverride);
            // A read material renamed is written under its new name only when a model this compile makes
            // names it; the model the game loads otherwise (the game's own for a recolor, the mod's while
            // it is held back) still asks for the old name, so each copy stays as it is.
            bool renamed = !overridden && namesMaterials && RenamedSinceRead(mat);
            var effectiveName = overridden ? slot.NameOverride : mat.Name;

            foreach (var race in item.MaterialRaces)
            {
                // The item's models use the copy whoever writes it, so the race's claim is made either way.
                if (subject is GearSubject materialGear && race is { } materialRace)
                    Claim(mat.Option, materialRace, EqdpInfo.Material(materialGear.Item.Slot));
                if (mat.Provided)
                    continue;

                // A copy the mod has stays where it is (another variant folder, its own name); with no race
                // (an item with no models), each copy the mod has is written where it is. A renamed copy
                // stays in its folder under the new name, made from the mod's copy.
                var read = overridden ? new List<string>()
                    : race == null && mat.ModPaths.Count > 0 ? mat.ModPaths.Values.ToList()
                    : mat.ModPaths.TryGetValue(race?.RaceCode ?? string.Empty, out var ownPath) ? new List<string> { ownPath }
                    : new List<string>();
                // Where each copy is written and the mod's copy it was read from, null for none.
                var copies = read.Select(path => (GamePath: renamed ? RenamedCopy(subject, path, effectiveName, race) : path, Read: (string?)path)).ToList();
                if (copies.Count == 0)
                    copies.Add((subject.MaterialGamePath(subject.MaterialNameFor(effectiveName, race), race), null));
                foreach (var (gamePath, copy) in copies)
                {
                    if (materialHeld)
                    {
                        Hold(materialTarget, gamePath);
                        continue;
                    }

                    // Replaced by a file, with nothing of the set-up's to wire into it.
                    if (MaterialFile.CopiedAsIs(mat) || points[m].Count == 0)
                    {
                        Put(inputs.OptionOf(mat.Option), gamePath, new ResourceReplacement { SourcePath = mat.SourcePath }, materialTarget);
                        continue;
                    }

                    // The material only points at its textures, so a texture edit leaves the material's recipe as it was.
                    var authored = mat.Clone();
                    for (int t = 0; t < authored.Textures.Count; t++)
                    {
                        var tex = authored.Textures[t];
                        authored.Textures[t] = new TextureSlot
                        {
                            Type           = tex.Type,
                            Postfix        = tex.Postfix,
                            SharedGamePath = points[m].TryGetValue(t, out var texPath) ? texPath : string.Empty,
                        };
                    }
                    var recipe = new ResourceReplacement { Authored = authored, Dyeable = dyeables.GetValueOrDefault(m) };

                    // Its own file; else the mod's material while its shader stays (or for a recolor, the game's); else the preset;
                    // else the game's material.
                    if (mat.SourcePath.Length > 0)
                    {
                        // The writer starts from the file the set-up names.
                    }
                    else if (mat.FromMod.Length > 0 && mat.ModShader == mat.ShaderType)
                    {
                        recipe.CloneModMaterial = true;
                        recipe.TemplatePath = Origin(mat, mat.FromMod, copy, renamed);
                        recipe.TemplateOption = mat.CopiedFrom != null ? inputs.OptionOf(mat.CopiedFrom)?.Serialize() : null;
                    }
                    else if (mat.FromGame.Length > 0 && mat.ModShader == mat.ShaderType)
                    {
                        recipe.CloneGameMaterial = true;
                        recipe.TemplatePath = Origin(mat, mat.FromGame, copy, renamed);
                    }
                    else if (inputs.PresetPath(mat) == null
                             && item.VanillaTemplates.TryGetValue(BuildRequest.TemplateKey(effectiveName, race), out var template) && template is { } found)
                    {
                        recipe.CloneGameMaterial = true;
                        recipe.TemplatePath = found.GamePath;
                    }
                    Put(inputs.OptionOf(mat.Option), gamePath, recipe, materialTarget);
                }
            }
        }

        // ── Metadata: where the item goes ────────────────────────────────
        foreach (var race in item.VanillaModelsOff)
            Claim(PackPlace.Default, race, 0);   // a race whose vanilla model is off needs an entry even claiming nothing
        foreach (var (place, eqdp) in ItemEqdp.Overrides(item, claims))
            AddManipulations(compile, inputs.OptionOf(place), subject.DisplayName, ModMetaWriter.ManipulationJsons([eqdp], [], [], []));

        // ── Effect: its file under the set's effect number, where the item goes; its rows name the number ──
        if (item.Effect is { Problem: null } effect)
        {
            var effectTarget = new Target(TargetKind.Effect, subject.Key);
            var files = new List<(string GamePath, ResourceReplacement Recipe)>
            {
                (effect.GamePath, effect.SourcePath.Length > 0
                    ? new ResourceReplacement { SourcePath = effect.SourcePath }
                    : new ResourceReplacement { GameSource = PathNormalizer.GamePath(effect.GameSource) }),
            };
            files.AddRange(effect.Files.Select(file => (file.Key, new ResourceReplacement { SourcePath = file.Value })));
            foreach (var (gamePath, recipe) in files)
            {
                if (held.ContainsKey(effectTarget))
                    Hold(effectTarget, gamePath);
                else
                    Put(inputs.OptionOf(item.Option), gamePath, recipe, effectTarget);
            }
        }

        List<ModEqpOverride> eqp = item.EqpOverride is { } entry ? [entry, .. item.CoveredEqp] : [.. item.CoveredEqp];
        AddManipulations(compile, inputs.OptionOf(item.Option), subject.DisplayName,
            ModMetaWriter.ManipulationJsons([], item.ImcRows, eqp, item.EstOverrides ?? []));
        // A place with metadata of its own for the item writes its rows there, over the item's.
        foreach (var placed in item.MetaInPlaces)
        {
            List<ModEqpOverride> placedEqp = placed.Eqp is { } own ? [own, .. placed.CoveredEqp] : [.. placed.CoveredEqp];
            AddManipulations(compile, inputs.OptionOf(placed.Place), subject.DisplayName, ModMetaWriter.ManipulationJsons([], [], placedEqp, placed.Est));
        }

        if (PartToggleGroup(item, inputs, out bool partsRefused) is { } group)
            compile.Groups.Add(group);
        compile.PartsRefused = partsRefused;

        return compile;
    }

    /// <summary>
    /// What the problems hold back of an item, each with the message that holds it: a part with a
    /// problem; a material whose texture has one, or that points at a held texture of another
    /// material; and while any material is held, every model, since a model takes in the names of
    /// all the item's materials. A problem with the item itself holds all of it.
    /// </summary>
    internal static Dictionary<Target, string> HeldParts(ItemBuildRequest item, IReadOnlyDictionary<Target, string> problems)
    {
        var key = item.Subject.Key;
        var held = new Dictionary<Target, string>();
        foreach (var (target, why) in problems)
            if (target.Item == key && target.Kind is TargetKind.Item or TargetKind.Model or TargetKind.Material or TargetKind.Texture or TargetKind.Effect)
                held.TryAdd(target, why);
        if (held.Count == 0)
            return held;

        var heldTextures = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int m = 0; m < item.Materials.Count; m++)
        {
            var mat = item.Materials[m];
            for (int t = 0; t < mat.Textures.Count; t++)
            {
                if (!held.TryGetValue(new Target(TargetKind.Texture, key, m, t), out var why))
                    continue;
                if (!mat.Textures[t].IsShared)
                    heldTextures.TryAdd(TexturePath(item.Subject, mat, mat.Textures[t]), why);
                held.TryAdd(new Target(TargetKind.Material, key, m), why);
            }
        }
        for (int m = 0; m < item.Materials.Count; m++)
            foreach (var tex in item.Materials[m].Textures)
                if (tex.IsShared && heldTextures.TryGetValue(PathNormalizer.GamePath(tex.SharedGamePath), out var why))
                    held.TryAdd(new Target(TargetKind.Material, key, m), why);

        var material = Enumerable.Range(0, item.Materials.Count)
            .Select(m => held.GetValueOrDefault(new Target(TargetKind.Material, key, m))).FirstOrDefault(why => why != null);
        if (material != null)
            for (int i = 0; i < item.Models.Count; i++)
                held.TryAdd(new Target(TargetKind.Model, key, i), material);
        return held;
    }

    /// <summary>The game path a texture slot is written at: the mod's own, else the one made from the material's name.</summary>
    private static string TexturePath(PortSubject subject, MaterialSetup mat, TextureSlot tex)
        => PathNormalizer.GamePath(MaterialCopy.WrittenPath(subject, mat, tex));

    /// <summary>
    /// Whether a read material's name is no longer the one it was read under: the file name of its
    /// copies, with the set-up's race code put in, as the reader names a set-up.
    /// </summary>
    private static bool RenamedSinceRead(MaterialSetup mat)
    {
        if (mat.ModPaths.Count == 0)
            return false;
        var raceCode = MaterialNaming.RaceCodeIn(mat.Name);
        var name = MaterialNaming.SanitizeFileName(mat.Name);
        return !mat.ModPaths.Values.Any(path => MaterialNaming.SanitizeFileName(
            MaterialNaming.WithRaceCode(Path.GetFileNameWithoutExtension(path), raceCode)) == name);
    }

    /// <summary>
    /// The material a copy is made from: "" for the mod's own file at its path, else a game path. One made here from a material
    /// somewhere else is made from that one again, however often it is renamed: the names in between are gone from the mod.
    /// </summary>
    private static string Origin(MaterialSetup mat, string readFrom, string? copy, bool renamed)
        => copy == null ? readFrom
            : mat.Origins.TryGetValue(copy, out var origin) ? origin
            : !mat.ModPaths.Values.Any(path => PathNormalizer.SameGamePath(path, readFrom)) ? readFrom
            : renamed ? copy : string.Empty;

    /// <summary>
    /// Where a copy of a renamed material is written: in the folder the mod has the copy in (the IMC
    /// variant the game looks in stays the same), under the new name with the copy's own race code.
    /// </summary>
    private static string RenamedCopy(PortSubject subject, string copy, string name, RaceGender? race)
    {
        var file = subject.MaterialNameFor(name, race);
        var raceCode = MaterialNaming.RaceCodeIn(Path.GetFileNameWithoutExtension(copy));
        if (raceCode.Length > 0)
            file = MaterialNaming.WithRaceCode(file, raceCode);
        var path = PathNormalizer.GamePath(copy);
        return $"{path[..(path.LastIndexOf('/') + 1)]}{MaterialNaming.SanitizeFileName(file)}.mtrl";
    }

    /// <summary>Adds each manipulation into an option; one whose option the mod has no option for yet is listed as not placed.</summary>
    private static void AddManipulations(LiveCompile compile, OptionRef? option, string label, IReadOnlyList<string> jsons)
    {
        foreach (var text in jsons)
        {
            var json = JObject.Parse(text);
            var identity = PenumbraModMeta.IdentityOf(json);
            if (option is not { } where)
            {
                if (!compile.Unplaced.Contains("meta:" + identity))
                    compile.Unplaced.Add("meta:" + identity);
                continue;
            }
            if (!compile.Manipulations.Exists(m => m.Option == where && m.Identity == identity))
                compile.Manipulations.Add(new LiveManipulation(where, identity, json, Label: label));
        }
    }

    /// <summary>
    /// The IMC group a build makes for a gear item whose models carry the slot's part tags (see
    /// <see cref="PartToggleGroups"/>), named after the item its model's group is named after; none when the mod already has a
    /// toggle group of its own for the item. <paramref name="refused"/>: the set-up asks for the group and it can't be made.
    /// </summary>
    private static ModGroupOut? PartToggleGroup(ItemBuildRequest item, LiveCompileInputs inputs, out bool refused)
    {
        refused = false;
        if (item.Subject is not GearSubject gear || item.PartAttributes.Count == 0)
            return null;
        if (inputs.PartToggles.TryGetValue(gear.Key, out var own)
            && !(Guid.TryParse(own, out var id) && id == PartToggleGroups.IdFor(gear.Item.Slot, gear.Item.ModelId)))
            return null;   // the mod's own group: edited in Penumbra, never replaced by one made here
        bool forcesMaterial = item.WritesImc;
        bool inOption = inputs.OptionOf(item.Option) is { IsDefault: false };
        var names = inputs.Groups.Select(g => g.Name).Concat(inputs.TakenNames).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var name = PartToggleGroups.GroupName(item.Parts, PartToggleGroups.ItemNameOf(item), names);
        var plan = PartToggleGroups.Plan(name, gear.Item.Slot, gear.Item.ModelId, item.PartAttributes,
            item.ImcOverrides, forcesMaterial, inputs.GroupPriority, inOption, item.Parts);
        refused = plan.Group == null && plan.Kind != PartsProblem.None;
        return plan.Group;
    }

    /// <summary>
    /// Whether the writer reads the material's shader (and opacity scale) for a slot: to pick an Auto
    /// format for an image, and for a normal made from an image, whose opacity goes where the shader
    /// reads it. A .tex kept at its format or a placeholder is the same file whatever the shader, so a
    /// shader edit leaves it alone.
    /// </summary>
    private static bool ShaderMatters(TextureSlot tex)
    {
        return FromImage(tex) && (tex.Compression == TextureCompression.Auto || tex.Type == TextureType.Normal);
    }

    /// <summary>Whether a slot's texture is converted from an image: not a placeholder, nor a .tex taken as it is or at another format.</summary>
    private static bool FromImage(TextureSlot tex)
        => !tex.UseWhiteDummy && (tex.UseMadeMask && tex.Type == TextureType.Mask || tex.UseDiffuseNormal || tex.UseHairDiffuseMask || tex.UseAlphaOverlay
                                  || !TextureSources.IsTex(tex.SourcePath));

    /// <summary>Whether a texture's recipe converts an image (see <see cref="FromImage(TextureSlot)"/>), so how its material reads it always shapes the file.</summary>
    internal static bool FromImage(ResourceReplacement recipe)
        => recipe.Generated is { Slot: { } slot } generated ? generated.OpacityFrom.Length > 0 || FromImage(slot) : !TextureSources.IsTex(recipe.SourcePath);

    /// <summary>
    /// How a material reads a slot's texture, as a build takes it: from the preset the material is made from. Null where that
    /// doesn't shape the file (only Auto's check and the mipmaps of a compressed normal or index map follow it), and for a
    /// material copied from the mod's or the game's, whose own cutoff and transparency aren't the preset's.
    /// </summary>
    private static TextureReading? ReadingOf(MaterialSetup mat, TextureSlot tex, bool fromImage, LiveCompileInputs inputs)
    {
        bool shapes = tex.Compression == TextureCompression.Auto ? fromImage
            : tex.Compression != TextureCompression.None && tex.Type is TextureType.Normal or TextureType.Index;
        bool copied = (mat.FromMod.Length > 0 || mat.FromGame.Length > 0) && mat.ModShader == mat.ShaderType;
        return shapes && !copied ? AutoCompression.ReadingOf(tex.Type, mat.ShaderType, inputs.PresetTemplate(mat), mat.Translucent) : null;
    }

    private static ResourceReplacement ModelRecipe(ItemBuildRequest item, string sourcePath, IReadOnlyList<int>? links, RaceGender materialRace)
    {
        var written = ModelMaterialLinks.WrittenNames(item.Subject, item.Materials, materialRace);
        return new ResourceReplacement
        {
            SourcePath = sourcePath,
            Generated  = new GeneratedFile
            {
                Kind         = GeneratedKind.Model,
                Links        = links?.ToList(),
                WrittenNames = written,
                HairNames    = ModelFiles.HairNames(item.Materials, written.Count),
            },
        };
    }

    /// <summary>
    /// The option each file of a slot of variants goes into: the one the reader found it in, else the
    /// option of the slot's group made for its name, as a build places it.
    /// </summary>
    private static Func<string, OptionRef?> VariantPlaceOf(LiveCompileInputs inputs, Guid? groupId, IReadOnlyList<string> files, IReadOnlyList<VariantName> names)
    {
        var group = groupId is { } id ? inputs.Groups.FirstOrDefault(g => g.Id == id) : null;
        var keys = PortSession.VariantKeys(files, names);
        return file =>
        {
            if (inputs.VariantOptions.TryGetValue(file, out var read))
                return read;
            return group != null && keys.TryGetValue(file, out var key) && PortSession.OptionFor(group, key) is { } option
                ? inputs.OptionOf(PackPlace.Of(group.Id, option.Id))
                : null;
        };
    }
}
