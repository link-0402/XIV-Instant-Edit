namespace InstantEdit.Services.TextureEditor;

/// <summary> What becomes of a remembered swap after this frame's walk. </summary>
internal enum SwapFollow
{
    /// <summary> Nothing to change. </summary>
    Keep,
    /// <summary> No actor reaches the handle: keep the pointers as identities only. </summary>
    Detach,
    /// <summary> The detached handle is reached again with ours in it. </summary>
    Reattach,
    /// <summary> The game put another texture in the handle and released ours: let go of the original only. </summary>
    GameReplaced,
    /// <summary> The address now holds another file: drop the identities without letting go of anything. </summary>
    AddressReused,
}

/// <summary> What a push does. </summary>
internal enum SwapPush
{
    Lost,
    /// <summary> Nothing matches now: the bound handle gets its original back. </summary>
    PutBackLost,
    /// <summary> Swap a new texture into the bound handle. </summary>
    Swap,
    /// <summary> The matching handle holds a texture of ours: never take it for the original. </summary>
    SkipOurs,
    PutBackThenBind,
    /// <summary> The detached handle is left as it is (ours leaked) and the new match is bound. </summary>
    LeakThenBind,
    Bind,
}

internal enum SwapRestore
{
    Nothing,
    PutBack,
    /// <summary> No actor reaches the handle: leave it, remembering ours as leaked. </summary>
    Leak,
}

/// <summary> What tells a texture of ours from one the game made later at the same address: its size, format and mips, read right after it was made. </summary>
internal readonly record struct TextureStamp(uint Width, uint Height, uint Format, byte Mips);

/// <summary> The live texture swap's decisions, free of game types. </summary>
internal static class TextureSwapFollow
{
    /// <summary> Whether a texture a reached handle holds is ours: the same address and the same stamp. </summary>
    public static bool IsOurs(nint texture, TextureStamp seen, nint ours, TextureStamp stamp)
        => texture != 0 && texture == ours && seen == stamp;

    /// <summary> Whether a texture is one we leaked. An entry whose stamp differs now is the game's texture at a reused address: it is dropped. </summary>
    public static bool IsLeaked(Dictionary<nint, TextureStamp> leaked, nint texture, TextureStamp seen)
    {
        if (texture == 0 || !leaked.TryGetValue(texture, out var stamp))
            return false;
        if (stamp == seen)
            return true;
        leaked.Remove(texture);
        return false;
    }

    public static SwapFollow Follow(bool stored, bool detached, bool reached, bool nameMatches, bool holdsOurs)
    {
        if (!stored)
            return SwapFollow.Keep;
        if (!reached)
            return SwapFollow.Detach;
        if (!nameMatches)
            return SwapFollow.AddressReused;
        if (holdsOurs)
            return detached ? SwapFollow.Reattach : SwapFollow.Keep;
        return SwapFollow.GameReplaced;
    }

    /// <summary> Called after <see cref="Follow"/>; <paramref name="matchHoldsOurs"/> means the match's texture is ours now or one we leaked. </summary>
    public static SwapPush Push(bool stored, bool detached, bool hasMatch, bool matchIsStored, bool matchTextureNull, bool matchHoldsOurs)
    {
        if (!hasMatch)
            return stored && !detached ? SwapPush.PutBackLost : SwapPush.Lost;
        if (matchTextureNull)
            return SwapPush.Lost;
        if (stored && matchIsStored)
            return SwapPush.Swap;
        if (matchHoldsOurs)
            return SwapPush.SkipOurs;
        if (!stored)
            return SwapPush.Bind;
        return detached ? SwapPush.LeakThenBind : SwapPush.PutBackThenBind;
    }

    /// <summary> Called after <see cref="Follow"/> over every loaded character. </summary>
    public static SwapRestore Restore(bool stored, bool detached)
        => !stored ? SwapRestore.Nothing : detached ? SwapRestore.Leak : SwapRestore.PutBack;
}
