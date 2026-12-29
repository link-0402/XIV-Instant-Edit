using System.Text.Json.Nodes;
using InstantEdit.Studio;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Services.Stash;

namespace InstantEdit.Services.Testing;

/// <summary>
/// The build tool: a new mod made the way the Mod Browser's "Build a new mod" window makes one, without anyone
/// clicking. It works on a modpack of its own (<see cref="ScriptedBuild"/>), kept in memory only, so the user's draft
/// and settings are never touched. It writes only a new mod folder (a build refuses one that is there) and, when asked,
/// a new .pmp; it never enables the mod or changes a collection. A build needs confirm = the folder it makes, and the
/// dyeable question of a fit is answered only with what the caller passes.
/// </summary>
internal sealed partial class BridgeTools
{
    private StudioHost? studio;

    /// <summary>Hands the tools the Mod Browser once it exists (it is made after them).</summary>
    public void AttachStudio(StudioHost host) => studio = host;

    private const string BuildToolJson = """
          { "name": "build",
            "writes": { "action": ["build", "write_pmp"] },
            "description": "Builds a NEW Penumbra mod the way the Mod Browser's 'Build a new mod' window does, on a draft of its own kept in memory (the user's draft and settings are never read back or changed). Actions: status, new_draft, discard, add_item, add_model, fit_materials, answer_dyeable, set_details, build, write_pmp. Every action but write_pmp returns the draft's status; a refusal returns {\"error\": \"<why>\"} instead. A build writes only a new folder in Penumbra's mod directory and registers it with Penumbra; it never enables it or changes a collection. Only build and write_pmp write files: they need the player's automation on; run them when the user asked for the mod.",
            "inputSchema": { "type": "object", "properties": {
              "action": { "type": "string", "enum": ["status", "new_draft", "discard", "add_item", "add_model", "fit_materials", "answer_dyeable", "set_details", "build", "write_pmp"], "description": "Default status." },
              "key": { "type": "integer", "description": "An item of the draft, by the key add_item returned (add_model, fit_materials, answer_dyeable); for add_item, any subject key the builder saves (gear row id, weapon, feature, minion, mount, emote)." },
              "item_id": { "type": "integer", "description": "add_item: the game item's row id (gear or weapon)." },
              "off_hand": { "type": "boolean", "description": "add_item with item_id or a weapon name: the item's off-hand model. Default false." },
              "name": { "type": "string", "description": "add_item: the item's name in the game's language (exact, else every word); several matches are listed, pass item_id then. set_details: the mod's name, which is also its folder." },
              "slot": { "type": "string", "description": "add_item by name: Head, Body, Hands, Legs, Feet, Earring, Neck, Wrists, RingRight, RingLeft, or weapon." },
              "feature": { "type": "object", "description": "add_item: a character feature.", "properties": {
                "kind": { "type": "string", "enum": ["hair", "face", "tail", "ear", "body"] },
                "skin": { "type": "string", "enum": ["vanilla", "bibo", "gen3"], "description": "Start a face (vanilla) or a body with this skin material." },
                "race": { "type": "string", "description": "Race code such as 0201." },
                "id": { "type": "integer" } } },
              "races": { "type": "array", "items": { "type": "string" }, "description": "add_item: race codes to add model rows for (gear, hair), such as [\"0201\"]." },
              "race": { "type": "string", "description": "add_model: the race code the model is for (none for a weapon). A race the item lacks is added." },
              "path": { "type": "string", "description": "add_model: full path of the .mdl (a Blender stash export). write_pmp: full path of the new .pmp, outside Penumbra's mod directory." },
              "fit": { "type": "boolean", "description": "add_model: set the item's materials up from a stash model when it has none, as dropping it does. Default true." },
              "stash": { "type": "string", "description": "add_model, fit_materials: a folder of loose files (model and <material>_<role> textures) read as if opened in the stash, for this fit only. Not needed for a model Blender saved to the stash." },
              "replace": { "type": "boolean", "description": "fit_materials: required true when the item already has materials; they are replaced." },
              "answer": { "type": "string", "enum": ["fit", "keep_diffuses", "cancel"], "description": "answer_dyeable: the button the user picked. fit needs choices." },
              "choices": { "type": "array", "description": "answer_dyeable fit: one entry for every material the pending fit asks about, as the user chose.", "items": { "type": "object", "properties": {
                "material": { "type": ["string", "integer"], "description": "The material's name or its index in the pending fit." },
                "dyeable": { "type": "boolean" },
                "normal": { "type": "boolean", "description": "Make its normal from the diffuse." },
                "from": { "type": ["string", "integer"], "description": "Of colour variants, the diffuse it is made dyeable from: a file name or index of the candidate's diffuses. Default the first." },
                "masks": { "type": "boolean", "description": "Take the part masks found for it (candidate masks). Default what the window would tick." } }, "required": ["material", "dyeable", "normal"] } },
              "description": { "type": "string", "description": "set_details: the mod's description." },
              "author": { "type": "string", "description": "set_details: the mod's author (this draft only)." },
              "version": { "type": "string", "description": "set_details: the mod's version (this draft only)." },
              "website": { "type": "string", "description": "set_details: the mod's website (this draft only)." },
              "confirm": { "type": "string", "description": "build: must equal status.folder, the folder the build makes. Pass it only once the user asked for the mod." } } } }
        """;

    /// <summary>
    /// Runs one action. A refusal comes back as <c>{"error": "..."}</c> rather than thrown: bridges before 2026-12-06
    /// report a thrown exception only as TargetInvocationException, without its message.
    /// </summary>
    private JsonNode Build(JsonObject arguments)
    {
        var action = String(arguments, "action") ?? "status";
        try
        {
            return action == "write_pmp"
                ? WritePmp(arguments)
                : framework.RunOnFrameworkThread(() => BuildAction(action, arguments)).GetAwaiter().GetResult();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            return new JsonObject { ["error"] = ex.Message };
        }
    }

    private JsonNode BuildAction(string action, JsonObject arguments)
    {
        var host = studio ?? throw new InvalidOperationException("The Mod Browser isn't loaded.");
        switch (action)
        {
            case "status":
                return BuildStatus(host, null);
            case "new_draft":
                if (host.Scripted?.Builds.IsRunning == true)
                    throw new InvalidOperationException("The last draft is still building. Wait for it, then start a new one.");
                host.StartScripted();
                return BuildStatus(host, "Started a new draft. The last one, if any, is gone.");
            case "discard":
                if (host.Scripted?.Builds.IsRunning == true)
                    throw new InvalidOperationException("The draft is still building.");
                host.DropScripted();
                return BuildStatus(host, "Discarded the draft.");
        }

        var scripted = host.Scripted ?? throw new InvalidOperationException("Start a draft first (action new_draft).");
        var pack = scripted.Pack;
        if (!pack.EnsureLoaded())
            throw new InvalidOperationException("The game's item list is still loading. Try again in a moment.");
        if (scripted.Builds.IsRunning && action != "set_details")
            throw new InvalidOperationException("The draft is building. Wait for it to finish.");

        string result = action switch
        {
            "add_item"       => AddItem(host, pack, arguments),
            "add_model"      => AddModel(host, pack, arguments),
            "fit_materials"  => FitMaterials(host, pack, arguments),
            "answer_dyeable" => AnswerDyeable(pack, arguments),
            "set_details"    => SetDetails(scripted, arguments),
            "build"          => StartBuild(host, scripted, arguments),
            _                => throw new ArgumentException($"The build tool has no action '{action}'."),
        };
        return BuildStatus(host, result);
    }

    // ---- Actions ----

    private string AddItem(StudioHost host, PortSession pack, JsonObject arguments)
    {
        var races = new List<RaceGender>();
        if (arguments["races"] is JsonArray listed)
            foreach (var code in listed)
                races.Add(BuildToolRules.ParseRace(code?.GetValue<string>()) ?? throw new ArgumentException($"\"{code}\" is no playable race code."));

        var subject = FindSubject(host, arguments);
        var item = pack.AddItem(subject);
        var refused = new List<string>();
        foreach (var race in races)
        {
            if (item.Models.Exists(m => m.RaceGender == race))
                continue;
            if (pack.AddableRaces(item).Contains(race))
                pack.AddModel(item, race);
            else
                refused.Add(race.RaceCode);
        }
        return refused.Count == 0
            ? $"Added {subject.DisplayName} (key {subject.Key})."
            : $"Added {subject.DisplayName} (key {subject.Key}), but it can't take a model for {string.Join(", ", refused)}.";
    }

    private PortSubject FindSubject(StudioHost host, JsonObject arguments)
    {
        var data = host.GameData;
        if (arguments["key"] is JsonValue keyValue && keyValue.TryGetValue<long>(out var key))
            return RequireCache(data) && key is > 0 and <= uint.MaxValue && PortSubject.FromKey((uint)key, data) is { } byKey
                ? byKey
                : throw new ArgumentException($"No subject has the key {key}.");

        if (arguments["feature"] is JsonObject feature)
        {
            var kind = (String(feature, "kind") ?? string.Empty).ToLowerInvariant() switch
            {
                "hair" => SubjectKind.Hair,
                "face" => SubjectKind.Face,
                "tail" => SubjectKind.Tail,
                "ear"  => SubjectKind.Ear,
                "body" => SubjectKind.Body,
                _      => throw new ArgumentException("feature.kind is hair, face, tail, ear or body."),
            };
            var race = BuildToolRules.ParseRace(String(feature, "race")) ?? throw new ArgumentException("feature.race is a race code such as 0201.");
            var id = Int(feature, "id") is { } number and > 0 and <= ushort.MaxValue ? (ushort)number : throw new ArgumentException("feature.id is the feature's number.");
            SkinKind? skin = String(feature, "skin") is not { } named ? null
                : Enum.TryParse<SkinKind>(named, true, out var picked) && SkinMaterials.Choices(new FeatureSubject(kind, race, id)).Contains(picked) ? picked
                : throw new ArgumentException("feature.skin is vanilla for a face, or vanilla, bibo or gen3 for a body.");
            var subject = new FeatureSubject(kind, kind == SubjectKind.Body ? RaceInfo.SkinOwner(race) : race, id) { StartSkin = skin };
            return data.GetNativeRaces(subject).Contains(subject.Race)
                ? subject
                : throw new ArgumentException($"The game has no {kind.ToString().ToLowerInvariant()} {id} for {race.DisplayName}.");
        }

        bool offHand = Bool(arguments, "off_hand") ?? false;
        if (Int(arguments, "item_id") is { } rowId)
        {
            RequireCache(data);
            if (!offHand && data.GetItemByRowId((uint)rowId) is { } gear)
                return new GearSubject(gear);
            return data.GetWeapon((uint)rowId, offHand) is { } weapon
                ? new WeaponSubject(weapon)
                : throw new ArgumentException($"No {(offHand ? "off-hand weapon" : "gear or weapon")} has the item id {rowId}.");
        }

        if (String(arguments, "name") is not { } name)
            throw new ArgumentException("Name the item: key, item_id, name (with slot) or feature.");
        RequireCache(data);
        var slot = String(arguments, "slot");
        bool weapons = slot is null || slot.Equals("weapon", StringComparison.OrdinalIgnoreCase);
        EquipSlot? only = null;
        if (slot != null && !weapons)
            only = Enum.TryParse<EquipSlot>(slot, true, out var parsed) ? parsed
                : SlotInfo.ReverseMap.TryGetValue(slot, out var byKey2) ? byKey2
                : SlotInfo.TryFromPenumbra(slot, out var byLabel) ? byLabel
                : throw new ArgumentException($"\"{slot}\" is no slot.");

        var subjects = new List<PortSubject>();
        if (slot is null || only != null)
            foreach (var equip in SlotInfo.AllSlots.Where(s => only == null || s == only))
                subjects.AddRange(data.GetAllItemsForSlot(equip).Select(i => (PortSubject)new GearSubject(i)));
        if (weapons)
            subjects.AddRange(data.GetWeapons().Where(w => w.OffHand == offHand).Select(w => (PortSubject)new WeaponSubject(w)));

        var found = BuildToolRules.FindByName(subjects, s => s is WeaponSubject w ? w.Model.Name : s.DisplayName, name);
        return found.Count switch
        {
            1 => found[0],
            0 => throw new ArgumentException($"No item is named \"{name}\"."),
            _ => throw new ArgumentException($"{found.Count} items match \"{name}\"; pass item_id: "
                + string.Join("; ", found.Take(12).Select(Describe)) + (found.Count > 12 ? "; and more" : string.Empty)),
        };
    }

    private static string Describe(PortSubject subject) => subject switch
    {
        GearSubject gear     => $"{gear.Item.Name} (item_id {gear.Item.RowId}, {gear.Item.Slot}, {gear.IdDisplay})",
        WeaponSubject weapon => $"{weapon.DisplayName} (item_id {weapon.Model.RowId}, weapon, {weapon.IdDisplay})",
        _                    => $"{subject.DisplayName} (key {subject.Key})",
    };

    private static bool RequireCache(GameDataService data)
        => data.IsItemCacheReady ? true : throw new InvalidOperationException("The game's item list is still loading. Try again in a moment.");

    private string AddModel(StudioHost host, PortSession pack, JsonObject arguments)
    {
        var item = DraftItem(pack, arguments);
        var path = String(arguments, "path");
        if (path is null || !Path.IsPathFullyQualified(path) || !path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("path is the full path of a .mdl file.");
        path = Path.GetFullPath(path);
        if (!File.Exists(path))
            throw new ArgumentException($"{path} isn't there.");

        RaceModelEntry? model;
        if (!item.Subject.HasRaces)
        {
            model = item.Models.FirstOrDefault() ?? throw new InvalidOperationException($"{item.Subject.DisplayName} has no model row.");
        }
        else
        {
            var race = BuildToolRules.ParseRace(String(arguments, "race")) ?? throw new ArgumentException("race is a race code such as 0201.");
            model = item.Models.Find(m => m.RaceGender == race);
            if (model == null)
            {
                if (!pack.AddableRaces(item).Contains(race))
                    throw new ArgumentException($"{item.Subject.DisplayName} can't take a model for {race.DisplayName}.");
                pack.AddModel(item, race);
                model = item.Models.Find(m => m.RaceGender == race)!;
            }
        }
        pack.SetModelFile(model, path);

        // As dropping a stash model: an item without materials gets one for each material the model names.
        if ((Bool(arguments, "fit") ?? true) && MaterialFitJobs.FileToFit(item, [path]) is { } file)
        {
            pack.FitMaterialsToModel(item, file, OtherPreset(host, item.Subject), onlyFromStash: true, StashArgument(arguments));
            return $"{model.RaceGender.RaceCode} builds from {Path.GetFileName(path)}. Fitting materials; poll status until fit_running is false. A model outside the stash keeps its own material paths and nothing changes.";
        }
        return $"{model.RaceGender.RaceCode} builds from {Path.GetFileName(path)}.";
    }

    private string FitMaterials(StudioHost host, PortSession pack, JsonObject arguments)
    {
        var item = DraftItem(pack, arguments);
        if (item.Animation != null)
            throw new ArgumentException("An animation has no materials.");
        var model = MaterialFitJobs.ModelFile(item) ?? throw new InvalidOperationException($"{item.Subject.DisplayName} builds from no model file. Add one first.");
        if (item.Materials.Count > 0 && Bool(arguments, "replace") != true)
            throw new InvalidOperationException($"{item.Subject.DisplayName} has {item.Materials.Count} material(s). Pass replace: true to set them up again from the model.");
        pack.FitMaterialsToModel(item, model, OtherPreset(host, item.Subject), alsoOpened: StashArgument(arguments));
        return $"Fitting materials to {Path.GetFileName(model)}; poll status until fit_running is false.";
    }

    /// <summary>The stash argument: a folder of loose files read as if opened in the stash, for this fit only; never saved.</summary>
    private static string[]? StashArgument(JsonObject arguments)
    {
        if (String(arguments, "stash") is not { } folder)
            return null;
        return Path.IsPathFullyQualified(folder) && Directory.Exists(folder)
            ? [Path.GetFullPath(folder)]
            : throw new ArgumentException("stash is the full path of a folder that exists.");
    }

    private static MaterialPreset? OtherPreset(StudioHost host, PortSubject subject)
        => MaterialPresets.SuggestedIndex(subject, host.GameData) is var index and >= 0 ? MaterialPresets.All[index] : null;

    private string AnswerDyeable(PortSession pack, JsonObject arguments)
    {
        var pending = pack.PendingDyeableFit ?? throw new InvalidOperationException("No fit waits for an answer.");
        var item = pending.Done.Request.Item;
        if (Key(arguments) != item)
            throw new ArgumentException($"The waiting fit is for the item with key {item}; pass that key.");
        switch (String(arguments, "answer"))
        {
            case "fit":
                var fit = pending.Done.Outcome!.Fit!;
                var answers = (arguments["choices"] as JsonArray ?? throw new ArgumentException("answer fit needs choices, one per material the fit asks about."))
                    .Select(node => node as JsonObject ?? throw new ArgumentException("Each choice is an object."))
                    .Select(choice => new DyeableAnswer(
                        choice["material"] is JsonValue m && m.TryGetValue<int>(out var index) ? index.ToString(System.Globalization.CultureInfo.InvariantCulture)
                            : String(choice, "material") ?? throw new ArgumentException("Each choice names its material."),
                        Bool(choice, "dyeable") ?? throw new ArgumentException("Each choice says dyeable."),
                        Bool(choice, "normal") ?? throw new ArgumentException("Each choice says normal."),
                        choice["from"] is JsonValue f && f.TryGetValue<int>(out var fromIndex) ? fromIndex.ToString(System.Globalization.CultureInfo.InvariantCulture)
                            : String(choice, "from"),
                        Bool(choice, "masks")))
                    .ToList();
                var choices = BuildToolRules.Choices(fit.Candidates, fit.Materials.Select(m => m.Name).ToList(), answers, out var error)
                              ?? throw new ArgumentException(error);
                pending.Choices.Clear();
                pending.Choices.AddRange(choices);
                pack.ConfirmDyeableFit();
                break;
            case "keep_diffuses":
                pack.KeepDiffuses();
                break;
            case "cancel":
                pack.CancelDyeableFit();
                break;
            default:
                throw new ArgumentException("answer is fit, keep_diffuses or cancel.");
        }
        return pack.LiveStatus?.Text ?? "Answered.";
    }

    private string SetDetails(ScriptedBuild scripted, JsonObject arguments)
    {
        var pack = scripted.Pack;
        var settings = scripted.Settings;
        if (arguments["name"] is JsonValue) pack.ModName = String(arguments, "name") ?? string.Empty;
        if (arguments["description"] is JsonValue) pack.ModDescription = String(arguments, "description") ?? string.Empty;
        if (arguments["author"] is JsonValue) settings.ModAuthor = String(arguments, "author") ?? string.Empty;
        if (arguments["version"] is JsonValue) settings.ModVersion = String(arguments, "version") ?? string.Empty;
        if (arguments["website"] is JsonValue) settings.ModWebsite = String(arguments, "website") ?? string.Empty;
        pack.MarkDirty();
        return "Details set.";
    }

    private string StartBuild(StudioHost host, ScriptedBuild scripted, JsonObject arguments)
    {
        var pack = scripted.Pack;
        var builds = scripted.Builds;
        if (BuildBlock(host, scripted) is { } block)
            throw new InvalidOperationException(block);
        if (BuildToolRules.ConfirmProblem(String(arguments, "confirm"), builds.FolderName) is { } problem)
            throw new InvalidOperationException(problem);
        builds.Start();
        if (!builds.IsRunning)
            throw new InvalidOperationException(pack.LiveStatus?.Text ?? "The build didn't start.");
        return $"Building {builds.FolderName}; poll status until build is null, then read last_report.";
    }

    /// <summary>Why the draft can't build now, or null when it can.</summary>
    private static string? BuildBlock(StudioHost host, ScriptedBuild scripted)
    {
        if (host.Builds.IsRunning)
            return "The build window is building. Wait for it to finish.";
        if (scripted.Pack.AnyFitRunning)
            return "A material fit is still running.";
        if (scripted.Pack.PendingDyeableFit != null)
            return "A fit waits for its dyeable answer (answer_dyeable).";
        return scripted.Builds.CanBuild(out var reason) ? null : reason;
    }

    private JsonNode WritePmp(JsonObject arguments)
    {
        var (folder, root) = framework.RunOnFrameworkThread(() =>
        {
            var host = studio ?? throw new InvalidOperationException("The Mod Browser isn't loaded.");
            var scripted = host.Scripted ?? throw new InvalidOperationException("Start a draft and build it first.");
            if (scripted.Builds.IsRunning)
                throw new InvalidOperationException("The draft is building. Wait for it to finish.");
            if (scripted.Builds.LastReport is not { FatalError: null, Cancelled: false } report || !Directory.Exists(report.ModPath))
                throw new InvalidOperationException("This draft has no built mod to pack.");
            return (report.ModPath, host.PenumbraIpc.GetModDirectory());
        }).GetAwaiter().GetResult();

        var path = String(arguments, "path");
        if (BuildToolRules.PmpProblem(path, root) is { } problem)
            throw new InvalidOperationException(problem);
        path = Path.GetFullPath(path!);
        var (files, bytes) = BuildToolRules.WritePmp(folder, path);
        return new JsonObject { ["pmp"] = path, ["mod_path"] = folder, ["files"] = files, ["bytes"] = bytes };
    }

    private static PortItem DraftItem(PortSession pack, JsonObject arguments)
        => Key(arguments) is { } key && pack.FindItem(key) is { } item
            ? item
            : throw new ArgumentException("key names no item of the draft; use the key add_item returned.");

    /// <summary>A subject key: feature keys use the top bit, so they don't fit an int.</summary>
    private static uint? Key(JsonObject arguments)
        => arguments["key"] is JsonValue value && value.TryGetValue<long>(out var key) && key is > 0 and <= uint.MaxValue ? (uint)key : null;

    // ---- Status ----

    private static JsonNode BuildStatus(StudioHost host, string? result)
    {
        var status = new JsonObject();
        if (result != null)
            status["result"] = result;
        var scripted = host.Scripted;
        status["draft"] = scripted != null;
        if (scripted == null)
            return status;

        var pack = scripted.Pack;
        var builds = scripted.Builds;
        var penumbra = host.PenumbraIpc.IsAvailable;
        var loaded = pack.EnsureLoaded();
        if (loaded)
        {
            pack.SyncVariantGroups();
            pack.Issues = PortValidator.Validate(pack, host.GameData, host.MaterialTemplates, host.ModelFiles, host.ImageFiles, penumbra);
        }
        var root = penumbra ? host.PenumbraIpc.GetModDirectory() : null;

        status["loaded"]      = loaded;
        status["name"]        = pack.ModName;
        status["folder"]      = builds.FolderName;
        status["mod_path"]    = string.IsNullOrEmpty(root) ? null : Path.Combine(root, builds.FolderName);
        status["author"]      = scripted.Settings.ModAuthor;
        status["version"]     = scripted.Settings.ModVersion;
        status["website"]     = scripted.Settings.ModWebsite;
        status["description"] = pack.ModDescription;
        status["items"]       = new JsonArray(pack.Items.Select(item => ItemJson(pack, item)).ToArray());
        status["fit_running"] = pack.AnyFitRunning;
        status["pending_fit"] = pack.PendingDyeableFit is { } pending ? PendingJson(pending) : null;
        status["problems"]    = new JsonArray(pack.Issues.Select(issue => (JsonNode)new JsonObject
        {
            ["severity"] = issue.Severity.ToString().ToLowerInvariant(),
            ["key"]      = issue.Target.Item == 0 ? null : issue.Target.Item,
            ["message"]  = issue.Message,
        }).ToArray());
        var block = builds.IsRunning ? "The draft is building." : BuildBlock(host, scripted);
        status["can_build"]   = block == null;
        status["why_not"]     = block;
        status["build"]       = builds.Running is { } job ? new JsonObject
        {
            ["fraction"] = job.Progress.Fraction,
            ["current"]  = job.Progress.Current,
        } : null;
        status["last_report"] = builds.LastReport is { } report ? ReportJson(report) : null;
        status["message"]     = pack.LiveStatus?.Text;
        return status;
    }

    private static JsonNode ItemJson(PortSession pack, PortItem item) => new JsonObject
    {
        ["key"]         = item.Key,
        ["kind"]        = item.Subject.Kind.ToString().ToLowerInvariant(),
        ["name"]        = item.Subject.DisplayName,
        ["id"]          = item.Subject.IdDisplay,
        ["fit_running"] = pack.FitRunning(item.Key),
        ["models"]      = new JsonArray(item.Models.Select(model => (JsonNode)new JsonObject
        {
            ["race"]     = item.Subject.HasRaces ? model.RaceGender.RaceCode : null,
            ["file"]     = model.UseDummy || model.UseVariants ? null : model.SourcePath,
            ["variants"] = model.UseVariants ? new JsonArray(model.VariantPaths.Select(p => (JsonNode)p).ToArray()) : null,
            ["dummy"]    = model.UseDummy,
        }).ToArray()),
        ["materials"]   = new JsonArray(item.Materials.Select((material, index) => (JsonNode)new JsonObject
        {
            ["index"]    = index,
            ["name"]     = material.Name,
            ["shader"]   = material.ShaderType.ToString(),
            ["textures"] = new JsonArray(material.Textures.Select(TextureJson).ToArray()),
        }).ToArray()),
    };

    private static JsonNode TextureJson(TextureSlot texture)
    {
        var json = new JsonObject
        {
            ["role"]         = texture.Type.ToString(),
            ["file"]         = texture.UseWhiteDummy ? null : texture.SourcePath,
            ["placeholder"]  = texture.UseWhiteDummy,
            ["variants"]     = texture.UseVariants,
            ["dyeable"]      = texture.UseDyeable,
            ["from_diffuse"] = texture.UseDiffuseNormal || texture.UseHairDiffuseMask,
        };
        if (BuildToolRules.MaskStatus(texture) is { } masks)
            json["masks"] = masks;
        return json;
    }

    private static JsonNode PendingJson(PendingFit pending)
    {
        var fit = pending.Done.Outcome!.Fit!;
        var suggested = DyeableFit.Defaults(fit.Candidates);
        var names = fit.Materials.Select(m => m.Name).ToList();
        return new JsonObject
        {
            ["key"]       = pending.Done.Request.Item,
            ["model"]     = pending.Done.Request.ModelPath,
            ["from_drop"] = pending.FromDrop,
            ["materials"] = new JsonArray(fit.Materials.Select(m => (JsonNode)m.Name).ToArray()),
            ["candidates"] = new JsonArray(fit.Candidates.Select(candidate =>
                (JsonNode)BuildToolRules.CandidateJson(candidate, names, suggested.FirstOrDefault(c => c.Material == candidate.Material))).ToArray()),
        };
    }

    private static JsonNode ReportJson(BuildReport report) => new JsonObject
    {
        ["mod_name"]   = report.ModName,
        ["mod_path"]   = report.ModPath,
        ["succeeded"]  = report.Succeeded,
        ["cancelled"]  = report.Cancelled,
        ["fatal_error"] = report.FatalError,
        ["ok"]         = report.Ok,
        ["skipped"]    = report.Skipped,
        ["failed"]     = report.Failed,
        ["registered"] = report.RegisteredWithPenumbra,
        ["penumbra"]   = report.AddModResult?.ToString(),
        ["seconds"]    = Math.Round(report.Duration.TotalSeconds, 1),
        ["summary"]    = report.Summary(),
        ["issues"]     = new JsonArray(report.Entries.Where(e => e.Outcome != BuildOutcome.Ok).Select(entry => (JsonNode)new JsonObject
        {
            ["outcome"]   = entry.Outcome.ToString().ToLowerInvariant(),
            ["category"]  = entry.Category.ToString().ToLowerInvariant(),
            ["label"]     = entry.Label,
            ["game_path"] = entry.GamePath,
            ["detail"]    = entry.Detail,
            ["item"]      = entry.ItemName.Length == 0 ? null : entry.ItemName,
        }).ToArray()),
    };
}
