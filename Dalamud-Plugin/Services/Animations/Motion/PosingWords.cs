using System.Runtime.CompilerServices;

namespace InstantEdit.Services.Animations.Motion;

/// <summary>What the posing solvers say when they refuse a bone, in the plugin's words and with its bone names.</summary>
internal static class PosingWords
{
    // As the assembly loads, before anything can solve: the suites use the solvers without a plugin.
#pragma warning disable CA2255 // Meant for libraries others build on; only the game and the suites load this one.
    [ModuleInitializer]
#pragma warning restore CA2255
    internal static void Set()
    {
        PosingText.MissingBone = bone => $"This animation's skeleton has no bone {AnimationPresentation.BoneName(bone)}.";
        PosingText.WrongTop = (name, bone, top) =>
            $"{name} bends {AnimationPresentation.BoneName(bone)} up to {AnimationPresentation.BoneName(top)}, which isn't between it and the body.";
    }
}
