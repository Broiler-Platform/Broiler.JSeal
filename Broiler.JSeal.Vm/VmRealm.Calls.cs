using Broiler.VM.Profile.JavaScript;

namespace Broiler.JSeal.Vm;

/// <summary>
/// <see cref="IJsCalls"/>: calling into JavaScript, and raising a JavaScript error from host code.
/// </summary>
internal partial class VmRealm
{
    /// <inheritdoc />
    /// <remarks>
    /// A value whose handle is not a function is refused before the crossing, with the realm's
    /// <c>TypeError</c> carried by a <see cref="JsEngineException"/>: the answer ECMAScript's Call
    /// gives and the one Broiler.JS gives, rather than the host surface's refusal. The check precedes
    /// the foreign-realm check, so a non-function handle from another realm gets the same
    /// <c>TypeError</c>; a function handle from another realm is still refused at the crossing.
    /// </remarks>
    public JsValue Invoke(JsValue function, JsValue thisValue, ReadOnlySpan<JsValue> arguments = default)
    {
        if (!function.IsFunction)
            throw Error(JsErrorKind.TypeError, "the value passed to Invoke is not a function");

        return InStep(
            (function: VmMarshal.Unwrap(function), receiver: VmMarshal.Unwrap(thisValue), arguments: VmMarshal.UnwrapAll(arguments)),
            static (realm, s) => VmMarshal.Wrap(realm.Invoke(s.function, s.receiver, s.arguments)));
    }

    /// <inheritdoc />
    public JsValue Construct(JsValue constructor, ReadOnlySpan<JsValue> arguments = default)
    {
        if (!constructor.IsFunction)
            throw Error(JsErrorKind.TypeError, "the value passed to Construct is not a constructor");

        return InStep(
            (constructor: VmMarshal.Unwrap(constructor), arguments: VmMarshal.UnwrapAll(arguments)),
            static (realm, s) => VmMarshal.Wrap(realm.Construct(s.constructor, s.arguments)));
    }

    /// <inheritdoc />
    /// <remarks>
    /// It answers rather than throws, so a body reads <c>throw realm.Error(...)</c> and the compiler
    /// knows the path ends. The value inside it is built by the engine's own error constructor, so
    /// <c>e instanceof TypeError</c> holds for the page rather than only the name matching.
    /// <para>
    /// The exception's own message names the kind as well, as the profile's does for an error a script
    /// throws. It is what the host reads if no script catches this one (<see cref="VmThrow"/>).
    /// </para>
    /// </remarks>
    public Exception Error(JsErrorKind kind, string message)
    {
        var vmKind = kind switch
        {
            JsErrorKind.TypeError => JsHostErrorKind.TypeError,
            JsErrorKind.RangeError => JsHostErrorKind.RangeError,
            JsErrorKind.SyntaxError => JsHostErrorKind.SyntaxError,
            JsErrorKind.ReferenceError => JsHostErrorKind.ReferenceError,
            _ => JsHostErrorKind.Error,
        };

        return InStep<Exception>(realm =>
        {
            var raised = realm.Error(vmKind, message ?? string.Empty);
            return new JsEngineException(Headline(vmKind.ToString(), raised.Message), VmMarshal.Wrap(raised.Thrown), raised);
        });
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// <b>It constructs through the realm's own <c>DOMException</c>, resolved when the error is
    /// raised rather than when the realm was built.</b> That global is the bridge's to install, and
    /// a provider that captured it at construction would capture whatever was there before the
    /// bridge ran - which is nothing.
    /// </para>
    /// <para>
    /// <b>A realm with no <c>DOMException</c> gets a plain error carrying the name.</b> That is a
    /// degradation and it is the honest one: the alternatives are throwing a second exception while
    /// raising the first, which loses what the caller was trying to say, or silently answering a
    /// <c>TypeError</c>, which a page would branch on wrongly.
    /// </para>
    /// </remarks>
    public Exception DomError(string name, string message)
    {
        var wanted = name ?? "Error";
        var detail = message ?? string.Empty;

        return InStep<Exception>(realm =>
        {
            var constructor = realm.GetProperty(realm.Global, "DOMException");

            if (constructor.Kind is not JsHostValueKind.Function)
            {
                var fallback = realm.Error(JsHostErrorKind.Error, wanted + ": " + detail);
                return new JsEngineException(fallback.Message, VmMarshal.Wrap(fallback.Thrown), fallback);
            }

            JsHostValue[] arguments = [JsHostValue.String(detail), JsHostValue.String(wanted)];
            var raised = realm.Construct(constructor, arguments);

            return new JsEngineException(Headline(wanted, detail), VmMarshal.Wrap(raised));
        });
    }

    /// <summary>An error in one line, as the profile writes one: its name, and its message if it has one.</summary>
    private static string Headline(string name, string message) =>
        message.Length == 0 ? name : name + ": " + message;
}

