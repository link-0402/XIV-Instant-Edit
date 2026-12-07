using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using InstantEdit.Services.Animations;
using InstantEdit.Services.Animations.Timeline;

namespace InstantEdit.Services.ItemEffects;

/// <summary>
/// A gear item's effect file (AVFX) as the item effect editor changes it. Its binders pick the bone they sit on by the
/// bind point id (BPID) of each property block (PrpS, Prp1, Prp2, PrpG); a gear effect's blocks are caster, ByName with a
/// placeholder name, so the id alone picks the bone (measured 2026-12-01). Moving reuses the Timeline's binder move.
/// </summary>
internal static class ItemEffectFile
{
    private static readonly HashSet<string> BinderBlocks = new(StringComparer.Ordinal) { "PrpS", "Prp1", "Prp2", "PrpG" };

    /// <summary>The bind point id of every binder property block that has one, in file order.</summary>
    /// <exception cref="InvalidDataException">The file isn't an effect it can read.</exception>
    public static IReadOnlyList<int> Bones(byte[] avfx) => [.. Leaves(avfx).Select(at => BinaryPrimitives.ReadInt32LittleEndian(avfx.AsSpan(at)))];

    /// <summary>The one bone every binder sits on; null when the file has none or uses several.</summary>
    public static int? Bone(byte[] avfx) => Bones(avfx).Distinct().ToList() is [var only] ? only : null;

    /// <summary><paramref name="avfx"/> with every binder sitting on <paramref name="bone"/>; the same length, only the ids change.</summary>
    /// <exception cref="InvalidDataException">The file has no binder, or its binders sit on several bones.</exception>
    public static byte[] Reattach(byte[] avfx, int bone)
    {
        var leaves = Leaves(avfx);
        if (leaves.Count == 0)
            throw new InvalidDataException("This effect isn't attached to a bone.");
        if (leaves.Select(at => BinaryPrimitives.ReadInt32LittleEndian(avfx.AsSpan(at))).Distinct().Count() > 1)
            throw new InvalidDataException("This effect is attached to multiple bones.");
        var output = (byte[])avfx.Clone();
        foreach (var at in leaves)
            BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(at), bone);
        return output;
    }

    /// <summary>
    /// The effect for the item: <paramref name="source"/> moved by <paramref name="move"/> metres (on its binders' positions,
    /// or its root offset when it has no binder) and, when <paramref name="bone"/> is set, re-attached to that bone.
    /// </summary>
    /// <exception cref="InvalidDataException">The file can't be read, or it can't be moved or re-attached that way.</exception>
    public static byte[] Build(byte[] source, Vector3 move, int? bone)
    {
        var moved = move == Vector3.Zero ? source : TimelineEffectLooks.Apply(source, new TimelineEffectEdit { Move = move });
        return bone is { } id && Bone(moved) != id ? Reattach(moved, id) : moved;
    }

    /// <summary>The sounds the effect's emitters play, each once, in file order.</summary>
    /// <exception cref="InvalidDataException">The file isn't an effect it can read.</exception>
    public static IReadOnlyList<string> Sounds(byte[] avfx) => AnimationDependencies.ReadVfxPaths(avfx).Sounds;

    /// <summary><paramref name="avfx"/> with every emitter that plays <paramref name="from"/> playing the first sound of <paramref name="to"/>.</summary>
    /// <exception cref="InvalidDataException">The effect doesn't play <paramref name="from"/>, or can't be read.</exception>
    public static byte[] SwapSound(byte[] avfx, string from, string to)
    {
        var output = WithEmitterSound(avfx, (_, sound) => sound != null && sound.Equals(from, StringComparison.OrdinalIgnoreCase), to);
        return output ?? throw new InvalidDataException($"The effect doesn't play {Path.GetFileName(from)}.");
    }

    /// <summary>
    /// <paramref name="avfx"/>, which plays no sound, with <paramref name="to"/>'s first sound on the emitter a timeline starts first
    /// (the lowest emitter number its items name), else the first emitter. Sounds play when their emitter is made.
    /// </summary>
    /// <exception cref="InvalidDataException">The effect has no emitter, or can't be read.</exception>
    public static byte[] AddSound(byte[] avfx, string to)
    {
        var length = RootLength(avfx);
        var started = int.MaxValue;
        foreach (var (name, start, size) in AnimationDependencies.Chunks(avfx, 8, 8 + length))
            if (name == "TmLn")
                foreach (var (block, at, count) in AnimationDependencies.Chunks(avfx, start, start + size))
                    if (block == "Item")
                        foreach (var (field, from, bytes) in AnimationDependencies.Chunks(avfx, at, at + count))
                            if (field == "EmNo" && bytes >= 4 && BinaryPrimitives.ReadInt32LittleEndian(avfx.AsSpan(from)) is >= 0 and var emitter)
                                started = Math.Min(started, emitter);
        var emitters = AnimationDependencies.Chunks(avfx, 8, 8 + length).Count(chunk => chunk.Name == "Emit");
        var chosen = started < emitters ? started : 0;
        return WithEmitterSound(avfx, (index, _) => index == chosen, to) ?? throw new InvalidDataException("This effect has no emitter to play a sound.");
    }

    /// <summary>
    /// The effect with each root emitter <paramref name="pick"/> takes (by its index and the sound it plays, null for none) playing sound 0
    /// of <paramref name="to"/>: its sound name set or added first, its sound number set to 0. Null when no emitter was taken.
    /// </summary>
    private static byte[]? WithEmitterSound(byte[] avfx, Func<int, string?, bool> pick, string to)
    {
        if (!AnimationDependencies.SafeGamePath(to) || !Path.GetExtension(to).Equals(".scd", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The sound's path can't be used.");
        var length = RootLength(avfx);
        byte[] name = [.. Encoding.ASCII.GetBytes(to), 0];
        byte[] first = new byte[4];
        using var stream = new MemoryStream(avfx.Length + name.Length + 16);
        stream.Write(avfx, 0, 8);
        var index = 0;
        var taken = 0;
        foreach (var (chunk, start, size) in AnimationDependencies.Chunks(avfx, 8, 8 + length))
        {
            var header = avfx.AsSpan(start - 8, 4);
            if (chunk != "Emit")
            {
                TimelineEffectFiles.WriteChunk(stream, header, avfx.AsSpan(start, size));
                continue;
            }
            var fields = AnimationDependencies.Chunks(avfx, start, start + size).ToList();
            var sound = fields.FirstOrDefault(f => f.Name == "SdNm") is { Size: > 0 } named ? AnimationDependencies.ReadString(avfx, named.Start, named.Start + named.Size) : null;
            if (!pick(index++, sound?.Length > 0 ? sound : null))
            {
                TimelineEffectFiles.WriteChunk(stream, header, avfx.AsSpan(start, size));
                continue;
            }
            taken++;
            using var emitter = new MemoryStream(size + name.Length + 16);
            // The game writes the sound name first, then its number.
            var hasNumber = fields.Any(f => f.Name == "SdNo");
            if (!fields.Any(f => f.Name == "SdNm"))
            {
                TimelineEffectFiles.WriteChunk(emitter, SoundName, name);
                if (!hasNumber)
                    TimelineEffectFiles.WriteChunk(emitter, SoundNumber, first);
            }
            foreach (var (field, at, count) in fields)
            {
                var fieldHeader = avfx.AsSpan(at - 8, 4);
                if (field == "SdNm")
                {
                    TimelineEffectFiles.WriteChunk(emitter, fieldHeader, name);
                    if (!hasNumber)
                        TimelineEffectFiles.WriteChunk(emitter, SoundNumber, first);
                }
                else
                    TimelineEffectFiles.WriteChunk(emitter, fieldHeader, field == "SdNo" ? first.AsSpan() : avfx.AsSpan(at, count));
            }
            TimelineEffectFiles.WriteChunk(stream, header, emitter.ToArray());
        }
        if (taken == 0)
            return null;
        var output = stream.ToArray();
        BinaryPrimitives.WriteInt32LittleEndian(output.AsSpan(4), output.Length - 8);
        if (!Sounds(output).Contains(to, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("The sound couldn't be put in the effect.");
        return output;
    }

    /// <summary>
    /// An effect that only carries a sound: one emitter with no particles, textures or models, made once by the one scheduled
    /// timeline and never dying (a sound stops with its emitter), on one binder at <paramref name="bone"/>. It plays nothing until
    /// <see cref="AddSound"/> gives it a sound. Laid out like VFXEditor's sound-only weapon template, with the sound left off.
    /// </summary>
    public static byte[] SoundCarrier(int bone)
    {
        using var root = new MemoryStream();
        foreach (var (name, value) in CarrierRoot)
            Leaf(root, name, value);
        foreach (var (name, count) in new[] { ("ScCn", 1), ("TlCn", 1), ("EmCn", 1), ("PrCn", 0), ("EfCn", 0), ("BdCn", 1), ("TxCn", 0), ("MdCn", 0) })
            Leaf(root, name, count);

        // The scheduler starts timeline 0 at frame 0; its 12 triggers start nothing. Its lists are cumulative.
        byte[] item = [.. LeafBytes("bEna", 1), .. LeafBytes("StTm", 0), .. LeafBytes("TlNo", 0)];
        byte[] idle = [.. LeafBytes("bEna", 1), .. LeafBytes("StTm", 0), .. LeafBytes("TlNo", -1)];
        using (var scheduler = new MemoryStream())
        {
            Leaf(scheduler, "ItCn", 1);
            Leaf(scheduler, "TrCn", 12);
            Node(scheduler, "Item", item);
            var triggers = new List<byte>(item);
            for (var i = 0; i < 12; i++)
            {
                triggers.AddRange(idle);
                Node(scheduler, "Trgr", [.. triggers]);
            }
            Node(root, "Schd", scheduler.ToArray());
        }

        // The timeline makes emitter 0 on binder 0 at frame 0 and never ends it.
        Node(root, "TmLn", [.. LeafBytes("LpSt", 0), .. LeafBytes("LpEd", 0), .. LeafBytes("BnNo", -1), .. LeafBytes("TICn", 1), .. LeafBytes("CpCn", 0),
            .. NodeBytes("Item", [.. LeafBytes("bEna", 1), .. LeafBytes("StTm", 0), .. LeafBytes("EdTm", -1), .. LeafBytes("BdNo", 0), .. LeafBytes("EfNo", -1),
                .. LeafBytes("EmNo", 0), .. LeafBytes("Plfm", 0), .. LeafBytes("ClNo", 0)])]);

        // No sound name and sound number -1 is how the game writes an emitter without a sound. Life is the bare endless -1.
        Node(root, "Emit", [.. LeafBytes("SdNo", -1), .. LeafBytes("LpSt", 0), .. LeafBytes("LpEd", 0), .. LeafBytes("ClCn", 30), .. LeafBytes("EfNo", -1),
            .. NodeBytes("bAD", [0]), .. LeafBytes("EVT", 0), .. LeafBytes("RBDT", 2), .. LeafBytes("CCOT", 0), .. LeafBytes("ROT", 2),
            .. LeafBytes("PrCn", 0), .. LeafBytes("EmCn", 0), .. LeafBytes("Life", -1),
            .. Curve("CrC", 1f), .. Curve("CrI", 30f), .. Curve("ARs", 1f),
            .. NodeBytes("Col", NodeBytes("RGB", [.. LeafBytes("KeyC", 1), .. LeafBytes("BvPr", 0), .. LeafBytes("BvPo", 0), .. NodeBytes("Keys", Key(1f))])),
            .. Still("Pos"), .. Still("Rot"), .. Still("Scl")]);

        // A gear effect's binder: caster, ByName with the placeholder name, the bone picked by its bind point id.
        Node(root, "Bind", [.. NodeBytes("bStG", [0xFF]), .. NodeBytes("bVSc", [0xFF]), .. LeafBytes("bVSb", BitConverter.SingleToInt32Bits(1f)),
            .. NodeBytes("bVSd", [0xFF]), .. NodeBytes("bVSi", [0]), .. NodeBytes("bTSc", [0xFF]), .. NodeBytes("bTSd", [0]), .. NodeBytes("bTSi", [0]),
            .. NodeBytes("bFTO", [0xFF]), .. NodeBytes("bDSE", [0]), .. NodeBytes("bATS", [0]), .. LeafBytes("Life", -1), .. LeafBytes("RoTp", 0), .. LeafBytes("BnVr", 0),
            .. NodeBytes("PrpS", [.. LeafBytes("BPT", 0), .. LeafBytes("BPTP", 3), .. NodeBytes("Name", "name"u8), .. LeafBytes("BPID", bone), .. LeafBytes("GenD", 0),
                .. LeafBytes("CoUF", -1), .. LeafBytes("bRng", 0), .. LeafBytes("RnPT", 1), .. LeafBytes("RnPX", 0), .. LeafBytes("RnPY", 0), .. LeafBytes("RnPZ", 0),
                .. LeafBytes("RnRd", 0), .. Still("Pos")]),
            .. NodeBytes("Data", Curve("SpS", 1f))]);

        using var file = new MemoryStream();
        Node(file, "AVFX", root.ToArray());
        return file.ToArray();
    }

    private static readonly (string Name, int Value)[] CarrierRoot =
    [
        ("Ver", 0x20110913), ("bDFP", 1), ("bFG", 0), ("bTS", 0), ("bASH", 0), ("bCBC", 1), ("bCul", 1), ("CBPx", 0), ("CBPy", 0), ("CBPz", 0),
        ("CBSx", F(0.5f)), ("CBSy", F(0.5f)), ("CBSz", F(0.5f)), ("ZBMs", F(1f)), ("ZBMd", 0), ("bCmS", 0), ("bFEL", 0), ("bOSt", 0), ("SPFR", F(0.1f)),
        ("SKO", 0), ("DwLy", 2), ("DwOT", 0), ("DLST", 0), ("PL1S", 0), ("PL2S", 0), ("RvPx", 0), ("RvPy", 0), ("RvPz", 0), ("RvRx", 0), ("RvRy", 0),
        ("RvRz", 0), ("RvSx", F(1f)), ("RvSy", F(1f)), ("RvSz", F(1f)), ("RvR", F(1f)), ("RvG", F(1f)), ("RvB", F(1f)), ("AFXe", 0), ("AFXi", F(MathF.PI)),
        ("AFXo", F(MathF.PI)), ("AFYe", 0), ("AFYi", F(MathF.PI)), ("AFYo", F(MathF.PI)), ("AFZe", 0), ("AFZi", F(MathF.PI)), ("AFZo", F(MathF.PI)),
        ("bGFE", 0), ("GFIM", F(1f)), ("bLTS", 0),
    ];

    private static int F(float value) => BitConverter.SingleToInt32Bits(value);

    /// <summary>A chunk name as the file stores it: back to front, zero padded to 4 bytes.</summary>
    private static byte[] Name(string name)
    {
        var stored = new byte[4];
        for (var i = 0; i < name.Length; i++)
            stored[i] = (byte)name[name.Length - 1 - i];
        return stored;
    }

    private static void Node(Stream stream, string name, ReadOnlySpan<byte> payload) => TimelineEffectFiles.WriteChunk(stream, Name(name), payload);

    private static void Leaf(Stream stream, string name, int value)
    {
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, value);
        Node(stream, name, bytes);
    }

    private static byte[] NodeBytes(string name, ReadOnlySpan<byte> payload)
    {
        using var stream = new MemoryStream();
        Node(stream, name, payload);
        return stream.ToArray();
    }

    private static byte[] LeafBytes(string name, int value)
    {
        using var stream = new MemoryStream();
        Leaf(stream, name, value);
        return stream.ToArray();
    }

    /// <summary>One key at frame 0 (linear) holding (1, 1, <paramref name="value"/>); single-value curves read Z.</summary>
    private static byte[] Key(float value)
    {
        var key = new byte[16];
        BinaryPrimitives.WriteInt16LittleEndian(key.AsSpan(2), 1);
        BinaryPrimitives.WriteSingleLittleEndian(key.AsSpan(4), 1f);
        BinaryPrimitives.WriteSingleLittleEndian(key.AsSpan(8), 1f);
        BinaryPrimitives.WriteSingleLittleEndian(key.AsSpan(12), value);
        return key;
    }

    private static byte[] Curve(string name, float value) => NodeBytes(name, [.. LeafBytes("KeyC", 1), .. LeafBytes("BvPr", 0), .. LeafBytes("BvPo", 0),
        .. LeafBytes("RanT", 0), .. NodeBytes("Keys", Key(value))]);

    /// <summary>An unanimated transform block: no axis curves.</summary>
    private static byte[] Still(string name) => NodeBytes(name, [.. LeafBytes("ACT", 0), .. LeafBytes("ACTR", 0)]);

    // Chunk names are stored back to front.
    private static ReadOnlySpan<byte> SoundName => "mNdS"u8;
    private static ReadOnlySpan<byte> SoundNumber => "oNdS"u8;

    private static int RootLength(byte[] avfx)
    {
        if (avfx.Length < 8 || !avfx.AsSpan(0, 4).SequenceEqual("XFVA"u8))
            throw new InvalidDataException("This is not an effect file.");
        var length = BinaryPrimitives.ReadInt32LittleEndian(avfx.AsSpan(4));
        if (length < 0 || length != avfx.Length - 8)
            throw new InvalidDataException("The effect file is damaged.");
        return length;
    }

    /// <summary>Where each BPID value is: the payload of the leaf in a property block of a root Bind chunk.</summary>
    private static List<int> Leaves(byte[] avfx)
    {
        if (avfx.Length < 8)
            throw new InvalidDataException("The effect file is incomplete.");
        var length = Math.Min(BinaryPrimitives.ReadInt32LittleEndian(avfx.AsSpan(4)), avfx.Length - 8);
        if (length < 0)
            throw new InvalidDataException("The effect file is damaged.");
        var found = new List<int>();
        foreach (var (name, start, size) in AnimationDependencies.Chunks(avfx, 8, 8 + length))
            if (name == "Bind")
                foreach (var (block, at, count) in AnimationDependencies.Chunks(avfx, start, start + size))
                    if (BinderBlocks.Contains(block))
                        foreach (var (field, from, bytes) in AnimationDependencies.Chunks(avfx, at, at + count))
                            if (field == "BPID" && bytes >= 4)
                                found.Add(from);
        return found;
    }
}

/// <summary>A bone a gear effect can sit on: its bind point id, the label the editor shows and the skeleton bone the gizmo starts from.</summary>
internal sealed record ItemEffectBone(int Id, string Label, string Anchor, bool Measured);

/// <summary>
/// The bind points the item effect editor offers. The game's own gear effects use 26, 28, 6, 7, 30 and 31 (survey
/// 2026-12-01); 26 and 30 were seen moving the effect in game. The others are known bind points not yet checked on gear.
/// </summary>
internal static class ItemEffectBones
{
    public static readonly IReadOnlyList<ItemEffectBone> All =
    [
        new(26, "Head", "j_kao", true),
        new(25, "Top of head", "j_kao", false),
        new(1, "Face", "j_kao", false),
        new(28, "Chest", "j_sebo_c", false),
        new(30, "Body centre", "n_hara", true),
        new(31, "Waist", "j_kosi", false),
        new(6, "Right shoulder", "j_ude_a_r", false),
        new(7, "Left shoulder", "j_ude_a_l", false),
        new(8, "Right forearm", "j_ude_b_r", false),
        new(9, "Left forearm", "j_ude_b_l", false),
        new(32, "Right hand", "j_te_r", false),
        new(33, "Left hand", "j_te_l", false),
        new(10, "Right calf", "j_asi_c_r", false),
        new(11, "Left calf", "j_asi_c_l", false),
        new(34, "Right foot", "j_asi_d_r", false),
        new(35, "Left foot", "j_asi_d_l", false),
    ];

    /// <summary>The bone with bind point id <paramref name="id"/>; null for one the editor doesn't offer.</summary>
    public static ItemEffectBone? Find(int id) => All.FirstOrDefault(b => b.Id == id);
}
