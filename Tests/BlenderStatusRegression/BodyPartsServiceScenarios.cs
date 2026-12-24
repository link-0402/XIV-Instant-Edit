using System.Reflection;
using Dalamud.Plugin.Services;
using InstantEdit.Services.BodyParts;
using InstantEdit.Services.Heels;
using static InstantEdit.TestSupport.Assertions;

/// <summary>Add body parts' service: what a failed Add leaves on the card.</summary>
internal static class BodyPartsServiceScenarios
{
    public static void Run()
    {
        using var service = new BodyPartsService(null!, null!, null!, null!, null!, null!, null!, [], DispatchProxy.Create<IPluginLog, QuietLog>());
        // Gear no model can be made for, so Add fails before it writes anything.
        var gear = new WornBodyGear(HeelsSlot.Top, "top.mdl", "chara/equipment/e0123/model/c0201e0123_top.mdl", "Ring Mod", null, [], "It doesn't fit.");
        var part = new BodyPartOffer(gear, null!, null);
        var check = new BodyPartsCheck(0, [gear], [part], "Ring Mod", true);
        typeof(BodyPartsService).GetField("_check", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(service, check);
        Require(service.Add([part], toggles: false) && SpinWait.SpinUntil(() => !service.Busy, TimeSpan.FromSeconds(30)), "body parts service: Add runs and ends");
        Require(service.LastError is { Length: > 0 } && ReferenceEquals(service.Checked, check),
            $"body parts service: parts that don't fit leave the check as it was, so others can be picked ({service.LastError})");
    }
}
