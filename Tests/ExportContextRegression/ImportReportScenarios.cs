using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using InstantEdit.Models;
using InstantEdit.Services;
using InstantEdit.Services.CharacterSend;
using InstantEdit.Ui;
using static InstantEdit.TestSupport.Assertions;

/// <summary>
/// What Blender reports of an import, the status line that follows it, the wait for a character's imports, and
/// how long a client of the plugin's listener may take over its request.
/// </summary>
internal static class ImportReportScenarios
{
    public static void Run()
    {
        CheckReading();
        CheckSingleSend();
        CheckCharacterSend();
        CheckWait();
    }

    private static ImportReport Imported(string id, params string[] parts) => ImportReport.Read(
        id, parts.Length > 0 ? ImportReport.WarnedStatus : ImportReport.ImportedStatus, parts, parts.Length)!;

    private static void CheckReading()
    {
        ImportReport? Read(string status, string?[]? parts, int count) => ImportReport.Read("import", status, parts, count);
        Require(Read("imported", null, 0) is { Failed: false, Note: "" }, "a clean import needs no list and has nothing to say");
        Require(Read("imported_with_warnings", ["1.0"], 40) is { SkippedPartCount: 40, SkippedParts.Count: 1 },
            "a report can count more parts than it names");
        Require(Read("imported", ["1.0"], 1) is null && Read("imported_with_warnings", [], 0) is null,
            "a report that contradicts its status is refused");
        Require(Read("imported_with_warnings", ["1.0", "1.1"], 1) is null && Read("imported", [], 3) is null &&
                Read("imported_with_warnings", ["1.0"], -1) is null,
            "a count that doesn't fit the named parts is refused");
        Require(Read("imported_with_warnings", Enumerable.Repeat("1.0", ImportReport.MaxSkippedParts + 1).ToArray(), 99) is null &&
                Read("imported_with_warnings", [new string('1', ImportReport.MaxPartNameLength + 1)], 1) is null &&
                Read("imported_with_warnings", [null], 1) is null && Read("imported_with_warnings", [" "], 1) is null,
            "a report past the bounds, or with empty entries, is refused");
        var cleaned = Read("imported_with_warnings", ["C:\\Users\\Example\\skin.tex", "two\nlines"], 2)!;
        Require(!cleaned.Note.Contains("Example", StringComparison.Ordinal) && !cleaned.Note.Contains('\n'),
            "local paths and line breaks don't reach the status line");
        Require(new[] { "failed", "imported", "imported_with_warnings" }.All(ImportReport.IsStatus) && !ImportReport.IsStatus("queued") && !ImportReport.IsStatus(null),
            "only the three statuses are known");
    }

    private static void CheckSingleSend()
    {
        var feed = new StatusFeed();
        var news = new List<string>();
        feed.Reported += entry => news.Add(entry.Text);
        string? Latest() => feed.Latest(StatusChannel.Models)?.Text;
        var line = new SendStatusLine(feed);
        SendStatusLine.Send Send(string id, bool warned = false)
        {
            var send = line.Begin();
            send.Expect(id, $"{id}.mdl");
            send.Show($"Sent {id}", $"Imported {id}", warned);
            return send;
        }

        Send("a");
        Require(Latest() == "Sent a" && news.SequenceEqual(["Sent a"]), "a send shows its own line first");
        line.Report(Imported("other"));
        Require(Latest() == "Sent a", "a report on an import the send doesn't hold changes nothing");
        line.Report(Imported("a"));
        Require(Latest() == "Imported a" && news.Count == 1 && feed.History().Select(entry => entry.Text).SequenceEqual(["Imported a"]),
            "a clean import replaces the line without another notification");
        line.Report(Imported("a", "1.0"));
        Require(Latest() == "Imported a" && news.Count == 1, "an import is reported on once");

        Send("b", warned: true);
        line.Report(Imported("b"));
        Require(feed.Latest(StatusChannel.Models) is { Text: "Imported b", Severity: FeedbackSeverity.Warning }, "the send's own warnings stay");

        news.Clear();
        Send("c");
        line.Report(Imported("c", "1.0", "1.1"));
        Require(feed.Latest(StatusChannel.Models) is { Severity: FeedbackSeverity.Warning } warning &&
                warning.Text.StartsWith("Imported c", StringComparison.Ordinal) && warning.Text.Contains("1.1", StringComparison.Ordinal) && news.Count == 2,
            "skipped parts are named in a warning, which is news");

        // Blender may be done before the send is.
        news.Clear();
        var early = line.Begin();
        early.Expect("d", "d.mdl");
        line.Report(Imported("d", "2.0"));
        Require(news.Count == 0, "a report before the send is over waits for it");
        early.Show("Sent d", "Imported d", false);
        Require(Latest() is { } now && now.StartsWith("Imported d", StringComparison.Ordinal) && now.Contains("2.0", StringComparison.Ordinal) && news.Count == 1,
            "and then the line says at once what Blender made of it");

        Send("e");
        Send("f");
        line.Report(Imported("e", "1.0"));
        Require(Latest() == "Sent f", "a late report of a send since replaced changes nothing");
        feed.Report(StatusChannel.Models, FeedbackSeverity.Info, "Something newer");
        line.Report(Imported("f"));
        Require(Latest() == "Something newer", "a clean import doesn't take the line from a newer message");

        Send("g");
        feed.Report(StatusChannel.Models, FeedbackSeverity.Error, "Failed: g");
        line.Report(ImportReport.FailedImport("g"));
        Require(Latest() == "Failed: g", "a failed import keeps the failure's own line");
    }

    private static void CheckCharacterSend()
    {
        var feed = new StatusFeed();
        var news = 0;
        feed.Reported += _ => news++;
        var line = new SendStatusLine(feed);
        (string Text, FeedbackSeverity Severity) card = ("", FeedbackSeverity.Info);
        SendStatusLine.Send Send(params string[] ids)
        {
            var send = line.Begin((text, severity) => card = (text, severity));
            foreach (var id in ids)
                send.Expect(id, $"{id}.mdl");
            return send;
        }

        var send = Send("top", "glv", "lost");
        send.Forget("lost");
        send.Show("Sent 2 models", "Imported 2 models", false);
        line.Report(Imported("top"));
        Require(card.Text == "Sent 2 models", "the line waits for every model of the send");
        line.Report(Imported("glv"));
        Require(card == ("Imported 2 models", FeedbackSeverity.Success) && feed.Latest(StatusChannel.Models)!.Text == card.Text && news == 1,
            "a model that never reached Blender isn't waited for, and the card's own line follows");

        send = Send("top", "glv", "dwn", "sho", "met");
        send.Show("Sent 5 models", "Imported 5 models", false);
        foreach (var id in new[] { "top", "glv", "dwn", "sho" })
            line.Report(Imported(id, "1.0"));
        line.Report(Imported("met"));
        Require(card.Severity == FeedbackSeverity.Warning && card.Text.StartsWith("Imported 5 models", StringComparison.Ordinal) &&
                card.Text.Contains("top.mdl", StringComparison.Ordinal) && card.Text.Contains("dwn.mdl", StringComparison.Ordinal) && news == 3,
            "a character's skipped parts are named by model in one warning");

        send = Send("top", "glv");
        send.Show("Sent 2 models", "Imported 2 models", false);
        line.Report(ImportReport.FailedImport("top"));
        line.Report(Imported("glv", "1.0"));
        Require(card.Text.Contains("glv.mdl", StringComparison.Ordinal) && !card.Text.Contains("Imported 2 models", StringComparison.Ordinal), "with a failed model the line doesn't say all were imported");

        // A send with a pose is over only after Blender ran its imports.
        send = Send("top", "glv", "dwn");
        line.Report(ImportReport.FailedImport("top"));
        line.Report(Imported("glv", "1.0"));
        line.Report(Imported("dwn"));
        send.Show("Sent 3 models.", "Imported 3 models.", false);
        Require(card.Severity == FeedbackSeverity.Warning && card.Text.StartsWith("Sent 3 models.", StringComparison.Ordinal) &&
                card.Text.Contains("top.mdl", StringComparison.Ordinal) && card.Text.Contains("glv.mdl", StringComparison.Ordinal),
            "a model that failed before the send was over is named in its line");
        feed.Report(StatusChannel.Models, FeedbackSeverity.Error, "Failed: top");
        send = Send("top");
        line.Report(ImportReport.FailedImport("top"));
        send.Show("Sent top.", "Imported top.", false);
        Require(feed.Latest(StatusChannel.Models)!.Text == "Failed: top", "a single model's early failure isn't covered by Sent");
    }

    private static void CheckWait()
    {
        BlenderStatus Status(int pending, bool waiting = false) => new(true, "9.9.9") { PendingImports = pending, WaitingForAnswer = waiting };
        TimeSpan At(int seconds) => TimeSpan.FromSeconds(seconds);
        var wait = new ImportWait(At(90));
        Require(!wait.Over(Status(3), At(1)), "a wait with imports left goes on");
        Require(!wait.Over(Status(3), At(80)) && wait.Over(Status(3), At(91)), "a count that stops falling ends it");
        wait = new ImportWait(At(90));
        Require(!wait.Over(Status(3), At(1)) && !wait.Over(Status(3, true), At(89)) &&
                !wait.Over(Status(3, true), At(170)) && !wait.Over(Status(3), At(250)) && wait.Over(Status(3), At(261)),
            "a question Blender asks is no stall");
        Require(new ImportWait(At(90)).Over(Status(0), At(1)) && new ImportWait(At(90)).Over(Status(-1), At(1)), "no pending imports, or no count, end it");
        wait = new ImportWait(At(90));
        Require(!wait.Over(new BlenderStatus(false, null), At(89)) && wait.Over(new BlenderStatus(false, null), At(90)), "a silent Blender is a stall");
    }

    public static void RunRequestReading()
    {
        const string Body = "{\"ok\":true}";
        var request = $"POST /import/status HTTP/1.1\r\nHost: 127.0.0.1:1\r\nContent-Length: {Body.Length}\r\n\r\n{Body}";
        var (whole, _) = Read(TimeSpan.FromSeconds(10), client => client.Write(Encoding.ASCII.GetBytes(request)));
        Require(whole.Request is { Method: "POST", Path: "/import/status" } read && Encoding.ASCII.GetString(read.Body) == Body, "a request is read whole");
        var (parts, _) = Read(TimeSpan.FromSeconds(10), client =>
        {
            foreach (var part in new[] { request[..20], request[20..^5], request[^5..] })
            {
                client.Write(Encoding.ASCII.GetBytes(part));
                Thread.Sleep(30);
            }
        });
        Require(parts.Request is not null, "one that arrives in pieces too");

        foreach (var (name, text) in new[] { ("headers", new string('a', 4096)), ("body", request[..^Body.Length].Replace($"{Body.Length}", "4096") + new string('a', 4096)) })
        {
            var (slow, took) = Read(TimeSpan.FromMilliseconds(600), client =>
            {
                foreach (var letter in text)
                {
                    client.Write([(byte)letter]);
                    Thread.Sleep(20);
                }
            });
            Require(slow.Request is null && slow.Error?.Code == ResultCode.RequestTimedOut && took < TimeSpan.FromSeconds(20),
                $"a client that trickles its {name} is dropped when its time is up");
        }
        var (idle, _) = Read(TimeSpan.FromMilliseconds(300), _ => Thread.Sleep(1500));
        Require(idle.Error?.Code == ResultCode.RequestTimedOut, "and so is one that sends nothing");
    }

    /// <summary> Reads the request <paramref name="send"/> writes to a loopback connection, and how long that took. </summary>
    private static ((ExportServer.HttpRequest? Request, ExportServer.RequestReadError? Error) Result, TimeSpan Took) Read(TimeSpan time, Action<NetworkStream> send)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient();
        client.Connect((IPEndPoint)listener.LocalEndpoint);
        using var server = listener.AcceptTcpClient();
        var writer = Task.Run(() =>
        {
            try { send(client.GetStream()); }
            catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException) { }
        });
        var clock = Stopwatch.StartNew();
        var result = ExportServer.ReadRequest(server.GetStream(), time);
        var took = clock.Elapsed;
        client.Close();
        writer.Wait(TimeSpan.FromSeconds(10));
        return (result, took);
    }
}
