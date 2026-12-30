using Broiler.VM.Profile.JavaScript;

namespace Broiler.JSeal.Vm;

/// <summary>
/// A JSEAL host-completed lookup, in the shape the Broiler.VM realm asks for one.
/// </summary>
/// <remarks>
/// <para>
/// The VM checks ordinary own storage before asking this adapter. JSEAL also gives inherited
/// properties precedence over named handler values, so the adapter declines names present on the
/// prototype chain. The engine then reads that property with the original receiver.
/// </para>
/// <para>
/// <b>The two contracts differ in one respect and it is worth naming.</b> JSEAL's
/// <c>SupportedNames</c> and <c>IndexedLength</c> are properties; the VM's take the realm, because
/// a live collection may need to ask the realm something to answer them. Nothing is lost in the
/// direction that matters - a property can always answer a method - and no realm argument has to be
/// invented on the JSEAL side.
/// </para>
/// <para>
/// <b>What a handler raises is translated here.</b> The profile calls these members directly, so an
/// error made by <see cref="IJsCalls.Error"/> has to become the guest's throw on the way out
/// (<see cref="VmRealm.Raising"/>), or it passes the page's <c>try</c> and ends the evaluation. Any
/// other exception is the host's own and goes through unchanged.
/// </para>
/// </remarks>
internal class VmExoticObject : IJsHostExotic
{
    private readonly IJsExotic _handler;

    internal VmExoticObject(IJsExotic handler) => _handler = handler;

    // Attached immediately after creation, before the object is exposed to callers.
    internal JsHostValue Target { get; set; }

    /// <inheritdoc />
    public bool TryGetNamed(JsHostRealm realm, string name, out JsHostValue value)
    {
        var prototype = realm.GetPrototype(Target);
        if (prototype.IsObject && realm.HasProperty(prototype, name))
        {
            value = JsHostValue.Missing;
            return false;
        }

        var answered = VmRealm.Raising(realm, (_handler, name), static s =>
            s._handler.TryGetNamed(s.name, out var supplied) ? supplied : default(JsValue?));

        value = answered is { } found ? VmMarshal.Unwrap(found) : JsHostValue.Missing;
        return answered is not null;
    }

    /// <inheritdoc />
    public bool TryGetIndex(JsHostRealm realm, uint index, out JsHostValue value)
    {
        var answered = VmRealm.Raising(realm, (_handler, index), static s =>
        {
            var length = s._handler.IndexedLength;
            if (s.index >= length)
                return default(JsValue?);

            return s._handler.TryGetIndex(s.index, out var supplied) ? supplied : throw Hole(s.index, length);
        });

        value = answered is { } found ? VmMarshal.Unwrap(found) : JsHostValue.Missing;
        return answered is not null;
    }

    /// <inheritdoc />
    public bool TrySetNamed(JsHostRealm realm, string name, JsHostValue value) =>
        VmRealm.Raising(
            realm, (_handler, name, value), static s => s._handler.TrySetNamed(s.name, VmMarshal.Wrap(s.value)));

    /// <inheritdoc />
    public System.Collections.Generic.IReadOnlyList<string> SupportedNames(JsHostRealm realm) =>
        VmRealm.Raising(realm, _handler, static handler => handler.SupportedNames);

    /// <inheritdoc />
    public uint IndexedLength(JsHostRealm realm) => VmRealm.Raising(realm, _handler, static handler =>
    {
        var length = handler.IndexedLength;
        for (uint index = 0; index < length; index++)
        {
            if (!handler.TryGetIndex(index, out _))
                throw Hole(index, length);
        }

        return length;
    });

    private static InvalidOperationException Hole(uint index, uint length) =>
        new($"IJsExotic must supply index {index} below IndexedLength ({length}).");
}

/// <summary>
/// The same for a handler that also completes deletions, which the profile asks for by interface when
/// the object is minted.
/// </summary>
/// <remarks>
/// The profile offers every name once per deletion, whichever route performs it, before the ordinary
/// deletion whose answer <c>delete</c> gives: the order <see cref="IJsExoticDelete"/> specifies. An array
/// index and a symbol are never offered.
/// </remarks>
internal sealed class VmDeletingExoticObject(IJsExotic handler, IJsExoticDelete deleter)
    : VmExoticObject(handler), IJsHostExoticDeletion
{
    /// <inheritdoc />
    public bool TryDeleteNamed(JsHostRealm realm, string name) =>
        VmRealm.Raising(realm, (deleter, name), static s => s.deleter.TryDeleteNamed(s.name));
}
