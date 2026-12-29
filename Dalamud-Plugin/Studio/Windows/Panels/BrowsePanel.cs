using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services;
using InstantEdit.Studio.Windows.UI;

namespace InstantEdit.Studio.Windows.Panels;

/// <summary>
/// Stage 1 — find what to port. The canvas is the game browser (gear by slot, character
/// features by race and id); the inspector shows what the game ships for the highlighted row,
/// so it can be checked before it joins the modpack.
/// </summary>
internal sealed class BrowsePanel : IStagePanel
{
    private readonly StudioHost _host;
    private readonly PortSession _session;
    private readonly ItemBrowserPanel _browser;

    public BrowsePanel(StudioHost host, PortSession session)
    {
        _host  = host;
        _session = session;
        _browser = new ItemBrowserPanel(host, session);
    }

    public StageId         Id      => StageId.Browse;
    public string          Title   => "Browse";
    public FontAwesomeIcon Icon    => FontAwesomeIcon.Search;
    public string          Purpose => "Find gear or a character feature and add it to the modpack.";

    public void DrawCanvas() => _browser.Draw();

    public void DrawInspector()
    {
        var subject = _browser.Highlighted;
        if (subject == null)
        {
            Lu.HintWrapped("Select a row to view its game files. Click + or drag it to the list on the left to add it.");
            return;
        }

        bool inPack = _session.IsInModpack(subject.Key);
        Lu.SectionHeader(subject.DisplayName);
        if (inPack)
            Lu.Tooltip("Already in the modpack.");

        if (subject is AnimationSubject animation)
        {
            if (animation.Target.Command.Length > 0)
                Lu.LabeledValue("Command", animation.Target.Command);
            ImGui.Spacing();
            ImGui.TextColored(Theme.Muted, "Animations");
            foreach (var timeline in animation.Target.Timelines)
            {
                Lu.Icon(timeline.Editable ? FontAwesomeIcon.Check : FontAwesomeIcon.Minus, timeline.Editable ? Theme.Good : Theme.Faint);
                ImGui.SameLine();
                ImGui.TextColored(timeline.Editable ? Theme.Muted : Theme.Faint, $"{timeline.Label}: {timeline.Key}");
                if (timeline.Reason != null)
                    Lu.Tooltip(timeline.Reason);
            }
            return;
        }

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
        else if (subject is WeaponSubject weapon)
        {
            Lu.LabeledValue("Class", weapon.Model.Category.Length > 0 ? weapon.Model.Category : "Weapon");
            Lu.LabeledValue("Model", weapon.Model.OffHand ? $"{weapon.IdDisplay}, off hand" : weapon.IdDisplay, "Weapon ID and body.");
            Lu.LabeledValue("Game path", weapon.ModelGamePath(default));
        }
        else if (subject is CreatureSubject creature)
        {
            Lu.LabeledValue("Model", creature.IdDisplay, "Model ID and body, or a demihuman's equipment ID and part.");
            Lu.LabeledValue("Game path", creature.ModelGamePath(default));
        }
        Lu.LabeledValue("Materials", subject.MaterialFolder(subject.BaseRace), "Where the mod writes .mtrl files for this item.");
        Lu.LabeledValue("Textures", subject.TextureFolder);

        ImGui.Spacing();
        if (subject.MultiRace)
        {
            var native = _host.GameData.GetNativeRaces(subject);
            ImGui.TextColored(Theme.Muted, subject is GearSubject ? "Races with their own model" : "Races that have this ID");
            if (ImGui.BeginTable("##BrowseRaces", 2, ImGuiTableFlags.SizingStretchSame))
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
        if (inPack)
        {
            if (Lu.IconTextButton(FontAwesomeIcon.ArrowRight, "Open its set-up"))
                _session.Focus(new Target(TargetKind.Item, subject.Key));
        }
        else if (Lu.IconTextButton(FontAwesomeIcon.Plus, "Add to modpack", $"Adds to {_session.Label(_session.AddInto)}."))
        {
            _session.AddItem(subject);
        }
        else if (subject is FeatureSubject { Kind: SubjectKind.Face } face
                 && Lu.IconTextButton(FontAwesomeIcon.Palette, "Add with skin material", "For replacing its textures."))
        {
            _session.AddItem(SkinMaterials.StartWith(face, SkinKind.Vanilla));
        }
    }
}
