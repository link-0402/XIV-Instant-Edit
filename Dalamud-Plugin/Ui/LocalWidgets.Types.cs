using System;
using InstantEdit.Studio.Services;

namespace InstantEdit.Studio.Windows.UI;

internal enum PathKind { File, Folder }

/// <summary>Lets a path field take dropped files: why a drop would be refused (null = accepted), and what to do with it.</summary>
internal sealed record FileDropRule(Func<DroppedPaths, string?> Reject, Action<DroppedPaths> OnDrop);
