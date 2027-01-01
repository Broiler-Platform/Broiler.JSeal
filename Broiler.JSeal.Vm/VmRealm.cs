using System.Runtime.ExceptionServices;

using Broiler.VM.Abstractions;
using Broiler.VM.Profile.JavaScript;

namespace Broiler.JSeal.Vm;

/// <summary>
/// A JSEAL realm over one Broiler.VM instance and the host surface its profile publishes.
/// </summary>
/// <remarks>
/// <para>
/// <b>The whole of this provider's difficulty is that the two realms disagree about when they may
/// be touched.</b> A JSEAL realm is held by the host and called whenever the host likes; a
/// Broiler.VM realm is valid only inside a step, on the guest's own thread, because outside one
/// there is no meter to charge the work to and no operation to fault. Neither is wrong. What
/// bridges them is <see cref="InStep{TState, TResult}"/>: a crossing made while guest code is on the stack -
/// which is where a DOM binding does almost all of its work - runs inline and costs nothing extra,
/// and a crossing made between two invocations asks the profile for a turn and runs inside that.
/// </para>
/// <para>
/// <b>A turn is an invocation, and an embedder pays for it.</b> That is the honest price of
/// reaching into a realm from outside its execution, and it is why the fast path is the one that
/// matters: installing a document's members happens inside the realm-created callback, and every
/// property read and listener dispatch afterwards happens inside a step already.
/// </para>
/// </remarks>
internal sealed partial class VmRealm : IJsRealm, IJsModules
{
    private readonly VmSession _session;
    private readonly VmHostBridge _bridge;
    private readonly VmSourceProvider _sources;
    private readonly JsRealmOptions _options;

    private bool _disposed;

    /// <summary>What ended the realm, once something has.</summary>
    private string? _ended;

    /// <summary>Whether a turn is running, which is asked and answered from more than one thread.</summary>
    private bool _turning;

    internal VmRealm(
        VmSession session,
        VmHostBridge bridge,
        VmSourceProvider sources,
        JsRealmOptions options,
        JsCapabilities capabilities,
        string engineName)
    {
        _session = session;
        _bridge = bridge;
        _sources = sources;
        _options = options;
        Capabilities = capabilities;
        EngineName = engineName;
    }

    /// <inheritdoc />
    public JsCapabilities Capabilities { get; }

    /// <inheritdoc />
    public string EngineName { get; }

    /// <inheritdoc />
    /// <remarks>
    /// Taken when the profile handed the realm over. It is one object for the life of the realm, and
    /// asking the realm for it outside a step would cost a turn.
    /// </remarks>
    public JsValue Global
    {
        get
        {
            ThrowIfDisposed();
            ThrowIfInModuleHost();
            return _bridge.Global;
        }
    }

    /// <inheritdoc />
    /// <remarks>
    /// One turn of the profile's, with the realm's step open for all of it, so that every crossing in it is
    /// the in-step case of <see cref="InStep{TState, TResult}"/>.
    /// </remarks>
    public void RunTurn(Action body)
    {
        ArgumentNullException.ThrowIfNull(body);

        InStep(body, static (_, body) => body());
    }

    /// <inheritdoc />
    public bool IsEntered
    {
        get
        {
            ThrowIfDisposed();
            return Host.IsCurrent;
        }
    }

    /// <summary>The VM realm, which is only meaningful inside a step.</summary>
    private JsHostRealm Host =>
        _bridge.Realm ?? throw new JsEngineException(
            "the Broiler.VM instance never handed its realm to this provider, which means the "
                + "composition did not register the host-surface capability");

    /// <summary>
    /// Runs one crossing where the VM realm is willing to be touched, and answers what it produced.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The in-step case is checked first and is not an optimisation.</b> Asking for a turn while
    /// a step is already open would be asking the instance to run an invocation while it is
    /// executing, which its own lifecycle refuses - so the fast path is also the only correct path
    /// for a crossing made from inside a host callback.
    /// </para>
    /// <para>
    /// <b>It allocates nothing in a step, and its shape is what keeps that true.</b> A DOM binding
    /// comes through here for every property it reads, so a caller on that path passes what its
    /// operation needs as <paramref name="state"/> and a static lambda, which the compiler caches.
    /// The turn is a method of its own because the closure it needs would otherwise be allocated on
    /// entry here, whichever way the test went.
    /// </para>
    /// </remarks>
    internal TResult InStep<TState, TResult>(TState state, Func<JsHostRealm, TState, TResult> body)
    {
        ThrowIfDisposed();
        ThrowIfInModuleHost();

        var host = Host;

        return host.IsCurrent ? Translate(host, state, body) : InTurn(state, body);
    }

    /// <summary>The same for an operation that produces nothing.</summary>
    internal void InStep<TState>(TState state, Action<JsHostRealm, TState> body) =>
        InStep((state, body), static (realm, crossing) =>
        {
            crossing.body(realm, crossing.state);
            return true;
        });

    /// <summary>The same for an operation off the paths that must not allocate, which may capture.</summary>
    internal T InStep<T>(Func<JsHostRealm, T> body) => InStep(body, static (realm, body) => body(realm));

    /// <inheritdoc cref="InStep{T}(Func{JsHostRealm, T})"/>
    internal void InStep(Action<JsHostRealm> body) => InStep(body, static (realm, body) => body(realm));

    /// <summary>Runs one crossing in a turn of its own, for a caller outside the realm's execution.</summary>
    /// <remarks>
    /// <b>An exception raised inside a turn is captured and rethrown here, with its stack.</b> A
    /// turn is an invocation, so an exception escaping it would be flattened into an outcome and a
    /// reason, and a page's own <c>TypeError</c> would reach the bridge as "the invocation faulted".
    /// Capturing it on the way out keeps a guest throw a guest throw.
    /// <para>
    /// <b>A turn that spends its allowance ends the realm</b> (<see cref="VmAllowances"/>). What was raised
    /// under it then says only that it was cut off, so the outcome is asked first, and the cause is kept: the
    /// VM answers any later turn that the instance is over, and not why.
    /// </para>
    /// </remarks>
    private TResult InTurn<TState, TResult>(TState state, Func<JsHostRealm, TState, TResult> body)
    {
        // The bridge holds one crossing. A second thread would put its own in the place of the one about to run,
        // and that one's caller would be handed nothing as if it were the answer.
        if (Interlocked.Exchange(ref _turning, true))
            throw new InvalidOperationException("The realm is in use on another thread. It is one thread's at a time.");

        try
        {
            return Turn(state, body);
        }
        finally
        {
            Volatile.Write(ref _turning, false);
        }
    }

    private TResult Turn<TState, TResult>(TState state, Func<JsHostRealm, TState, TResult> body)
    {
        if (_ended is { } cause)
            throw Ended(cause, null);

        var result = default(TResult);
        ExceptionDispatchInfo? failure = null;

        _bridge.Raised = null;
        _bridge.Pending = asked =>
        {
            try
            {
                result = Translate(asked, state, body);
            }
            catch (Exception raised)
            {
                failure = ExceptionDispatchInfo.Capture(raised);
            }
        };

        var request = new VmInvocationRequest(new VmUtf8Text(TurnEntryPoint));
        var outcome = _session.Instance.Invoke(in request, CancellationToken.None);

        if (outcome.Outcome is not VmOutcome.Normal)
        {
            var answer = $"the Broiler.VM instance answered {outcome.Outcome}/{outcome.Reason} for a host turn";

            // An instance that has not faulted goes on: this was the end of the turn and not of the realm.
            if (_session.Instance.State is not VmInstanceState.Faulted)
            {
                if (_bridge.Raised is { } raised)
                    throw new JsEngineException($"The host raised an error where the engine cannot go on without its answer: {raised.Message}", raised);

                // What an entry may spend is counted and named (below). This is a bound inside one operation.
                throw new JsEngineException(
                    outcome.Reason is VmReason.AllowanceExhausted
                        ? "The task was ended because one operation in it met a limit of the Broiler.VM profile, as a regular expression does that has too much to remember. The realm goes on."
                        : answer,
                    failure?.SourceException);
            }

            _ended = outcome.Outcome is VmOutcome.ResourceExhaustion
                ? VmAllowances.Spent(outcome.Diagnostics, _session.InstructionsPerEntry)
                : answer;

            throw Ended(_ended, failure?.SourceException);
        }

        failure?.Throw();
        return result!;
    }

    private static JsEngineException Ended(string cause, Exception? cut) =>
        new($"The realm has ended: {cause}.", cut) { RealmEnded = true };

    /// <summary>The profile's name for a turn, in the encoding a request carries.</summary>
    private static readonly byte[] TurnEntryPoint =
        System.Text.Encoding.UTF8.GetBytes(JavaScriptProfile.TurnEntryPoint);

    /// <summary>
    /// Runs a crossing and turns the VM's three failure shapes into JSEAL's two.
    /// </summary>
    /// <remarks>
    /// <b>A guest throw and a host mistake are different exceptions on both sides, and the mapping
    /// keeps them apart.</b> The VM raises a throw-carrying exception for what the page threw and a
    /// surface exception for what the embedder did wrong; JSEAL has
    /// <see cref="JsEngineException"/> for the first and expects the second to be a defect. The
    /// termination is the one that must not be softened: it means the operation ended underneath
    /// this call, and turning it into an ordinary engine exception would let a <c>catch</c> in the
    /// bridge continue past a spent allowance.
    /// </remarks>
    private static TResult Translate<TState, TResult>(
        JsHostRealm realm, TState state, Func<JsHostRealm, TState, TResult> body)
        where TState : allows ref struct
    {
        try
        {
            return body(realm, state);
        }
        catch (JsHostThrowException thrown)
        {
            throw new JsEngineException(VmThrow.TextOf(thrown), VmMarshal.Wrap(thrown.Thrown), thrown);
        }
        catch (JsHostSurfaceException refusal)
        {
            throw new JsEngineException(
                "the Broiler.VM host surface refused this crossing: " + refusal.Message, refusal);
        }
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, typeof(VmRealm));

    /// <summary>
    /// Raises the capability refusal a host that did not branch on <see cref="Capabilities"/> gets.
    /// </summary>
    private JsCapabilityUnavailableException Lacking(JsCapabilities missing) =>
        new(EngineName, missing);

    /// <inheritdoc />
    /// <remarks>
    /// <b>Disposal drops queued jobs rather than running them</b>, which is what the contract asks
    /// and what the VM does anyway on its own terminal unwind: a job is guest code, and running
    /// guest code while tearing a realm down is the one thing an unwind must not do.
    /// </remarks>
    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;

        // The module map first: its loads are cancelled and its waiters released while the
        // instance still exists, and nothing it does afterwards reaches the realm.
        _moduleMap?.DisposeWithRealm();

        _session.Dispose();
    }
}

