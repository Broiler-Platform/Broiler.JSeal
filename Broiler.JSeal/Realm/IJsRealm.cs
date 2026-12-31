namespace Broiler.JSeal;

/// <summary>One JavaScript realm: its global object, intrinsics and reachable values.</summary>
/// <remarks>
/// <para>
/// The realm aggregates value, member, call, job, source and clone operations. Global is separate
/// from the realm object so providers can represent their engine's global-object model accurately.
/// JsCapabilities.GlobalIsVariableScope describes whether top-level declarations are global properties.
/// </para>
/// <para>
/// Hosts serialize operations on a realm; providers may impose thread affinity. WorkerRealms means
/// separate realms can be created on separate threads and exchange structured clones. It does not
/// permit two threads to execute one realm concurrently.
/// </para>
/// <para>
/// Dispose is idempotent and does not run queued jobs. EngineName and Capabilities remain readable.
/// Every other realm operation throws ObjectDisposedException after disposal for valid arguments,
/// including primitive inputs and unavailable capabilities. Invalid-argument validation order is
/// unspecified. Retained promise settlers also throw, even for settled promises, without reading
/// thenables or scheduling reactions. Handle-only JsValue inspections remain available.
/// </para>
/// <para>
/// An adopted wrapper discards its own jobs but does not own the underlying context or host queue;
/// see IJsRealmAdoption. Hosts must serialize settlement and disposal with other operations and
/// dispose only after an active operation returns.
/// </para>
/// </remarks>
public interface IJsRealm : IJsValues, IJsMembers, IJsCalls, IJsJobs, IJsSource, IJsClone, IDisposable
{
    /// <summary>The global object — <c>globalThis</c>.</summary>
    JsValue Global { get; }

    /// <summary>What this realm's engine can do. Fixed for the life of the realm.</summary>
    JsCapabilities Capabilities { get; }

    /// <summary>
    /// The engine that built this realm, for a host that needs to name it in a log line or a
    /// diagnostic.
    /// </summary>
    string EngineName { get; }

    /// <summary>
    /// Runs host work that reaches into this realm many times as one entry into it.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>It saves entries and changes nothing else.</b> An operation made while none of the realm's code
    /// is running has to enter the realm first, and on some engines that costs far more than the
    /// operation: Broiler.VM runs whatever touches a realm on a thread of the realm's. A host that
    /// installs a document's members, or reads a hundred properties in a row, does it in here and
    /// enters once. Every operation answers as it would have, the jobs it queues wait for the host to
    /// drain them, and what <paramref name="body"/> throws leaves as it was thrown.
    /// </para>
    /// <para>
    /// <b>The body may run on another thread, as a host function may</b>, while the calling thread waits
    /// for it. The caller's execution context goes with it: its <c>AsyncLocal</c> values and its culture.
    /// What the host keeps in the thread itself, a thread static or a synchronization context, does not.
    /// </para>
    /// <para>
    /// Where the realm is entered already (<see cref="IsEntered"/>), the body is run and that is all.
    /// </para>
    /// </remarks>
    void RunTurn(Action body)
    {
        ArgumentNullException.ThrowIfNull(body);
        body();
    }

    /// <summary>
    /// Whether the calling thread is inside this realm: in its script, in a host function that script
    /// called, in a job, or in a turn.
    /// </summary>
    /// <remarks>
    /// It is what a host asks before it does something that belongs after the last script has returned,
    /// as a microtask checkpoint does. A turn counts, whether or not it has run any script. An adopted
    /// realm (<see cref="IJsRealmAdoption"/>) knows of the script it was asked to run and of the host
    /// functions it made, and not of what the host runs in the context by the engine's own means.
    /// </remarks>
    bool IsEntered => throw new NotSupportedException($"The '{EngineName}' provider does not say whether its realms are entered.");
}

