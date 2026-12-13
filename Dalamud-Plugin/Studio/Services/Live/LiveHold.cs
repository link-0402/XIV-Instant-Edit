using System.Collections.Generic;

namespace InstantEdit.Studio.Services.Live;

/// <summary>
/// Which items an open mod's window shows as the user has them rather than as the mod was last read:
/// one saved a moment ago until its write has been read back, one edited since its last save, and
/// one with parts that cannot be saved yet. Otherwise the mod as written is what is shown.
/// </summary>
internal sealed class LiveHold
{
    // What each item was last saved as, or the read it was last shown from.
    private readonly Dictionary<uint, string> _saved = new();
    private readonly HashSet<uint> _waiting = new();
    private readonly HashSet<uint> _pending = new();

    // The problems each pending item had at its last save.
    private readonly Dictionary<uint, string> _problems = new();

    /// <summary>After a save that changed the mod: the item waits for its write to be read back.</summary>
    public void Saved(uint key, string fingerprint)
    {
        _saved[key] = fingerprint;
        _waiting.Add(key);
    }

    /// <summary>The item is shown as <paramref name="fingerprint"/> says, with nothing to wait for (the read won, or a save changed nothing).</summary>
    public void Accept(uint key, string fingerprint) => _saved[key] = fingerprint;

    /// <summary>Every write has gone through and a read made after it is in: no item waits any more.</summary>
    public void Settled() => _waiting.Clear();

    /// <summary>Whether the item has parts held back or with nowhere to go, and the problems that held them back.</summary>
    public void Pending(uint key, bool pending, string problems = "")
    {
        if (pending)
        {
            _pending.Add(key);
            _problems[key] = problems;
        }
        else
        {
            _pending.Remove(key);
            _problems.Remove(key);
        }
    }

    /// <summary>The items with parts held back or with nowhere to go.</summary>
    public IReadOnlyCollection<uint> PendingItems => _pending;

    /// <summary>
    /// The problems of an item with parts held back are now <paramref name="problems"/>: when they
    /// changed, its last save is forgotten, so the next save compiles it again. True when they did.
    /// </summary>
    public bool Recheck(uint key, string problems)
    {
        if (!_pending.Contains(key) || _problems.GetValueOrDefault(key) == problems)
            return false;
        _problems[key] = problems;
        _saved.Remove(key);
        return true;
    }

    /// <summary>The item left the mod: nothing of it is kept or waited for.</summary>
    public void Forget(uint key)
    {
        _saved.Remove(key);
        _waiting.Remove(key);
        _pending.Remove(key);
        _problems.Remove(key);
    }

    /// <summary>Whether the item has changed since it was last saved or shown from a read.</summary>
    public bool Moved(uint key, string fingerprint) => !_saved.TryGetValue(key, out var saved) || saved != fingerprint;

    /// <summary>Whether the item waits for its write to be read back, or has parts held back: a later read may yet be kept over by it.</summary>
    public bool Waits(uint key) => _pending.Contains(key) || _waiting.Contains(key);

    /// <summary>Keep the session's item instead of the read one?</summary>
    public bool Keeps(uint key, string sessionFingerprint, string readFingerprint)
    {
        if (sessionFingerprint == readFingerprint)
            return false;
        if (_pending.Contains(key) || _waiting.Contains(key))
            return true;
        return _saved.TryGetValue(key, out var saved) && saved != sessionFingerprint;
    }
}
