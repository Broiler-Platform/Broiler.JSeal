using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

using Broiler.VM.Profile.JavaScript;

namespace Broiler.JSeal.Vm;

/// <summary>
/// <see cref="IJsValues"/>: minting values, the two coercions that can run guest code, and a truthiness
/// test that on this profile needs no crossing at all.
/// </summary>
internal partial class VmRealm
{
    /// <inheritdoc />
    public JsValue NewObject() => InStep(static realm => VmMarshal.Wrap(realm.NewObject()));

    /// <inheritdoc />
    public JsValue NewArray(ReadOnlySpan<JsValue> elements = default) =>
        InStep(VmMarshal.UnwrapAll(elements), static (realm, elements) => VmMarshal.Wrap(realm.NewArray(elements)));

    /// <inheritdoc />
    public JsValue NewMethod(string name, JsNativeFunction body, int length = 0)
    {
        ArgumentNullException.ThrowIfNull(body);

        return InStep(
            (name, body: Trampoline(body), length),
            static (realm, s) => VmMarshal.Wrap(realm.NewMethod(s.name, s.body, s.length)));
    }

    /// <inheritdoc />
    public JsValue NewConstructor(string name, JsNativeFunction body, int length = 0)
    {
        ArgumentNullException.ThrowIfNull(body);

        return InStep(
            (name, body: Trampoline(body), length),
            static (realm, s) => VmMarshal.Wrap(realm.NewConstructor(s.name, s.body, s.length)));
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// The profile builds the buffer on the realm's intrinsic <c>ArrayBuffer.prototype</c> and copies the
    /// bytes in, in one crossing whatever their number and with no writable global involved. A page can
    /// <c>new Uint8Array(b)</c> it, <c>b.slice()</c> it and find it <c>instanceof ArrayBuffer</c>.
    /// </para>
    /// <para>
    /// <b>What bounds it is fuel, and fuel is a LIFETIME total for the realm rather than a per-call
    /// one.</b> <c>VmBudgetLevel.Release</c> refunds only a ceiling-class dimension - "an allowance never
    /// refunds", in its own words - and fuel is an allowance, of which each byte costs one unit in each
    /// direction. <b>Measured on a realm that has run nothing else: twenty-four megabytes make the round
    /// trip and twenty-five do not</b>, failing as a termination rather than as anything a page could
    /// catch. A realm that has loaded a page has spent some of that allowance already. It is written down
    /// here because a ceiling nobody wrote down is one somebody meets by surprise.
    /// </para>
    /// </remarks>
    public JsValue NewArrayBuffer(ReadOnlySpan<byte> bytes)
    {
        ThrowIfDisposed();

        if ((Capabilities & JsCapabilities.BinaryData) == 0)
            throw Lacking(JsCapabilities.BinaryData);

        ThrowIfInModuleHost();

        // A step runs on this thread, so the span crosses as it is. A turn runs on the guest's, where
        // this frame's span may not go, so for one the bytes are copied first.
        return Host.IsCurrent
            ? Translate(Host, bytes, static (realm, bytes) => VmMarshal.Wrap(realm.NewArrayBuffer(bytes)))
            : InTurn(bytes.ToArray(), static (realm, bytes) => VmMarshal.Wrap(realm.NewArrayBuffer(bytes)));
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// <b>The profile's read answers the brand and the bytes together, by CLR type.</b> It consults no
    /// property, so nothing a page can write - a prototype, a <c>Symbol.toStringTag</c>, the accessors
    /// and species of a typed array - decides what the host reads. A <c>DataView</c> and every typed
    /// array are not buffers and answer <see langword="false"/>.
    /// </para>
    /// <para>
    /// A detached buffer is one, and answers <see langword="true"/> with no bytes, as the contract
    /// specifies. <b>There is no <c>SharedArrayBuffer</c> to exclude here</b>, which the profile states as
    /// a deliberate omission; the other provider's engine declares one as a subclass of the ordinary
    /// buffer and has to exclude it by hand.
    /// </para>
    /// </remarks>
    public bool TryGetArrayBufferBytes(JsValue value, [NotNullWhen(true)] out byte[]? bytes)
    {
        ThrowIfDisposed();

        if ((Capabilities & JsCapabilities.BinaryData) == 0)
            throw Lacking(JsCapabilities.BinaryData);

        var candidate = VmMarshal.Unwrap(value);

        // Only an object can be a buffer, so a primitive is answered without a crossing.
        bytes = candidate.Kind is JsHostValueKind.Object
            ? InStep(candidate, static (realm, candidate) =>
                realm.TryReadArrayBuffer(candidate, out var read) is JsHostBufferStatus.NotAnArrayBuffer ? null : read)
            : null;

        return bytes is not null;
    }

    /// <inheritdoc />
    public string ToJsString(JsValue value) =>
        InStep(VmMarshal.Unwrap(value), static (realm, value) => realm.ToJsString(value));

    /// <inheritdoc />
    public double ToNumber(JsValue value) =>
        InStep(VmMarshal.Unwrap(value), static (realm, value) => realm.ToNumber(value));

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// <b>No crossing: the handle decides every kind but a BigInt, and the box decides a BigInt.</b>
    /// The host realm publishes no truthiness coercion, and the host value's own <c>AsBoolean()</c>
    /// reads a boolean's payload and answers <see langword="false"/> for every other kind, so there is
    /// nothing to delegate to - and a BigInt handle from this provider carries its exact integer,
    /// which is <c>0n</c> or it is not.
    /// </para>
    /// <para>
    /// <b>The unwrap is also the foreign-engine check.</b> Answering from the handle alone would answer
    /// <see langword="true"/> for another engine's <c>0n</c>, which is the defect this member was added
    /// to remove; <see cref="VmMarshal.Unwrap"/> refuses such a handle instead.
    /// </para>
    /// </remarks>
    public bool ToBoolean(JsValue value)
    {
        ThrowIfDisposed();
        var converted = VmMarshal.Unwrap(value);

        return converted.Kind is JsHostValueKind.BigInt
            ? !converted.AsBigInt().GetValueOrDefault().IsZero
            : value.AsBoolean;
    }

    /// <inheritdoc />
    /// <remarks>
    /// The handle's operator, after both handles pass the foreign-engine check, except for two
    /// BigInts: the operator compares their boxes by reference, and the language compares their
    /// values, which the boxes carry exactly. <see cref="JsValue.Missing"/> is taken as
    /// <c>undefined</c>, as the contract says.
    /// </remarks>
    public bool IsStrictlyEqual(JsValue left, JsValue right)
    {
        ThrowIfDisposed();
        var leftValue = VmMarshal.Unwrap(left);
        var rightValue = VmMarshal.Unwrap(right);

        if (leftValue.Kind is JsHostValueKind.BigInt || rightValue.Kind is JsHostValueKind.BigInt)
            return leftValue.Kind == rightValue.Kind && leftValue.AsBigInt() == rightValue.AsBigInt();

        return (left.IsMissing ? JsValue.Undefined : left) == (right.IsMissing ? JsValue.Undefined : right);
    }

    private const int InlineArgumentCapacity = 8;

    // JsValue contains managed references, so use a GC-tracked inline array, not stackalloc.
    [InlineArray(InlineArgumentCapacity)]
    private struct ArgumentBuffer
    {
#pragma warning disable IDE0051 // Storage for the inline array.
        private JsValue _element0;
#pragma warning restore IDE0051
    }

    /// <summary>Wraps a JSEAL host body in the shape the VM realm calls.</summary>
    /// <remarks>
    /// Up to eight arguments use this invocation's inline buffer. Larger calls rent an array and
    /// clear its references in finally, including when conversion or the body throws. Each recursive
    /// invocation owns its buffer until its body returns. This removes the adapter's argument-array
    /// allocation; the VM host API still projects arguments into its own array before calling here.
    /// Guest exceptions retain their thrown value; ordinary host exceptions propagate unchanged.
    /// </remarks>
    private JsHostFunction Trampoline(JsNativeFunction body) =>
        (realm, thisValue, arguments) =>
        {
            var buffer = default(ArgumentBuffer);
            JsValue[]? rented = null;
            Span<JsValue> converted = arguments.Length <= InlineArgumentCapacity
                ? buffer[..arguments.Length]
                : (rented = ArrayPool<JsValue>.Shared.Rent(arguments.Length)).AsSpan(0, arguments.Length);

            try
            {
                for (var at = 0; at < arguments.Length; at++)
                    converted[at] = VmMarshal.Wrap(arguments[at]);

                var call = new JsCall(
                    this,
                    VmMarshal.Wrap(thisValue),
                    converted,
                    VmMarshal.Wrap(realm.NewTarget));

                return VmMarshal.Unwrap(body(in call));
            }
            catch (JsEngineException raised) when (!raised.Thrown.IsMissing)
            {
                // Preserve the thrown value so guest code can catch it. The VM constructs its
                // own exception; ordinary host failures pass through this adapter unchanged.
                throw realm.Throw(VmMarshal.Unwrap(raised.Thrown));
            }
            finally
            {
                if (rented is not null)
                    ArrayPool<JsValue>.Shared.Return(rented, clearArray: true);
            }
        };
}

