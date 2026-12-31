using Broiler.VM.Profile.JavaScript;

namespace Broiler.JSeal.Vm;

/// <summary>
/// What the composition registers so the profile hands its realm over, and how a turn is taken.
/// </summary>
/// <remarks>
/// <para>
/// <b>It installs nothing at realm creation, which is the opposite of what an embedder usually does
/// with this callback.</b> The profile's host surface is designed for a composition that installs
/// its own object model the moment a realm exists; a JSEAL provider installs nothing, because what
/// goes into the realm is the DOM bridge's business and it has not been asked yet. So this takes the
/// profile's own shell off the global, captures the realm and returns, and every later crossing
/// arrives either inside a step already or through a turn.
/// </para>
/// <para>
/// <b>The pending action is one deep and cleared before it runs.</b> A turn runs one crossing,
/// because a crossing is what asked for the turn; clearing first means an action that itself asks
/// for a turn - which it cannot, being already in a step - could not re-enter this one.
/// </para>
/// <para>
/// <b>The module loader is on this type from the start</b>, because the profile recognises one only when
/// the realm is handed over; the map is attached when the host opens it. Before that, and after the map is
/// disposed, every import is answered <see cref="JsHostModuleLoad.Now"/>: the source provider is asked in
/// the guest's step, holds no permit for it and answers not found, and the import rejects with a
/// <c>TypeError</c>.
/// </para>
/// </remarks>
internal class VmHostBridge : IJsHostSurface, IJsHostModuleLoader
{
    /// <summary>The realm the profile handed over, or null before instantiation completed.</summary>
    internal JsHostRealm? Realm { get; private set; }

    /// <summary>The realm's global object, as the handle every later crossing answers for it.</summary>
    internal JsValue Global { get; private set; }

    /// <summary>
    /// The realm's <c>Proxy</c>, taken before any page script could replace it.
    /// </summary>
    /// <remarks>
    /// The profile's host-object surface has no indexed write hook, so a handler that completes indexed
    /// writes is expressed as a proxy over the host exotic; see <c>VmRealm.Trapped</c>. <c>Proxy</c> is
    /// an ordinary writable global, as the language requires, so reading it when an option list is
    /// minted - which is after the bridge has installed a document, and can be after page script has
    /// run - would let a page hand itself every such object the bridge builds from then on.
    /// </remarks>
    internal JsHostValue Proxy { get; private set; }

    /// <summary>
    /// The realm's <c>eval</c>, taken before any page script could replace it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>This is the capture with the most on it, because reading it late was a
    /// Content-Security-Policy bypass and not only an interception.</b> <c>eval</c> is an ordinary
    /// writable global - <c>JsRealm.Dynamic.cs</c> installs it <c>Writable | Configurable</c>, as the
    /// language requires - so <c>globalThis.eval = f</c> is a thing a page may legally do. Reading it
    /// when a host asked the realm to run a script therefore invoked the page's function, handing it
    /// every polyfill the bridge installs and taking whatever it returned as the result.
    /// </para>
    /// <para>
    /// <see cref="VmSourceProvider"/> authorizes one compilation for a host or classic script.
    /// Capturing the intrinsic ensures that the authorized source reaches the compiler directly:
    /// a page-supplied replacement must not run first and spend that permit on its own source.
    /// </para>
    /// <para>
    /// The permit is consumed before the script executes. If host script subsequently invokes a
    /// page callback, that callback's eval and Function requests still meet the realm's guest
    /// policy. Both this capture and consumption before execution are required for the boundary.
    /// </para>
    /// </remarks>
    internal JsHostValue Eval { get; private set; }

    /// <summary>
    /// The realm's <c>Reflect.set</c>, taken at the same moment and for the same reason.
    /// </summary>
    /// <remarks>
    /// The forwarder an indexed-write <c>set</c> trap needs for every write it does not take: a named
    /// one, which must still reach the host exotic's own named setter, a symbol-keyed one, and one to
    /// an object that only inherits from the proxy - with the receiver it was given, which no member
    /// of the host surface takes.
    /// </remarks>
    internal JsHostValue ReflectSet { get; private set; }

    /// <summary>
    /// The realm's <c>Promise.prototype.then</c>, taken at the same moment and for the same reason.
    /// </summary>
    /// <remarks>
    /// The module map attaches one reaction to each evaluation promise it starts, to learn that the
    /// settlement has been delivered. A page that replaced <c>then</c> must not see or intercept those calls.
    /// </remarks>
    internal JsHostValue PromiseThen { get; private set; }

    /// <summary>The realm's open module map, or null.</summary>
    internal VmModuleMap? Loader { get; set; }

    /// <summary>
    /// Whether the realm made an <c>ArrayBuffer</c> and read it back when it was handed over.
    /// </summary>
    /// <remarks>
    /// The profile builds its binary intrinsics only for a composition that admits its binary surface,
    /// which this provider's does. It is performed rather than assumed for the reason
    /// <see cref="HasClone"/> is, and the provider narrows <see cref="JsCapabilities.BinaryData"/> out of
    /// a realm that refused.
    /// </remarks>
    internal bool HasBinary { get; private set; }

    /// <summary>
    /// Whether the realm completed one structured clone - <c>undefined</c> through
    /// <c>DetachClone</c> and <c>AdoptClone</c> - when it was handed over.
    /// </summary>
    /// <remarks>
    /// The clone members are the host surface's own and depend on no optional composition surface in
    /// the pinned profile, so this is expected to hold for every realm; it is performed rather than
    /// assumed so that a realm never declares a capability it has not shown.
    /// </remarks>
    internal bool HasClone { get; private set; }

    /// <summary>
    /// What the profile puts on every global for its command line and the conformance suite: a printer and
    /// a reader with nothing behind them here, and <c>$262</c>, which makes realms, starts agents and
    /// detaches buffers.
    /// </summary>
    private static readonly string[] Shell = ["$262", "print", "read"];

    /// <summary>The one crossing waiting for a step.</summary>
    internal Action<JsHostRealm>? Pending { get; set; }

    /// <summary>
    /// What the host raised where the profile could only end the operation, for whoever made that operation.
    /// </summary>
    internal Exception? Raised { get; set; }

    /// <inheritdoc />
    /// <remarks>
    /// This runs inside a step the profile opens at instantiation, so the crossing below is legal
    /// here and would not be from anywhere else this class is reachable from.
    /// </remarks>
    public void OnRealmCreated(JsHostRealm realm)
    {
        Realm = realm;

        // None of it is a page's, and this is the one moment before any script could have kept it.
        foreach (var name in Shell)
            realm.DeleteProperty(realm.Global, name);

        Global = VmMarshal.Wrap(realm.Global);
        Proxy = realm.GetProperty(realm.Global, "Proxy");
        Eval = realm.GetProperty(realm.Global, "eval");
        ReflectSet = realm.GetProperty(realm.GetProperty(realm.Global, "Reflect"), "set");
        PromiseThen = realm.GetProperty(realm.GetProperty(realm.GetProperty(realm.Global, "Promise"), "prototype"), "then");
        HasBinary = Performs(realm, static realm =>
            realm.TryReadArrayBuffer(realm.NewArrayBuffer(default), out _) is JsHostBufferStatus.Copied);
        HasClone = Performs(realm, static realm =>
            realm.AdoptClone(realm.DetachClone(JsHostValue.Undefined)).Kind is JsHostValueKind.Undefined);
    }

    /// <summary>Whether the realm performs an operation, for a capability declared on having seen it.</summary>
    private static bool Performs(JsHostRealm realm, Func<JsHostRealm, bool> operation)
    {
        try
        {
            return operation(realm);
        }
        catch (JsHostSurfaceException)
        {
            return false;
        }
    }

    /// <inheritdoc />
    /// <remarks>Every import the realm cannot answer from the calling module's own static requests.</remarks>
    public JsHostModuleLoad OnImport(JsHostRealm realm, JsHostModuleRequest request) =>
        Loader?.OfferImport(request) ?? JsHostModuleLoad.Now;

    /// <inheritdoc />
    public void OnTurn(JsHostRealm realm)
    {
        var work = Pending;
        Pending = null;
        work?.Invoke(realm);
    }
}

