using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;

namespace InstantEdit.Ui.Main;

/// <summary> The toolbar's options popover: model import and animation export settings. </summary>
internal sealed class OptionsPopup
{
    private const string OptionsPopupName = "##instant-edit-options";
    private readonly Configuration _config;
    private readonly Action _saveConfig;

    public OptionsPopup(Configuration config, Action saveConfig)
    {
        _config = config;
        _saveConfig = saveConfig;
    }

    public void Open() => ImGui.OpenPopup(OptionsPopupName);

    public void Draw()
    {
        ImGui.SetNextWindowSizeConstraints(Theme.Scaled(440, 0), Theme.Scaled(600, 640));
        using var popup = ImRaii.Popup(OptionsPopupName);
        if (!popup.Success)
            return;
        Lu.SectionHeader("Model import");
        DrawModelOptions();
        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();
        Lu.SectionHeader("Animation export");
        DrawAnimationExportOptions();
    }

    private void DrawModelOptions()
    {
        var useExistingSkeleton = _config.UseExistingSkeleton;
        if (ImGui.Checkbox("Remove imported armature and use existing skeleton", ref useExistingSkeleton))
        {
            _config.UseExistingSkeleton = useExistingSkeleton;
            SaveModelOptions();
        }

        if (_config.UseExistingSkeleton)
        {
            Lu.HintWrapped("Imported meshes receive an Armature modifier targeting this Blender object:");
            var skeletonName = _config.SkeletonObjectName;
            ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(180), ImGui.GetContentRegionAvail().X * 0.45f));
            if (ImGui.InputText("Skeleton object", ref skeletonName, 128))
            {
                _config.SkeletonObjectName = skeletonName;
                SaveModelOptions();
            }
            ImGui.SameLine();
            Lu.Hint("must be an existing Blender Armature");
        }
        else
        {
            Lu.HintWrapped("Each import creates its own InstantEditArmature.");
        }

        var racialScaling = _config.ApplyRacialScaling;
        if (ImGui.Checkbox("Apply racial scaling for model import", ref racialScaling))
        {
            _config.ApplyRacialScaling = racialScaling;
            SaveModelOptions();
        }
        Lu.HintWrapped("Reshapes models made for another race to your character's race. Quick Export saves them only as your race's own model.");

        var applyTexturesAndMaterials = _config.ApplyTexturesAndMaterials;
        if (ImGui.Checkbox("Apply textures and materials", ref applyTexturesAndMaterials))
        {
            _config.ApplyTexturesAndMaterials = applyTexturesAndMaterials;
            SaveModelOptions();
        }
        Lu.HintWrapped("Creates display-only Blender materials. Quick Export still writes model data only.");

        using var indent = ImRaii.PushIndent();
        using (ImRaii.Disabled(!applyTexturesAndMaterials))
        {
            var excludeBodyAndGeneralMaterials = _config.ExcludeBodyAndGeneralMaterials;
            if (ImGui.Checkbox("Exclude body and general materials", ref excludeBodyAndGeneralMaterials))
            {
                _config.ExcludeBodyAndGeneralMaterials = excludeBodyAndGeneralMaterials;
                SaveModelOptions();
            }
        }
        Lu.HintWrapped("Leaves body skin, body-piercing and pube materials as coloured placeholders.");
    }

    private void SaveModelOptions()
    {
        _config.SkeletonObjectName = string.IsNullOrWhiteSpace(_config.SkeletonObjectName)
            ? "Skeleton"
            : _config.SkeletonObjectName.Trim();
        if (_config.SkeletonObjectName.Length > 128)
            _config.SkeletonObjectName = _config.SkeletonObjectName[..128];
        _saveConfig();
    }

    private void DrawAnimationExportOptions()
    {
        var armature = _config.AnimationArmatureName;
        ImGui.SetNextItemWidth(Math.Max(Theme.Scaled(180), ImGui.GetContentRegionAvail().X * 0.45f));
        if (ImGui.InputText("Blender armature", ref armature, 128))
        {
            _config.AnimationArmatureName = armature;
            _saveConfig();
        }
        Lu.HintWrapped("Animations go onto this armature as a new action, or onto the active armature if it isn't found.");
        var keyScale = _config.AnimationKeyScale;
        if (ImGui.Checkbox("Key bone scale", ref keyScale))
        {
            _config.AnimationKeyScale = keyScale;
            _saveConfig();
        }
        Lu.HintWrapped("Also keyframes bone scale to match the game. Recordings leave out Customize+, since Magic Fit adds it.");
    }
}
