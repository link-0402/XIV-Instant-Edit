using System.Text.Json;
using System.Text.Json.Nodes;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;
using Dalamud.Plugin.Services;
using InstantEdit.Ui;
using InstantEdit.Ui.Material;

namespace InstantEdit.Services.Testing;

/// <summary>
/// Test tools for XIV Bridge, a separate dev plugin that lets Claude Code look inside the running game:
/// read-only state dumps that answer the in-game acceptance checklists in Tests/, and the build tool, which
/// makes a new mod from a model and textures (BridgeTools.Build.cs). Registered over Dalamud IPC only when
/// Instant Edit runs as a dev plugin; without the bridge nothing happens. The bridge calls
/// <c>InstantEdit.XivBridge.Invoke</c> on a worker thread, any time (it doesn't ask for automation), and tools
/// that read UI state hop to the framework thread, where the windows draw.
/// </summary>
internal sealed partial class BridgeTools : IDisposable
{
    private const string Owner = "InstantEdit";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    private readonly IDalamudPluginInterface pi;
    private readonly IFramework framework;
    private readonly IPluginLog log;
    private readonly Configuration config;
    private readonly ExportContextRegistry contexts;
    private readonly ModelBackupStore backups;
    private readonly EstEntryStore estEntries;
    private readonly PhysicsWindow physics;
    private readonly MaterialWindows material;
    private readonly ICallGateProvider<string, string, string> invoke;
    private readonly ICallGateSubscriber<object> ready;
    private readonly Dictionary<string, Func<JsonObject, JsonNode?>> tools;

    public BridgeTools(IDalamudPluginInterface pi, IFramework framework, IPluginLog log, Configuration config, ExportContextRegistry contexts,
        ModelBackupStore backups, EstEntryStore estEntries, PhysicsWindow physics, MaterialWindows material)
    {
        this.pi = pi;
        this.framework = framework;
        this.log = log;
        this.config = config;
        this.contexts = contexts;
        this.backups = backups;
        this.estEntries = estEntries;
        this.physics = physics;
        this.material = material;
        tools = new Dictionary<string, Func<JsonObject, JsonNode?>>(StringComparer.Ordinal)
        {
            ["state"] = State,
            ["contexts"] = Contexts,
            ["est_entries"] = EstEntries,
            ["physics"] = Physics,
            ["material"] = Material,
            ["build"] = Build,
            ["tour_targets"] = TourMarks,
        };

        invoke = pi.GetIpcProvider<string, string, string>($"{Owner}.XivBridge.Invoke");
        invoke.RegisterFunc(Invoke);
        ready = pi.GetIpcSubscriber<object>("XivBridge.Ready");
        ready.Subscribe(Register);
        Register();
    }

    private const string Tools = """
        [
          { "name": "state",
            "description": "Instant Edit's version, plugin instance, ports and the settings exports and previews depend on.",
            "inputSchema": { "type": "object", "properties": {} } },
          { "name": "contexts",
            "description": "Export contexts (Blender imports) this instance holds, newest first: source mod, target file, collection, racial scaling, source option, export receipts and the model backups kept for the target. Capabilities are left out.",
            "inputSchema": { "type": "object", "properties": {
              "filter": { "type": "string", "description": "Keep contexts whose mod, mod name, game path or target path contains this text." },
              "limit": { "type": "integer", "description": "Contexts to return. Default 20." },
              "manifest": { "type": "boolean", "description": "Include the resource manifest (materials, textures, meta snapshot). Default false." },
              "all_backups": { "type": "boolean", "description": "List every backup of each target, not only the newest 3. Default false." } } } },
          { "name": "est_entries",
            "description": "The EST entries exports wrote into mods (mod as id:<Penumbra stable id>, container, slot, set, gender/race, value written, value replaced).",
            "inputSchema": { "type": "object", "properties": {
              "mod": { "type": "string", "description": "Keep entries whose mod key contains this text, such as part of the mod's stable id." } } } },
          { "name": "physics",
            "description": "The Body Physics builder: window, character and loaded physics file, document, message line, automatic preview, the preview itself and the physics mods it saved.",
            "inputSchema": { "type": "object", "properties": {
              "detail": { "type": "string", "enum": ["summary", "areas", "full"], "description": "summary (default); areas adds each simulator; full adds chains, connectors, springs and collision bits." } } } },
          { "name": "material",
            "description": "The last opened Material window (with how many windows exist and are open): the open material's source and document, the temporary-mod preview, and the live binding (where the material sits on the character, snapshot size, last write, whether the loaded material still holds its bind-time values).",
            "inputSchema": { "type": "object", "properties": {
              "constant": { "type": "string", "description": "A constant id in hex (such as 0x29AC0223): also read its value from the loaded material and from the document." } } } },
          { "name": "tour_targets",
            "description": "The guided tours' targets: every control id the windows marked in the last frames, with its screen rect, viewport id and age in frames, plus the running tour (key, step index, n of N, the step's target), the paused tour, the hint shown and the finished tours. Windows mark only while a tour or hint shows, or while record is on: record true takes marks without a tour for record_seconds (it ends by itself; call again to extend it), record false stops. Changes nothing else.",
            "inputSchema": { "type": "object", "properties": {
              "record": { "type": "boolean", "description": "true: take marks without a tour for record_seconds; false: stop. Left out: as it is." },
              "record_seconds": { "type": "integer", "description": "With record true: how long, at most 600. Default 60." },
              "max_age": { "type": "integer", "description": "List marks at most this many frames old. Default 5." } } } }
        ]
        """;

    /// <summary>The tool list sent to the bridge; the build tool's entry goes last.</summary>
    internal static string RegistrationJson => Tools.TrimEnd()[..^1].TrimEnd() + "," + BuildToolJson + "]";

    private void Register()
    {
        try
        {
            pi.GetIpcSubscriber<string, string, object>("XivBridge.RegisterTools").InvokeAction(Owner, RegistrationJson);
            log.Debug("Registered the XIV Bridge test tools.");
        }
        catch (IpcNotReadyError)
        {
            // The bridge isn't loaded; XivBridge.Ready calls Register when it is.
        }
        catch (Exception error)
        {
            log.Warning(error, "Could not register the XIV Bridge test tools.");
        }
    }

    private string Invoke(string tool, string argumentsJson)
    {
        if (!tools.TryGetValue(tool, out var run))
            throw new ArgumentException($"Instant Edit has no test tool '{tool}'.");
        var arguments = (string.IsNullOrWhiteSpace(argumentsJson) ? null : JsonNode.Parse(argumentsJson)) as JsonObject ?? new JsonObject();
        return run(arguments)?.ToJsonString(JsonOptions) ?? "null";
    }

    // ---- Tools ----

    private JsonNode State(JsonObject arguments) => new JsonObject
    {
        ["version"] = BlenderClient.CurrentPluginVersion,
        ["dev"] = pi.IsDev,
        ["pluginInstanceId"] = contexts.PluginInstanceId,
        ["configDirectory"] = pi.ConfigDirectory.FullName,
        ["cacheDirectory"] = config.TextureCacheDirectory,
        ["listenPort"] = config.ListenPort,
        ["blenderPort"] = config.BlenderPort,
        ["settings"] = new JsonObject
        {
            ["applyRacialScaling"] = config.ApplyRacialScaling,
            ["applyTexturesAndMaterials"] = config.ApplyTexturesAndMaterials,
            ["excludeBodyAndGeneralMaterials"] = config.ExcludeBodyAndGeneralMaterials,
            ["includeVanillaResources"] = config.IncludeVanillaResources,
            ["autoCompressTextures"] = config.AutoCompressTextures,
            ["autoFixHeels"] = config.AutoFixHeels,
            ["autoFaceAsymmetry"] = config.AutoFaceAsymmetry,
            ["faceAsymmetrySkin"] = config.FaceAsymmetrySkin,
            ["faceAsymmetryBrows"] = config.FaceAsymmetryBrows,
            ["refitHairUvs"] = config.RefitHairUvs,
            ["useExistingSkeleton"] = config.UseExistingSkeleton,
            ["physicsAutoPreview"] = config.PhysicsAutoPreview,
        },
    };

    private JsonNode Contexts(JsonObject arguments)
    {
        var filter = String(arguments, "filter");
        var limit = Math.Clamp(Int(arguments, "limit") ?? 20, 1, 500);
        var manifest = Bool(arguments, "manifest") ?? false;
        var allBackups = Bool(arguments, "all_backups") ?? false;
        var all = contexts.Summaries();
        var matching = all.Where(summary => filter is null || new[]
            {
                summary.Context.SourceModDirectory, summary.Context.SourceModName, summary.Context.GamePath,
                summary.Context.ResolvedGamePath, summary.Context.TargetRelativePath, summary.Context.TargetFilePath,
            }.Any(text => text?.Contains(filter, StringComparison.OrdinalIgnoreCase) == true)).ToArray();

        var list = new JsonArray();
        foreach (var summary in matching.Take(limit))
        {
            var context = JsonSerializer.SerializeToNode(summary.Context) as JsonObject ?? new JsonObject();
            // The capability is the add-on's secret for this context; it isn't test data.
            context.Remove("capability");
            if (!manifest)
                context.Remove("resourceManifest");
            context["pendingExports"] = summary.PendingExports;
            context["exports"] = new JsonArray(summary.Exports.Select(export => (JsonNode)new JsonObject
            {
                ["exportId"] = export.ExportId,
                ["file"] = export.FilePath,
                ["created"] = export.CreatedAt.ToString("O"),
                ["completed"] = export.CompletedAt?.ToString("O"),
                ["success"] = export.Receipt?.Success,
                ["code"] = export.Receipt?.Code,
                ["message"] = export.Receipt?.Message,
                ["warnings"] = export.Receipt?.Warnings is { } warnings ? new JsonArray(warnings.Select(text => (JsonNode)text).ToArray()) : null,
                ["targetFilePath"] = export.Receipt?.TargetFilePath,
                ["destinationName"] = export.Receipt?.DestinationName,
            }).ToArray());
            var kept = Backups(summary.Context.SourceModDirectory, summary.Context.TargetRelativePath);
            context["backupCount"] = kept.Count;
            context["backups"] = new JsonArray(kept.Take(allBackups ? kept.Count : 3).Select(backup => backup.DeepClone()).ToArray());
            list.Add(context);
        }
        return new JsonObject
        {
            ["total"] = all.Count,
            ["matching"] = matching.Length,
            ["contexts"] = list,
        };
    }

    /// <summary> The backups kept of a context's target, newest first. </summary>
    private IReadOnlyList<JsonNode> Backups(string? modDirectory, string? targetRelativePath)
    {
        if (string.IsNullOrEmpty(modDirectory) || string.IsNullOrEmpty(targetRelativePath))
            return [];
        var rows = new List<JsonNode>();
        foreach (var backup in backups.List(modDirectory, targetRelativePath))
        {
            // A backup cleaned up between listing and reading it is left out, not the whole call.
            string path;
            long size;
            try
            {
                path = backups.Resolve(backup.TargetId, backup.Name);
                size = new FileInfo(path).Length;
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
            {
                continue;
            }
            rows.Add(new JsonObject
            {
                ["targetId"] = backup.TargetId,
                ["name"] = backup.Name,
                ["created"] = backup.Created.ToString("O"),
                ["size"] = size,
                ["estState"] = File.Exists(path + ".est.json"),
                ["raceState"] = File.Exists(path + ".race.json"),
            });
        }
        return rows;
    }

    private JsonNode EstEntries(JsonObject arguments)
    {
        var mod = String(arguments, "mod");
        var entries = estEntries.Load().Where(entry => mod is null || entry.Mod.Contains(mod, StringComparison.OrdinalIgnoreCase)).ToArray();
        return new JsonObject
        {
            ["count"] = entries.Length,
            ["entries"] = JsonSerializer.SerializeToNode(entries),
        };
    }

    private JsonNode Physics(JsonObject arguments)
    {
        var detail = String(arguments, "detail") ?? "summary";
        return framework.RunOnFrameworkThread(() => physics.TestState(detail)).GetAwaiter().GetResult();
    }

    private JsonNode Material(JsonObject arguments)
    {
        uint? constant = String(arguments, "constant") is { } text
                         && uint.TryParse(text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text,
                             System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out var id)
            ? id
            : null;
        return framework.RunOnFrameworkThread(() => material.TestState(constant)).GetAwaiter().GetResult();
    }

    // ---- Arguments ----

    private static string? String(JsonObject arguments, string name)
        => arguments[name] is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > 0 ? text : null;

    private static int? Int(JsonObject arguments, string name)
        => arguments[name] is JsonValue value && value.TryGetValue<int>(out var number) ? number : null;

    private static bool? Bool(JsonObject arguments, string name)
        => arguments[name] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : null;

    public void Dispose()
    {
        try { pi.GetIpcSubscriber<string, object>("XivBridge.UnregisterTools").InvokeAction(Owner); }
        catch (IpcNotReadyError) { }
        catch (Exception error) { log.Warning(error, "Could not unregister the XIV Bridge test tools."); }
        ready.Unsubscribe(Register);
        invoke.UnregisterFunc();
    }
}
