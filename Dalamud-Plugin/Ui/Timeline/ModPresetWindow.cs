using System.Collections.Immutable;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Motion;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Studio.Models;

namespace InstantEdit.Ui.Timeline;

/// <summary>
/// Apply preset to a mod, opened from the bone lane's menu: a layer preset, a mod, and the mod's animations by option to tick. Apply saves the preset's
/// layers into each ticked one, on or off in Penumbra, as one batch the window or the Save history undoes. Reads and saves run on workers and are polled
/// here; a run goes on with the window closed.
/// </summary>
internal sealed class ModPresetWindow : LinkUi.ToolWindow, IDisposable
{
    // The mod as read: its animations, the character they are read for, and which options are on in its collection.
    private sealed record Loaded((string Directory, string Name, string Root) Mod, ModPresetList List, ModFileActor Actor, bool Enabled,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? Picks, DateTime Written);

    // How long the redraw a stopped preview made may take: the run's own waits for it.
    private static readonly TimeSpan RedrawEnds = TimeSpan.FromSeconds(2);

    private readonly TimelineWindow timeline;
    private readonly Func<AnimationEditService?> animations;

    private ImmutableArray<(string Directory, string Name, string Root)> mods = [];
    private Task<ImmutableArray<(string Directory, string Name, string Root)>>? modsTask;
    private string modFilter = string.Empty;
    // The mod to pick once the list is in: the open clip's.
    private string? wanted;
    private (string Directory, string Name, string Root)? mod;

    private Loaded? loaded;
    private Task<Loaded>? reading;
    // The list a read replaces, whose ticks stay.
    private ModPresetList? replaced;
    private CancellationTokenSource readCancel = new();
    private string? error;

    private string? presetName;
    private (LayerPreset Preset, ImmutableArray<MotionLayer> Layers, string? Note)? chosen;

    // When the shown mod's meta.json is looked at next: a save or an undo elsewhere renames files in it.
    private long nextLook;
    private const int LookEvery = 1000;

    // When playback was last stopped for a save, and whether the plugin is going.
    private long stoppedAt;
    private volatile bool disposed;

    private ModPresetRun? run;
    private Task? undoing;

    internal ModPresetWindow(TimelineWindow timeline, Func<AnimationEditService?> animations)
        : base("Apply preset to a mod###XIVInstantEditModPresets", ImGuiWindowFlags.NoScrollbar | ImGuiWindowFlags.NoScrollWithMouse)
    {
        this.timeline = timeline;
        this.animations = animations;
        Size = new Vector2(680, 520);
        SizeCondition = ImGuiCond.FirstUseEver;
        SizeConstraints = new WindowSizeConstraints
        {
            MinimumSize = new Vector2(480, 300),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
        AllowPinning = true;
        RespectCloseHotkey = true;
    }

    /// <summary>Opens the window, on <paramref name="modDirectory"/> (the open clip's mod) unless a run is there to look at.</summary>
    internal void Open(string? modDirectory)
    {
        IsOpen = true;
        BringToFront();
        if (run != null)
            return;
        wanted = modDirectory ?? mod?.Directory;
        ReadMods();
    }

    public void Dispose()
    {
        disposed = true;
        run?.Cancel();
        readCancel.Cancel();
        readCancel.Dispose();
    }

    private void ReadMods()
    {
        if (modsTask == null && animations() is { } service)
            modsTask = service.InstalledModsAsync();
    }

    protected override void DrawContent()
    {
        if (animations() is not { } service)
        {
            Lu.EmptyState(FontAwesomeIcon.Film, "Animation editing is unavailable");
            return;
        }
        Poll(service);
        DrawPreset(service);
        DrawMod();
        if (error != null)
            Lu.Banner("##mod-preset-error", LinkUi.Severity.Error, error);
        var unsaved = mod is { } open ? timeline.UnsavedModFiles(open.Directory) : [];
        string? Blocked(ModAnimationRow row) => row.Files.Any(file => unsaved.Contains(file.RelativePath)) ? "Unsaved changes in the Timeline" : null;
        var footer = ImGui.GetFrameHeightWithSpacing() + ImGui.GetStyle().ItemSpacing.Y * 2;
        using (var child = ImRaii.Child("##mod-preset-list", new Vector2(0, Math.Max(1, ImGui.GetContentRegionAvail().Y - footer)), true))
            if (child.Success)
                DrawList(Blocked);
        DrawFooter(service, Blocked);
    }

    // ---- What finished since the last frame ----

    private void Poll(AnimationEditService service)
    {
        if (modsTask is { IsCompleted: true } listed)
        {
            modsTask = null;
            if (listed.IsCompletedSuccessfully)
                mods = listed.Result;
            else
                error = Reason(listed.Exception);
            if (wanted is { } directory && run == null)
            {
                wanted = null;
                var found = mods.Where(item => string.Equals(item.Directory, directory, StringComparison.OrdinalIgnoreCase)).ToList();
                if (found.Count > 0)
                    Pick(service, found[0]);
            }
        }
        if (reading is { IsCompleted: true } read)
        {
            reading = null;
            if (read.IsCompletedSuccessfully)
            {
                loaded = read.Result;
                if (replaced != null)
                    loaded.List.TakeTicks(replaced);
                Inspect(service, loaded);
            }
            else if (!read.IsCanceled)
            {
                error = Reason(read.Exception);
                loaded = null;
            }
            replaced = null;
        }
        if (loaded is { } shown && run == null && reading == null && !service.Busy && Environment.TickCount64 >= nextLook)
        {
            nextLook = Environment.TickCount64 + LookEvery;
            if (Written(shown.Mod.Root) != shown.Written)
                Read(service, shown.Mod, shown.List);
        }
        if (undoing is { IsCompleted: true })
        {
            undoing = null;
            if (service.LastFailed)
                error = service.Status;
            else
            {
                run = null;
                if (mod is { } same)
                    Read(service, same, loaded?.List);
            }
        }
    }

    private static string Reason(AggregateException? failed) => failed?.GetBaseException().Message ?? "The mod can't be read.";

    private static DateTime Written(string root) => File.GetLastWriteTimeUtc(Path.Combine(root, "meta.json"));

    // ---- Reading a mod ----

    private void Pick(AnimationEditService service, (string Directory, string Name, string Root) picked)
    {
        mod = picked;
        Read(service, picked, null);
    }

    /// <summary>Reads <paramref name="picked"/>'s animations; again with <paramref name="keep"/>, its list until now, which stays on screen and hands on its ticks.</summary>
    private void Read(AnimationEditService service, (string Directory, string Name, string Root) picked, ModPresetList? keep)
    {
        StopReading();
        if (keep == null)
            loaded = null;
        error = null;
        replaced = keep;
        var token = readCancel.Token;
        var character = timeline.CharacterIndex;
        reading = Task.Run(async () =>
        {
            var written = Written(picked.Root);
            var list = new ModPresetList(service.ModAnimations(picked.Root));
            var actor = await service.ModFileActorAsync(character, token);
            var enabled = await service.ModEnabledAsync(actor.Collection, picked.Directory);
            var picks = enabled ? await service.ModSettingsAsync(actor.Collection, picked.Directory) : null;
            token.ThrowIfCancellationRequested();
            return new Loaded(picked, list, actor, enabled, picks, written);
        }, token);
    }

    private void StopReading()
    {
        readCancel.Cancel();
        readCancel.Dispose();
        readCancel = new CancellationTokenSource();
        reading = null;
    }

    /// <summary>Reads each file in turn, in the background: the rows fill in as it goes.</summary>
    private void Inspect(AnimationEditService service, Loaded shown)
    {
        var token = readCancel.Token;
        _ = Task.Run(async () =>
        {
            foreach (var (row, file) in shown.List.Rows.SelectMany(row => row.Files.Select(file => (row, file))))
                shown.List.Post(file.RelativePath, await service.InspectModFileAsync(shown.Actor, Pinned(shown.Mod, file), row.Key, token));
        }, token);
    }

    private static PinnedModFile Pinned((string Directory, string Name, string Root) mod, ModAnimationFile file) =>
        new(mod.Directory, mod.Root, mod.Name, file.RelativePath, file.GamePaths);

    // ---- The preset and the mod ----

    private void DrawPreset(AnimationEditService service)
    {
        var library = service.LayerPresets;
        var presets = library.List;
        if (presetName == null || !library.Contains(presetName))
            presetName = presets.Count > 0 ? presets[0].Name : null;
        var preset = presetName == null ? null : library.Get(presetName);
        if (preset == null)
            chosen = null;
        else if (!ReferenceEquals(chosen?.Preset, preset))
            chosen = (preset, ModPresetLayers.Usable(preset).Layers, ModPresetLayers.Note(preset));

        Heading("Preset");
        ImGui.SetNextItemWidth(Theme.Scaled(280));
        using (ImRaii.Disabled(run != null))
        using (var combo = ImRaii.Combo("##mod-preset-pick", preset == null ? "No presets saved" : Label(preset.Name, preset.Layers.Length)))
        {
            if (combo.Success)
            {
                foreach (var entry in presets)
                    if (ImGui.Selectable($"{Label(entry.Name, entry.Layers)}###{entry.Name}", entry.Name == presetName))
                        presetName = entry.Name;
            }
            else if (run == null && LinkUi.ComboWheel.Scroll(presets.Select(entry => entry.Name).ToList(), presetName ?? string.Empty, out var picked))
                presetName = picked;
        }
        if ((preset == null ? "Save layers as a preset first." : chosen?.Note) is not { } note)
            return;
        ImGui.SameLine(0, Theme.Gap);
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(chosen is { Layers.IsEmpty: false } ? Theme.Hint : Theme.Warning, note);
    }

    private static string Label(string name, int layers) => $"{name} ({(layers == 1 ? "1 layer" : $"{layers} layers")})";

    private void DrawMod()
    {
        Heading("Mod");
        ImGui.SetNextItemWidth(Theme.Scaled(280));
        using (ImRaii.Disabled(run != null))
        {
            using (var combo = ImRaii.Combo("##mod-preset-mod", mod?.Name ?? (modsTask != null ? "Reading the mod list" : "Choose a mod")))
            {
                if (combo.Success)
                    DrawMods();
                else if (run == null && mods.Length > 0 && LinkUi.ComboWheel.Steps() is var steps and not 0)
                    PickMod(LinkUi.ComboWheel.Pick(mods, item => item.Directory == mod?.Directory, steps));
            }
            ImGui.SameLine(0, Theme.Gap);
            using (ImRaii.Disabled(loaded == null))
            {
                if (ImGui.Button("All##mod-preset-all"))
                    tickAll = true;
                ImGui.SameLine(0, Theme.Gap);
                if (ImGui.Button("None##mod-preset-none"))
                    loaded?.List.TickNone();
            }
        }
    }

    // All was pressed: the list ticks them, which knows the files open with unsaved changes.
    private bool tickAll;

    private void DrawMods()
    {
        if (ImGui.IsWindowAppearing())
        {
            ReadMods();
            ImGui.SetKeyboardFocusHere();
        }
        ImGui.SetNextItemWidth(-1);
        ImGui.InputTextWithHint("##mod-preset-filter", "Search mods", ref modFilter, 128);
        var filter = modFilter.Trim();
        var shown = filter.Length == 0 ? mods : [.. mods.Where(item => item.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
                                                                      item.Directory.Contains(filter, StringComparison.OrdinalIgnoreCase))];
        var clipper = ImGui.ImGuiListClipper();
        try
        {
            clipper.Begin(shown.Length, -1);
            while (clipper.Step())
                for (var index = clipper.DisplayStart; index < clipper.DisplayEnd; index++)
                {
                    using var id = ImRaii.PushId(index);
                    if (ImGui.Selectable(shown[index].Name, shown[index].Directory == mod?.Directory))
                        PickMod(shown[index]);
                }
            clipper.End();
        }
        finally
        {
            clipper.Destroy();
        }
    }

    private void PickMod((string Directory, string Name, string Root) picked)
    {
        if (picked.Directory != mod?.Directory && animations() is { } service)
            Pick(service, picked);
    }

    private static void Heading(string text)
    {
        ImGui.AlignTextToFramePadding();
        ImGui.TextColored(Theme.Hint, text);
        ImGui.SameLine(Theme.Scaled(64));
    }

    // ---- The animations ----

    private void DrawList(Func<ModAnimationRow, string?> blocked)
    {
        if (loaded is not { } shown)
        {
            tickAll = false;
            if (reading != null || modsTask != null)
                Lu.EmptyState(FontAwesomeIcon.Film, "Reading the mod");
            else if (error == null)
                Lu.EmptyState(FontAwesomeIcon.Film, "Choose a mod");
            return;
        }
        if (shown.List.Groups.IsEmpty)
        {
            Lu.HintWrapped("This mod has no animations.");
            return;
        }
        IReadOnlyCollection<MotionLayer> layers = chosen?.Layers ?? [];
        if (tickAll)
        {
            tickAll = false;
            shown.List.TickAll(layers, blocked);
        }
        using var table = ImRaii.Table("##mod-preset-rows", 4, ImGuiTableFlags.SizingStretchProp | ImGuiTableFlags.PadOuterX);
        if (!table.Success)
            return;
        ImGui.TableSetupColumn("name", ImGuiTableColumnFlags.WidthStretch, 3);
        ImGui.TableSetupColumn("races", ImGuiTableColumnFlags.WidthStretch, 1.6f);
        ImGui.TableSetupColumn("length", ImGuiTableColumnFlags.WidthFixed, Theme.Scaled(56));
        ImGui.TableSetupColumn("note", ImGuiTableColumnFlags.WidthStretch, 2.2f);
        foreach (var group in shown.List.Groups)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextColored(Theme.Accent, group.Title);
            if (Off(shown, group))
            {
                ImGui.TableNextColumn();
                ImGui.TextColored(Theme.Hint, "off in Penumbra");
            }
            foreach (var row in group.Rows)
                DrawRow(shown.List, row, layers, blocked);
        }
    }

    /// <summary>Whether <paramref name="group"/>'s files don't play now: the mod is off, or its option isn't picked. Combined options count as on with the mod.</summary>
    private static bool Off(Loaded shown, ModAnimationGroup group) =>
        !shown.Enabled || group is { Group: { } name, Option: { } option } && !(shown.Picks?.GetValueOrDefault(name)?.Contains(option) ?? false);

    private void DrawRow(ModPresetList list, ModAnimationRow row, IReadOnlyCollection<MotionLayer> layers, Func<ModAnimationRow, string?> blocked)
    {
        using var id = ImRaii.PushId(row.Id);
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        var can = list.CanTick(row, blocked);
        var ticked = list.Ticked(row) && (can || run != null);
        using (ImRaii.Disabled(run != null || !can))
            if (Lu.Checkbox(row.Name, ref ticked))
                list.Tick(row, ticked);
        ImGui.TableNextColumn();
        ImGui.TextColored(Theme.Hint, ModAnimationList.RacesText(row.Races));
        if (row.Races.Length is > 1 and < 18 && ImGui.IsItemHovered())
            ImGui.SetTooltip(string.Join("\n", row.Races.Select(RaceInfo.NameOf)));
        ImGui.TableNextColumn();
        if (list.Seconds(row) is { } seconds)
            ImGui.TextColored(Theme.Hint, FormattableString.Invariant($"{seconds:0.0} s"));
        ImGui.TableNextColumn();
        if (run?.Find(row) is { State: not ModPresetState.Waiting } stands)
        {
            var (colour, text) = stands.State switch
            {
                ModPresetState.Saving => (Theme.Warning, "Saving"),
                ModPresetState.Saved => (Theme.Success, "Saved"),
                _ => (Theme.Error, stands.Error ?? "Not saved."),
            };
            Note(colour, text);
        }
        else if (list.Note(row, layers, blocked) is { } note)
            Note(note.Problem ? Theme.Error : Theme.Hint, note.Text);
    }

    private static void Note(Vector4 colour, string text)
    {
        ImGui.TextColored(colour, text);
        if (ImGui.CalcTextSize(text).X > ImGui.GetColumnWidth() && ImGui.IsItemHovered())
            ImGui.SetTooltip(text);
    }

    // ---- Apply, and what it did ----

    private void DrawFooter(AnimationEditService service, Func<ModAnimationRow, string?> blocked)
    {
        if (run is not { } current)
        {
            var rows = loaded?.List.Chosen(blocked) ?? [];
            var ready = rows.Length > 0 && chosen is { Layers.IsEmpty: false } && reading == null && !service.Busy;
            if (Lu.PrimaryButton(rows.Length == 1 ? "Apply to 1 animation###mod-preset-apply" : $"Apply to {rows.Length} animations###mod-preset-apply", enabled: ready))
                Apply(service, loaded!, rows, chosen!.Value.Preset, chosen.Value.Layers);
            ImGui.SameLine(0, Theme.Gap);
            ImGui.AlignTextToFramePadding();
            ImGui.TextColored(Theme.Hint, "Saves into the mod.");
            return;
        }
        ImGui.AlignTextToFramePadding();
        if (current.Running)
        {
            ImGui.TextColored(Theme.Hint, $"Saving {current.Position} of {current.Total}");
            ImGui.SameLine(0, Theme.Gap);
            if (ImGui.Button("Cancel##mod-preset-cancel"))
                current.Cancel();
            return;
        }
        var saved = current.Saved;
        ImGui.TextColored(saved == current.Total ? Theme.Success : Theme.Warning, $"{saved} of {current.Total} saved.");
        using (ImRaii.Disabled(undoing != null || service.Busy))
        {
            if (saved < current.Total)
            {
                ImGui.SameLine(0, Theme.Gap);
                if (ImGui.Button("Try again##mod-preset-again"))
                {
                    error = null;
                    StopPlayback();
                    current.Start();
                }
            }
            if (current.AnySaved)
            {
                ImGui.SameLine(0, Theme.Gap);
                if (ImGui.Button("Undo all##mod-preset-undo"))
                    Undo(service, current);
            }
            ImGui.SameLine(0, Theme.Gap);
            if (ImGui.Button("Done##mod-preset-done"))
            {
                run = null;
                // The saved files have new names in the mod.
                if (mod is { } same)
                    Read(service, same, null);
            }
        }
    }

    private void Apply(AnimationEditService service, Loaded shown, ImmutableArray<ModAnimationRow> rows, LayerPreset preset, ImmutableArray<MotionLayer> layers)
    {
        // The rows still being read wait: each save reads its own file.
        StopReading();
        error = null;
        StopPlayback();
        var character = timeline.CharacterIndex;
        var (measureBody, readSkin) = (timeline.MeasureClipBody, timeline.ReadImpactBody);
        // Read once by the first save that needs them, for the whole run: your character, its body and, for each skeleton, the skin hands hit.
        ModFileActor? actor = null;
        ClipBody? body = null;
        var skins = new Dictionary<string, ImpactBody>(StringComparer.Ordinal);

        async Task<TimelineDocument> WithPreset(AnimationTimelineSource source, CancellationToken token)
        {
            if (body == null && ModPresetLayers.NeedsBody(layers))
                body = (await (measureBody ?? throw new InvalidOperationException(ClipMeasure.Unreadable))(token)).Body;
            ImpactBody? skin = null;
            if (ModPresetLayers.NeedsSkin(layers))
            {
                var skeleton = source.Clip.Resolution?.Selected?.Skeleton;
                if (readSkin == null || skeleton == null)
                    throw new InvalidOperationException(ImpactMeasure.Unreadable);
                if (!skins.TryGetValue(skeleton.Fingerprint, out skin))
                    skins[skeleton.Fingerprint] = skin = await readSkin(character, null, skeleton, token);
            }
            return ModPresetLayers.Add(source.Document!, preset, layers, body, skin);
        }

        run = new ModPresetRun([.. rows.Select(row => (row, shown.List.Files(row)))], async (row, file, batch, token) =>
        {
            actor ??= await service.ModFileActorAsync(character, token);
            return await service.EditModFileAsync(actor, Pinned(shown.Mod, file), row.Key, WithPreset, batch, token);
        }, async () =>
        {
            var left = RedrawEnds - TimeSpan.FromMilliseconds(Environment.TickCount64 - stoppedAt);
            if (left > TimeSpan.Zero)
                await Task.Delay(left);
            if (!disposed)
                await service.RedrawForModFilesAsync(character);
        });
        run.Start();
    }

    private void StopPlayback()
    {
        timeline.StopEveryPlayback();
        stoppedAt = Environment.TickCount64;
    }

    private void Undo(AnimationEditService service, ModPresetRun current)
    {
        error = null;
        var saves = AnimationEditService.BatchJournals(service.Recovery, current.Batch);
        if (saves.Count > 0 && timeline.HistoryUndoBlock(saves) is { } why)
        {
            error = why;
            return;
        }
        // An open clip one of them wrote reads its file again once the undo ends.
        timeline.HistoryUndoing(saves);
        undoing = service.UndoBatch(current.Batch);
        if (undoing == null)
            error = AnimationEditService.ModFileBusy;
    }
}
