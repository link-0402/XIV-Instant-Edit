using InstantEdit.Services.PenumbraMods;

/// <summary>
/// A file swap resolves to another game path, which Penumbra hands back as the mod's meta spells it (often with backslashes); the
/// clip's read takes only forward slashes, so a swap-only animation mod was never read and its clip never listed in the Timeline.
/// </summary>
internal static class ResolvedPathFixture
{
    public static void Run(Action<bool, string> check)
    {
        const string Swapped = "chara/human/c0601/animation/a0001/bt_common/emote_sp/sp04.pap";
        check(ModPaths.ResolvedPath(Swapped.Replace('/', '\\')) == Swapped, "a backslashed swap target reads as its game path");
        check(InstantEdit.Services.Animations.AnimationDependencies.SafeGamePath(ModPaths.ResolvedPath(Swapped.Replace('/', '\\'))),
            "the swap target passes the read's game path check");
        check(ModPaths.ResolvedPath(Swapped) == Swapped, "a forward-slash game path stays as it is");
        const string ModFile = @"G:\Mods\Ring Mod\emote\sp04.pap";
        check(ModPaths.ResolvedPath(ModFile) == ModFile, "a mod's file keeps its full Windows path");
    }
}
