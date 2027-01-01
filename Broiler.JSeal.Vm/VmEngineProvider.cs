using System.Runtime.CompilerServices;

using Broiler.VM.Profile.JavaScript;

namespace Broiler.JSeal.Vm;

/// <summary>The Broiler.VM JavaScript profile behind the JSEAL realm contracts.</summary>
/// <remarks>
/// Each created realm owns a runtime, verified bootstrap artifact and instance. The provider uses
/// the profile's in-realm host surface for objects, callbacks and guest calls. It declares Document
/// capabilities, but that declaration is not evidence that an external browser uses it for page loads.
/// Host integration is tracked separately in docs/roadmap.integration.md.
/// </remarks>
public sealed class VmEngineProvider : IJsEngineProvider
{
    private readonly VmForm? _asked;

    /// <summary>
    /// A provider whose realms run as machine code where this process can run it, and interpreted where it
    /// cannot. <see cref="Execution"/> says which.
    /// </summary>
    /// <remarks>
    /// Interpreting takes two to ten times as long and gives the same answers. A host that would rather not
    /// start than interpret asks for <see cref="VmExecution.MachineCode"/> by name.
    /// </remarks>
    public VmEngineProvider()
    {
    }

    /// <summary>A provider whose realms run their programs in one way and in no other.</summary>
    /// <exception cref="PlatformNotSupportedException">
    /// Machine code was asked for, and this process cannot run it; see <see cref="CanRunMachineCode"/>.
    /// </exception>
    public VmEngineProvider(VmExecution execution)
    {
        _asked = execution switch
        {
            VmExecution.Interpreted => VmForm.Interpreted,
            VmExecution.MachineCode => VmForm.MachineCode ?? throw new PlatformNotSupportedException(
                "This process cannot run machine code Broiler.VM writes: there is none for its processor, or the system " +
                "does not let it make memory it has written executable."),
            _ => throw new ArgumentOutOfRangeException(nameof(execution)),
        };
    }

    /// <summary>A provider over one form of the test's own.</summary>
    internal VmEngineProvider(VmForm form) => _asked = form;

    // Found out when first needed, and not when the module initializer makes the registered instance.
    private VmForm Form => _asked ?? VmForm.MachineCode ?? VmForm.Interpreted;

    /// <summary>
    /// Whether this process can run machine code the VM writes: its processor is one the VM writes code for,
    /// and the system lets the process make memory it has written executable.
    /// </summary>
    public static bool CanRunMachineCode => VmForm.MachineCode is not null;

    /// <summary>How this provider's realms run their programs.</summary>
    public VmExecution Execution => Form.Native is null ? VmExecution.Interpreted : VmExecution.MachineCode;

    /// <inheritdoc />
    public string Name { get; internal init; } = "broiler-vm";

    /// <inheritdoc />
    public string Description => Form.Native is { } native
        ? $"The Broiler.VM JavaScript profile, run as machine code ({native})."
        : "The Broiler.VM JavaScript profile, interpreted.";

    /// <summary>The capabilities available before realm-specific narrowing.</summary>
    /// <remarks>
    /// <para>
    /// The provider declares every flag. Creation removes GuestEval when disallowed, and BinaryData, or
    /// StructuredClone and WorkerRealms, when the realm turns out not to have them.
    /// </para>
    /// <para>
    /// Every realm implements <see cref="IJsModules"/>. One whose host opens no map refuses a guest's
    /// <c>import()</c> as a module nobody can find.
    /// </para>
    /// <para>
    /// A realm may be built and driven on any thread, one thread at a time, and
    /// <c>VmRealm.Detach</c>/<c>Adopt</c> move values between two such realms through the profile's own
    /// carrier.
    /// </para>
    /// </remarks>
    public JsCapabilities Capabilities =>
        JsCapabilities.HostScriptSource |
        JsCapabilities.ClassicScriptSource |
        JsCapabilities.GuestEval |
        JsCapabilities.Promises |
        JsCapabilities.ExoticObjects |
        JsCapabilities.GlobalIsVariableScope |
        JsCapabilities.ReentrantHostCalls |
        JsCapabilities.BinaryData |
        JsCapabilities.StructuredClone |
        JsCapabilities.Modules |
        JsCapabilities.DynamicImport |
        JsCapabilities.WorkerRealms |
        JsCapabilities.JobContexts;

    /// <summary>The programs of host scripts this provider's realms keep and share, when not the form's.</summary>
    internal VmScriptCache? Scripts { get; init; }

    /// <summary>How many instructions one entry into a realm may run; a test has less patience than a page.</summary>
    internal ulong InstructionsPerEntry { get; init; } = VmAllowances.InstructionsPerEntry;

    /// <summary>The zone that is local time in this provider's realms; the one the process is in, but for a test.</summary>
    internal TimeZoneInfo? TimeZone { get; init; }

    /// <inheritdoc />
    public IJsRealm CreateRealm(JsRealmOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var bridge = options.JobContexts is { } contexts ? new VmJobContextBridge(contexts) : new VmHostBridge();
        var form = Form;
        var sources = new VmSourceProvider(form, options.AllowGuestEval, Scripts ?? form.Scripts);
        var zone = VmLocalTimeZone.Of(TimeZone ?? TimeZoneInfo.Local, DateTimeOffset.UtcNow);
        var session = VmSession.Open(bridge, sources, InstructionsPerEntry, zone);

        var capabilities = options.AllowGuestEval
            ? Capabilities
            : Capabilities & ~JsCapabilities.GuestEval;

        // NARROWED TO WHAT THE REALM ACTUALLY HAS. The profile builds ArrayBuffer and the typed
        // arrays only for a composition that admits its binary surface; this provider asks for
        // every surface, so they are there - but a realm is entitled to answer for itself rather
        // than for the composition that usually builds it, and a capability that is declared
        // where it is not true is worse than one that is absent.
        if (!bridge.HasBinary)
            capabilities &= ~JsCapabilities.BinaryData;

        // AND THE SAME FOR DYNAMIC SOURCE. `eval` is behind the profile's dynamic surface the way
        // the binary intrinsics are behind its binary one, and dynamic source is evaluated
        // through it. Host and classic scripts are not: they go through
        // `JsHostRealm.EvaluateScript`, which needs only the source provider VmSession registers.
        if (bridge.Eval.Kind is not JsHostValueKind.Function)
            capabilities &= ~JsCapabilities.GuestEval;

        // AND FOR CLONE: declared only when the realm cloned a value at handover.
        if (!bridge.HasClone)
            capabilities &= ~(JsCapabilities.StructuredClone | JsCapabilities.WorkerRealms);

        return new VmRealm(session, bridge, sources, options, capabilities, Name);
    }

    // One instance, however often and from whichever thread it is registered: a new one per call would
    // replace the entry, and a caller that had just read the provider would no longer find it there.
    private static readonly VmEngineProvider Registered = new();

    /// <summary>Registers this provider. Idempotent: registering again leaves the same instance registered.</summary>
    public static void Register() => JsEngineRegistry.Register(Registered);

    /// <summary>
    /// Registers on assembly load, for a host that reaches this assembly without naming this type.
    /// </summary>
    /// <remarks>
    /// A module initializer runs when the CLR first loads the assembly, and the CLR loads it when a
    /// type in it is first touched - so this is a convenience for a host that touches one, and not a
    /// substitute for a host that names the provider deliberately.
    /// </remarks>
    [ModuleInitializer]
    internal static void AutoRegister() => Register();
}

