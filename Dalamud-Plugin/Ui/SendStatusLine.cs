using InstantEdit.Models;

namespace InstantEdit.Ui;

/// <summary>
/// The status line of the latest model send, kept up with what Blender reports of its imports. Once Blender has run all of
/// them, "Sent" quietly becomes "Imported", or a warning names what Blender left out. Reports of a send that another one
/// replaced change nothing, and without reports (an older add-on) the line stays "Sent".
/// </summary>
internal sealed class SendStatusLine(StatusFeed feed)
{
    private const int ShownNotes = 3;
    private readonly object _lock = new();
    private Send? _current;

    /// <summary> Starts a send, which takes the line over. <paramref name="shown"/> hears every text the line gets. </summary>
    public Send Begin(Action<string, FeedbackSeverity>? shown = null)
    {
        lock (_lock)
            return _current = new Send(this, shown);
    }

    /// <summary> Blender reported on an import. </summary>
    public void Report(ImportReport report)
    {
        lock (_lock)
            _current?.Report(report);
    }

    /// <summary> One send: a single model, or all of a character's. </summary>
    internal sealed class Send(SendStatusLine owner, Action<string, FeedbackSeverity>? shown)
    {
        // By import id: the model's file name, and what Blender said of it.
        private readonly Dictionary<string, (string FileName, ImportReport? Report)> _imports = new(StringComparer.Ordinal);
        private (string Text, bool Warned)? _imported;
        private StatusEntry? _entry;

        /// <summary> An import about to go to Blender, which may report on it before the send is over. </summary>
        public void Expect(string importId, string fileName)
        {
            lock (owner._lock)
                _imports[importId] = (fileName, null);
        }

        /// <summary> An import that didn't reach Blender. </summary>
        public void Forget(string importId)
        {
            lock (owner._lock)
                _imports.Remove(importId);
        }

        /// <summary> The send is over: shows <paramref name="sent"/>, or what Blender made of it when it is done already. </summary>
        /// <param name="imported">The text once Blender has imported everything.</param>
        /// <param name="warned">Whether the send itself has something to warn about, which both texts say.</param>
        public void Show(string sent, string imported, bool warned)
        {
            lock (owner._lock)
            {
                _imported = (imported, warned);
                var failed = _imports.Values.Where(import => import.Report is { Failed: true }).Select(import => import.FileName).ToArray();
                // A single model's failure has its own line already.
                if (failed.Length > 0 && _imports.Count == 1)
                    return;
                if (failed.Length > 0)
                    Put($"{sent} Blender couldn't import {string.Join(", ", failed.Take(ShownNotes))}" +
                        $"{(failed.Length > ShownNotes ? $" and {failed.Length - ShownNotes} more" : "")}." +
                        (Outcome() is { } partly ? $" {partly.Text}" : ""), FeedbackSeverity.Warning);
                else if (Outcome() is { } outcome)
                    Put(outcome.Text, outcome.Severity);
                else
                    Put(sent, warned ? FeedbackSeverity.Warning : FeedbackSeverity.Success);
            }
        }

        public void Report(ImportReport report)
        {
            if (!_imports.TryGetValue(report.ImportId, out var import) || import.Report is not null)
                return;
            _imports[report.ImportId] = (import.FileName, report);
            if (Outcome() is not { } outcome)
                return;
            if (outcome.News)
                Put(outcome.Text, outcome.Severity);
            else
            {
                if (_entry is not null)
                    owner.Feed.Replace(_entry, outcome.Text);
                shown?.Invoke(outcome.Text, outcome.Severity);
            }
        }

        private void Put(string text, FeedbackSeverity severity)
        {
            _entry = owner.Feed.Report(StatusChannel.Models, severity, text);
            shown?.Invoke(text, severity);
        }

        /// <summary>
        /// The line once Blender has run every import, and whether it says anything the user should hear of; null before
        /// that, and when an import failed and the others went through whole: the failure has its own line.
        /// </summary>
        private (string Text, FeedbackSeverity Severity, bool News)? Outcome()
        {
            if (_imported is not { } imported || _imports.Count == 0 || _imports.Values.Any(import => import.Report is null))
                return null;
            var notes = _imports.Values.Where(import => import.Report!.Note.Length > 0)
                .Select(import => _imports.Count == 1 ? import.Report!.Note : $"{import.FileName}: {import.Report!.Note}").ToArray();
            var failed = _imports.Values.Any(import => import.Report!.Failed);
            if (notes.Length == 0)
                return failed ? null : (imported.Text, imported.Warned ? FeedbackSeverity.Warning : FeedbackSeverity.Success, false);
            var more = notes.Length - ShownNotes;
            var text = string.Join(" ", notes.Take(ShownNotes)) +
                       (more > 0 ? $" {more} more model{(more == 1 ? " is" : "s are")} missing parts." : "");
            return (failed ? text : $"{imported.Text} {text}", FeedbackSeverity.Warning, true);
        }
    }

    private StatusFeed Feed => feed;
}
