using System.Numerics;
using InstantEdit.Services.Physics;
using InstantEdit.Ui;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// Simple mode of the physics editor: how a chain hangs and swings worked out from its settings, the settings worked out for a wanted
/// look, and the sliders over both, with their undo steps, both sides, start marks and reset.
/// </summary>
internal static class PhysicsSimpleScenarios
{
    public static void Run()
    {
        CheckHang();
        CheckLooks();
        CheckFloaty();
        CheckGlued();
        CheckParts();
        CheckOpening();
        CheckDrag();
        CheckSides();
        CheckSkeletons();
        CheckEnds();
        CheckCalibration();
        CheckReset();
    }

    // ---- Made-up chains ----

    /// <summary> A turn whose X axis points along <paramref name="direction"/>. </summary>
    private static Quaternion Along(Vector3 direction)
    {
        var to = Vector3.Normalize(direction);
        return Quaternion.Normalize(new Quaternion(Vector3.Cross(Vector3.UnitX, to), 1 + to.X));
    }

    private static readonly PhysicsSkeleton Bones = Skeleton();
    private static readonly Dictionary<string, PhysicsFrame> Rest = PhysicsBody.RestPose(Bones);

    /// <summary> A spine and hips with the physics bones of three parts, the right side's mirroring the left's. </summary>
    private static PhysicsSkeleton Skeleton()
    {
        var bones = new List<PhysicsBone>
        {
            new("n_root", "", Vector3.Zero, Quaternion.Identity),
            new("j_sebo_b", "n_root", new Vector3(0, 1.1f, 0), Quaternion.Identity),
            new("j_kosi", "n_root", new Vector3(0, 0.9f, 0), Quaternion.Identity),
        };
        void Pair(string name, string parent, Vector3 place, Vector3 direction)
        {
            var turn = Along(direction);
            bones.Add(new PhysicsBone(name + "_l", parent, place, turn));
            bones.Add(new PhysicsBone(name + "_r", parent, place with { X = -place.X }, new Quaternion(turn.X, -turn.Y, -turn.Z, turn.W)));
        }
        Pair("j_mune", "j_sebo_b", new Vector3(0.06f, 0, 0.05f), new Vector3(0.25f, -0.1f, 1));
        Pair("iv_shiri", "j_kosi", new Vector3(0.07f, 0, -0.05f), new Vector3(0.2f, 0.1f, -1));
        Pair("ya_shiri_phys", "j_kosi", new Vector3(0.08f, -0.02f, -0.06f), new Vector3(0.1f, 0, -1));
        Pair("iv_daitai_phys", "j_kosi", new Vector3(0.09f, -0.2f, 0), new Vector3(0.05f, -1, 0.05f));
        return new PhysicsSkeleton(bones);
    }

    /// <summary> A spring of a left bone: how hard, and where from the resting tip it pulls, in metres. </summary>
    private readonly record struct Pull(float Stiffness, Vector3 Off, string Bone = "j_sebo_b");

    /// <summary> An area of a bone and its mirror, the left side given. </summary>
    private static PhybSimulator Area(string bone, float length, float weight, float settle, float follow, float swing, int loops, float gravity, params Pull[] pulls)
    {
        var simulator = new PhybSimulator { Gravity = new Vector3(0, gravity, 0), ConstraintLoop = (short)loops, Group = PhysicsAreas.ChestGroup };
        foreach (var side in new[] { "_l", "_r" })
        {
            var name = bone + side;
            var parent = Bones.ParentOf(name);
            var tip = side == "_l" ? new Vector3(length, 0, 0) : PhysicsAreas.MirrorOffset(new Vector3(length, 0, 0), bone + "_l", name, Rest);
            simulator.Chains.Add(new PhybChain
            {
                Dampening = settle, MaxSpeed = 10, LastBoneOffset = tip,
                Nodes =
                [
                    new PhybNode { Bone = PhybName.From(name), ConeMaxAngle = PhysicsTemplates.Radians(swing), ConeAxisOffset = Rest[parent].ToLocal(Rest[parent].Position + Rest[name].Turn(tip)) },
                    new PhybNode { GravityScale = weight, AttractByAnimation = follow, ConeMaxAngle = MathF.PI },
                ],
            });
            foreach (var pull in pulls)
            {
                var off = side == "_l" ? pull.Off : pull.Off with { X = -pull.Off.X };
                simulator.Attracts.Add(new PhybAttract
                {
                    Bone = PhybName.From(pull.Bone), Offset = Rest[pull.Bone].ToLocal(Rest[name].Place(tip) + off), Chain = (short)(simulator.Chains.Count - 1), Node = 1,
                    Stiffness = pull.Stiffness,
                });
            }
        }
        return simulator;
    }

    private static PhybFile File(params PhybSimulator[] areas)
    {
        var file = new PhybFile();
        file.Simulators.AddRange(areas);
        return file;
    }

    private static PhysicsTipChain Read(PhybFile file, int simulator = 0, int chain = 0)
        => PhysicsTipChain.Read(file, simulator, chain, Bones, Rest) ?? throw new InvalidOperationException("The made-up chain should read.");

    private static PhybSimulator Chest(float weight = 0.2f, float settle = 0.1f, float stiffness = 0.035f)
        => Area("j_mune", 0.145f, weight, settle, 0.02f, 40, 2, -9.8f, new Pull(stiffness, Vector3.Zero));

    /// <summary> The kinds of chains found in physics mods, each once. </summary>
    private static IEnumerable<(string Name, PhybFile File)> Kinds()
    {
        yield return ("one spring", File(Chest()));
        yield return ("several springs, one pass", File(Area("iv_shiri", 0.106f, 0.1f, 0.01f, 0.03f, 60, 1, -9.8f, new Pull(0.04f, new Vector3(0.02f, 0.05f, -0.04f)),
            new Pull(0.02f, new Vector3(-0.05f, 0, 0), "j_kosi"), new Pull(0.005f, new Vector3(0, -0.1f, 0)))));
        yield return ("a spring that pushes", File(Area("j_mune", 0.145f, 0.1f, 0.04f, 0.03f, 60, 1, -9.8f, new Pull(-0.002f, new Vector3(0, -0.4f, 0)))));
        yield return ("no spring", File(Area("j_mune", 0.12f, 0.1f, 0.05f, 0.04f, 45, 1, -9.8f)));
        yield return ("no gravity", File(Area("iv_shiri", 0.1f, 0.1f, 0.02f, 0, 60, 2, 0, new Pull(0.015f, new Vector3(0, 0.03f, 0)))));
        yield return ("a spring far off rest", File(Area("ya_shiri_phys", 0.06f, 0.1f, 0.02f, 0.03f, 90, 1, -9.8f, new Pull(0.04f, new Vector3(0, 0.12f, 0.05f)))));
        yield return ("already weightless", File(Area("j_mune", 0.145f, 0, 0.05f, 0.03f, 60, 2, -9.8f, new Pull(0.03f, Vector3.Zero))));
        var trailing = Chest();
        trailing.Chains[0].Nodes.Add(new PhybNode { Bone = PhybName.From("iv_c_mune_l"), GravityScale = 0.4f, AttractByAnimation = 0.3f, ConeMaxAngle = 1 });
        yield return ("a bone after the tip", File(trailing));
    }

    // ---- One chain ----

    private static void CheckHang()
    {
        foreach (var (name, file) in Kinds())
        {
            var tip = Read(file);
            var (place, previous) = (tip.Shape.Rest, tip.Shape.Rest);
            for (var i = 0; i < 1200; i++)
                PhysicsTipMotion.Advance(tip.Shape, tip.Settings, Vector3.Zero, tip.Shape.Rest, tip.Shape.Axis,
                    Enumerable.Range(0, tip.Shape.Targets.Length).Select(k => PhysicsTipMotion.Target(tip.Shape, tip.Settings, k)).ToArray(), ref place, ref previous);
            Require(Degrees(place, PhysicsTipMotion.Hang(tip.Shape, tip.Settings)) < 0.1f, $"physics simple: {name}: the tip hangs where stepping it settles");
        }
        var heavy = Read(File(Chest(weight: 1.5f)));
        Require(Degrees(PhysicsTipMotion.Hang(heavy.Shape, heavy.Settings with { Swing = 0.1f }), heavy.Shape.Axis) is > 5.6f and < 5.8f,
            "physics simple: the swing limit holds a hanging tip at its edge");
        Require(Read(File(Chest())).Settings is { Weight: 0.2f, Settle: 0.1f, Follow: 0.02f, Springs: [0.035f], Lift: 0 },
            "physics simple: a chain's settings are the file's own");
        var chain = Chest();
        chain.Chains[0].Nodes[1].Bone = PhybName.From("j_sebo_b");
        Require(PhysicsTipChain.Read(File(chain), 0, 0, Bones, Rest) is null && PhysicsTipChain.Read(File(Chest()), 0, 0, Bones, new Dictionary<string, PhysicsFrame>()) is null,
            "physics simple: chains of several bones, and bones the skeleton lacks, aren't for Simple");
    }

    private static float Degrees(Vector3 a, Vector3 b)
        => PhysicsTemplates.Degrees(MathF.Acos(Math.Clamp(Vector3.Dot(Vector3.Normalize(a), Vector3.Normalize(b)), -1, 1)));

    private static void CheckLooks()
    {
        foreach (var (name, file) in Kinds())
        {
            var tip = Read(file);
            var now = new PhysicsOutcome(tip.Shape, tip.Settings);
            Require(now.Steers, $"physics simple: {name}: something pulls the tip back");
            foreach (var look in new[] { PhysicsLook.Sag, PhysicsLook.Bounce })
            {
                var (least, most) = now.Reach(look);
                Require(least <= now.Read(look) + 1e-3f && now.Read(look) <= most + 1e-3f && most - least > 1, $"physics simple: {name}: {look} reaches to both sides of today's");
                foreach (var share in new[] { -0.5f, 0.05f, 0.3f, 0.6f, 0.95f, 1.5f })
                {
                    var goal = least + (most - least) * share;
                    var made = now.With(look, goal);
                    var got = new PhysicsOutcome(tip.Shape, made);
                    goal = Math.Clamp(goal, least, most);
                    Require(MathF.Abs(got.Read(look) - goal) < (look == PhysicsLook.Sag ? 0.3f : MathF.Max(goal * 0.03f, 0.3f)),
                        $"physics simple: {name}: {look} gets to {goal:F2}, or stops at the end of its reach (got {got.Read(look):F2})");
                    if (look == PhysicsLook.Sag || goal < now.Bounce)
                        Require(made.Settle == tip.Settings.Settle && made.Swing == tip.Settings.Swing && made.MaxSpeed == tip.Settings.MaxSpeed,
                            $"physics simple: {name}: {look} leaves Settle and the limits alone, but for more bounce");
                    if (look == PhysicsLook.Bounce)
                        Require(MathF.Abs(got.Sag - now.Sag) < 0.3f && PhysicsTipMotion.Pull(made, tip.Shape.Loops) < 0.91f, $"physics simple: {name}: Bounce keeps the sag and never glues the tip");
                    else
                        Require(MathF.Abs(PhysicsTipMotion.Pull(made, tip.Shape.Loops) - PhysicsTipMotion.Pull(tip.Settings, tip.Shape.Loops)) < 1e-4f &&
                                made.Weight >= 0 && made.Lift is >= -PhysicsOutcome.MostLift and <= PhysicsOutcome.MostLift, $"physics simple: {name}: Sag keeps the whole pull");
                }
            }
            Require(Enum.GetValues<PhysicsLook>().All(look => ReferenceEquals(now.With(look, now.Read(look)), tip.Settings)), $"physics simple: {name}: today's look gives today's settings");
            var (shortest, longest) = now.Reach(PhysicsLook.Wobble);
            Require(shortest < 0.25f && longest >= 2.9f, $"physics simple: {name}: Wobble goes from hardly any to three seconds");
            foreach (var share in new[] { 0, 0.2f, 0.6f, 1 })
            {
                var made = now.With(PhysicsLook.Wobble, shortest + (longest - shortest) * share);
                var got = new PhysicsOutcome(tip.Shape, made);
                Require(MathF.Abs(got.Wobble - shortest - (longest - shortest) * share) < 0.03f && MathF.Abs(got.Sag - now.Sag) < 0.3f && made.Swing == tip.Settings.Swing &&
                        (got.Wobble > now.Wobble || made.Same(tip.Settings with { Settle = made.Settle })),
                    $"physics simple: {name}: Wobble gets there and keeps the sag, and less of it is Settle alone");
            }
            Require(now.With(PhysicsLook.Range, 20).Same(tip.Settings with { Swing = PhysicsTemplates.Radians(20) }), $"physics simple: {name}: Range changes the swing limit alone");
        }
        var chest = Read(File(Chest()));
        var look0 = new PhysicsOutcome(chest.Shape, chest.Settings);
        Require(look0.With(PhysicsLook.Sag, look0.Sag + 4).Same(chest.Settings with { Weight = look0.With(PhysicsLook.Sag, look0.Sag + 4).Weight }) &&
                look0.With(PhysicsLook.Sag, look0.Sag + 4).Weight > chest.Settings.Weight,
            "physics simple: hanging lower is Weight alone");
        Require(look0.With(PhysicsLook.Sag, look0.Reach(PhysicsLook.Sag).Least) is { Weight: 0, Lift: > 0 }, "physics simple: lifting past weightless moves the spring up");
        var pushing = Read(Kinds().First(kind => kind.Name == "a spring that pushes").File);
        var pushed = new PhysicsOutcome(pushing.Shape, pushing.Settings);
        Require(pushed.With(PhysicsLook.Sag, pushed.Reach(PhysicsLook.Sag).Least) is { Weight: 0, Lift: < 0 }, "physics simple: a spring that pushes lifts by going down");
        var weightless = Read(Kinds().First(kind => kind.Name == "no gravity").File);
        var floating = new PhysicsOutcome(weightless.Shape, weightless.Settings);
        Require(floating.With(PhysicsLook.Sag, floating.Sag + 5) is { Lift: < 0 } lower && lower.Weight == weightless.Settings.Weight &&
                floating.With(PhysicsLook.Sag, floating.Sag - 5) is { Lift: > 0 },
            "physics simple: without gravity the spring moves both ways and Weight stays");
        var bare = Read(Kinds().First(kind => kind.Name == "no spring").File);
        Require(new PhysicsOutcome(bare.Shape, bare.Settings) is var hung && hung.With(PhysicsLook.Sag, -90) is { Weight: < 0.001f, Lift: 0 },
            "physics simple: without a spring lifting stops at no weight");
        Require(!new PhysicsOutcome(chest.Shape, chest.Settings with { Swing = MathF.PI }).SagStopsAtRange && look0.SagStopsAtRange, "physics simple: a tight swing limit is what stops the sag");
    }

    /// <summary> A part so soft that firming it first makes it bounce more. </summary>
    private static void CheckFloaty()
    {
        var tip = Read(File(Area("j_mune", 0.145f, 0.02f, 0.02f, 0, 90, 1, -9.8f, new Pull(0.006f, Vector3.Zero))));
        var now = new PhysicsOutcome(tip.Shape, tip.Settings);
        var firmer = new PhysicsOutcome(tip.Shape, tip.Settings with { Springs = [0.02f] });
        Require(firmer.Bounce > now.Bounce, "physics simple: the made-up floaty part sits under its peak");
        var less = now.With(PhysicsLook.Bounce, now.Bounce * 0.7f);
        var more = now.With(PhysicsLook.Bounce, now.Bounce * 1.05f);
        Require(less.Springs[0] > more.Springs[0] && more.Springs[0] > tip.Settings.Springs[0] && MathF.Abs(new PhysicsOutcome(tip.Shape, less).Bounce / (now.Bounce * 0.7f) - 1) < 0.03f,
            "physics simple: less bounce always means firmer, also from under the peak");
    }

    private static void CheckGlued()
    {
        var chest = Read(File(Chest()));
        foreach (var (settings, name) in new[] { (chest.Settings with { Follow = 1 }, "stuck to the animation"), (chest.Settings with { Follow = 0, Springs = [0] }, "with nothing pulling") })
        {
            var look = new PhysicsOutcome(chest.Shape, settings);
            Require(!look.Steers && float.IsFinite(look.Sag) && float.IsFinite(look.Bounce) && ReferenceEquals(look.With(PhysicsLook.Sag, 10), settings) &&
                    ReferenceEquals(look.With(PhysicsLook.Bounce, 5), settings) && look.Reach(PhysicsLook.Bounce) == (look.Bounce, look.Bounce),
                $"physics simple: a tip {name} has a look but no way to another");
        }
        var stiff = new PhysicsOutcome(chest.Shape, chest.Settings with { Springs = [0.8f] });
        Require(stiff.Steers && MathF.Abs(stiff.Reach(PhysicsLook.Bounce).Least - stiff.Bounce) < 1e-3f && stiff.Reach(PhysicsLook.Bounce).Most > stiff.Bounce,
            "physics simple: a part firmer than Bounce goes only gets softer");
    }

    // ---- The sliders ----

    private static PhysicsDocument Open(PhybFile file) => new(PhybFile.Parse(file.ToBytes()), new PhysicsSource(PhysicsSourceKind.File, "Test", ""), 801);

    private static PhysicsSimpleModel Show(PhysicsDocument document, PhysicsPart? part = null)
    {
        var model = new PhysicsSimpleModel();
        model.Show(document, Bones, Rest);
        if (part is { } wanted)
            model.Pick(wanted);
        return model;
    }

    private static PhybSimulator Thighs() => Area("iv_daitai_phys", 0.09f, 0.1f, 0.03f, 0.03f, 40, 1, -9.8f, new Pull(0.015f, Vector3.Zero, "j_kosi"));
    private static PhybSimulator ButtIvcs() => Area("iv_shiri", 0.106f, 0.1f, 0.03f, 0.02f, 60, 1, -9.8f, new Pull(0.03f, new Vector3(0, 0.02f, -0.02f), "j_kosi"));
    private static PhybSimulator ButtYas() => Area("ya_shiri_phys", 0.06f, 0.15f, 0.05f, 0.02f, 60, 1, -9.8f, new Pull(0.03f, new Vector3(0, -0.02f, 0), "j_kosi"));

    private static void CheckParts()
    {
        var skirt = new PhybSimulator { Group = 2, Chains = [new PhybChain { LastBoneOffset = Vector3.UnitX, Nodes = [new PhybNode { Bone = PhybName.From("j_sk_b_a_l") }, new PhybNode()] }] };
        var model = Show(Open(File(skirt, Thighs(), ButtYas(), Chest(), ButtIvcs())));
        Require(model.Parts.SequenceEqual([PhysicsPart.Chest, PhysicsPart.Butt, PhysicsPart.Thighs]) && model.Part == PhysicsPart.Chest && model.Areas.SequenceEqual([3]),
            "physics simple: one button per part the file has, both skeletons' bones under one, skirts left out");
        model.Pick(PhysicsPart.Butt);
        Require(model.Part == PhysicsPart.Butt && model.Areas.Order().SequenceEqual([2, 4]) && model.Looks.Count == 4, "physics simple: a part covers every area that has its bones");
        model.Pick(PhysicsPart.Pecs);
        Require(model.Part == PhysicsPart.Butt, "physics simple: a part the file lacks can't be picked");
        model.Pick(PhysicsPart.Thighs);
        Require(!model.Looks.Contains(PhysicsLook.Sag) && model.Looks.Count == 3, "physics simple: thighs have no Sag");
        Require(Show(Open(File(skirt))) is { Parts.Count: 0, Part: null, CanReset: false } empty && empty.Areas.Count == 0 && empty.Balls(1).Count == 0,
            "physics simple: a file without body parts has nothing to set");

        var document = Open(File(Chest(), Thighs()));
        model = Show(document, PhysicsPart.Thighs);
        document.Checkpoint();
        document.File.Simulators[1].Excluded = true;
        document.Changed();
        model.Show(document, Bones, Rest);
        Require(model.Parts.SequenceEqual([PhysicsPart.Chest]) && model.Part == PhysicsPart.Chest, "physics simple: an area switched off in Advanced leaves, and its part with it");
        document.Undo();
        model.Show(document, Bones, Rest);
        Require(model.Parts.Count == 2 && model.Part == PhysicsPart.Chest, "physics simple: undo brings it back");
    }

    private static void CheckOpening()
    {
        var document = Open(File(Chest(), ButtIvcs(), ButtYas()));
        var bytes = document.File.ToBytes();
        var model = Show(document);
        foreach (var part in model.Parts)
        {
            model.Pick(part);
            foreach (var look in model.Looks)
                Require(model.Slide(look) is { Off: null, Start: { } start } slide && slide.At == start && slide.Least <= slide.At && slide.At <= slide.Most && slide.At is > 0 and < 1,
                    $"physics simple: {part}: {look} opens at its start mark, inside its reach");
            model.Balls(1);
            model.Release();
        }
        Require(document.File.ToBytes().AsSpan().SequenceEqual(bytes) && !document.CanUndo && !document.Dirty && !model.CanReset, "physics simple: opening and looking around changes nothing");
    }

    private static void CheckDrag()
    {
        var document = Open(File(Chest(), Thighs()));
        var opened = document.File.ToBytes();
        var model = Show(document);
        foreach (var look in model.Looks)
        {
            var from = model.Slide(look);
            var before = document.File.ToBytes();
            foreach (var at in new[] { from.At + 0.03f, from.At + 0.06f, from.At + 0.04f })
            {
                model.Drag(look, at);
                Require(MathF.Abs(model.Slide(look).At - at) < 0.01f, $"physics simple: {look} follows the drag");
            }
            var there = document.File.ToBytes();
            Require(!there.AsSpan().SequenceEqual(before) && model.Slide(look).Start == from.Start, $"physics simple: a drag of {look} writes to the file and leaves its start mark");
            model.Drag(look, from.At);
            Require(document.File.ToBytes().AsSpan().SequenceEqual(before), $"physics simple: dragging {look} back puts back the same settings");
            model.Drag(look, from.At + 0.04f);
            model.Release();
            Require(document.File.ToBytes().AsSpan().SequenceEqual(there), $"physics simple: where {look} was dragged by way of doesn't matter");
            Require(document.NextUndo() is { Name: { Length: > 0 } } && document.Undo() && document.File.ToBytes().AsSpan().SequenceEqual(before), $"physics simple: a drag of {look} is one undo step");
            model.Show(document, Bones, Rest);
            Require(MathF.Abs(model.Slide(look).At - from.At) < 1e-4f, $"physics simple: undo moves {look} back");
            document.Redo();
            model.Show(document, Bones, Rest);
        }
        Require(document.File.Simulators[1].Chains[0].Nodes[1].GravityScale == document.Start.Simulators[1].Chains[0].Nodes[1].GravityScale && !document.File.ToBytes().AsSpan().SequenceEqual(opened),
            "physics simple: other parts stay as they are");

        // The character is read again after a preview, which can end while the next drag is on.
        document = Open(File(Chest()));
        opened = document.File.ToBytes();
        model = Show(document);
        var place = model.Slide(PhysicsLook.Sag).At;
        model.Drag(PhysicsLook.Sag, place + 0.1f);
        var again = new PhysicsSkeleton(Bones.Body);
        model.Show(document, again, PhysicsBody.RestPose(again));
        model.Drag(PhysicsLook.Sag, place + 0.15f);
        model.Drag(PhysicsLook.Sag, place);
        Require(document.File.ToBytes().AsSpan().SequenceEqual(opened), "physics simple: reading the same character again in the middle of a drag keeps its start");
        model.Drag(PhysicsLook.Sag, place + 0.15f);
        Require(document.Undo() && !document.CanUndo && document.File.ToBytes().AsSpan().SequenceEqual(opened), "physics simple: and its one undo step");
        var moved = Bones.Body.Select(bone => bone.Name.StartsWith("j_mune") ? bone with { Rotation = Along(new Vector3(0.25f, 0.4f, 1)) } : bone).ToList();
        var other = new PhysicsSkeleton(moved);
        model.Show(document, other, PhysicsBody.RestPose(other));
        Require(MathF.Abs(model.Slide(PhysicsLook.Sag).At - place) > 0.01f, "physics simple: another character's bones are read anew");

        // Parts too stiff for the slider's scale to tell their bounce.
        foreach (var (stiffness, follow, loops) in new[] { (0.9f, 0.02f, 1), (0.6f, 0.1f, 2), (0.035f, 0.5f, 4) })
        {
            document = Open(File(Area("j_mune", 0.145f, 0.2f, 0.1f, follow, 40, loops, -9.8f, new Pull(stiffness, Vector3.Zero))));
            opened = document.File.ToBytes();
            model = Show(document);
            var stiff = model.Slide(PhysicsLook.Bounce).At;
            model.Drag(PhysicsLook.Bounce, 0.3f);
            model.Drag(PhysicsLook.Bounce, stiff);
            model.Release();
            Require(document.File.ToBytes().AsSpan().SequenceEqual(opened), $"physics simple: a very stiff part ({stiffness} x{loops}) goes back to its own settings too");
        }

        // Wobble shows on Bounce, which writes nothing of its own.
        document = Open(File(Chest()));
        model = Show(document);
        var bounce = model.Slide(PhysicsLook.Bounce).At;
        model.Drag(PhysicsLook.Wobble, 0);
        Require(model.Slide(PhysicsLook.Bounce).At < bounce && document.File.Simulators[0].Attracts[0].Stiffness == document.Start.Simulators[0].Attracts[0].Stiffness &&
                document.File.Simulators[0].Chains[0].Dampening is > 0.15f and <= 0.3f,
            "physics simple: settling faster bounces less, by Settle alone");
        model.Release();
    }

    private static void CheckSides()
    {
        var document = Open(File(Chest()));
        var model = Show(document);
        foreach (var (look, at) in new[] { (PhysicsLook.Sag, 0f), (PhysicsLook.Bounce, 0f), (PhysicsLook.Range, 0.1f) })
        {
            model.Drag(look, at);
            model.Release();
        }
        var area = document.File.Simulators[0];
        var (left, right) = (Read(document.File), Read(document.File, 0, 1));
        Require(left.Mirrors(right) && left.Settings.Weight == 0 && left.Settings.Springs[0] > 0.035f && area.Attracts[0].Offset != document.Start.Simulators[0].Attracts[0].Offset &&
                Vector3.Distance(PhysicsAreas.MirrorOffset(Rest["j_sebo_b"].ToLocal(Rest["j_sebo_b"].Place(area.Attracts[0].Offset)), "j_sebo_b", "j_sebo_b", Rest), area.Attracts[1].Offset) < 1e-5f,
            "physics simple: both sides get the same settings, the spring's place mirrored");

        var uneven = Chest();
        uneven.Chains[1].Nodes[1].GravityScale = 0.4f;
        document = Open(File(uneven));
        var before = (Sag(document, 0), Sag(document, 1));
        model = Show(document);
        model.Drag(PhysicsLook.Sag, model.Slide(PhysicsLook.Sag).At + 0.05f);
        model.Release();
        Require(MathF.Abs(Sag(document, 0) - before.Item1 - 3) < 0.05f && MathF.Abs(Sag(document, 1) - before.Item2 - 3) < 0.05f && before.Item2 - before.Item1 > 1,
            "physics simple: sides that differ keep their difference");
    }

    private static float Sag(PhysicsDocument document, int chain, int simulator = 0) => Looks(document, simulator, chain).Sag;

    private static float Range(PhysicsDocument document, int simulator) => Looks(document, simulator).Read(PhysicsLook.Range);

    private static PhysicsOutcome Looks(PhysicsDocument document, int simulator, int chain = 0)
    {
        var tip = Read(document.File, simulator, chain);
        return new PhysicsOutcome(tip.Shape, tip.Settings);
    }

    private static void CheckSkeletons()
    {
        var document = Open(File(ButtIvcs(), ButtYas()));
        var model = Show(document);
        var (sagA, sagB) = (Sag(document, 0), Sag(document, 0, 1));
        model.Drag(PhysicsLook.Sag, model.Slide(PhysicsLook.Sag).At + 0.05f);
        model.Release();
        Require(MathF.Abs(sagB - sagA) > 3 && MathF.Abs(Sag(document, 0) - sagA - 4.25f) < 0.05f && MathF.Abs(Sag(document, 0, 1) - sagB - 4.25f) < 0.05f,
            "physics simple: two skeletons' bones sag by the same degrees");
        var (a, b) = (Looks(document, 0).Bounce, Looks(document, 1).Bounce);
        var (mostA, mostB) = (Looks(document, 0).Reach(PhysicsLook.Bounce).Most, Looks(document, 1).Reach(PhysicsLook.Bounce).Most);
        model.Drag(PhysicsLook.Bounce, model.Slide(PhysicsLook.Bounce).At / 2);
        Require(Looks(document, 0).Bounce < a * 0.9f && Looks(document, 1).Bounce < b * 0.9f, "physics simple: and both bounce less");
        model.Drag(PhysicsLook.Bounce, 1);
        Require(Looks(document, 0).Bounce > mostA * 0.9f && Looks(document, 1).Bounce > mostB * 0.9f, "physics simple: or both get to about their most, at the same end of the slider");
        model.Release();

        // Where one starts much tighter than the other, neither stands completely still.
        foreach (var (start, at, tighter, wider) in new[] { (30f, 0.1f, 2.98f, 5.96f), (3f, 0f, 1f, 9f) })
        {
            var narrow = ButtIvcs();
            foreach (var chain in narrow.Chains)
                chain.Nodes[0].ConeMaxAngle = PhysicsTemplates.Radians(start);
            document = Open(File(narrow, ButtYas()));
            model = Show(document);
            model.Drag(PhysicsLook.Range, at);
            Require(MathF.Abs(Range(document, 0) - tighter) < 0.02f && MathF.Abs(Range(document, 1) - wider) < 0.05f && MathF.Abs(model.Slide(PhysicsLook.Range).At - at) < 0.01f,
                "physics simple: Range narrows two skeletons' bones by the same factor, down to a degree");
            model.Release();
        }

        // A broken value stays where it is.
        var broken = Chest();
        broken.Chains[0].Dampening = float.NaN;
        document = Open(File(broken));
        model = Show(document);
        model.Drag(PhysicsLook.Wobble, 0.2f);
        model.Drag(PhysicsLook.Sag, 0.5f);
        model.Release();
        Require(document.File.Simulators[0].Chains is [{ Dampening: float.NaN }, var sound] && float.IsFinite(sound.Dampening) && sound.Dampening != 0.1f &&
                float.IsFinite(sound.Nodes[1].GravityScale) && document.File.Simulators[0].Attracts.All(spring => float.IsFinite(spring.Stiffness)),
            "physics simple: a value that isn't a number doesn't spread to the other side");

        // One can hang 10 degrees, the other much further.
        var tight = ButtIvcs();
        foreach (var chain in tight.Chains)
            chain.Nodes[0].ConeMaxAngle = PhysicsTemplates.Radians(12);
        document = Open(File(tight, ButtYas()));
        model = Show(document);
        var sag = model.Slide(PhysicsLook.Sag);
        for (var at = sag.At; at < sag.Most; at += 0.04f)
        {
            model.Drag(PhysicsLook.Sag, at);
            Require(MathF.Abs(model.Slide(PhysicsLook.Sag).At - at) < 0.01f, "physics simple: once one bone is at its end the other goes on, so the slider keeps up");
        }
        model.Drag(PhysicsLook.Sag, 1);
        Require(MathF.Abs(model.Slide(PhysicsLook.Sag).At - sag.Most) < 0.01f, "physics simple: and it gets all the way to the end it shows");
        model.Release();
    }

    private static void CheckEnds()
    {
        var document = Open(File(Chest(weight: 0.1f)));
        var model = Show(document);
        model.Drag(PhysicsLook.Range, 0.05f);
        model.Release();
        var sag = model.Slide(PhysicsLook.Sag);
        Require(sag.Most < 0.7f, "physics simple: a tight range takes a stretch off Sag");
        model.Drag(PhysicsLook.Sag, 1);
        Require(MathF.Abs(model.Slide(PhysicsLook.Sag).At - sag.Most) < 0.01f, "physics simple: a drag stops where the reach ends");
        model.Release();
        model.Drag(PhysicsLook.Bounce, 1);
        Require(MathF.Abs(model.Slide(PhysicsLook.Bounce).At - model.Slide(PhysicsLook.Bounce).Most) < 0.02f,
            "physics simple: Bounce gets to the end it shows");
        model.Release();

        var wide = Area("j_mune", 0.145f, 0.1f, 0, 0, 40, 2, -9.8f, new Pull(0.003f, Vector3.Zero));
        foreach (var chain in wide.Chains)
            chain.Nodes[0].ConeMaxAngle = 13;
        document = Open(File(wide));
        model = Show(document);
        Require(model.Slide(PhysicsLook.Wobble) is { At: 1, Most: 1 } && model.Slide(PhysicsLook.Range) is { At: 1 }, "physics simple: a file outside the slider's ends stretches it");
        model.Drag(PhysicsLook.Range, 0.5f);
        model.Drag(PhysicsLook.Range, 1);
        Require(document.File.Simulators[0].Chains[0].Nodes[0].ConeMaxAngle == 13, "physics simple: and going back there puts back even a limit past half a turn");
        model.Release();

        var loose = Chest(stiffness: 0);
        foreach (var chain in loose.Chains)
            chain.Nodes[1].AttractByAnimation = 0;
        document = Open(File(loose));
        model = Show(document);
        Require(model.Slide(PhysicsLook.Bounce).Off is { Length: > 0 } && model.Slide(PhysicsLook.Sag).Off is { Length: > 0 } && model.Slide(PhysicsLook.Wobble).Off is null,
            "physics simple: with nothing pulling it back, Sag and Bounce say why they're off");
        model.Drag(PhysicsLook.Sag, 0.9f);
        Require(!document.CanUndo && model.NeedsSpring, "physics simple: and don't move");
        var bare = document.File.ToBytes();
        model.AddSprings();
        Require(!model.NeedsSpring && document.File.Simulators[0].Attracts.Count(spring => spring.Stiffness == 0.04f) == 2 && model.Slide(PhysicsLook.Sag).Off is null &&
                model.Slide(PhysicsLook.Bounce).Off is null && model.CanReset,
            "physics simple: a spring for each loose bone gives them back");
        Require(document.Undo() && document.File.ToBytes().AsSpan().SequenceEqual(bare), "physics simple: in one undo step");
        document.Redo();
        model.Show(document, Bones, Rest);
        model.Reset();
        Require(document.File.ToBytes().AsSpan().SequenceEqual(bare) && model.NeedsSpring, "physics simple: and Reset takes the springs away again");
    }

    /// <summary> What the places on Bounce and Wobble look like, which the first version got wrong: most of the way moved too little to see. </summary>
    private static void CheckCalibration()
    {
        // Ten degrees root mean square on a chest: nobody saw that move.
        var faint = Show(Open(File(Area("j_mune", 0.12f, 0.335f, 0.106f, 0.079f, 35, 1, -9.8f, new Pull(0.002f, Vector3.Zero)))));
        Require(faint.Slide(PhysicsLook.Bounce).At < 0.2f, $"physics simple: a swing too small to see is near the firm end ({faint.Slide(PhysicsLook.Bounce).At:F2})");

        foreach (var (name, area) in new[] { ("chest", Chest()), ("IVCS butt", ButtIvcs()), ("YAS butt", ButtYas()), ("thighs", Thighs()) })
        {
            foreach (var chain in area.Chains)
                chain.MaxSpeed = 0.6f;
            var document = Open(File(area));
            var model = Show(document);
            var opened = Looks(document, 0).Bounce;
            Require(model.Slide(PhysicsLook.Bounce) is { Least: < 0.02f, Most: > 0.98f } && model.Slide(PhysicsLook.Wobble) is { Least: < 0.02f, Most: > 0.98f }, $"physics simple: {name}: all of Bounce and Wobble can be used");
            var swings = new[] { 0, 0.25f, 0.5f, 0.75f, 1 }.Select(at =>
            {
                model.Drag(PhysicsLook.Bounce, at);
                return Looks(document, 0).Bounce;
            }).ToArray();
            Require(swings.Zip(swings.Skip(1)).All(pair => pair.Second > pair.First + swings[^1] * 0.08f), $"physics simple: {name}: every quarter of Bounce shows ({string.Join(", ", swings.Select(swing => swing.ToString("F0")))})");
            Require(swings[2] > swings[^1] * 0.6f && swings[^1] > opened * 1.1f && swings[^1] > 60, $"physics simple: {name}: half of Bounce swings a lot, its end more than the file did ({opened:F0}: {string.Join(", ", swings.Select(swing => swing.ToString("F0")))})");
            var before = Read(document.Start).Settings;
            Require(Looks(document, 0).Settings is var loose && loose.Settle < before.Settle && loose.Swing > before.Swing && loose.MaxSpeed > before.MaxSpeed * 2,
                $"physics simple: {name}: its end takes down what holds the swing back");
            model.Drag(PhysicsLook.Bounce, 0);
            Require(Looks(document, 0).Settings is { MaxSpeed: 0.6f } firm && firm.Settle == document.Start.Simulators[0].Chains[0].Dampening && firm.Springs[0] > document.Start.Simulators[0].Attracts[0].Stiffness * 2,
                $"physics simple: {name}: its firm end is firmer springs alone");
            model.Release();
            model.Reset();
            model.Drag(PhysicsLook.Wobble, 0.5f);
            Require(Looks(document, 0).Wobble is > 1.4f and < 1.8f, $"physics simple: {name}: half of Wobble swings on for well over a second");
            model.Release();
            model.Reset();
            Require(!model.CanReset, $"physics simple: {name}: Reset takes the limits back too");
        }
    }

    private static void CheckReset()
    {
        var document = Open(File(Chest(), ButtIvcs()));
        var opened = document.File.ToBytes();
        var model = Show(document);
        model.Drag(PhysicsLook.Sag, 0.1f);
        model.Release();
        var moved = document.File.ToBytes();
        model.Pick(PhysicsPart.Butt);
        Require(!model.CanReset, "physics simple: another part has nothing to reset");
        model.Pick(PhysicsPart.Chest);
        Require(model.CanReset, "physics simple: a changed part can be reset");
        model.Reset();
        Require(document.File.ToBytes().AsSpan().SequenceEqual(opened) && !model.CanReset, "physics simple: reset puts the opened file's settings back");
        Require(document.Undo() && document.File.ToBytes().AsSpan().SequenceEqual(moved), "physics simple: as one undo step");
        document.Undo();

        // A spring deleted, a tip resized and another part changed in Advanced.
        document.Checkpoint();
        document.File.Simulators[0].Attracts.RemoveAt(0);
        document.File.Simulators[0].Chains[0].Nodes[1].Radius = 0.03f;
        document.File.Simulators[1].Chains[0].Dampening = 0.4f;
        document.Changed();
        model.Show(document, Bones, Rest);
        Require(model.CanReset && model.Slide(PhysicsLook.Sag).Off is null, "physics simple: changes made in Advanced show and count");
        model.Reset();
        var area = document.File.Simulators[0];
        Require(area.Attracts.Count == 2 && area.Attracts.Any(spring => spring is { Chain: 0, Stiffness: 0.035f }) && !model.CanReset && area.Chains[0].Nodes[1].Radius == 0.03f &&
                document.File.Simulators[1].Chains[0].Dampening == 0.4f,
            "physics simple: reset brings a deleted spring back and leaves what the sliders don't set");
    }
}
