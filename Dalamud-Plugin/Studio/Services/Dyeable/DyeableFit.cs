using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using InstantEdit.Studio.Models;
using InstantEdit.Studio.Services.Stash;

namespace InstantEdit.Studio.Services;

/// <summary>A gear or weapon material Fit to model gave a diffuse from the stash, which the user may make dyeable from it.</summary>
/// <param name="Material">Its position in <see cref="MaterialFitResult.Materials"/>.</param>
/// <param name="Diffuse">Its diffuse file; of colour variants, the first.</param>
/// <param name="OnlyDiffuse">The diffuse is the stash's only texture for it.</param>
/// <param name="HasNormal">The stash has a normal for it.</param>
/// <param name="HasVariants">Its diffuse slot holds colour variants.</param>
internal sealed record DyeableCandidate(int Material, string Diffuse, bool OnlyDiffuse, bool HasNormal, bool HasVariants);

/// <summary>What the user picked for a candidate: make it dyeable from its diffuse, and make its normal from that diffuse.</summary>
internal sealed record DyeableChoice(int Material, bool Dyeable, bool Normal);

/// <summary>A finished fit with candidates, held until the user confirms what is made dyeable.</summary>
/// <param name="FromDrop">The fit is of a model dropped or picked, not of Fit to model.</param>
internal sealed record PendingFit(FinishedFit Done, bool FromDrop, List<DyeableChoice> Choices);

/// <summary>
/// Which materials of a fit are made dyeable from their diffuse. Nothing is made dyeable until the user confirms:
/// the fit is held (see <see cref="PendingFit"/>) with <see cref="Defaults"/> as the starting choices.
/// </summary>
internal static class DyeableFit
{
    /// <summary>
    /// The starting choices: a diffuse alone in the stash is made dyeable, with a normal made from it; one with other
    /// textures is left as it is. Colour variants are never made dyeable by default, and a normal from the stash is kept.
    /// </summary>
    public static IReadOnlyList<DyeableChoice> Defaults(IReadOnlyList<DyeableCandidate> candidates)
        => candidates.Select(c => new DyeableChoice(c.Material, c.OnlyDiffuse && !c.HasVariants, c.OnlyDiffuse && !c.HasNormal)).ToList();

    /// <summary>
    /// Puts the choices into the fit's materials; a choice for a material that is no candidate is skipped, and a diffuse
    /// of colour variants keeps its variants. Returns how many were made dyeable.
    /// </summary>
    public static int Apply(MaterialFitResult fit, IReadOnlyList<DyeableChoice> choices)
    {
        int dyeable = 0;
        foreach (var choice in choices)
        {
            if (fit.Candidates.FirstOrDefault(c => c.Material == choice.Material) is not { } candidate
                || candidate.Material < 0 || candidate.Material >= fit.Materials.Count)
                continue;
            var material = fit.Materials[candidate.Material];
            if (choice.Dyeable && !candidate.HasVariants && material.Textures.FirstOrDefault(t => t.Type == TextureType.Diffuse) is { } diffuse)
            {
                DyeableSetup.Enable(material, diffuse);
                dyeable++;
            }
            if (choice.Normal && material.Textures.FirstOrDefault(t => t.Type == TextureType.Normal) is { } normal)
                NormalFromDiffuse(normal, candidate.Diffuse);
        }
        return dyeable;
    }

    /// <summary>The next finished fit, as <see cref="MaterialFitJobs.TakeFinished"/>; none while one waits for the user, so the rest stay in the jobs.</summary>
    public static bool TakeNextFit(MaterialFitJobs jobs, PendingFit? pending, [NotNullWhen(true)] out FinishedFit? done)
    {
        done = null;
        return pending == null && jobs.TakeFinished(out done);
    }

    /// <summary>Whether a waiting fit's item no longer wants it (see <see cref="MaterialFitJobs.StillWanted"/>), so it is dropped unasked.</summary>
    public static bool Stale(PendingFit pending, PortItem? item) => !MaterialFitJobs.StillWanted(pending.Done.Request, item);

    // As From diffuse in the slot editor: the slot's own file waits aside.
    private static void NormalFromDiffuse(TextureSlot normal, string diffuse)
    {
        if (!normal.UseDiffuseNormal && !normal.UseHairDiffuseMask)
            normal.NormalSourcePath = normal.SourcePath;
        normal.SourcePath         = diffuse;
        normal.UseDiffuseNormal   = true;
        normal.UseHairDiffuseMask = false;
        normal.UseWhiteDummy      = false;
        normal.UseVariants        = false;
        normal.UseAlphaOverlay    = false;
        normal.UseMadeMask        = false;
    }
}
