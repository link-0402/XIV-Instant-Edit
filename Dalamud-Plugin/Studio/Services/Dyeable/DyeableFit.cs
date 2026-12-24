using System;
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
internal sealed record DyeableCandidate(int Material, string Diffuse, bool OnlyDiffuse, bool HasNormal, bool HasVariants)
{
    /// <summary>Its diffuse slot's files, <see cref="Diffuse"/> first: its colour variants, or that one file. Empty reads as that one file.</summary>
    public IReadOnlyList<string> Diffuses { get; init; } = [];

    /// <summary>The black-and-white part masks the stash has for it that its meshes draw on, as full paths (see <see cref="FoundTextures.PartMasks"/>).</summary>
    public IReadOnlyList<string> Masks { get; init; } = [];
}

/// <summary>
/// What the user picked for a candidate: make it dyeable from its diffuse (of colour variants, the one <paramref name="From"/>
/// names, else the first) with its part masks or without, and make its normal from that diffuse.
/// </summary>
internal sealed record DyeableChoice(int Material, bool Dyeable, bool Normal, string? From = null, bool Masks = true);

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
    /// The starting choices: a diffuse alone in the stash is made dyeable; one with other textures is left as it is. Colour
    /// variants are never made dyeable by default. No normal is made from a diffuse unasked: prints and painted seams would become bumps.
    /// </summary>
    public static IReadOnlyList<DyeableChoice> Defaults(IReadOnlyList<DyeableCandidate> candidates)
        => candidates.Select(c => new DyeableChoice(c.Material, c.OnlyDiffuse && !c.HasVariants, false)).ToList();

    /// <summary>
    /// Puts the choices into the fit's materials; a choice for a material that is no candidate is skipped. A diffuse of colour
    /// variants made dyeable is made from the one picked, and its other variants are dropped; one made dyeable without its masks
    /// drops them. A normal made from the diffuse uses the one picked. Returns how many were made dyeable.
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
            var normalFrom = candidate.Diffuse;
            if (choice.Dyeable && material.Textures.FirstOrDefault(t => t.Type == TextureType.Diffuse) is { } diffuse)
            {
                if (candidate.HasVariants)
                {
                    diffuse.SourcePath   = FromOf(candidate, choice.From);
                    diffuse.UseVariants  = false;
                    diffuse.VariantGroup = null;
                    diffuse.VariantPaths = new List<string>();
                }
                if (!choice.Masks)
                    diffuse.DyeableMasks.Clear();
                DyeableSetup.Enable(material, diffuse);
                normalFrom = diffuse.SourcePath;
                dyeable++;
            }
            if (choice.Normal && material.Textures.FirstOrDefault(t => t.Type == TextureType.Normal) is { } normal)
                NormalFromDiffuse(normal, normalFrom);
        }
        return dyeable;
    }

    /// <summary>The candidate's diffuse files, <see cref="DyeableCandidate.Diffuse"/> alone when it lists none.</summary>
    public static IReadOnlyList<string> DiffusesOf(DyeableCandidate candidate)
        => candidate.Diffuses.Count > 0 ? candidate.Diffuses : [candidate.Diffuse];

    /// <summary>The diffuse a choice makes the candidate dyeable from: the one of its files <paramref name="from"/> names, else the first.</summary>
    public static string FromOf(DyeableCandidate candidate, string? from)
        => DiffusesOf(candidate).FirstOrDefault(d => string.Equals(d, from, StringComparison.OrdinalIgnoreCase)) ?? DiffusesOf(candidate)[0];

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
        normal.DiffuseNormalStrength = 1f;   // the fit's flat normal with an opacity is at 0
        normal.UseHairDiffuseMask = false;
        normal.UseWhiteDummy      = false;
        normal.UseVariants        = false;
        normal.UseAlphaOverlay    = false;
        normal.UseMadeMask        = false;
    }
}
