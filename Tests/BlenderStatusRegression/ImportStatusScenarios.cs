using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;
using Dalamud.Plugin.Services;
using InstantEdit;
using InstantEdit.Models;
using InstantEdit.Services;
using static InstantEdit.TestSupport.Assertions;

/// <summary>Blender's /import/status reports as the running listener takes them: whose it accepts, and what it raises.</summary>
internal static class ImportStatusScenarios
{
    private const string Model = "chara/equipment/e0001/model/c0101e0001_top.mdl";

    public static async Task RunAsync()
    {
        // Starting the listener tidies its folder in temp; keep it out of the real one.
        var temp = Directory.CreateTempSubdirectory("instant-edit-import-status-");
        var before = new[] { "TMP", "TEMP" }.ToDictionary(name => name, Environment.GetEnvironmentVariable);
        foreach (var name in before.Keys)
            Environment.SetEnvironmentVariable(name, temp.FullName);
        try
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            using var contexts = new ExportContextRegistry("import-status-regression", persist: null);
            using var server = new ExportServer(new Configuration { ListenPort = port }, null!, null!, null!, null!, null!, null!, contexts,
                DispatchProxy.Create<IPluginLog, QuietLog>());
            var failures = new List<BridgeFailure>();
            var reports = new List<ImportReport>();
            server.ImportFailureReceived += failures.Add;
            server.ImportReported += reports.Add;
            using (var taken = new TcpListener(IPAddress.Loopback, port))
            {
                taken.Start();
                server.Start();
                Require(server.Problem is not null, "a listener whose port is taken says so");
            }
            server.Restart();
            Require(server.Problem is null, "started again on the freed port, it has no problem");
            using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });

            async Task<(int Status, string Code)> PostAsync(JsonObject body)
            {
                using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                using var response = await http.PostAsync($"http://127.0.0.1:{port}/import/status", content);
                return ((int)response.StatusCode, JsonNode.Parse(await response.Content.ReadAsStringAsync())!["code"]!.GetValue<string>());
            }

            var context = contexts.CreateGameContext(Model, Model, 0, port);
            JsonObject Body(string status) => new()
            {
                ["schema"] = "instant-edit.import-status", ["version"] = 1, ["pluginInstanceId"] = context.PluginInstanceId,
                ["contextId"] = context.ContextId, ["importId"] = context.ImportId, ["capability"] = context.Capability,
                ["status"] = status, ["component"] = "blender_addon", ["operation"] = "import",
            };
            JsonObject With(JsonObject body, string field, JsonNode? value)
            {
                body[field] = value;
                return body;
            }

            Require(await PostAsync(Body("imported")) == (200, "import_report_recorded") && reports is [{ Failed: false, Note: "" }] &&
                    reports[0].ImportId == context.ImportId && failures.Count == 0,
                "a clean import is reported without a failure");
            var warned = Body("imported_with_warnings");
            warned["skippedParts"] = new JsonArray("1.0", "mesh 2");
            warned["skippedPartCount"] = 2;
            Require(await PostAsync(warned) == (200, "import_report_recorded") && reports.Count == 2 && reports[1].SkippedParts.SequenceEqual(["1.0", "mesh 2"]),
                "an import with skipped parts names them");

            foreach (var (body, status, code) in new[]
            {
                (With(Body("imported"), "capability", "someone else's"), 401, "invalid_capability"),
                (With(Body("imported"), "importId", "another-import"), 401, "import_id_mismatch"),
                (With(Body("imported"), "pluginInstanceId", "another-plugin"), 401, "plugin_instance_mismatch"),
                (With(Body("imported"), "contextId", "another-context"), 410, "stale_context"),
                (Body("queued"), 400, "invalid_status"),
                (Body("imported_with_warnings"), 400, "invalid_import_report"),
                (With(Body("imported"), "skippedPartCount", 3), 400, "invalid_import_report"),
            })
            {
                var answer = await PostAsync(body);
                Require(answer.Code == code && answer.Status == status && reports.Count == 2, $"a report is refused with {code} and changes nothing (got {answer})");
            }

            var failed = Body("failed");
            foreach (var (field, value) in new[] { ("stage", "import_processing"), ("code", "import_cancelled"), ("cause", "Cancelled."), ("remedy", "Try again."), ("diagnosticId", "0123abcd") })
                failed[field] = value;
            Require(await PostAsync(failed) == (200, "import_failure_recorded") && failures is [{ Code: "import_cancelled" }] && reports is [.., { Failed: true }],
                "a failure is recorded as before, and the import counts as over");

            contexts.RemoveContext(context.ContextId);
            Require(await PostAsync(Body("imported")) == (410, "stale_context") && reports.Count == 3, "a report on an import since replaced is refused");
        }
        finally
        {
            foreach (var (name, value) in before)
                Environment.SetEnvironmentVariable(name, value);
            temp.Delete(true);
        }
    }
}
