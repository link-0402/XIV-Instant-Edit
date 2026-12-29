using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Windows.Panels;
using InstantEdit.Studio.Windows.UI;

namespace InstantEdit.Studio.Windows.Studio;

/// <summary>
/// Edit mode's "Add from game" view: the game's item browser, adding an item to the open mod. An
/// added item's models are listed in the mod's tree with the game's materials and textures under
/// them, and files dropped on them go into the option picked here.
/// </summary>
internal sealed class ModBrowseView
{
    private readonly StudioHost _host;
    private readonly ModSession _session;
    private readonly ItemBrowserPanel _browser;

    public ModBrowseView(StudioHost host, ModSession session)
    {
        _host  = host;
        _session = session;
        _browser = new ItemBrowserPanel(host, session);
    }

    public void DrawCanvas() => _browser.Draw();

    public void DrawInspector()
    {
        var project = _session.Project;
        if (project == null)
            return;

        var meta = project.Meta;
        Lu.SectionHeader("Add into");
        Lu.Tooltip("Choose whether added item files go into the default files (always on) or an option.");
        var option = _session.AddInto;
        if (!meta.OptionExists(option))
            option = _session.AddInto = Services.Project.OptionRef.Default;
        if (ResourceActions.DrawOptionCombo("##addinto", meta, ref option))
            _session.AddInto = option;

        ImGui.Spacing();
        ImGui.Spacing();
        var subject = _browser.Highlighted;
        if (subject == null)
        {
            Lu.HintWrapped("Select a row to view its game files. Click + or drag it to the list on the left to add it.");
            return;
        }

        var added = _session.FindAddedItem(subject.Key);
        Lu.SectionHeader(subject.DisplayName);
        if (added != null)
            Lu.Tooltip("Already added to the mod.");
        if (subject is GearSubject gear)
        {
            Lu.LabeledValue("Slot", SlotInfo.DisplayLabelMap[gear.Item.Slot]);
            Lu.LabeledValue("Model", gear.Item.ModelIdDisplay, "Model set ID and variant.");
        }
        else if (subject is FeatureSubject feature)
        {
            Lu.LabeledValue("Race", feature.Race.DisplayName);
            Lu.LabeledValue("ID", feature.IdDisplay);
            if (feature is { Kind: SubjectKind.Body, StartSkin: { } start })
                Lu.LabeledValue("Material", SkinMaterials.Label(start, feature));
        }
        if (subject is not AnimationSubject)
        {
            Lu.LabeledValue("Materials", subject.MaterialFolder(subject.BaseRace));
            Lu.LabeledValue("Textures", subject.TextureFolder);
        }

        if (subject.MultiRace)
        {
            ImGui.Spacing();
            var native = _host.GameData.GetNativeRaces(subject);
            ImGui.TextColored(Theme.Muted, subject is GearSubject ? "Races with their own model (each is listed)" : "Races with this ID (each is listed)");
            if (ImGui.BeginTable("##AddRaces", 2, ImGuiTableFlags.SizingStretchSame))
            {
                foreach (var rg in RaceInfo.AllRaces)
                {
                    ImGui.TableNextColumn();
                    bool has = native.Contains(rg);
                    Lu.Icon(has ? FontAwesomeIcon.Check : FontAwesomeIcon.Minus, has ? Theme.Good : Theme.Faint);
                    ImGui.SameLine();
                    ImGui.TextColored(has ? Theme.Muted : Theme.Faint, rg.DisplayName);
                }
                ImGui.EndTable();
            }
        }

        ImGui.Spacing();
        ImGui.Spacing();
        if (added != null)
        {
            if (Lu.IconTextButton(FontAwesomeIcon.ArrowRight, "Open in mod", "Show this item's files in the mod tree."))
                _session.FocusItem(added);
        }
        else
        {
            bool addClicked = Lu.PrimaryButton("Add to mod", FontAwesomeIcon.Plus, width: Theme.S(170));
            Lu.Tooltip($"Lists this item's game files in {meta.OptionLabel(_session.AddInto)}, ready for your files.");
            if (addClicked)
                _session.AddItem(subject, _session.AddInto);
            else if (subject is FeatureSubject { Kind: SubjectKind.Face } face
                     && Lu.IconTextButton(FontAwesomeIcon.Palette, "Add with skin material", "For replacing its textures."))
                _session.AddItem(SkinMaterials.StartWith(face, SkinKind.Vanilla), _session.AddInto);
        }
    }
}
