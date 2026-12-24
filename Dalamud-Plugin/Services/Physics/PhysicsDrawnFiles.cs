namespace InstantEdit.Services.Physics;

/// <summary> The files behind the body models an actor draws, for the reads of another actor's body. </summary>
internal static class PhysicsDrawnFiles
{
    /// <summary> How often Penumbra is asked for a drawn model's file in all, and how long the wait between asks is, in ms. </summary>
    internal const int Tries = 4, Wait = 500;

    /// <summary>
    /// Each of <paramref name="models"/>' file and game path (<see cref="PhysicsPaths.ResolveDrawn"/>) from Penumbra's resolved paths
    /// <paramref name="resolved"/>, and the paths last given. A body model Penumbra doesn't list yet, as right after a redraw, is looked for
    /// again in what <paramref name="ask"/> gives a few times; a file found stays, as later paths may lack it. An accessory's is null when it isn't
    /// listed by then. Throws <see cref="IOException"/> when a body model stays unlisted, naming <paramref name="owner"/> ("the partner").
    /// <paramref name="wait"/> waits that many ms; <see cref="Task.Delay(int, CancellationToken)"/> when null.
    /// </summary>
    public static async Task<((string Actual, string GamePath)?[] Files, IReadOnlyDictionary<string, HashSet<string>>? Resolved)> ResolveAsync(
        IReadOnlyList<PhysicsDrawnModel> models, IReadOnlyDictionary<string, HashSet<string>>? resolved,
        Func<Task<IReadOnlyDictionary<string, HashSet<string>>?>> ask, string owner, CancellationToken token, Func<int, CancellationToken, Task>? wait = null)
    {
        var files = new (string Actual, string GamePath)?[models.Count];
        for (var attempt = 1; ; attempt++)
        {
            for (var i = 0; i < models.Count; i++)
                files[i] ??= PhysicsPaths.ResolveDrawn(resolved, models[i].File, models[i].Slot);
            var missing = Enumerable.Range(0, files.Length).FirstOrDefault(i => files[i] is null && !PhysicsPaths.IsAccessory(models[i].Slot), -1);
            if (missing < 0)
                return (files, resolved);
            if (attempt == Tries)
                throw new IOException($"Penumbra doesn't list {owner}'s {PhysicsPaths.SlotName(models[missing].Slot)} model.");
            await (wait ?? Task.Delay)(Wait, token).ConfigureAwait(false);
            resolved = await ask().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The bytes <paramref name="read"/> gives for <paramref name="model"/>'s file. Null when it can't read an accessory's; for a body model it
    /// throws <see cref="IOException"/>, naming <paramref name="owner"/>, as the body would have a hole there.
    /// </summary>
    public static async Task<byte[]?> ReadAsync(PhysicsDrawnModel model, Func<byte[]?> read, string owner, CancellationToken token)
    {
        var bytes = await Task.Run(read, token).ConfigureAwait(false);
        return bytes is null && !PhysicsPaths.IsAccessory(model.Slot)
            ? throw new IOException($"Couldn't read {owner}'s {PhysicsPaths.SlotName(model.Slot)} model.") : bytes;
    }
}
