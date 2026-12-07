using InstantEdit.Services.Animations.Timeline;
using InstantEdit.Services.Audio;

namespace InstantEdit.Ui.Timeline;

/// <summary>What a sound's Lip sync row offers.</summary>
internal enum LipSyncRowState { Add, Has, Unreadable }

/// <summary>
/// The view model of a sound's Lip sync row and its lips' Mouth open (<see cref="LipSyncLinks"/>). No ImGui or Dalamud dependencies.
/// </summary>
internal static class LipSyncRows
{
    public const int MinPercent = 0, MaxPercent = 200, StepPercent = 5;

    /// <summary>
    /// What the row of a sound offers: it has lips, or its audio (alternative <paramref name="alternative"/> of sound
    /// <paramref name="sound"/>) can't be read once its file was (<paramref name="read"/>), else Add lip sync.
    /// </summary>
    public static LipSyncRowState State(bool hasLips, bool read, ScdModel? model, int sound, int alternative) =>
        hasLips ? LipSyncRowState.Has
        : !read ? LipSyncRowState.Add
        : model != null && LipSyncSource.Readable(LipSyncSource.AudioOf(model, sound, alternative)) ? LipSyncRowState.Add
        : LipSyncRowState.Unreadable;

    /// <summary>Whether the lips follow only the first of several sounds a random set picks from: it isn't pinned.</summary>
    public static bool MatchesFirstOnly(ScdModel? model, int sound, bool pinned) =>
        !pinned && model != null && sound >= 0 && sound < model.Sounds.Count && model.Sounds[sound] is { Random: true, Entries.Count: > 1 };

    /// <summary>The lips' Mouth open in whole percent, 100 as the sound gives it.</summary>
    public static int MouthOpenPercent(TimelineEvent lips) => (int)MathF.Round((lips.MouthOpen ?? 1) * 100);

    /// <summary><paramref name="lips"/> opening the mouth <paramref name="percent"/> as wide, 0 to 200 in steps of 5; 100 stores none.</summary>
    public static TimelineEvent WithMouthOpen(TimelineEvent lips, int percent)
    {
        var stepped = Math.Clamp((int)MathF.Round(percent / (float)StepPercent) * StepPercent, MinPercent, MaxPercent);
        return lips with { MouthOpen = stepped == 100 ? null : stepped / 100f };
    }
}
