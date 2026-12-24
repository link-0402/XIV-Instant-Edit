using System.Numerics;
using InstantEdit.Services.Physics;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// The steps undo and redo go over, the state each brings back, and the groin's IVCS areas.
/// </summary>
internal static class PhysicsHistoryScenarios
{
    public static void Run()
    {
        CheckLabels();
        CheckSteps();
    }

    private static PhybSimulator Area(params string[] bones)
    {
        var simulator = new PhybSimulator { Group = PhysicsAreas.ChestGroup };
        foreach (var bone in bones)
        {
            simulator.Attracts.Add(new PhybAttract { Bone = PhybName.From(bone), Chain = (short)simulator.Chains.Count, Node = 2, Stiffness = 0.02f });
            simulator.Chains.Add(new PhybChain
            {
                Dampening = 0.1f,
                LastBoneOffset = new Vector3(0.12f, 0, 0),
                Nodes =
                [
                    new PhybNode { Bone = PhybName.From(bone), ConeMaxAngle = PhysicsTemplates.Radians(8) },
                    new PhybNode { Bone = PhybName.From(bone + "_mid"), Radius = 0.01f, ConeMaxAngle = PhysicsTemplates.Radians(4) },
                    new PhybNode { Radius = 0.04f },
                ],
            });
        }
        return simulator;
    }

    private static void CheckLabels()
    {
        var file = new PhybFile();
        file.Simulators.Add(Area("iv_ochinko_b", "iv_ochinko_c"));
        file.Simulators.Add(Area("iv_kougan_l", "iv_kougan_r"));
        file.Simulators.Add(Area("iv_funyachin_phy_a"));
        file.Simulators.Add(Area("iv_kintama_phys_l", "iv_kintama_phys_r"));
        file.Simulators.Add(Area("iv_kuritto"));
        Require(file.Simulators.All(simulator => PhysicsAreas.Classify(simulator) is { Part: PhysicsPart.Groin, Body: true }),
            "physics history: the groin's parts are body areas of the groin");
    }

    private static PhybFile Chest()
    {
        var file = new PhybFile();
        file.Simulators.Add(Area("j_mune_l", "j_mune_r"));
        return file;
    }

    private static void CheckSteps()
    {
        var document = new PhysicsDocument(Chest(), new PhysicsSource(PhysicsSourceKind.File, "Chest", "chest.phyb"), 801);
        Require(document.NextUndo() is null && document.NextRedo() is null, "physics history: a new document has nothing to undo or redo");
        var history = document.History;
        document.Checkpoint("Fit to my body");
        PhysicsKnobs.Write(document.File.Simulators[0], 0, PhysicsKnob.Damping, 0.3f);
        document.Changed();
        // A slider clicked without moving is a step that changes nothing.
        document.Checkpoint();
        Require(document.NextUndo() is { Name: "Fit to my body" } step && PhysicsKnobs.Read(step.File.Simulators[0], 0, PhysicsKnob.Damping) == 0.1f &&
                document.History > history,
            "physics history: undo names the step it goes back over, past steps that changed nothing");
        var undone = document.Undo();
        var redo = document.NextRedo();
        Require(undone && redo is { Name: "Fit to my body" } && PhysicsKnobs.Read(redo.File.Simulators[0], 0, PhysicsKnob.Damping) == 0.3f &&
                document.NextUndo() is null,
            "physics history: the step's name moves to redo, with the state redo brings back");
        document.Redo();
        document.MarkSaved(new PhysicsSource(PhysicsSourceKind.Mine, "Mine", "mine.phyb"), document.OutputBytes());
        Require(PhysicsKnobs.Read(document.Start.Simulators[0], 0, PhysicsKnob.Damping) == 0.1f &&
                PhysicsKnobs.Read(document.File.Simulators[0], 0, PhysicsKnob.Damping) == 0.3f,
            "physics history: the sliders' starting values stay those of the file as opened, through edits and saves");
    }
}
