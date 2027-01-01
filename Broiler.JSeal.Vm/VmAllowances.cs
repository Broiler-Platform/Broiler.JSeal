using System.Collections.Immutable;

using Broiler.VM;
using Broiler.VM.Abstractions;

namespace Broiler.JSeal.Vm;

/// <summary>What a realm may spend of each thing the VM counts.</summary>
/// <remarks>
/// <para>
/// <b>Every entry has an allowance of its own</b>: a script, a call, a drain of the job queue, or everything
/// a host does in one turn. A document lives as long as its tab, so nothing it spends may add up over that
/// time; what has to end is a task that does not end by itself.
/// </para>
/// <para>
/// <b>Instructions end such a task, because only running code spends them.</b> Time passes in a host function
/// as well, which may be waiting for an answer from the network, or from a user who has left a dialog open,
/// so its limit is the longest the profile admits: an hour.
/// </para>
/// <para>
/// The rest is the most the profile admits too. It keeps its reasons for having a bound and this provider has
/// none for a tighter one. What a realm holds (<see cref="VmBudgetDimension.LiveBytes"/>) is one amount for
/// all of its life, since a ceiling on what is held cannot start again with every entry.
/// </para>
/// </remarks>
internal static class VmAllowances
{
    /// <summary>
    /// How many instructions one entry may run. As machine code an endless loop spends them in twenty seconds to
    /// a few minutes. A loop inside one of the profile's own functions is charged less than it takes, and may go
    /// on for a quarter of an hour, or until time runs out.
    /// </summary>
    internal const ulong InstructionsPerEntry = 10_000_000_000;

    /// <summary>One ceiling for every dimension, for a runtime that hosts <paramref name="profile"/>.</summary>
    internal static ImmutableArray<VmCeilingSpec> For(VmProfileDescriptor profile, ulong instructions)
    {
        var ceilings = ImmutableArray.CreateBuilder<VmCeilingSpec>();

        foreach (var dimension in VmBudgetDimensions.All)
        {
            ceilings.Add(dimension switch
            {
                VmBudgetDimension.Fuel =>
                    VmCeilingSpec.Value(dimension, instructions, VmAllowanceMode.Replenishing),
                VmBudgetDimension.WallClock or VmBudgetDimension.AllocatedBytes or VmBudgetDimension.HostCalls or
                    VmBudgetDimension.VerifierWork or VmBudgetDimension.NestedLoadFanOut or VmBudgetDimension.NestedLoadBytes =>
                    VmCeilingSpec.Value(dimension, profile.ProfileHardMaxima[dimension], VmAllowanceMode.Replenishing),
                VmBudgetDimension.LiveBytes or VmBudgetDimension.ArtifactBytes =>
                    VmCeilingSpec.Value(dimension, profile.ProfileHardMaxima[dimension]),
                VmBudgetDimension.LiveRuntimes => VmCeilingSpec.AdoptParentRemaining(dimension),
                _ => VmCeilingSpec.AdoptProfileDefault(dimension),
            });
        }

        return ceilings.ToImmutable();
    }

    /// <summary>What to tell a host that an entry of a realm ended by spending something.</summary>
    internal static string Spent(VmDiagnostics diagnostics, ulong instructions) => diagnostics.ExhaustedDimension switch
    {
        VmBudgetDimension.Fuel => $"a task ran its {instructions.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)} instructions and did not end",
        VmBudgetDimension.WallClock => "a task took longer than an hour",
        VmBudgetDimension.LiveBytes => "it held more memory than the Broiler.VM profile admits",
        VmBudgetDimension.AllocatedBytes => "a task allocated more memory than the Broiler.VM profile admits",
        var other => $"a task spent all the {other} the Broiler.VM profile admits",
    };
}
