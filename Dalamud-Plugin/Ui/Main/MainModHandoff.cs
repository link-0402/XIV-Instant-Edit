using InstantEdit.Studio;

namespace InstantEdit.Ui.Main;

/// <summary>
/// The hand-offs of the files of a mod open in a mod window: the same Edit in Blender, Edit
/// texture and Send animation as the main window's rows, reported in its status feed.
/// </summary>
internal sealed class MainModHandoff : IModHandoff
{
    private readonly ModelSender _models;
    private readonly TextureSessionsTab _textureTab;
    private readonly AnimationSendDialog _animationSend;
    private readonly StatusFeed _feed;

    public MainModHandoff(ModelSender models, TextureSessionsTab textureTab, AnimationSendDialog animationSend, StatusFeed feed)
    {
        _models = models;
        _textureTab = textureTab;
        _animationSend = animationSend;
        _feed = feed;
    }

    string? IModHandoff.ModelBlock(ResourceView row)
    {
        if (!row.IsModel || !ResourceViews.IsSafeModel(row))
            return "Only .mdl files of the mod can be sent to Blender.";
        return _models.Busy.IsBusy ? "Another model is being sent." : null;
    }

    void IModHandoff.EditModel(ResourceView row, ActorView mod) => _models.TryEditNode(row, mod);

    string? IModHandoff.ModelFilesBlock(IReadOnlyList<string> files) => _models.FilesBlock(files);

    void IModHandoff.SendModelFiles(IReadOnlyList<string> files, IReadOnlyDictionary<string, string> stashFolders) => _models.SendFiles(files, stashFolders);

    string? IModHandoff.TextureBlock(ResourceView row)
    {
        if (!TextureSessionsTab.IsTextureRow(row))
            return "Only .tex files can be edited.";
        if (TextureSessionsTab.TextureEditBlock(row) is { Length: > 0 } blocked)
            return blocked;
        if (!TextureSessionsTab.TextureEditAvailable(row))
            return "This texture doesn't come from a writable mod.";
        return _textureTab.Busy.IsBusy ? "Another texture is being opened." : null;
    }

    void IModHandoff.EditTexture(ResourceView row, ActorView mod) => _textureTab.StartTextureEdit(row, mod);

    private Func<ResourceView, string?>? _materialBlock;
    private Action<ResourceView, ActorView, IModFileCopies?>? _editMaterial;

    /// <summary>The Material window's open (with the mod window's copies) and its reasons not to, once it exists.</summary>
    public void AttachMaterials(Action<ResourceView, ActorView, IModFileCopies?> edit, Func<ResourceView, string?> block)
    {
        _editMaterial = edit;
        _materialBlock = block;
    }

    string? IModHandoff.MaterialBlock(ResourceView row) => _materialBlock is null ? "The Material window is unavailable." : _materialBlock(row);

    void IModHandoff.EditMaterial(ResourceView row, ActorView mod, IModFileCopies copies) => _editMaterial?.Invoke(row, mod, copies);

    private Func<ResourceView, string?>? _itemEffectsBlock;
    private Action<ResourceView, ActorView, IModFileCopies?>? _editItemEffects;

    /// <summary>The Item effects window's open (with the mod window's copies) and its reasons not to, once it exists.</summary>
    public void AttachItemEffects(Action<ResourceView, ActorView, IModFileCopies?> edit, Func<ResourceView, string?> block)
    {
        _editItemEffects = edit;
        _itemEffectsBlock = block;
    }

    string? IModHandoff.ItemEffectsBlock(ResourceView row) => _itemEffectsBlock is null ? "The Item effects window is unavailable." : _itemEffectsBlock(row);

    void IModHandoff.EditItemEffects(ResourceView row, ActorView mod, IModFileCopies copies) => _editItemEffects?.Invoke(row, mod, copies);

    string? IModHandoff.AnimationBlock(ResourceView row) => _animationSend.AnimationSendBlock(row);

    void IModHandoff.SendAnimation(ResourceView row, string owner) => _animationSend.OpenAnimationSend(row, owner);

    void IModHandoff.DrawDialogs(string owner) => _animationSend.Draw(owner);

    (DateTimeOffset Time, string Text, FeedbackSeverity Severity)? IModHandoff.LatestMessage
    {
        get
        {
            StatusEntry? latest = null;
            foreach (var channel in new[] { StatusChannel.Models, StatusChannel.Textures, StatusChannel.Animations })
                if (_feed.Latest(channel) is { } entry && (latest is null || entry.Time > latest.Time))
                    latest = entry;
            return latest is null ? null : (latest.Time, latest.Text, latest.Severity);
        }
    }
}
