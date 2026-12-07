using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Kernel;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using InstantEdit.Services.Materials;
using TextureResourceHandle = FFXIVClientStructs.FFXIV.Client.System.Resource.Handle.TextureResourceHandle;

namespace InstantEdit.Services.TextureEditor;

/// <summary> Whether the edited texture shows on the character. </summary>
internal enum LiveSwapState
{
    Off,
    Shown,
    Lost,
}

/// <summary>
/// Shows the editor's composed pixels on the character: a texture made from them goes into the
/// loaded texture's handle, and the game's own texture goes back on Restore. The handle is found
/// again every frame through the actor's materials (and, when the actor misses it, every loaded
/// character's); a stored handle is only an identity to compare with, never read unless this
/// frame's walk reached it. When no character reaches it, the swap is detached: the pointers are
/// kept as identities only and picked up again once a walk reaches the handle with ours still in it.
/// Ours is told by its address and its stamp (size, format and mips), since the game can make a
/// texture of its own at a freed address of ours.
/// While ours is in the handle, the original is kept alive by one reference of ours. The decisions
/// are <see cref="TextureSwapFollow"/>'s. Framework thread only.
/// </summary>
internal sealed unsafe class LiveTextureSwap : IDisposable
{
    private const uint CreateUnknown = 7;
    private const int MaximumModels = 64;

    // Every texture of ours left without a DecRef while it may still sit in a handle, with its stamp: never taken for an original.
    private static readonly Dictionary<nint, TextureStamp> Leaked = [];

    private readonly IObjectTable objects;
    private readonly IPluginLog log;
    private int objectIndex = -1;
    private IReadOnlyCollection<string> paths = [];
    // Set together: the handle ours sits in, the game's texture (one reference of ours) and ours (the handle's reference).
    private nint handle;
    private nint original;
    private nint current;
    // Ours besides its address: a texture the game makes at a freed address of ours differs in it.
    private TextureStamp stamp;
    // No character reached the handle on the last walk: the three pointers above are identities only.
    private bool detached;
    private bool loggedSeveral;
    private bool loggedOwn;
    private bool warned;

    public LiveTextureSwap(IObjectTable objects, IPluginLog log)
    {
        this.objects = objects;
        this.log = log;
    }

    public LiveSwapState State { get; private set; }

    /// <summary>
    /// The actor and the paths the texture may be loaded under. New paths put the old texture back
    /// first; the same paths on another actor keep the swap, judged again on the next walk.
    /// </summary>
    public void Target(int objectIndex, IReadOnlyCollection<string> paths)
    {
        var samePaths = paths.Count == this.paths.Count && paths.All(path => this.paths.Contains(path, StringComparer.OrdinalIgnoreCase));
        if (samePaths)
        {
            this.objectIndex = objectIndex;
            return;
        }
        Restore();
        this.objectIndex = objectIndex;
        this.paths = paths.ToArray();
        loggedSeveral = false;
        loggedOwn = false;
    }

    /// <summary>
    /// Puts <paramref name="bgra"/> (BGRA, rows top-down, the texture's full size) on the character. False only when
    /// the game could not make the texture; whether it shows is <see cref="State"/>.
    /// </summary>
    public bool Push(int width, int height, byte[] bgra)
    {
        if (objectIndex < 0 || paths.Count == 0)
            return true;
        var walk = Walk(match: true);
        Follow(walk.Reached);
        var match = (TextureResourceHandle*)walk.Match;
        var matchTexture = match == null ? 0 : (nint)match->Texture;
        var holdsOurs = matchTexture != 0 &&
            (HoldsCurrent(match) || TextureSwapFollow.IsLeaked(Leaked, matchTexture, StampOf(match->Texture)));
        switch (TextureSwapFollow.Push(handle != 0, detached, match != null, walk.Match == handle, matchTexture == 0, holdsOurs))
        {
            case SwapPush.Lost:
                State = LiveSwapState.Lost;
                return true;
            case SwapPush.PutBackLost:
                Release();
                State = LiveSwapState.Lost;
                return true;
            case SwapPush.SkipOurs:
                if (!loggedOwn)
                {
                    loggedOwn = true;
                    log.Warning("Texture Editor live view: the loaded texture is still one of ours; the update was skipped.");
                }
                State = LiveSwapState.Lost;
                return true;
            case SwapPush.PutBackThenBind:
                Release();
                break;
            case SwapPush.LeakThenBind:
                Leak();
                break;
        }
        var texture = Create(width, height, bgra);
        if (texture == null)
        {
            if (handle == 0)
                State = LiveSwapState.Lost;
            return false;
        }
        if (handle == 0)
        {
            // The handle's reference to the original moves to us below; this one keeps it alive meanwhile.
            match->Texture->IncRef();
            handle = walk.Match;
            original = matchTexture;
        }
        // The handle's reference to what it held (the original, or our previous texture) is let go.
        var previous = (Texture*)Interlocked.Exchange(ref *(nint*)&match->Texture, (nint)texture);
        if (previous != null)
            previous->DecRef();
        current = (nint)texture;
        stamp = StampOf(texture);
        State = LiveSwapState.Shown;
        return true;
    }

    /// <summary> Every frame while the editor is open: follows whether the swap is still reached and still ours. </summary>
    public void Revalidate()
    {
        if (handle == 0)
            return;
        Follow(Walk(match: false).Reached);
        State = handle != 0 && !detached ? LiveSwapState.Shown : LiveSwapState.Lost;
    }

    /// <summary> Puts the game's own texture back where ours still sits, and lets go of everything. </summary>
    public void Restore()
    {
        try
        {
            if (handle != 0)
            {
                Follow(Walk(match: false).Reached);
                switch (TextureSwapFollow.Restore(handle != 0, detached))
                {
                    case SwapRestore.PutBack:
                        Release();
                        break;
                    case SwapRestore.Leak:
                        log.Warning($"Texture Editor live view: the original texture could not be put back for {paths.FirstOrDefault()}.");
                        Leak();
                        break;
                }
            }
        }
        catch (Exception e)
        {
            log.Warning(e, "Could not put the texture back.");
            Leak();
        }
        State = LiveSwapState.Off;
    }

    public void Dispose() => Restore();

    /// <summary> Brings the stored swap up to this frame's walk; the handle is read only when the walk reached it. </summary>
    private void Follow(bool reached)
    {
        if (handle == 0)
            return;
        var nameMatches = false;
        var holdsOurs = false;
        if (reached)
        {
            var target = (TextureResourceHandle*)handle;
            nameMatches = TexturePathMatch.Matches(target->FileName.Utf8(), paths);
            holdsOurs = HoldsCurrent(target);
        }
        switch (TextureSwapFollow.Follow(true, detached, reached, nameMatches, holdsOurs))
        {
            case SwapFollow.Detach:
                detached = true;
                break;
            case SwapFollow.Reattach:
                // The remembered original and our reference to it still hold; nothing is taken anew.
                detached = false;
                break;
            case SwapFollow.GameReplaced:
                // The handle owned our only reference to ours and the game released it when it put its own
                // texture in, so ours is not DecRef'd; only our reference to the original is let go.
                ((Texture*)original)->DecRef();
                Clear();
                break;
            case SwapFollow.AddressReused:
                Leak();
                break;
        }
    }

    /// <summary>
    /// The handle was reached this frame: when it holds ours, the original goes back (our reference to it becomes the
    /// handle's) and ours is let go; otherwise the game replaced ours, and only our reference to the original is let go.
    /// </summary>
    private void Release()
    {
        var target = (TextureResourceHandle*)handle;
        if (HoldsCurrent(target))
        {
            target->Texture = (Texture*)original;
            ((Texture*)current)->DecRef();
        }
        else
            ((Texture*)original)->DecRef();
        Clear();
    }

    /// <summary> Drops the identities without letting go of anything; ours is remembered as leaked. </summary>
    private void Leak()
    {
        if (current != 0)
            Leaked[current] = stamp;
        Clear();
    }

    private void Clear()
    {
        handle = 0;
        original = 0;
        current = 0;
        stamp = default;
        detached = false;
    }

    /// <summary> Whether a handle this frame's walk reached holds ours, by address and stamp. </summary>
    private bool HoldsCurrent(TextureResourceHandle* target)
        => target->Texture != null && TextureSwapFollow.IsOurs((nint)target->Texture, StampOf(target->Texture), current, stamp);

    private static TextureStamp StampOf(Texture* texture)
        => new(texture->ActualWidth, texture->ActualHeight, (uint)texture->TextureFormat, texture->MipLevel);

    /// <summary> Swaps red and blue in place, RGBA to BGRA. Runs on a worker, off the framework thread. </summary>
    public static void ToBgra(byte[] pixels)
    {
        for (var i = 0; i < pixels.Length; i += 4)
            (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
    }

    /// <summary> A one-mip BGRA texture with the pixels, or null when the game could not make or fill one. </summary>
    private Texture* Create(int width, int height, byte[] bgra)
    {
        var texture = Texture.CreateTexture2D(width, height, 1, TextureFormat.B8G8R8A8_UNORM,
            TextureFlags.TextureNoSwizzle | TextureFlags.Immutable | TextureFlags.Managed, CreateUnknown);
        if (texture == null)
        {
            Warn("The game could not make a texture.");
            return null;
        }
        bool filled;
        fixed (byte* data = bgra)
            filled = texture->InitializeContents(data);
        if (filled)
            return texture;
        texture->DecRef();
        Warn("The game could not fill a texture.");
        return null;
    }

    /// <summary>
    /// This frame's walk: with <paramref name="match"/>, the first handle on the editor's actor loaded
    /// under one of the paths; and whether the stored handle is reached, by the editor's actor or,
    /// when that misses it, by any other loaded character. A missing actor reaches nothing.
    /// </summary>
    private (bool Reached, nint Match) Walk(bool match)
    {
        var reached = false;
        nint found = 0;
        WalkActor(objectIndex, match, ref reached, ref found);
        if (handle != 0 && !reached)
            for (var index = 0; index < objects.Length && !reached; index++)
                if (index != objectIndex)
                    WalkActor(index, false, ref reached, ref found);
        return (reached, found);
    }

    private void WalkActor(int index, bool match, ref bool reached, ref nint found)
    {
        foreach (var kind in Enum.GetValues<DrawObjectKind>())
        {
            var characterBase = LiveMaterial.DrawObject(objects, index, kind);
            if (characterBase == null || characterBase->Models == null)
                continue;
            for (var slot = 0; slot < Math.Min(characterBase->SlotCount, MaximumModels); slot++)
            {
                var model = characterBase->Models[slot];
                if (model == null || model->Materials == null)
                    continue;
                for (var materialIndex = 0; materialIndex < Math.Min(model->MaterialCount, CharacterBase.MaterialsPerSlot); materialIndex++)
                {
                    var material = model->Materials[materialIndex];
                    var resource = material == null ? null : material->MaterialResourceHandle;
                    if (resource == null || resource->Textures == null)
                        continue;
                    for (var i = 0; i < resource->TextureCount; i++)
                    {
                        var texture = resource->Textures[i].TextureResourceHandle;
                        if (texture == null)
                            continue;
                        if ((nint)texture == handle)
                            reached = true;
                        if (!match || (nint)texture == found || !TexturePathMatch.Matches(texture->FileName.Utf8(), paths))
                            continue;
                        if (found == 0)
                            found = (nint)texture;
                        else if (!loggedSeveral)
                        {
                            loggedSeveral = true;
                            log.Debug("Texture Editor live view: two loaded textures match the edited one; only the first is swapped.");
                        }
                    }
                }
            }
        }
    }

    private void Warn(string message)
    {
        if (warned)
            return;
        warned = true;
        log.Warning($"Texture Editor live view: {message}");
    }
}
