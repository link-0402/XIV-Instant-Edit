using System.Numerics;
using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.ItemEffects;

namespace InstantEdit.Ui.ItemEffects;

/// <summary>
/// The Item effects window's edit of one item: the item as it was read, the effect chosen for it (or its own), the bone it sits on,
/// how far it is moved, the sounds it plays and their edits, the movement sound, and the IMC edits and files that make it. No Dalamud
/// type: the offline suite checks it.
/// </summary>
internal sealed class ItemEffectsView
{
    /// <summary>The sound slot of an effect that plays none: a sound picked there is added to it.</summary>
    public const string NoSound = "";

    private static readonly IReadOnlyDictionary<string, byte[]> NoFiles = new Dictionary<string, byte[]>();
    private readonly Dictionary<string, ItemEffectSound> sounds = new(StringComparer.OrdinalIgnoreCase);
    // Each slot's sound edit (its sound entry 0, the one the emitter plays) with the bytes it starts from, and the audio its added sounds play.
    private readonly Dictionary<string, (byte[] Original, TimelineSoundEdit Edit)> soundEdits = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte[]> soundImports = new(StringComparer.OrdinalIgnoreCase);
    private (int Revision, ItemEffectWrite? Write, string? Error)? planned;
    private (byte[]? Effect, IReadOnlyList<string> Slots) slots = (null, []);

    public ItemEffectsView(ItemEffectTarget target, string itemName, ItemEffectState state)
    {
        Target = target;
        ItemName = itemName;
        State = state;
    }

    public ItemEffectTarget Target { get; }

    public string ItemName { get; }

    /// <summary>The item as it was read.</summary>
    public ItemEffectState State { get; private set; }

    /// <summary>The effect chosen in place of the item's own; null keeps the item's.</summary>
    public ItemEffectSource? Chosen { get; private set; }

    public string? ChosenLabel { get; private set; }

    /// <summary>The chosen effect is the sound-only carrier, which shows nothing and needs a picked sound.</summary>
    public bool SoundOnly { get; private set; }

    public const string SoundOnlyLabel = "Sound only (no visual)";

    /// <summary>The carrier sits on Body centre: a measured gear bind point.</summary>
    public const int SoundOnlyBone = 30;

    /// <summary>The item's effect is taken off.</summary>
    public bool Removed { get; private set; }

    /// <summary>The bone the effect is moved to; null keeps the effect's own.</summary>
    public int? Bone { get; private set; }

    /// <summary>How far the effect is moved, in the character's axes.</summary>
    public Vector3 Move { get; private set; }

    /// <summary>The movement sound set here; null keeps the item's.</summary>
    public byte? Sound { get; private set; }

    /// <summary>Counts changes, so a preview knows when it is out of date.</summary>
    public int Revision { get; private set; }

    /// <summary>The effect file the edit starts from: the chosen one, else the item's; null without one or once removed.</summary>
    public byte[]? Effect => Removed ? null : Chosen?.Effect ?? State.Effect;

    /// <summary>The item has an effect id, so Remove effect does something.</summary>
    public bool CanRemove => !Removed && (Chosen != null || State.Rows.Ids.Count > 0);

    /// <summary>The bone the effect's binders share; null when it has none, uses several or can't be read.</summary>
    public int? EffectBone
    {
        get
        {
            try { return Effect is { } effect ? ItemEffectFile.Bone(effect) : null; }
            catch (InvalidDataException) { return null; }
        }
    }

    /// <summary>The effect sits on several bones, so it can't be moved to another one.</summary>
    public bool SeveralBones
    {
        get
        {
            try { return Effect is { } effect && ItemEffectFile.Bones(effect).Distinct().Count() > 1; }
            catch (InvalidDataException) { return false; }
        }
    }

    /// <summary>The bone shown: the one chosen, else the effect's own.</summary>
    public int? ShownBone => Bone ?? EffectBone;

    /// <summary>The movement sound shown: the one set here, else the item's (the first row's when the rows differ).</summary>
    public byte ShownSound => Sound ?? State.Rows.Sound ?? State.Rows.Rows.FirstOrDefault()?.Entry.SoundId ?? 0;

    /// <summary>
    /// The effect's sound slots: the sounds it plays, else <see cref="NoSound"/> to add one; none without an effect or when it can't
    /// be read.
    /// </summary>
    public IReadOnlyList<string> SoundSlots
    {
        get
        {
            var effect = Effect;
            if (!ReferenceEquals(slots.Effect, effect))
            {
                IReadOnlyList<string> found = [];
                try { found = effect == null ? [] : ItemEffectFile.Sounds(effect) is { Count: > 0 } played ? played : [NoSound]; }
                catch (Exception e) when (e is InvalidDataException or ArgumentException or OverflowException) { }
                slots = (effect, found);
            }
            return slots.Slots;
        }
    }

    /// <summary>The sound picked for <paramref name="slot"/>; null keeps the effect's own.</summary>
    public ItemEffectSound? SoundFor(string slot) => sounds.GetValueOrDefault(slot);

    /// <summary>Plays <paramref name="sound"/> in <paramref name="slot"/>; null goes back to the effect's own. The slot's edit goes.</summary>
    public void SetEffectSound(string slot, ItemEffectSound? sound)
    {
        if (sound == null)
            sounds.Remove(slot);
        else
            sounds[slot] = sound;
        soundEdits.Remove(slot);
        Revision++;
    }

    /// <summary>The game path of the sound <paramref name="slot"/> plays: the picked one's, else the effect's own.</summary>
    public string SoundPath(string slot) => SoundFor(slot)?.GamePath ?? slot;

    /// <summary>
    /// The bytes of <paramref name="slot"/>'s sound the edit already holds: a picked file, else a library effect's copy. Null when it
    /// is read where the character (or the mod) finds it.
    /// </summary>
    public byte[]? KnownSoundFile(string slot) => SoundFor(slot)?.File ?? Chosen?.Files.GetValueOrDefault(SoundPath(slot));

    /// <summary>The edit of <paramref name="slot"/>'s sound and the bytes it starts from; null without one.</summary>
    public (byte[] Original, TimelineSoundEdit Edit)? SoundEditFor(string slot) => soundEdits.TryGetValue(slot, out var edit) ? edit : null;

    /// <summary>Edits <paramref name="slot"/>'s sound, read as <paramref name="original"/>.</summary>
    public void SetSoundEdit(string slot, byte[] original, TimelineSoundEdit edit)
    {
        soundEdits[slot] = (original, edit);
        Revision++;
    }

    /// <summary>Keeps an imported sound file a sound edit adds or puts in place of one of its sounds, by its game path.</summary>
    public void AddSoundImport(string gamePath, byte[] scd) => soundImports[gamePath] = scd;

    /// <summary>An imported sound file by its game path; null when there is none.</summary>
    public byte[]? SoundImport(string gamePath) => soundImports.GetValueOrDefault(gamePath);

    /// <summary>
    /// <paramref name="slot"/>'s edited sound, written under a new path; null without an edit or when the edit leaves the sound as it was.
    /// </summary>
    /// <exception cref="InvalidDataException">The edit can't be written; the message is for the user.</exception>
    private (string Path, byte[] Bytes)? EditedSound(string slot)
    {
        if (!soundEdits.TryGetValue(slot, out var edit))
            return null;
        byte[] bytes;
        try { bytes = TimelineSoundEdits.ApplyModel(edit.Original, 0, edit.Edit, SoundImport).Bytes; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException) { throw new InvalidDataException(e.Message); }
        return ReferenceEquals(bytes, edit.Original) ? null : (TimelineImports.SoundPath(Path.GetFileName(SoundPath(slot)), bytes), bytes);
    }

    private void ClearSounds()
    {
        sounds.Clear();
        soundEdits.Clear();
        soundImports.Clear();
    }

    public string EffectLabel => Removed ? "None" : ChosenLabel ?? (State.Effect != null ? "This item's effect" : State.Rows.Ids.Count > 0 ? "This item's effect (unreadable)" : "None");

    /// <summary>Chooses an effect that shows nothing and only carries the sound picked in its Sound row.</summary>
    public void ChooseSoundOnly()
    {
        Choose(new ItemEffectSource(ItemEffectFile.SoundCarrier(SoundOnlyBone), NoFiles), SoundOnlyLabel);
        SoundOnly = true;
    }

    public void Choose(ItemEffectSource source, string label)
    {
        Chosen = source;
        ChosenLabel = label;
        SoundOnly = false;
        Removed = false;
        Bone = null;
        ClearSounds();
        Revision++;
    }

    /// <summary>Goes back to the item's own effect, keeping the bone and move.</summary>
    public void KeepOwn()
    {
        Chosen = null;
        ChosenLabel = null;
        SoundOnly = false;
        Removed = false;
        ClearSounds();
        Revision++;
    }

    public void Remove()
    {
        Chosen = null;
        ChosenLabel = null;
        SoundOnly = false;
        Removed = true;
        Bone = null;
        Move = Vector3.Zero;
        ClearSounds();
        Revision++;
    }

    public void Attach(int bone)
    {
        Bone = bone == EffectBone ? null : bone;
        Revision++;
    }

    public void SetMove(Vector3 move)
    {
        if (move == Move)
            return;
        Move = move;
        Revision++;
    }

    public void SetSound(byte sound)
    {
        Sound = sound == State.Rows.Sound ? null : sound;
        Revision++;
    }

    /// <summary>Drops every change.</summary>
    public void Revert()
    {
        Chosen = null;
        ChosenLabel = null;
        SoundOnly = false;
        Removed = false;
        Bone = null;
        Move = Vector3.Zero;
        Sound = null;
        ClearSounds();
        Revision++;
    }

    /// <summary>Starts over from the item as read again (after a save).</summary>
    public void Reload(ItemEffectState state)
    {
        State = state;
        Revert();
    }

    /// <summary>The change as the plan takes it.</summary>
    /// <exception cref="InvalidDataException">The effect can't be moved or re-attached; the message is for the user.</exception>
    public ItemEffectChange Change()
    {
        if (Removed)
            return new ItemEffectChange(null, State.Rows.Ids.Count > 0, NoFiles, Sound);
        if (SoundOnly && sounds.Count == 0)
            throw new InvalidDataException("Pick a sound for the sound-only effect.");
        byte[]? effect = null;
        var files = Chosen?.Files ?? NoFiles;
        if ((Chosen?.Effect ?? State.Effect) is { } start)
        {
            var built = ItemEffectFile.Build(start, Move, Bone);
            var edited = soundEdits.Keys.Select(slot => (Slot: slot, Made: EditedSound(slot))).Where(e => e.Made != null)
                .ToDictionary(e => e.Slot, e => e.Made!.Value, StringComparer.OrdinalIgnoreCase);
            if (sounds.Count > 0 || edited.Count > 0)
            {
                // The effect copy plays each picked or edited sound from that sound's own path, so nothing else using the old one changes.
                var withSounds = new Dictionary<string, byte[]>(files, StringComparer.OrdinalIgnoreCase);
                foreach (var slot in sounds.Keys.Union(edited.Keys, StringComparer.OrdinalIgnoreCase).ToList())
                {
                    // An edited sound is written whole under its new path; the pick it was made from isn't needed.
                    var (path, file) = edited.TryGetValue(slot, out var made) ? (made.Path, made.Bytes) : (sounds[slot].GamePath, sounds[slot].File);
                    built = slot == NoSound ? ItemEffectFile.AddSound(built, path) : ItemEffectFile.SwapSound(built, slot, path);
                    // A library effect's own copy of the old sound would still be mapped, changing it for everything else.
                    withSounds.Remove(slot);
                    if (file != null)
                        withSounds[path] = file;
                }
                files = withSounds;
            }
            if (Chosen != null || !ReferenceEquals(built, start))
                effect = built;
        }
        // The item's own effect, edited, changes only the rows that show it.
        return new ItemEffectChange(effect, false, files, Sound, Chosen == null && State.EffectId > 0 ? State.EffectId : null);
    }

    /// <summary>What the edit writes, or why it can't be written; worked out once per change.</summary>
    public (ItemEffectWrite? Write, string? Error) Plan()
    {
        if (planned is { } kept && kept.Revision == Revision)
            return (kept.Write, kept.Error);
        ItemEffectWrite? write = null;
        string? error = null;
        try { write = ItemEffectPlan.Write(State.Rows, Change()); }
        catch (InvalidDataException e) { error = e.Message; }
        planned = (Revision, write, error);
        return (write, error);
    }

    /// <summary>The edit changes the item.</summary>
    public bool Changed => Plan() is { Write: { IsEmpty: false } } or { Error: not null };
}
