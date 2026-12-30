using System.Collections.Immutable;

using Broiler.VM;
using Broiler.VM.Abstractions;
using Broiler.VM.Profile.JavaScript;
using Broiler.VM.Profile.JavaScript.Compiler;
using Broiler.VM.Profile.JavaScript.Format;

namespace Broiler.JSeal.Vm;

/// <summary>
/// What one realm owns of Broiler.VM: a runtime, a verified bootstrap artifact, and the instance
/// whose creation built the realm. They are made together and disposed together.
/// </summary>
internal sealed class VmSession : IDisposable
{
    /// <summary>The caller identity this provider verifies its artifacts under.</summary>
    private const string Caller = "broiler-jseal-vm://realm";

    /// <summary>The smallest legal program, compiled once for the process.</summary>
    /// <remarks>
    /// THE REALM NEEDS AN INSTANCE AND AN INSTANCE NEEDS AN ARTIFACT, so this makes one. Nothing in it
    /// runs: what matters is that instantiating it is the moment the profile builds a realm and hands
    /// it over. So nothing about it depends on a realm's options, forced strictness included, which is
    /// an argument of each evaluation, and verification only reads it.
    /// </remarks>
    private static readonly Lazy<byte[]> Bootstrap = new(CompileBootstrap);

    private static readonly ImmutableArray<VmCeilingSpec> Ceilings = DefaultCeilings();

    private readonly VmRuntime _runtime;
    private VmVerifiedArtifact? _artifact;
    private VmInstance? _instance;

    private VmSession(VmRuntime runtime) => _runtime = runtime;

    /// <summary>The instance a turn is asked of.</summary>
    internal VmInstance Instance => _instance!;

    /// <summary>
    /// Builds the realm <paramref name="bridge"/> is handed, or throws having disposed whatever part of
    /// it was built.
    /// </summary>
    internal static VmSession Open(VmHostBridge bridge, VmSourceProvider sources, bool moduleContract)
    {
        var catalog = VmCatalog.CreateBuilder()
            .Add(JavaScriptProfile.DescriptorHostingRealms(bridge))
            .Build();

        var created = VmRuntime.Create(catalog, Options(sources, moduleContract));

        if (!created.TryGetRuntime(out var runtime))
        {
            throw new JsEngineException(
                $"the Broiler.VM runtime refused creation: {created.Outcome}/{created.Reason}");
        }

        var session = new VmSession(runtime);

        try
        {
            session.Instantiate(bridge);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    private void Instantiate(VmHostBridge bridge)
    {
        var descriptor = new VmArtifactDescriptor(
            JavaScriptProfile.Id,
            JsFormat.FormatVersion,
            JavaScriptProfile.WideManifest,
            default,
            VmCallerIdentity.FromCanonicalIdentity(Caller));

        var verified = _runtime.Verify(in descriptor, Bootstrap.Value, CancellationToken.None);

        if (!verified.TryGetArtifact(out _artifact))
        {
            throw new JsEngineException(
                $"the Broiler.VM verifier refused a bootstrap program: {verified.Outcome}/{verified.Reason}");
        }

        var instantiated = _runtime.Instantiate(_artifact, CancellationToken.None);

        if (!instantiated.TryGetInstance(out _instance))
        {
            throw new JsEngineException(
                $"the Broiler.VM runtime refused to instantiate: {instantiated.Outcome}/{instantiated.Reason}");
        }

        if (bridge.Realm is null)
        {
            throw new JsEngineException(
                "the Broiler.VM instance was created without handing over a realm, which means "
                    + "the host-surface capability was not bound");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _instance?.Dispose();
        _artifact?.Dispose();
        _runtime.Dispose();
    }

    private static byte[] CompileBootstrap()
    {
        var compiled = JsCompiler.Compile(
            [new JsScriptUnit("bootstrap", string.Empty, SliceParseOptions.Script, false, Caller)],
            [],
            new JsCompileRequest());

        return compiled is { Succeeded: true, Artifact: { } artifact }
            ? artifact
            : throw new JsEngineException("the Broiler.VM front end refused an empty program");
    }

    private static ImmutableArray<VmCeilingSpec> DefaultCeilings()
    {
        var ceilings = ImmutableArray.CreateBuilder<VmCeilingSpec>();

        foreach (var dimension in VmBudgetDimensions.All)
        {
            ceilings.Add(dimension is VmBudgetDimension.LiveRuntimes
                ? VmCeilingSpec.AdoptParentRemaining(dimension)
                : VmCeilingSpec.AdoptProfileDefault(dimension));
        }

        return ceilings.ToImmutable();
    }

    /// <summary>
    /// The runtime this provider builds: the host-surface permission, and a compiler behind
    /// <c>eval</c>.
    /// </summary>
    /// <remarks>
    /// <b>The host-surface capability is registered with a handler that does nothing, and that is
    /// what it is.</b> The profile asks whether the slot is bound and never invokes it; registering
    /// it is a composition saying that this runtime's realms may have host objects in them, which is
    /// the permission the whole seam hangs on.
    /// </remarks>
    private static VmRuntimeCreationOptions Options(VmSourceProvider sources, bool moduleContract)
    {
        var capabilities = ImmutableArray.CreateBuilder<VmCapabilityRegistration>();

        capabilities.Add(VmCapabilityRegistration.Value(
            JavaScriptProfile.HostSurfaceCapability,
            static (VmBytes argument, out VmOpaqueRef answer) =>
            {
                answer = default;
                return VmHostCallOutcome.Completed;
            }));

        capabilities.Add(VmCapabilityRegistration.ArtifactProvider(
            JavaScriptProfile.SourceProviderCapability, sources));

        // THE RESOLVER ONLY FOR A MODULE REALM. The profile asks it to confirm every resolution of
        // a module graph before linking it (JSD-0024 section 15.1), and a realm that answers module
        // requests from no map has none to confirm; leaving it unregistered keeps such a realm's
        // module artifacts refused exactly as before the contract existed.
        if (moduleContract)
        {
            capabilities.Add(VmCapabilityRegistration.Value(
                JavaScriptProfile.ResolveCapability,
                (VmBytes argument, out VmOpaqueRef answer) =>
                {
                    answer = default;
                    return sources.ConfirmResolution(argument.Span) ? VmHostCallOutcome.Completed : VmHostCallOutcome.Refused;
                }));
        }

        return new VmRuntimeCreationOptions(
            aggregateBudget: null,
            ceilings: Ceilings,
            maxSuspendedResidency: TimeSpan.FromMinutes(1),
            maxLiveSuspendedOperations: 1,
            guestLoadBounds: VmGuestLoadBoundsSpec.AdoptProfileMaxima,
            externalSuspension: VmExternalSuspensionMode.Disabled,
            capabilities: capabilities.ToImmutable());
    }
}
