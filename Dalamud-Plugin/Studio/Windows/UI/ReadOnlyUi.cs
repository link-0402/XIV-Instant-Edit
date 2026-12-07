using System;

namespace InstantEdit.Studio.Windows.UI;

/// <summary>
/// A scope in which the builder's shared views only show what they draw: drops are refused, tiles
/// draw no action buttons and menus offer only copying. An open mod's items are drawn in one, as
/// they are not saved from there yet.
/// </summary>
internal static class ReadOnlyUi
{
    private static int _depth;

    public static bool Active => _depth > 0;

    /// <summary>Starts a read-only scope; scopes nest, and each ends when disposed.</summary>
    public static IDisposable Begin()
    {
        _depth++;
        return new Scope();
    }

    private sealed class Scope : IDisposable
    {
        private bool _ended;

        public void Dispose()
        {
            if (_ended)
                return;
            _ended = true;
            _depth--;
        }
    }
}
