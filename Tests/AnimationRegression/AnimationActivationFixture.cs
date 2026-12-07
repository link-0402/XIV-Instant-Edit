using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.Animations;

internal static class AnimationActivationFixture
{
    public static async Task Run(Action<bool, string> check, Action<Action, string> reject)
    {
        const string root = @"D:\Mods\IE Animation 20260912 215419";
        const string path = "chara/human/c0801/skeleton/base/b0001/phy_c0801b0001.phyb";
        var file = new AnimationFileChange(path, root + @"\files/" + path, "created", root, "files/" + path, "", "hash", "", "staged");
        var other = file with { GamePath = "chara/animation.pap", Target = root + @"\files/chara/animation.pap" };
        check(PathRules.SamePhysicalPath(file.Target, file.Target.Replace('/', '\\')) &&
              PathRules.SamePhysicalPath(root + "/", root.ToLowerInvariant()) &&
              !PathRules.SamePhysicalPath(root, root + " other") &&
              !PathRules.SamePhysicalPath("Virtual Folder/created", root),
            "activation paths normalize Windows separators and root endings without accepting different or virtual paths");
        var events = new List<string>();
        Task Redraw() { events.Add("redraw"); return Task.CompletedTask; }
        Task<string> Resolve(string gamePath)
        {
            events.Add("resolve:" + gamePath);
            return Task.FromResult((gamePath == path ? file.Target : other.Target).Replace('/', '\\'));
        }
        void Validate(AnimationFileChange change) => events.Add("validate:" + change.GamePath);
        await AnimationCommitService.VerifyActivationAsync([file, other], Resolve, Validate, Redraw);
        check(events.SequenceEqual(["resolve:" + path, "validate:" + path, "resolve:chara/animation.pap", "validate:chara/animation.pap", "redraw"]),
            "activation verifies every effective mapping and file before issuing a single redraw");
        events.Clear();
        reject(() => AnimationCommitService.VerifyActivationAsync([file, other],
            p => p == path ? Resolve(p) : Task.FromResult(@"D:\Mods\Other\animation.pap"), Validate, Redraw).GetAwaiter().GetResult(),
            "an actual activation conflict is rejected");
        check(!events.Contains("redraw"), "a mapping conflict cannot trigger an unverified character rebuild");
        events.Clear();
        reject(() => AnimationCommitService.VerifyActivationAsync([file], Resolve,
            _ => throw new IOException("Output changed after activation"), Redraw).GetAwaiter().GetResult(),
            "changed animation output fails activation verification");
        check(!events.Contains("redraw"), "a changed output file cannot trigger an unverified character rebuild");
        events.Clear();
        var copy = other with { AddedFor = path, RaceCopy = true };
        await AnimationCommitService.VerifyActivationAsync([file, copy], p => p == path ? Resolve(p) : Task.FromResult(@"D:\Mods\Other\animation.pap"), Validate, Redraw);
        check(events.SequenceEqual(["resolve:" + path, "validate:" + path, "validate:chara/animation.pap", "redraw"]),
            "a race copy another mod outranks doesn't fail the save, and its file is still checked");
        reject(() => AnimationCommitService.VerifyActivationAsync([file, copy], Resolve,
            change => { if (change.RaceCopy) throw new IOException("Output changed after activation"); }, Redraw).GetAwaiter().GetResult(),
            "a race copy whose file changed fails activation");
        reject(() => AnimationCommitService.VerifyActivationAsync([file with { GamePath = "chara/animation.pap" }],
            _ => Task.FromResult(@"D:\Mods\Other\animation.pap"), Validate, Redraw).GetAwaiter().GetResult(),
            "the edited file outranked still fails activation");
        events.Clear();
        var shared = other with { AddedFor = path, SharedDependency = true };
        await AnimationCommitService.VerifyActivationAsync([file, shared], p => p == path ? Resolve(p) : Task.FromResult(@"D:\Mods\Library\animation.pap"), Validate, Redraw);
        check(events.SequenceEqual(["resolve:" + path, "validate:" + path, "validate:chara/animation.pap", "redraw"]),
            "a shared dependency a library outranks with its own file doesn't fail the save, and its file is still checked");
        reject(() => AnimationCommitService.VerifyActivationAsync([file, shared], Resolve,
            change => { if (change.SharedDependency) throw new IOException("Output changed after activation"); }, Redraw).GetAwaiter().GetResult(),
            "a shared dependency whose file changed fails activation");
    }
}
