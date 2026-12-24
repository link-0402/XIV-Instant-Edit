using System.Text.Json.Nodes;
using InstantEdit.Ui.Tours;

namespace InstantEdit.Services.Testing;

/// <summary>
/// The tour_targets tool: what the guided tours see, for the Bridge scripts that check every target is drawn. It reads only;
/// its record switch takes marks without a tour for a while, in memory, and ends by itself.
/// </summary>
internal sealed partial class BridgeTools
{
    private const int DefaultRecordSeconds = 60;
    private const int DefaultMaxAge = 5;

    private TourRunner? tourRunner;
    private TourOverlay? tourOverlay;

    /// <summary>Hands the tools the tours once they exist (they are made after them).</summary>
    public void AttachTours(TourRunner runner, TourOverlay overlay)
    {
        tourRunner = runner;
        tourOverlay = overlay;
    }

    private JsonNode TourMarks(JsonObject arguments)
    {
        var record = Bool(arguments, "record");
        var seconds = Math.Clamp(Int(arguments, "record_seconds") ?? DefaultRecordSeconds, 1, (int)(TourTargetStore.MaxRecordMs / 1000));
        var maxAge = Math.Clamp(Int(arguments, "max_age") ?? DefaultMaxAge, 0, 600);
        return framework.RunOnFrameworkThread(() =>
        {
            var store = TourTargets.Store;
            var now = Environment.TickCount64;
            if (record == true)
                store.RecordFor(now, seconds * 1000L);
            else if (record == false)
                store.StopRecording();

            var frame = TourTargets.Frame;
            var targets = new JsonArray();
            foreach (var (id, mark) in store.Recent(frame, maxAge).OrderBy(pair => pair.Id, StringComparer.Ordinal))
                targets.Add(new JsonObject
                {
                    ["id"] = id,
                    ["min"] = new JsonArray(mark.Min.X, mark.Min.Y),
                    ["max"] = new JsonArray(mark.Max.X, mark.Max.Y),
                    ["viewport"] = mark.Viewport,
                    ["age"] = frame - mark.Frame,
                });

            var runner = tourRunner;
            JsonNode? tour = runner?.Tour is { } running && runner.Step is { } step
                ? new JsonObject
                {
                    ["key"] = running.Key,
                    ["index"] = runner.Index,
                    ["number"] = runner.Number,
                    ["count"] = runner.Count,
                    ["target"] = step.Target,
                    ["kind"] = step.Kind.ToString(),
                    ["title"] = step.Title,
                    ["in_popup"] = step.InPopup,
                    ["fallback"] = runner.ShowFallback,
                }
                : null;
            return new JsonObject
            {
                ["frame"] = frame,
                ["active"] = TourTargets.Active,
                ["recording_seconds_left"] = Math.Round(store.RecordingLeft(now) / 1000.0, 1),
                ["tour"] = tour,
                ["paused"] = runner?.Paused is { } paused ? new JsonObject { ["key"] = paused.Key, ["index"] = paused.Index } : null,
                ["hint"] = tourOverlay?.Hint?.Target,
                ["completed"] = new JsonArray(config.CompletedTours.Select(key => (JsonNode)key).ToArray()),
                ["targets"] = targets,
            };
        }).GetAwaiter().GetResult();
    }
}
