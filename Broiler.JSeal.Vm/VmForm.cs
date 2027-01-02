using System.Diagnostics.CodeAnalysis;

using Broiler.VM.Abstractions;
using Broiler.VM.Emitter.Bytecode;
using Broiler.VM.Emitter.X86;
using Broiler.VM.Profile.JavaScript;
using Broiler.VM.Profile.JavaScript.Compiler;
using Broiler.VM.Profile.JavaScript.Format;
using Broiler.VM.Profile.JavaScript.Intl;
using Broiler.VM.Profile.MachineCode;
using Broiler.VM.Ubc;

namespace Broiler.JSeal.Vm;

/// <summary>
/// The form a realm's programs are in, and with it what runs them. One of each kind serves the process: it
/// holds nothing of a realm's.
/// </summary>
/// <remarks>
/// <para>
/// <b>Every program is universal bytecode</b>, translated from what the front end compiles, in either form.
/// Interpreted, it runs about twice as fast as the profile's own container does.
/// </para>
/// <para>
/// <b>Machine code is never handed to a runtime.</b> A program in that form names the processor's calling
/// convention and carries bytecode alone; the VM's verifier writes the code from the bytecode it has just
/// checked, onto pages <see cref="Map"/> makes executable only once they can no longer be written.
/// </para>
/// </remarks>
internal sealed class VmForm
{
    private readonly UbcForm _form;
    private readonly string? _native;
    private readonly Lazy<byte[]> _bootstrap;

    private VmForm(UbcForm form, string? native)
    {
        _form = form;
        _native = native;
        _bootstrap = new(CompileBootstrap);
    }

    internal static VmForm Interpreted { get; } = new(UbcBytecodeEmitter.Form, null);

    private static readonly Lazy<VmForm?> OfThisProcess = new(static () => InMachineCode(null));

    /// <summary>The machine-code form, or <see langword="null"/> where this process cannot run any.</summary>
    internal static VmForm? MachineCode => OfThisProcess.Value;

    /// <summary>The machine-code form with every instruction counted by what executed it, for a test.</summary>
    internal static VmForm? Counting(UbcInstructionCounts counts) => InMachineCode(counts);

    /// <summary>The name the VM gives the machine code, or <see langword="null"/> for the interpreted form.</summary>
    internal string? Native => _native;

    /// <summary>The programs of host scripts that realms in this form keep and share.</summary>
    internal VmScriptCache Scripts { get; } = new(16 * 1024 * 1024);

    /// <summary>The smallest legal program, compiled once.</summary>
    /// <remarks>
    /// A realm needs an instance and an instance needs an artifact, so this makes one. Nothing in it runs:
    /// instantiating it is the moment the profile builds a realm and hands it over. So nothing about it
    /// depends on a realm's options, forced strictness included, which is an argument of each evaluation.
    /// </remarks>
    internal byte[] Bootstrap => _bootstrap.Value;

    /// <summary>
    /// The profile, with every optional surface, whose local time is <paramref name="timeZone"/>'s, UTC for none. Intl,
    /// Temporal and a zone's name need the locale data handed over.
    /// </summary>
    internal VmProfileDescriptor Profile(IJsHostSurface surface, string? timeZone = null) =>
        JavaScriptProfile.DescriptorOverUniversalBytecode(
            _form, new JsComposition { HostSurface = surface, IntlData = JsCldrData.Instance, TimeZone = timeZone });

    /// <summary>What an artifact of this form is presented as, by <paramref name="caller"/>.</summary>
    internal static VmArtifactDescriptor Artifact(string caller) => new(
        JavaScriptProfile.Id,
        UbcFormat.FormatVersion,
        JavaScriptProfile.WideManifest,
        default,
        VmCallerIdentity.FromCanonicalIdentity(caller));

    /// <summary>Puts what the front end compiled into this form, or says why it cannot be.</summary>
    internal bool TryPut(byte[] compiled, [NotNullWhen(true)] out byte[]? program, out string refusal)
    {
        if (JsUniversal.TryTranslate(compiled, out var translated, out refusal) &&
            (_native is null || UbcNativeForms.TryDefer(translated, _native, out translated, out refusal)))
        {
            program = translated;
            return true;
        }

        program = null;
        return false;
    }

    private byte[] CompileBootstrap()
    {
        var compiled = JsCompiler.Compile(
            [new JsScriptUnit("bootstrap", string.Empty, SliceParseOptions.Script)], [], new JsCompileRequest());

        return compiled is { Succeeded: true, Artifact: { } artifact } && TryPut(artifact, out var program, out _)
            ? program
            : throw new JsEngineException("the Broiler.VM front end refused an empty program");
    }

    /// <summary>
    /// The form of this processor's machine code, when there is one and the system lets this process make a
    /// page executable that it has written. It is asked by doing it, once; the page is never run.
    /// </summary>
    private static VmForm? InMachineCode(UbcInstructionCounts? counts)
    {
        if (UbcNativeForms.HostForm is not { } identity)
            return null;

        using (var page = VmNativePage.TryMap(new byte[64]))
        {
            if (page is null || !page.Arm())
                return null;
        }

        return new VmForm(UbcBytecodeEmitter.NativeForm(UbcNativeForms.Code(identity, Map), counts), identity);
    }

    /// <summary>Puts code the VM has written where the processor can run it, or answers null.</summary>
    private static UbcMappedCode? Map(ReadOnlySpan<byte> code)
    {
        if (VmNativePage.TryMap(code) is not { } page)
            return null;

        if (!page.Arm())
        {
            page.Dispose();
            return null;
        }

        // Windows walks a thread's stack through this; elsewhere there is nothing to tell the system.
        if (UbcNativeForms.FunctionTableFromEnd is > 0 and var fromEnd)
            page.Describe(fromEnd);

        return new UbcMappedCode(page, page.At(0));
    }
}
