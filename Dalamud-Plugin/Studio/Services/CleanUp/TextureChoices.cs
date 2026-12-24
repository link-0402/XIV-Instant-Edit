using System;
using System.Collections.Generic;
using System.Linq;

namespace InstantEdit.Studio.Services.CleanUp;

/// <summary>What is picked for one texture.</summary>
/// <param name="MaxSide">The longest side to halve it to; 0 keeps its size.</param>
internal readonly record struct TextureChoice(bool Ticked, TextureFormatChoice Format, int MaxSide);

/// <summary>What the choices add up to.</summary>
/// <param name="TickedAfter">About how many bytes the ticked textures take once changed.</param>
/// <param name="MaxSide">The size every ticked texture has picked, or null when they differ or none is ticked; so <paramref name="Format"/>.</param>
/// <param name="Jobs">The ticked textures a run changes: one that keeps its format and already fits is none.</param>
/// <param name="WhyNot">Why there is nothing to run, or null.</param>
internal sealed record TextureTotals(int Ticked, long Bytes, long TickedBytes, long TickedAfter, int? MaxSide, TextureFormatChoice? Format,
    IReadOnlyList<TextureJob> Jobs, string? WhyNot);

/// <summary>The mod's textures with a tick, a size and a format each. Starts with the scan's own ticks. Dalamud-free.</summary>
internal sealed class TextureChoices
{
    private readonly Dictionary<string, TextureChoice> _choices = new(StringComparer.OrdinalIgnoreCase);
    private TextureTotals? _totals;

    public TextureChoices(IReadOnlyList<TextureCandidate> textures)
    {
        Textures = textures;
        foreach (var texture in textures)
            _choices[texture.RelPath] = new TextureChoice(texture.Preselected, TextureFormatChoice.Auto, 0);
        Bytes = textures.Sum(t => t.Length);
    }

    public IReadOnlyList<TextureCandidate> Textures { get; }

    private long Bytes { get; }

    public TextureChoice this[TextureCandidate texture]
    {
        get => _choices.GetValueOrDefault(texture.RelPath);
        set
        {
            _choices[texture.RelPath] = value;
            _totals = null;
        }
    }

    /// <summary>Added up once per change of a choice.</summary>
    public TextureTotals Totals => _totals ??= AddUp();

    /// <summary>Ticks what the scan suggests and nothing else; sizes and formats stay.</summary>
    public void TickSuggested() => Change(_ => true, (texture, choice) => choice with { Ticked = texture.Preselected });

    public void UntickAll() => Change(_ => true, (_, choice) => choice with { Ticked = false });

    /// <summary>
    /// Gives every ticked texture a size. A compressed one on Auto keeps its format then: only its size was asked for,
    /// and Auto would turn a BC1 or BC5 into a BC7. One whose format can't be written stays on Auto.
    /// </summary>
    public void SetSize(int maxSide) => Change(choice => choice.Ticked, (texture, choice) => choice with
    {
        MaxSide = maxSide,
        Format = maxSide > 0 && choice.Format == TextureFormatChoice.Auto && texture.Info.IsBlockCompressed
                 && TextureCleanUp.WhyNotFormat(texture.Info, TextureFormatChoice.Keep) is null
            ? TextureFormatChoice.Keep
            : choice.Format,
    });

    /// <summary>Gives every ticked texture a format.</summary>
    public void SetFormat(TextureFormatChoice format) => Change(choice => choice.Ticked, (_, choice) => choice with { Format = format });

    /// <summary>What a run would do to a texture as its choices are, ticked or not.</summary>
    public TextureJob JobOf(TextureCandidate texture)
    {
        var choice = this[texture];
        return new TextureJob(texture, choice.Format, choice.MaxSide > 0 ? choice.MaxSide : int.MaxValue);
    }

    private void Change(Func<TextureChoice, bool> which, Func<TextureCandidate, TextureChoice, TextureChoice> change)
    {
        foreach (var texture in Textures)
            if (which(this[texture]))
                this[texture] = change(texture, this[texture]);
    }

    private TextureTotals AddUp()
    {
        var ticked = Textures.Where(t => t.Selectable && this[t].Ticked).ToArray();
        var picks = ticked.Select(t => this[t]).ToArray();
        var jobs = ticked.Select(JobOf).Where(job => !TextureCleanUp.ChangesNothing(job)).ToArray();
        var before = ticked.Sum(t => t.Length);
        var unwritable = jobs.Select(job => (job.Candidate.RelPath, Reason: TextureCleanUp.WhyNotFormat(job.Candidate.Info, job.Format)))
            .FirstOrDefault(job => job.Reason is not null);
        return new TextureTotals(ticked.Length, Bytes, before, before - jobs.Sum(job => job.Candidate.Length - TextureCleanUp.EstimatedBytes(job)),
            picks.Select(p => p.MaxSide).Distinct().Count() == 1 ? picks[0].MaxSide : null,
            picks.Select(p => p.Format).Distinct().Count() == 1 ? picks[0].Format : null,
            jobs,
            ticked.Length == 0 ? "Tick the textures to change."
            : jobs.Length == 0 ? "Pick a size or a format."
            : unwritable.Reason is { } reason ? $"{System.IO.Path.GetFileName(unwritable.RelPath)}: {reason}"
            : null);
    }
}
