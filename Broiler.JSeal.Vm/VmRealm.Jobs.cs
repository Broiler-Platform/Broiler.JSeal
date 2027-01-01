using Broiler.VM.Profile.JavaScript;

namespace Broiler.JSeal.Vm;

/// <summary>
/// <see cref="IJsJobs"/>: the microtask queue, and a promise this engine can hand a host.
/// </summary>
internal partial class VmRealm
{
    /// <inheritdoc />
    /// <remarks>
    /// An evaluation of a module that has finished counts as one until the host's promise of it has settled,
    /// which the next drain sees to.
    /// </remarks>
    public bool HasPendingJobs =>
        InStep(_moduleMap, static (realm, map) => realm.HasPendingJobs || (map is not null && map.HasFinished(realm)));

    /// <inheritdoc />
    public void EnqueueJob(Action job)
    {
        ArgumentNullException.ThrowIfNull(job);

        InStep(job, static (realm, job) => realm.EnqueueJob(job));
    }

    /// <inheritdoc />
    /// <remarks>
    /// <b>A job queued by a job is followed, which is why there is a limit.</b> The count answered
    /// is the number that ran, so a caller draining with a limit can tell an exhausted queue from a
    /// truncated one by asking <see cref="HasPendingJobs"/> afterwards.
    /// <para>
    /// Settling what the host waits for from the module map comes last, and may queue jobs of its own, which
    /// are run as well.
    /// </para>
    /// </remarks>
    public int DrainJobs(int limit = 10_000) =>
        InStep((map: _moduleMap, limit), static (realm, drain) =>
        {
            var ran = realm.DrainJobs(drain.limit);

            while (drain.map is not null && drain.map.SettleFinished(realm) && ran < drain.limit)
                ran += realm.DrainJobs(drain.limit - ran);

            return ran;
        });

    /// <summary>A new pending promise, with the two functions that settle it.</summary>
    /// <remarks>
    /// <para>
    /// The profile makes a genuine promise of the realm and settles it through the language's own resolve
    /// procedure: a thenable is adopted, the first settlement wins and a later one does nothing, and
    /// reactions are queued rather than run. No writable global is involved, so a page that replaced
    /// <c>Promise</c> receives none of these, and a realm without GuestEval has them too. JSEAL defines
    /// no unhandled-rejection reporting contract.
    /// </para>
    /// <para>
    /// <b>A settlement is a crossing like any other, which is what makes one from outside the guest legal
    /// at all.</b> A host settles a promise at the moment its own work finished - a response arrived, a
    /// custom element was defined - which is almost never while guest code is on the stack, so it opens a
    /// turn, on the thread that asked. A host that completes work on the pool should post the settlement
    /// to the thread it drives the realm from, as it must for any other crossing. After disposal it is
    /// refused.
    /// </para>
    /// </remarks>
    public JsValue NewPromise(out Action<JsValue> resolve, out Action<JsValue> reject)
    {
        var capability = InStep(static realm => realm.NewPromiseCapability());

        resolve = value => InStep(
            (capability, value: VmMarshal.Unwrap(value)),
            static (realm, s) => realm.ResolvePromise(s.capability, s.value));
        reject = value => InStep(
            (capability, value: VmMarshal.Unwrap(value)),
            static (realm, s) => realm.RejectPromise(s.capability, s.value));

        return VmMarshal.Wrap(capability.Promise);
    }
}
