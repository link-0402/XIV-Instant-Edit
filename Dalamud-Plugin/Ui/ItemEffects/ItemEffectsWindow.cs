using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Bindings.ImGuizmo;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin.Services;
using InstantEdit.Models;
using InstantEdit.Services.Animations.Preview;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;
using InstantEdit.Services.ItemEffects;
using InstantEdit.Studio;
using InstantEdit.Studio.Services.Project;
using InstantEdit.Ui.Pose;
using InstantEdit.Ui.SoundLibrary;
using InstantEdit.Ui.Timeline;
using LinkUi;

namespace InstantEdit.Ui.ItemEffects;

/// <summary>
/// The Item effects window: a gear item's effect (added, swapped, moved, put on another bone or removed) and a Body item's movement
/// sound, shown live on the character through a temporary mod, then saved into the item's mod or as a mod of its own. Opened from a
/// gear model's row in On Screen (the character wearing it) or in a mod window (your character, when it wears the item). Draws on the
/// framework thread; reads and saves run on tasks polled here.
/// </summary>
internal sealed class ItemEffectsWindow : LinkUi.ToolWindow, IDisposable
{
    private const string WindowId = "###InstantEditItemEffects";
    private const string SavePopup = "Save item effect##item-effects-save";
    private const string DiscardPopup = "Discard changes##item-effects-discard";
    private const int GizmoId = 0x1E60;
    private const int NoGizmoId = -1;
    private const int ShownPerGroup = 200;

    private readonly ItemEffectService service;
    private readonly IFramework framework;
    private readonly IObjectTable objects;
    private readonly IPluginLog log;
    private readonly ActorPose pose = new();

    // The item and where it was opened from.
    private ItemEffectTarget? target;
    private string itemName = string.Empty;
    private int objectIndex;
    private string? modFolder;
    private string? modDirectory;
    private string modName = string.Empty;
    private OptionRef modOption;
    private IModFileCopies? copies;

    private Task<ItemEffectState>? loading;
    private ItemEffectsView? view;
    private string? loadError;

    private Task<IReadOnlyList<ItemEffectChoice>>? choices;
    private string search = string.Empty;
    private Task<ItemEffectSource>? choosing;
    private string choosingLabel = string.Empty;
    private bool onlyWithSound;
    private Task<IReadOnlySet<ItemEffectChoice>>? withSound;

    // The effect's sounds: the libraries' list, and a sound being read or imported for one slot.
    private Task<IReadOnlyList<ItemEffectSoundChoice>>? librarySounds;
    private string soundSearch = string.Empty;
    private Task<ItemEffectSound>? importing;
    private string importingSlot = string.Empty;
    private string importingLabel = string.Empty;
    private CancellationTokenSource? importCancel;
    private volatile string? importPhase;
    private bool linkImport;
    private readonly SoundLinkPopup linkPopup = new();
    private string linkSlot = string.Empty;
    private string? toolsFile;
    // Where an import goes: the slot's pick, or into its sound's set (in place of the sound ReplaceId when set); the link popup's until it starts.
    private (bool IntoSet, string? ReplaceId) importPlace;
    private (bool IntoSet, string? ReplaceId) linkPlace;
    // Each slot's sound controls, and the slots' sounds read by game path.
    private readonly Dictionary<string, SlotSound> slotSounds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Task<byte[]>> soundReads = new(StringComparer.OrdinalIgnoreCase);

    private bool previewOn = true;
    private int previewedRevision = -1;
    private Task<string?>? previewTask;
    private string? previewError;
    private Task? soundTask;

    // What a save says, whether that is a warning, and the mod it made.
    private sealed record SaveDone(string Text, bool Warning, ItemEffectMod? Made = null);
    private Task<SaveDone>? saving;
    // The mods the save popup offers, and the one picked; null saves a mod of its own.
    private IReadOnlyList<SavePlace> places = [];
    private SavePlace? saveInto;
    // The mod a save made for the item open now.
    private ItemEffectMod? madeMod;
    private string newModName = string.Empty;
    private bool openSave;
    // What a "Discard changes" answer does next.
    private Action? afterDiscard;
    private bool openDiscard;

    private bool showGizmo = true;
    private bool gizmoDragging;
    private bool gizmoOver;
    private Vector3 dragStart;

    private string message = string.Empty;
    private Vector4 messageColour;

    internal ItemEffectsWindow(ItemEffectService service, IFramework framework, IObjectTable objects, IPluginLog log)
        : base("Item effects" + WindowId)
    {
        this.service = service;
        this.framework = framework;
        this.objects = objects;
        this.log = log;
        Size = new Vector2(520, 420);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(420, 300), MaximumSize = new Vector2(float.MaxValue, float.MaxValue) };
        AllowPinning = true;
        AllowBackgroundBlur = true;
    }

    /// <summary>Why a row can't open here, or null when it can.</summary>
    public static string? Block(ResourceView row)
        => ItemEffectTarget.FromModel(row.GamePath) == null ? "Only gear and accessory models have item effects." : null;

    /// <summary>Opens the item of an On Screen gear model, as the character at <paramref name="actor"/> shows it.</summary>
    public void OpenWorn(ResourceView row, ActorView actor)
    {
        if (ItemEffectTarget.FromModel(row.GamePath) is not { } item || actor.Entity is not { } entity)
            return;
        Ask(() =>
        {
            Begin(item, row, entity.ObjectIndex, null);
            var index = objectIndex;
            loading = Task.Run(async () =>
            {
                await service.StopAsync(redraw: true).ConfigureAwait(false);
                return await service.ReadWornAsync(index, item).ConfigureAwait(false);
            });
        });
    }

    /// <summary>Opens the item of a mod window's gear model, as its mod makes it; saves go through the mod window.</summary>
    public void OpenMod(ResourceView row, ActorView mod, IModFileCopies modCopies)
    {
        if (ItemEffectTarget.FromModel(row.GamePath) is not { } item)
            return;
        Ask(() =>
        {
            Begin(item, row, mod.ImportObjectIndex, modCopies);
            var folder = modFolder!;
            var option = modOption;
            loading = Task.Run(async () =>
            {
                await service.StopAsync(redraw: true).ConfigureAwait(false);
                return service.ReadMod(folder, item, option);
            });
        });
    }

    /// <summary>Changes another item or a close would lose. The read after a save replaces the ones it saved.</summary>
    private bool Unsaved => loading == null && view is { Changed: true };

    /// <summary>Runs <paramref name="next"/> now, or after "Discard changes" when something is unsaved; refused while a save runs.</summary>
    private void Ask(Action next)
    {
        if (saving != null)
        {
            BringToFront();
            Show("Wait for the save to finish.", false, warning: true);
            return;
        }
        if (Unsaved)
        {
            BringToFront();
            afterDiscard = next;
            openDiscard = true;
            return;
        }
        next();
    }

    /// <summary>Closing with unsaved changes asks first; a save on its way finishes before the window can close.</summary>
    public override void PreOpenCheck()
    {
        if (IsOpen || (saving == null && !Unsaved))
            return;
        IsOpen = true;
        Ask(() =>
        {
            view = null;
            IsOpen = false;
        });
    }

    private void Begin(ItemEffectTarget item, ResourceView row, int index, IModFileCopies? modCopies)
    {
        IsOpen = true;
        BringToFront();
        target = item;
        itemName = $"{Path.GetFileNameWithoutExtension(row.GamePath)} ({item.SlotLabel})";
        objectIndex = index;
        copies = modCopies;
        var fromMod = row.SourceState == ResourceSourceState.LoadedMod && row.SourceModDirectory.Length > 0 && row.SourceModRootPath.Length > 0;
        modFolder = fromMod ? row.SourceModRootPath : null;
        modDirectory = fromMod ? row.SourceModDirectory : null;
        modName = fromMod ? row.SourceModName : string.Empty;
        modOption = row.OptionMemberships.Select(OptionOf).FirstOrDefault(option => option != null) ?? OptionRef.Default;
        Subtitle = itemName;
        view = null;
        loadError = null;
        choosing = null;
        // A sound still being read belongs to the last item.
        importCancel?.Cancel();
        importing = null;
        linkImport = false;
        importPhase = null;
        toolsFile = null;
        ForgetSounds();
        search = string.Empty;
        previewError = null;
        previewedRevision = -1;
        message = string.Empty;
        madeMod = null;
        newModName = $"{Path.GetFileNameWithoutExtension(row.GamePath)} effect";
    }

    /// <summary>"default" or "option:{group}:{option}" as an option of the mod.</summary>
    private static OptionRef? OptionOf(string membership)
    {
        if (membership == ModHandoffBridge.DefaultMembership)
            return OptionRef.Default;
        var parts = membership.Split(':');
        return parts is ["option", var group, var option] ? new OptionRef(group, option) : null;
    }

    public override void OnClose()
    {
        EndGizmo();
        importCancel?.Cancel();
        // Also when a preview is still on its way: the stop waits for it.
        _ = StopPreview();
        previewedRevision = -1;
        target = null;
        view = null;
        copies = null;
        ForgetSounds();
    }

    private Task StopPreview() => service.StopAsync(redraw: true).ContinueWith(task =>
    {
        if (task.Exception is { } e)
            log.Warning(e.GetBaseException(), "Could not end the item effect preview.");
    }, TaskScheduler.Default);

    protected override void DrawContent()
    {
        Poll();
        if (target == null)
        {
            Lu.Hint("Open a gear model's effect from On Screen or a mod window.");
            return;
        }
        if (loading != null)
        {
            Lu.Hint("Reading the item.");
            return;
        }
        if (view is not { } current)
        {
            Lu.Hint(loadError ?? "The item can't be read.");
            return;
        }
        var busy = saving != null || choosing != null || importing != null;
        using (Lu.Disabled(busy))
        {
            DrawEffect(current);
            DrawPlacement(current);
            DrawEffectSounds(current);
            if (current.Target.HasSound)
                DrawSound(current);
        }
        DrawLinkPopup();
        ImGui.Separator();
        DrawPreview(current);
        DrawFooter(current, busy);
        DrawSavePopup(current);
        PumpPreview(current);
        // Last: its answer may drop the edit drawn above.
        DrawDiscard();
    }

    private void Poll()
    {
        if (loading is { IsCompleted: true } read)
        {
            loading = null;
            if (read.IsCompletedSuccessfully && target != null)
            {
                if (view != null && view.Target == target)
                    view.Reload(read.Result);
                else
                    view = new ItemEffectsView(target, itemName, read.Result);
                previewedRevision = view.Revision;
            }
            else
            {
                // After a save, whose message comes first: its edits are in the mod, so they don't stay open as unsaved.
                view = null;
                loadError = $"{message} {(read.Exception?.GetBaseException() is IOException e ? e.Message : "The item can't be read.")}".Trim();
            }
        }
        if (choosing is { IsCompleted: true } chosen)
        {
            choosing = null;
            if (chosen.IsCompletedSuccessfully)
                view?.Choose(chosen.Result, choosingLabel);
            else
                Show(chosen.Exception?.GetBaseException() is InvalidDataException e ? e.Message : "The effect can't be read.", true);
        }
        if (previewTask is { IsCompleted: true } previewed)
        {
            previewTask = null;
            previewError = previewed.IsCompletedSuccessfully ? previewed.Result : previewed.Exception?.GetBaseException().Message;
        }
        if (importing is { IsCompleted: true } imported)
        {
            importing = null;
            if (linkImport)
                linkPopup.Close();
            linkImport = false;
            importPhase = null;
            if (imported.IsCompletedSuccessfully)
            {
                // The effect may have changed while it was read: the sound goes in only where that slot still is.
                if (view is { } shown && shown.SoundSlots.Contains(importingSlot, StringComparer.OrdinalIgnoreCase))
                {
                    if (importPlace.IntoSet)
                        PlaceSound(shown, importingSlot, importPlace.ReplaceId, imported.Result.Label, imported.Result);
                    else
                        shown.SetEffectSound(importingSlot, imported.Result);
                }
            }
            else if (!imported.IsCanceled && imported.Exception?.GetBaseException() is not OperationCanceledException)
                Show(imported.Exception?.GetBaseException() is { } e and (InvalidDataException or IOException) ? e.Message : "The sound can't be imported.", true);
        }
        if (soundTask is { IsCompleted: true } played)
        {
            soundTask = null;
            if (!played.IsCompletedSuccessfully)
                Show(played.Exception?.GetBaseException().Message ?? "The sound can't be played.", true);
        }
        if (saving is { IsCompleted: true } saved)
        {
            saving = null;
            if (saved.IsCompletedSuccessfully)
            {
                Show(saved.Result.Text, false, saved.Result.Warning);
                madeMod = saved.Result.Made ?? madeMod;
                Reload();
            }
            else
            {
                Show(saved.Exception?.GetBaseException().Message ?? "Nothing was saved.", true);
                // The save took the preview off: it shows the edit again.
                previewedRevision = -1;
            }
        }
    }

    /// <summary>Reads the item again, as after a save.</summary>
    private void Reload()
    {
        if (target is not { } item)
            return;
        var index = objectIndex;
        var folder = modFolder;
        var option = modOption;
        // A save may have changed the sounds the slots play.
        ForgetSounds();
        loading = copies != null && folder != null
            ? Task.Run(() => service.ReadMod(folder, item, option))
            : Task.Run(() => service.ReadWornAsync(index, item));
    }

    private void Show(string text, bool error, bool warning = false)
    {
        message = text;
        messageColour = error ? Theme.Error : warning ? Theme.Warning : Theme.Muted;
    }

    private static void Wrapped(Vector4 colour, string text)
    {
        using var wrap = ImRaii.TextWrapPos(0);
        ImGui.TextColored(colour, text);
    }

    // ── Effect ───────────────────────────────────────────────────────────────

    private void DrawEffect(ItemEffectsView current)
    {
        Lu.Label("Effect");
        var width = ImGui.GetContentRegionAvail().X - ImGui.GetFrameHeight() - ImGui.GetStyle().ItemSpacing.X;
        ImGui.SetNextItemWidth(width);
        var label = choosing != null ? $"{choosingLabel} (reading)" : current.EffectLabel;
        if (ImGui.BeginCombo("##item-effect", label, ImGuiComboFlags.HeightLarge))
        {
            if (ImGui.IsWindowAppearing())
            {
                if (choices is { IsFaulted: true } or { IsCanceled: true })
                    choices = null;
                ImGui.SetKeyboardFocusHere();
            }
            if (choices == null)
            {
                choices = service.ChoicesAsync();
                withSound = null;
            }
            Lu.SearchBox("##item-effect-search", ref search, "Search effects");
            Lu.Checkbox("Has sound##item-effect-has-sound", ref onlyWithSound);
            if (current.State.Effect != null && ImGui.Selectable("This item's effect", current.Chosen == null && !current.Removed))
                current.KeepOwn();
            if (ImGui.Selectable(ItemEffectsView.SoundOnlyLabel, current.SoundOnly))
                current.ChooseSoundOnly();
            if (ImGui.IsItemHovered())
                Lu.Tooltip("An effect that shows nothing and only plays the sound you pick below.");
            if (choices is { IsCompletedSuccessfully: true } listed)
                DrawChoices(listed.Result);
            else
                Lu.Hint(choices.IsCompleted ? "The effects can't be listed." : "Reading effects.");
            ImGui.EndCombo();
        }
        else if (ComboWheel.Steps() is var steps && steps != 0 && choices is { IsCompletedSuccessfully: true } wheel && wheel.Result.Count > 0)
        {
            var all = wheel.Result;
            var at = all.ToList().FindIndex(choice => choice.Label == current.ChosenLabel);
            Choose(all[ComboWheel.Step(at, all.Count, steps)]);
        }
        else if (ImGui.IsItemHovered())
            choices ??= service.ChoicesAsync();
        ImGui.SameLine();
        if (Lu.IconButton("item-effect-file", FontAwesomeIcon.FolderOpen, "Use an effect file"))
            LocalWidgets.Dialogs.OpenFileDialog("Effect file", "Effect files{.avfx}", (ok, path) =>
            {
                if (!ok || string.IsNullOrWhiteSpace(path))
                    return;
                choosingLabel = Path.GetFileName(path);
                choosing = Task.Run(() => service.ReadFile(path));
            });
    }

    private void DrawChoices(IReadOnlyList<ItemEffectChoice> all)
    {
        IReadOnlySet<ItemEffectChoice>? sounding = null;
        if (onlyWithSound)
        {
            if (withSound is { IsFaulted: true } or { IsCanceled: true })
                withSound = null;
            withSound ??= service.WithSoundAsync(all);
            if (!withSound.IsCompletedSuccessfully)
            {
                Lu.Hint("Finding effects with sound.");
                return;
            }
            sounding = withSound.Result;
        }
        var words = search.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var group in all.GroupBy(choice => choice.Group))
        {
            var shown = 0;
            var header = false;
            foreach (var choice in group)
            {
                if (sounding != null && !sounding.Contains(choice))
                    continue;
                if (!words.All(word => choice.Label.Contains(word, StringComparison.OrdinalIgnoreCase) ||
                                       choice.GamePath.Contains(word, StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (!header)
                {
                    ImGui.Spacing();
                    Lu.Muted(group.Key);
                    header = true;
                }
                if (shown++ >= ShownPerGroup)
                {
                    Lu.Hint("Search to find more.");
                    break;
                }
                if (ImGui.Selectable($"{choice.Label}##{choice.Group}{choice.GamePath}"))
                    Choose(choice);
                if (ImGui.IsItemHovered())
                    Lu.Tooltip(choice.GamePath);
            }
        }
    }

    private void Choose(ItemEffectChoice choice)
    {
        choosingLabel = choice.Label;
        choosing = Task.Run(() => service.ReadChoice(choice));
    }

    // ── Placement ────────────────────────────────────────────────────────────

    private void DrawPlacement(ItemEffectsView current)
    {
        var hasEffect = current.Effect != null;
        Lu.Label("Attach to");
        using (Lu.Disabled(!hasEffect || current.SeveralBones || current.EffectBone == null))
        {
            var shown = current.ShownBone is { } id ? ItemEffectBones.Find(id)?.Label ?? $"Point {id}" : current.SeveralBones ? "Several bones" : "None";
            ImGui.SetNextItemWidth(-1);
            if (ImGui.BeginCombo("##item-effect-bone", shown))
            {
                foreach (var bone in ItemEffectBones.All)
                    if (ImGui.Selectable(bone.Label, bone.Id == current.ShownBone))
                        current.Attach(bone.Id);
                ImGui.EndCombo();
            }
            else if (ComboWheel.Steps() is var steps && steps != 0)
                current.Attach(ComboWheel.Pick(ItemEffectBones.All, bone => bone.Id == current.ShownBone, steps).Id);
        }

        Lu.Label("Move (cm)");
        using (Lu.Disabled(!hasEffect))
        {
            var cm = (gizmoDragging ? dragStart : current.Move) * 100f;
            ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - ImGui.GetFrameHeight() - ImGui.GetStyle().ItemSpacing.X);
            if (ImGui.DragFloat3("##item-effect-move", ref cm, 0.1f, -500f, 500f, "%.1f"))
                current.SetMove(cm / 100f);
            ImGui.SameLine();
            if (Lu.IconButton("item-effect-move-reset", FontAwesomeIcon.Undo, "Reset", current.Move != Vector3.Zero))
                current.SetMove(Vector3.Zero);
            Lu.Label(string.Empty);
            Lu.Checkbox("Show gizmo", ref showGizmo);
            ImGui.SameLine();
            if (Lu.IconTextButton(FontAwesomeIcon.Trash, "Remove effect", enabled: current.CanRemove))
                current.Remove();
        }
    }

    // ── Effect sounds ────────────────────────────────────────────────────────

    /// <summary>One row per sound the effect plays, or one to add a sound to an effect playing none.</summary>
    private void DrawEffectSounds(ItemEffectsView current)
    {
        var slots = current.SoundSlots;
        for (var i = 0; i < slots.Count; i++)
            DrawEffectSound(current, slots[i], slots.Count > 1 ? $"Sound {i + 1}" : "Sound", i);
    }

    private void DrawEffectSound(ItemEffectsView current, string slot, string label, int index)
    {
        using var id = ImRaii.PushId($"item-effect-sound-{index}");
        Lu.Label(label);
        var picked = current.SoundFor(slot);
        var adds = slot == ItemEffectsView.NoSound;
        var shown = importing != null && importingSlot == slot && !importPlace.IntoSet ? $"{importingLabel} (reading)"
            : picked?.Label ?? (adds ? "None" : Path.GetFileName(slot));
        var button = ImGui.GetFrameHeight() + ImGui.GetStyle().ItemSpacing.X;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - 2 * button);
        if (ImGui.BeginCombo("##sound", shown, ImGuiComboFlags.HeightLarge))
        {
            if (ImGui.IsWindowAppearing())
            {
                if (librarySounds is { IsCompleted: true })
                    librarySounds = null;
                ImGui.SetKeyboardFocusHere();
            }
            librarySounds ??= service.LibrarySoundsAsync();
            Lu.SearchBox("##sound-search", ref soundSearch, "Search sounds");
            if (ImGui.Selectable(adds ? "None" : "This effect's sound", picked == null))
                current.SetEffectSound(slot, null);
            if (ImGui.Selectable("Sound from a link"))
            {
                linkSlot = slot;
                linkPlace = (false, null);
                linkPopup.OpenForLink();
            }
            if (librarySounds.IsCompletedSuccessfully)
                DrawSoundChoices(current, slot, librarySounds.Result);
            else if (!librarySounds.IsCompleted)
                Lu.Hint("Reading sound libraries.");
            var (game, loading) = service.GameSounds();
            DrawSoundChoices(current, slot, game);
            if (loading)
                Lu.Hint("Reading game sounds.");
            ImGui.EndCombo();
        }
        else if (ComboWheel.Steps() is var steps && steps != 0)
        {
            var all = new List<ItemEffectSoundChoice>();
            if (librarySounds is { IsCompletedSuccessfully: true } listed)
                all.AddRange(listed.Result);
            all.AddRange(service.GameSounds().Sounds);
            if (all.Count > 0)
                PickSound(current, slot, all[ComboWheel.Step(all.FindIndex(choice => choice.Label == picked?.Label), all.Count, steps)]);
        }
        ImGui.SameLine();
        if (Lu.IconButton("file", FontAwesomeIcon.FolderOpen, "Use a sound file"))
            ChooseSoundFile(slot, (false, null));
        ImGui.SameLine();
        if (Lu.IconButton("reset", FontAwesomeIcon.Undo, adds ? "No sound" : "Back to the effect's sound", picked != null))
            current.SetEffectSound(slot, null);
        DrawSoundPanel(current, slot);
    }

    /// <summary>The Timeline's sound controls for the sound <paramref name="slot"/> plays; none while it plays nothing.</summary>
    private void DrawSoundPanel(ItemEffectsView current, string slot)
    {
        var path = current.SoundPath(slot);
        if (path.Length == 0)
            return;
        if (!slotSounds.TryGetValue(slot, out var sound))
            slotSounds[slot] = sound = new SlotSound(this, slot);
        var edit = current.SoundEditFor(slot);
        var (original, error) = edit is { } kept ? ((byte[]?)kept.Original, (string?)null) : SlotOriginal(current, slot);
        var key = new TimelineSoundKey(path, 0);
        var shown = original == null ? null : sound.Made.Shown(key, original, edit?.Edit, current.SoundImport);
        var kind = shown?.Model is { } model && model.Sounds.Count > 0 ? model.Sounds[0].Type : (int?)null;
        using var indent = ImRaii.PushIndent();
        if (kind is { } type && !SoundLibraryViews.Editable(type))
            Lu.HintWrapped(SoundLibraryViews.CantEdit);
        sound.Set(key, shown, error, original, kind is { } editable && SoundLibraryViews.Editable(editable),
            current.SoundFor(slot) == null ? "the effect's own" : "picked");
        sound.Panel.Draw(sound, key, $"{slot}|{path}");
        ImGui.Spacing();
    }

    /// <summary>The bytes the sound in <paramref name="slot"/> starts from: held by the edit, else read once per path; null with why while it is read or when it can't be.</summary>
    private (byte[]? Bytes, string? Error) SlotOriginal(ItemEffectsView current, string slot)
    {
        if (current.KnownSoundFile(slot) is { } known)
            return (known, null);
        var path = current.SoundPath(slot);
        if (!soundReads.TryGetValue(path, out var read))
        {
            var index = objectIndex;
            var folder = copies != null ? modFolder : null;
            var option = modOption;
            soundReads[path] = read = Task.Run(() => service.ReadSoundAsync(index, folder, option, path));
        }
        if (!read.IsCompleted)
            return (null, null);
        return read.IsCompletedSuccessfully ? (read.Result, null)
            : (null, read.Exception?.GetBaseException() is IOException e ? e.Message : "The file can't be read.");
    }

    private void ForgetSounds()
    {
        slotSounds.Clear();
        soundReads.Clear();
    }

    /// <summary>A change from <paramref name="slot"/>'s sound controls, while that slot still plays the sound they show.</summary>
    private void SetSoundEdit(string slot, byte[]? original, TimelineSoundEdit edit)
    {
        if (original != null && view is { } current && current.SoundSlots.Contains(slot, StringComparer.OrdinalIgnoreCase))
            current.SetSoundEdit(slot, original, edit);
    }

    /// <summary>
    /// An imported sound put into <paramref name="slot"/>'s sound set as the Timeline places one, or in place of its sound
    /// <paramref name="replaceId"/>.
    /// </summary>
    private void PlaceSound(ItemEffectsView current, string slot, string? replaceId, string name, ItemEffectSound imported)
    {
        var edit = current.SoundEditFor(slot);
        var original = edit?.Original ?? SlotOriginal(current, slot).Bytes;
        if (imported.File is not { } scd || original == null || !slotSounds.TryGetValue(slot, out var sound) ||
            sound.Made.Shown(new TimelineSoundKey(current.SoundPath(slot), 0), original, edit?.Edit, current.SoundImport) is not { Model: { } model } shown ||
            SoundFiles.EditOf(shown) is not { } now)
        {
            Show($"{name} was imported, but its sound file couldn't be read.", true);
            return;
        }
        int clips;
        try { clips = ScdEdits.Clips(scd).Length; }
        catch (InvalidDataException e)
        {
            Show($"{name} can't be used. {e.Message}", true);
            return;
        }
        var (placed, error) = TimelineWindowViews.PlaceImport(now, model, 0, replaceId, imported.GamePath, clips, name);
        if (placed == null)
        {
            Show(error ?? $"{name} can't be added.", true);
            return;
        }
        current.AddSoundImport(imported.GamePath, scd);
        current.SetSoundEdit(slot, original, placed);
        Show(replaceId == null ? $"{name} was added." : $"Replaced the sound with {name}.", false);
    }

    /// <summary>The file dialog for a sound file: picked for <paramref name="slot"/>, or put into its sound's set (<paramref name="place"/>).</summary>
    private void ChooseSoundFile(string slot, (bool IntoSet, string? ReplaceId) place)
        => LocalWidgets.Dialogs.OpenFileDialog("Sound file", TimelineWindowViews.SoundFilter, (ok, chosen) =>
        {
            if (ok && !string.IsNullOrWhiteSpace(chosen))
                StartFileImport(slot, chosen, place);
        });

    private void OpenSoundLink(string slot, string? replaceId)
    {
        linkSlot = slot;
        linkPlace = (true, replaceId);
        linkPopup.OpenForLink();
    }

    /// <summary>
    /// The panel's host for one slot's sound: its changes go into the view's sound edit, its imports through this window's file dialog
    /// and link popup.
    /// </summary>
    private sealed class SlotSound(ItemEffectsWindow window, string slot) : ISoundFileHost
    {
        private TimelineSoundKey key;
        private byte[]? original;

        public SoundFilePanel Panel { get; } = new(window.service.SoundPlayer);

        /// <summary>The sound as its edit leaves it.</summary>
        public SoundLibraryShown Made { get; } = new();

        public void Set(TimelineSoundKey sound, SoundFiles.SoundShown? shown, string? error, byte[]? bytes, bool editable, string origin)
        {
            key = sound;
            Shown = shown;
            ReadError = error;
            original = bytes;
            Editable = editable;
            Origin = origin;
        }

        public SoundFiles.SoundShown? Shown { get; private set; }
        public string? ReadError { get; private set; }
        public ScdModel OriginalModel => Made.OriginalModel(key.Path, original ?? Shown!.Original);
        public bool Editable { get; private set; }
        public string Origin { get; private set; } = string.Empty;
        public string? Hint => null;
        public bool LinksAvailable => true;
        public void SetEdit(TimelineSoundEdit edit) => window.SetSoundEdit(slot, original, edit);
        public void AddSound(string? replaceId) => window.ChooseSoundFile(slot, (true, replaceId));
        public void AddFromLink(string? replaceId) => window.OpenSoundLink(slot, replaceId);
    }

    private void DrawSoundChoices(ItemEffectsView current, string slot, IReadOnlyList<ItemEffectSoundChoice> all)
    {
        var words = soundSearch.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        foreach (var group in all.GroupBy(choice => choice.Group))
        {
            var shown = 0;
            var header = false;
            foreach (var choice in group)
            {
                if (!words.All(word => choice.Label.Contains(word, StringComparison.OrdinalIgnoreCase) ||
                                       choice.GamePath.Contains(word, StringComparison.OrdinalIgnoreCase)))
                    continue;
                if (!header)
                {
                    ImGui.Spacing();
                    Lu.Muted(group.Key);
                    header = true;
                }
                if (shown++ >= ShownPerGroup)
                {
                    Lu.Hint("Search to find more.");
                    break;
                }
                if (ImGui.Selectable($"{choice.Label}##{choice.Group}{choice.GamePath}", current.SoundFor(slot)?.Label == choice.Label))
                    PickSound(current, slot, choice);
                if (ImGui.IsItemHovered())
                    Lu.Tooltip(choice.GamePath);
            }
        }
    }

    /// <summary>A game sound goes in at once; a library's file is read on a task first.</summary>
    private void PickSound(ItemEffectsView current, string slot, ItemEffectSoundChoice choice)
    {
        if (choice.File == null)
        {
            current.SetEffectSound(slot, service.ReadSoundChoice(choice));
            return;
        }
        BeginImport(slot, choice.Label, false);
        importing = Task.Run(() => service.ReadSoundChoice(choice));
    }

    private void StartFileImport(string slot, string file, (bool IntoSet, string? ReplaceId) place)
    {
        if (service.NeedsTools(file))
        {
            toolsFile = file;
            linkSlot = slot;
            linkPlace = place;
            linkPopup.OpenForFile();
            return;
        }
        var token = BeginImport(slot, Path.GetFileName(file), false, place);
        importing = Task.Run(() => service.ImportSoundFile(file, token), token);
    }

    private CancellationToken BeginImport(string slot, string label, bool fromLink, (bool IntoSet, string? ReplaceId) place = default)
    {
        message = string.Empty;
        importCancel?.Dispose();
        importCancel = new CancellationTokenSource();
        importingSlot = slot;
        importingLabel = label;
        importPlace = place;
        linkImport = fromLink;
        importPhase = null;
        return importCancel.Token;
    }

    /// <summary>The link popup, also asked before the sound tools are downloaded for a file that needs them.</summary>
    private void DrawLinkPopup()
    {
        linkPopup.Phase = linkImport && importing != null ? importPhase ?? "Downloading tools" : null;
        switch (linkPopup.Draw(service.ToolsInstalled, out var request))
        {
            case SoundLinkChoice.Import when request != null && importing == null:
            {
                var token = BeginImport(linkSlot, "Link", true, linkPlace);
                importing = Task.Run(() => service.ImportLinkAsync(request, phase => importPhase = phase, token), token);
                break;
            }
            case SoundLinkChoice.DownloadForFile when toolsFile is { } file && importing == null:
            {
                var token = BeginImport(linkSlot, Path.GetFileName(file), true, linkPlace);
                toolsFile = null;
                importing = Task.Run(() => service.ImportSoundFileWithToolsAsync(file, phase => importPhase = phase, token), token);
                break;
            }
            case SoundLinkChoice.Cancel:
                if (linkImport)
                    importCancel?.Cancel();
                toolsFile = null;
                break;
        }
    }

    // ── Sound ────────────────────────────────────────────────────────────────

    private void DrawSound(ItemEffectsView current)
    {
        Lu.Label("Movement sound");
        var sound = (int)current.ShownSound;
        ImGui.SetNextItemWidth(ImGui.GetContentRegionAvail().X - ImGui.GetFrameHeight() - ImGui.GetStyle().ItemSpacing.X);
        if (ImGui.BeginCombo("##item-effect-sound", $"Sound {sound}"))
        {
            for (var id = 0; id < 64; id++)
                if (ImGui.Selectable($"Sound {id}", id == sound))
                    current.SetSound((byte)id);
            ImGui.EndCombo();
        }
        else if (ComboWheel.Steps() is var steps && steps != 0)
            current.SetSound((byte)ComboWheel.Step(sound, 64, steps));
        ImGui.SameLine();
        var problem = service.SoundProblem(current.ShownSound);
        if (Lu.IconButton("item-effect-sound-play", FontAwesomeIcon.Play, problem ?? "Listen", problem == null && soundTask == null))
            soundTask = service.PlaySoundAsync(current.ShownSound);
    }

    // ── Preview ──────────────────────────────────────────────────────────────

    /// <summary>The character the preview shows on: the one the item was opened on, or your own wearing a mod window's item.</summary>
    private bool CanPreview(ItemEffectsView current)
        => copies == null || service.WearsOnFramework(objectIndex, current.Target);

    private void DrawPreview(ItemEffectsView current)
    {
        if (Lu.Checkbox("Preview", ref previewOn) && previewOn)
        {
            // Ticked again: tries again after a failed preview.
            previewedRevision = -1;
            previewError = null;
        }
        ImGui.SameLine();
        if (!previewOn)
            Lu.Muted("Off");
        else if (previewError != null)
            Wrapped(Theme.Error, previewError);
        else if (current.Plan().Error is { } planError)
            Wrapped(Theme.Error, planError);
        else if (!CanPreview(current))
            Lu.Muted("Wear the item to see it.");
        else if (previewTask != null)
            Lu.Muted("Updating");
        else
            Lu.Muted(service.Previewing ? "Shown on the character" : "Nothing changed");
    }

    /// <summary>Shows the edit once it settles (no field or gizmo held), or takes the preview off once nothing is changed.</summary>
    private void PumpPreview(ItemEffectsView current)
    {
        if (previewTask != null || saving != null || gizmoDragging || ImGui.IsAnyItemActive())
            return;
        var wanted = previewOn && CanPreview(current) && current.Plan() is { Write.IsEmpty: false, Error: null };
        if (wanted && current.Revision != previewedRevision && current.Plan() is { Write: { } write })
        {
            previewedRevision = current.Revision;
            previewTask = service.ShowAsync(objectIndex, write);
        }
        else if (!wanted && service.Previewing)
        {
            previewedRevision = -1;
            previewTask = EndPreview();
        }
    }

    private async Task<string?> EndPreview()
    {
        await service.StopAsync(redraw: true).ConfigureAwait(false);
        return null;
    }

    // ── Save ─────────────────────────────────────────────────────────────────

    private void DrawFooter(ItemEffectsView current, bool busy)
    {
        ImGui.Spacing();
        using (Lu.Disabled(busy || !current.Changed))
        {
            if (Lu.IconTextButton(FontAwesomeIcon.Undo, "Revert"))
                current.Revert();
            ImGui.SameLine();
            if (Lu.IconTextButton(FontAwesomeIcon.Save, "Save", enabled: current.Plan() is { Write.IsEmpty: false, Error: null }))
                StartSave();
        }
        if (saving != null)
        {
            ImGui.SameLine();
            Lu.Muted("Saving");
        }
        if (message.Length > 0)
            Wrapped(messageColour, message);
        if (openSave)
        {
            openSave = false;
            ImGui.OpenPopup(SavePopup);
        }
    }

    /// <summary>A mod a save can go into: its folder's name in Penumbra (null saves through the mod window), its options and the one picked.</summary>
    private sealed class SavePlace(string name, string? directory, IReadOnlyList<ModHandoffOption> options, string optionKey)
    {
        public string Name => name;
        public string? Directory => directory;
        public IReadOnlyList<ModHandoffOption> Options => options;
        public string OptionKey { get; set; } = optionKey;
        public ModHandoffOption? Option => options.FirstOrDefault(option => option.Key == OptionKey);
    }

    private void StartSave()
    {
        var found = new List<SavePlace>();
        if (view is { } current && current.Plan().Write is { } write)
        {
            var item = current.Target;
            // The mod the effect comes from wins over the gear's, so a save into the gear's wouldn't show.
            if (ItemEffectMod.Above(current.State.Mod, madeMod, modDirectory) is { } above &&
                Place(above.Name, above.Directory, above.Folder, OptionRef.Default, item, meta =>
                    ModHandoffCopies.Options(meta, [item.EffectPath(current.State.EffectId)], above.RelPath, (_, _) => false)) is { } first)
                found.Add(first);
            var paths = write.Files.Keys.DefaultIfEmpty(item.ImcPath).ToList();
            if (modFolder != null &&
                Place(modName, copies == null ? modDirectory : null, modFolder, modOption, item, meta =>
                    copies != null ? copies.Options(paths, string.Empty) : ModHandoffCopies.Options(meta, paths, string.Empty, (_, _) => false)) is { } gear)
                found.Add(gear);
        }
        places = found;
        saveInto = found.FirstOrDefault();
        openSave = true;
    }

    /// <summary>
    /// The mod in <paramref name="folder"/> as a place to save, on the option with the item's effect file, else <paramref name="own"/>;
    /// null when it can't be read.
    /// </summary>
    private SavePlace? Place(string name, string? directory, string folder, OptionRef own, ItemEffectTarget item,
        Func<PenumbraModMeta, IReadOnlyList<ModHandoffOption>> read)
    {
        try
        {
            PenumbraModMeta meta;
            lock (global::InstantEdit.Studio.Services.Project.ModFiles.Gate)
                meta = PenumbraModMeta.Load(folder);
            // An option the item's IMC rows can't be saved into (the save checks again) shows why.
            List<ModHandoffOption> options = [.. read(meta).Select(option =>
                option.Block == null && ItemEffectModWrite.Problem(meta, OptionRef.Parse(option.Key), item) is { } problem
                    ? option with { Block = problem }
                    : option)];
            var key = own.Serialize();
            var start = options.FirstOrDefault(option => option.UsesSource) ?? options.FirstOrDefault(option => option.Key == key) ?? options.FirstOrDefault();
            return start == null ? null : new SavePlace(name, directory, options, start.Key);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or Newtonsoft.Json.JsonException)
        {
            log.Debug(e, "The item effect editor couldn't read the options of {Mod}.", folder);
            return null;
        }
    }

    private void DrawSavePopup(ItemEffectsView current)
    {
        ImGui.SetNextWindowSize(new Vector2(Theme.Scaled(380), 0));
        if (!ImGui.BeginPopupModal(SavePopup, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        for (var i = 0; i < places.Count; i++)
        {
            var place = places[i];
            using var id = ImRaii.PushId(i);
            if (ImGui.RadioButton($"Into {place.Name}", saveInto == place))
                saveInto = place;
            using (Lu.Disabled(saveInto != place))
            {
                ImGui.SetNextItemWidth(-1);
                if (ImGui.BeginCombo("##item-effect-option", place.Option?.Label ?? "Choose an option"))
                {
                    foreach (var option in place.Options)
                    {
                        using (Lu.Disabled(option.Block != null))
                            if (ImGui.Selectable(option.Label, option.Key == place.OptionKey))
                                place.OptionKey = option.Key;
                        if (option.Block != null && ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                            Lu.Tooltip(option.Block);
                    }
                    ImGui.EndCombo();
                }
                else if (ComboWheel.Scroll(place.Options, place.Option ?? place.Options[0], out var picked))
                    place.OptionKey = picked.Key;
            }
        }
        if (ImGui.RadioButton("As its own mod", saveInto == null))
            saveInto = null;
        using (Lu.Disabled(saveInto != null))
        {
            ImGui.SetNextItemWidth(-1);
            ImGui.InputTextWithHint("##item-effect-mod-name", "Mod name", ref newModName, 100);
        }
        ImGui.Spacing();
        var ready = saveInto != null ? saveInto.Option is { Block: null } : newModName.Trim().Length > 0;
        if (Lu.IconTextButton(FontAwesomeIcon.Save, "Save", enabled: ready) && current.Plan().Write is { } write)
        {
            Save(current, write);
            ImGui.CloseCurrentPopup();
        }
        ImGui.SameLine();
        if (ImGui.Button("Cancel"))
            ImGui.CloseCurrentPopup();
        ImGui.EndPopup();
    }

    /// <summary>Before another item opens or the window closes with unsaved changes.</summary>
    private void DrawDiscard()
    {
        if (openDiscard)
        {
            openDiscard = false;
            ImGui.OpenPopup(DiscardPopup);
        }
        if (!ImGui.BeginPopupModal(DiscardPopup, ImGuiWindowFlags.AlwaysAutoResize))
            return;
        ImGui.TextColored(Theme.Text, "Discard your unsaved changes?");
        ImGui.Spacing();
        if (ImGui.Button("Discard"))
        {
            var next = afterDiscard;
            afterDiscard = null;
            ImGui.CloseCurrentPopup();
            next?.Invoke();
        }
        ImGui.SameLine();
        if (ImGui.Button("Keep editing"))
        {
            afterDiscard = null;
            ImGui.CloseCurrentPopup();
        }
        ImGui.EndPopup();
    }

    /// <summary>What a save says: <paramref name="saved"/>, then its warnings.</summary>
    private static SaveDone Done(string saved, IEnumerable<string?> warnings, ItemEffectMod? made = null)
    {
        var told = warnings.OfType<string>().ToList();
        return new SaveDone(string.Join(" ", told.Prepend(saved)), told.Count > 0, made);
    }

    private void Save(ItemEffectsView current, ItemEffectWrite write)
    {
        message = string.Empty;
        var index = objectIndex;
        var wears = CanPreview(current);
        var item = current.Target;
        var rows = current.State.Rows;
        var change = current.Change();
        if (saveInto is { Directory: null } window && copies != null)
        {
            // The mod window writes on this thread, after the preview is gone.
            var into = copies;
            var key = window.OptionKey;
            saving = Task.Run(async () =>
            {
                await service.StopAsync(redraw: false).ConfigureAwait(false);
                var save = new ItemEffectSave(rows, change, service.GameImc(item));
                var copy = await framework.RunOnFrameworkThread(() => into.SaveItemEffect(key, save)).ConfigureAwait(false);
                if (copy.Error != null)
                    throw new IOException(copy.Error);
                var redraw = wears ? await service.RedrawAsync(index).ConfigureAwait(false) : null;
                return Done($"Saved into {copy.OptionLabel}.", [redraw]);
            });
            return;
        }
        if (saveInto is { Directory: { } directory } place)
        {
            var option = OptionRef.Parse(place.OptionKey);
            var label = place.Options.Count > 1 ? place.Option?.Label ?? place.Name : place.Name;
            saving = Task.Run(async () =>
            {
                await service.StopAsync(redraw: false).ConfigureAwait(false);
                var warning = await service.SaveIntoModAsync(directory, option, new ItemEffectSave(rows, change, service.GameImc(item))).ConfigureAwait(false);
                return Done($"Saved into {label}.", [warning, await service.RedrawAsync(index).ConfigureAwait(false)]);
            });
            return;
        }
        var name = newModName.Trim();
        var itemLabel = current.ItemName;
        saving = Task.Run(async () =>
        {
            await service.StopAsync(redraw: false).ConfigureAwait(false);
            var (made, warnings) = await service.SaveNewModAsync(name, itemLabel, write, index).ConfigureAwait(false);
            return Done($"Saved as {name}.", [.. warnings, await service.RedrawAsync(index).ConfigureAwait(false)], made);
        });
    }

    // ── Gizmo ────────────────────────────────────────────────────────────────

    /// <summary>The overlay draws: the window shows an effect with one bone, and the gizmo is on.</summary>
    internal bool OverlayWanted => IsOpen && showGizmo && view is { Effect: not null, ShownBone: not null } && saving == null;

    /// <summary>The gizmo is held, so the overlay takes the mouse.</summary>
    internal bool OverlayDragging => gizmoDragging || gizmoOver;

    /// <summary>
    /// The gizmo on the effect's spot (its bone on the character plus the move), Move only, in the character's axes. A drag moves only
    /// the gizmo; letting go adds its move to the edit, and the preview redraws.
    /// </summary>
    internal unsafe void DrawOverlay()
    {
        gizmoOver = false;
        if (view is not { ShownBone: { } boneId } current || ItemEffectBones.Find(boneId) is not { } bone ||
            objectIndex < 0 || objectIndex >= objects.Length || objects[objectIndex] is not { Address: not 0 } actor ||
            !pose.Read(actor.Address) || !pose.Index.TryGetValue(bone.Anchor, out var at) || GameCamera.Read() is not { } camera)
        {
            EndGizmo();
            return;
        }
        var viewport = ImGui.GetMainViewport();
        var modelView = PoseGizmo.World(pose.Position, pose.Rotation, pose.Scale) * camera.View;
        var projection = camera.Projection;
        if (!gizmoDragging)
            dragStart = current.Move;
        var matrix = PoseGizmo.Bone(pose.Positions[at] + dragStart, Quaternion.Identity);
        var before = matrix;
        ImGuizmo.SetID(GizmoId);
        ImGuizmo.BeginFrame();
        ImGuizmo.SetDrawlist();
        ImGuizmo.SetRect(viewport.Pos.X, viewport.Pos.Y, viewport.Size.X, viewport.Size.Y);
        ImGuizmo.SetOrthographic(false);
        ImGuizmo.AllowAxisFlip(false);
        ImGuizmo.Manipulate(ref modelView, ref projection, ImGuizmoOperation.Translate, ImGuizmoMode.World, ref matrix);
        var dragging = ImGuizmo.IsUsing();
        gizmoOver = ImGuizmo.IsOver();
        ImGuizmo.AllowAxisFlip(true);
        ImGuizmo.SetID(NoGizmoId);
        if (dragging || gizmoOver)
            ImGui.SetNextFrameWantCaptureMouse(true);
        dragStart += PoseGizmo.Delta(before, matrix).Move;
        if (dragging)
            gizmoDragging = true;
        else if (gizmoDragging)
        {
            gizmoDragging = false;
            current.SetMove(dragStart);
        }
    }

    /// <summary>Ends a drag the overlay no longer draws: its move so far is kept.</summary>
    internal void EndGizmo()
    {
        if (!gizmoDragging)
            return;
        gizmoDragging = false;
        view?.SetMove(dragStart);
        ImGuizmo.SetID(GizmoId);
        ImGuizmo.Enable(false);
        ImGuizmo.Enable(true);
        ImGuizmo.SetID(NoGizmoId);
    }

    public void Dispose() => service.Dispose();
}
