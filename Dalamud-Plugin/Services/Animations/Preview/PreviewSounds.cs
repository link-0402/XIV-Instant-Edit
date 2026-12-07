using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Sound;

namespace InstantEdit.Services.Animations.Preview;

/// <summary>
/// Holds the game sounds a preview's clip started while it is paused: they go to speed 0, and back to 1 on Play, which holds
/// the audio and plays it on from the same point (heard in game 2026-11-19). The game's own sound Pause and Resume aren't
/// reachable from a sound, so speed it is. A sound held at speed 0 never ends by itself: every way out of a pause plays it on
/// or stops it. Framework thread. The game's active sound list is walked again on every call, since its sound thread frees
/// sounds that ended.
/// </summary>
internal static unsafe class PreviewSounds
{
    private const int MaximumSounds = 512;

    /// <summary>
    /// Holds the clip's sounds playing near <paramref name="actor"/> that began within <paramref name="sincePlay"/> seconds
    /// (<see cref="AnimationPreviewRules.ClipSound"/>) and adds them to <paramref name="held"/>.
    /// </summary>
    public static void Hold(Vector3 actor, double sincePlay, List<(nint Sound, nint File)> held)
    {
        foreach (var address in Active())
        {
            var sound = (SoundData*)address;
            // A held sound that ended may have left its place to a new one with the same file: that one isn't held yet.
            if (Holds(held, sound) && sound->GetSpeed() == 0 || !sound->IsPlaying())
                continue;
            var distance = Vector3.Distance(actor, new Vector3(sound->PosX, sound->PosY, sound->PosZ));
            if (!AnimationPreviewRules.ClipSound(sound->IsPositional, sound->VolumeCategory == SoundVolumeCategory.BypassVolumeRules,
                    distance, sound->GetElapsedTime(), sincePlay))
                continue;
            sound->SetSpeed(0, 0);
            held.Add((address, (nint)sound->SoundResourceHandle));
        }
    }

    /// <summary> Plays the held sounds on from where they stood, or with <paramref name="stop"/> ends them, and forgets them. </summary>
    public static void Release(List<(nint Sound, nint File)> held, bool stop)
    {
        if (held.Count == 0)
            return;
        foreach (var address in Active())
        {
            var sound = (SoundData*)address;
            // Still the sound that was held: the game reuses a freed one for the next sound it plays.
            if (!Holds(held, sound) || sound->GetSpeed() != 0)
                continue;
            if (stop)
                sound->Stop(0);
            else
                sound->SetSpeed(1, 0);
        }
        held.Clear();
    }

    private static bool Holds(List<(nint Sound, nint File)> held, SoundData* sound)
        => held.Contains(((nint)sound, (nint)sound->SoundResourceHandle));

    /// <summary> The game's playing sounds now, by address. </summary>
    private static List<nint> Active()
    {
        var found = new List<nint>();
        var manager = SoundManager.Instance();
        if (manager == null)
            return found;
        for (var sound = manager->ActiveSoundDataListHead; sound != null && found.Count < MaximumSounds; sound = (SoundData*)sound->ISoundData.Next)
            found.Add((nint)sound);
        return found;
    }
}
