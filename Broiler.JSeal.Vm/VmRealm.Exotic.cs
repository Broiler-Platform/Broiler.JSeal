using Broiler.VM.Profile.JavaScript;

namespace Broiler.JSeal.Vm;

/// <summary>
/// <see cref="IJsValues.NewExotic"/>: objects whose lookup a host handler completes, and the one hook of
/// theirs the profile's host-object surface has no member for.
/// </summary>
internal partial class VmRealm
{
    /// <inheritdoc />
    public JsValue NewExotic(IJsExotic handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ThrowIfDisposed();

        if ((Capabilities & JsCapabilities.ExoticObjects) == 0)
            throw Lacking(JsCapabilities.ExoticObjects);

        return InStep(realm =>
        {
            var completion = handler is IJsExoticDelete deleter
                ? new VmDeletingExoticObject(handler, deleter)
                : new VmExoticObject(handler);
            var exotic = realm.NewExotic(completion);
            completion.Target = exotic;

            return VmMarshal.Wrap(
                handler is IJsExoticIndexedSet setter ? Trapped(realm, exotic, setter) : exotic);
        });
    }

    /// <summary>
    /// The same host exotic behind a proxy whose <c>set</c> trap offers the handler an indexed write.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The profile's host-object surface has no indexed write hook; this is the route around that
    /// rather than a change to the engine</b> (I19 in the integration roadmap). Every operation on a
    /// proxy costs a property read on the trap object plus a charge before it forwards, which is exactly
    /// the price the profile weighed when it made its host exotic a subclass instead of a proxy. So the
    /// option lists pay it, and the other live collections - whose indexed reads are the hottest path a
    /// page has - do not. This is the whole reason <see cref="IJsExoticIndexedSet"/> is a separate
    /// interface: a provider that could not ask the question at mint time would have to wrap everything.
    /// </para>
    /// <para>
    /// <b>Every operation without a trap forwards to the target unchanged</b> - reads, deletion,
    /// enumeration, descriptors and the prototype all reach the host exotic through the proxy's own
    /// missing-trap paths, which forward the internal method rather than an unchecked one. That includes
    /// the bridge's own member installation, which reaches the target while the realm is installing and
    /// is correctly not offered to the handler.
    /// </para>
    /// </remarks>
    private JsHostValue Trapped(JsHostRealm realm, JsHostValue exotic, IJsExoticIndexedSet setter)
    {
        var constructor = _bridge.Proxy;
        var forward = _bridge.ReflectSet;

        if (constructor.Kind is not JsHostValueKind.Function || forward.Kind is not JsHostValueKind.Function)
        {
            throw new JsEngineException(
                "the realm had no Proxy constructor or Reflect.set when it was created, so this provider "
                    + "cannot complete an indexed write on an exotic object");
        }

        // The proxy the guest holds, once it exists: the trap offers the handler a write to the object
        // itself only, and a write that arrives with another receiver is one to an object that merely
        // inherits from it.
        var proxy = JsHostValue.Undefined;

        // The language calls a set trap with exactly these four: target, key, value and receiver.
        var set = realm.NewMethod("set", (asked, _, arguments) =>
        {
            // AN INDEX, NEVER A NAME AND NEVER A SYMBOL: the named half is the host exotic's own
            // TrySetNamed, which the forward below still reaches.
            // AsString is null exactly when the key is not a String; the package does not annotate that
            // tie to Kind, so the pattern carries it instead of a '!'.
            if (arguments[1].AsString() is { } key &&
                TryParseArrayIndex(key, out var index) &&
                arguments[3].Equals(proxy) &&
                Raising(asked, (setter, index, value: arguments[2]), static s => s.setter.TrySetIndex(s.index, VmMarshal.Wrap(s.value))))
            {
                return JsHostValue.Boolean(true);
            }

            return JsHostValue.Boolean(asked.Invoke(forward, JsHostValue.Undefined, arguments).AsBoolean());
        }, length: 4);

        // A proxy looks up every trap by name, so what a page puts on Object.prototype must not be found here.
        var traps = realm.NewObject();
        realm.SetPrototype(traps, JsHostValue.Null);
        realm.DefineValue(traps, "set", set);

        proxy = realm.Construct(constructor, [exotic, traps]);
        return proxy;
    }

    /// <summary>Runs a handler's hook so that what it raises reaches the guest as what it is.</summary>
    /// <remarks>
    /// The profile calls a hook directly, not through a function minted by <see cref="NewMethod"/>, so it
    /// does not pass through the trampoline that turns a <see cref="IJsCalls.Error"/> into the guest's
    /// throw. Without this, a handler refusing a value threw past the page's <c>try</c> and out of the
    /// evaluation. The state is explicit so that asking a handler allocates nothing.
    /// </remarks>
    internal static TAnswer Raising<TState, TAnswer>(JsHostRealm realm, TState state, Func<TState, TAnswer> hook)
    {
        try
        {
            return hook(state);
        }
        catch (JsEngineException raised) when (!raised.Thrown.IsMissing)
        {
            throw realm.Throw(VmMarshal.Unwrap(raised.Thrown));
        }
    }

    /// <summary>
    /// Whether a key is a canonical array index, which is what makes it not a name, answering the index.
    /// </summary>
    /// <remarks>
    /// Spelled out rather than taken from <c>uint.TryParse</c> so that the leading-zero and
    /// upper-bound rules are visible: <c>"007"</c> and <c>"4294967295"</c> are names, <c>"7"</c> is
    /// an index, and a parse that accepted either would silently widen what reaches the handler. (It
    /// would accept <c>"7\0"</c> as well.)
    /// </remarks>
    private static bool TryParseArrayIndex(string key, out uint index)
    {
        index = 0;

        if (key.Length is 0 or > 10)
            return false;

        if (key.Length > 1 && key[0] == '0')
            return false;

        ulong value = 0;

        foreach (var digit in key)
        {
            if (digit is < '0' or > '9')
                return false;

            value = (value * 10) + (ulong)(digit - '0');
        }

        if (value >= uint.MaxValue)
            return false;

        index = (uint)value;
        return true;
    }
}
