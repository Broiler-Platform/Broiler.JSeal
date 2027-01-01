using System.Diagnostics.CodeAnalysis;

using Broiler.VM.Profile.JavaScript;
using Broiler.VM.Profile.JavaScript.Compiler;
using Broiler.VM.Profile.JavaScript.Format;

namespace Broiler.JSeal.Vm;

/// <summary>
/// The I11 module map over Broiler.VM: host resolution and loading in JSEAL, and linking, identity
/// and evaluation in the VM's own module graph (VM JSD-0024 section 15).
/// </summary>
/// <remarks>
/// <para>
/// <b>What the map does and what the VM does.</b> The map asks the host to resolve every specifier
/// and to load every key once, checks each text under the module goal as it arrives (so a parse
/// error is a load failure that loads nothing further), and records each module's resolutions. When
/// a graph's sources are all present it compiles them, under the module goal, into one artifact whose
/// root is the requested module, and asks the realm to link it with <c>JsHostRealm.LoadModule</c>.
/// The realm's source provider answers that one module request with that artifact, and the profile's
/// resolver question is answered from the same recorded resolutions. Linking, the realm-wide module
/// registry, namespaces, live bindings, cycles, top-level <c>await</c> and cached evaluation errors
/// are the VM's; nothing here links or evaluates a module.
/// </para>
/// <para>
/// <b>The realm is given a graph once.</b> It keeps every program it is given for as long as it lives, and it
/// adopts a module it already holds by its key, whatever else the program says. So the program of a whole
/// graph is made to link it, and whatever asks for one of its modules afterwards, another <c>import()</c>
/// or a handle the host's <see cref="IJsModule"/> needs, brings a program with nothing in it but the key
/// (<see cref="Naming"/>). Giving it the graph each time cost a page a copy of everything under a dialog for
/// every click that imported it. A new root that shares modules with another graph still brings its own copy
/// of them, because the compiler links names against their text.
/// </para>
/// <para>
/// <b>Compilation is the host's work, outside the realm's fuel.</b> Checking a text as it arrives and
/// compiling a graph are JSEAL calls into the VM's compiler, not guest execution, so no allowance of
/// the realm is charged for them; what bounds them is <see cref="JsModuleOptions.MaxModules"/> and
/// what the host's <see cref="IJsModuleHost.LoadAsync"/> agrees to supply.
/// </para>
/// <para>
/// <b>How an evaluation goes is read from the realm, and nothing here watches it.</b> The profile answers the
/// specification's <c>[[Status]]</c>, <c>[[EvaluationError]]</c> and <c>[[CycleRoot]]</c> for every module it
/// holds (JSD-0024 section 20.1). <see cref="StatusOf"/> asks it, and so does the end of every drain, which is
/// when the host's promises of the evaluations that have finished settle (<see cref="SettleFinished"/>). A
/// reaction on the realm's own promise would say so too, but not reliably: attaching one reads properties a
/// page can redefine, and a job is left out when whoever asked for the evaluation has gone.
/// </para>
/// <para>
/// <b>Everything here runs on the realm's thread.</b> Host loads complete wherever the host completes
/// them and are applied only in a task handed to <see cref="IJsModuleHost.QueueRealmTask"/>, even when
/// the host's value task has already completed.
/// </para>
/// </remarks>
internal sealed class VmModuleMap : IJsModuleMap
{
    private readonly VmRealm _realm;
    private readonly IJsModuleHost _host;
    private readonly JsModuleOptions _options;
    private readonly CancellationTokenSource _cancel = new();

    private readonly Dictionary<string, ModuleSource> _sources = new(StringComparer.Ordinal);
    private readonly HashSet<string> _fetching = new(StringComparer.Ordinal);
    private readonly Dictionary<string, VmModule> _modules = new(StringComparer.Ordinal);
    private readonly List<GraphLoad> _graphs = [];
    private readonly HashSet<JsHostModuleRequest> _imports = [];
    private readonly Dictionary<(JsModuleReferrer Referrer, string Specifier), JsModuleResolution> _resolutions = [];
    private readonly Dictionary<string, byte[]> _naming = new(StringComparer.Ordinal);

    /// <summary>The modules the host holds a promise of that has not settled.</summary>
    private readonly List<VmModule> _awaited = [];

    private bool _disposed;

    internal VmModuleMap(VmRealm realm, IJsModuleHost host, JsModuleOptions options)
    {
        _realm = realm;
        _host = host;
        _options = options;
    }

    /// <inheritdoc />
    public bool HasPendingLoads => _fetching.Count != 0;

    /// <summary>Whether the map or its realm is gone, so a module answers only its key and label.</summary>
    internal bool IsClosed => _disposed || _realm.IsDisposed;

    /// <inheritdoc />
    public ValueTask<IJsModule> LoadAsync(string specifier, JsModuleReferrer referrer, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(specifier);
        ThrowIfDisposed();
        _realm.ThrowIfInModuleHost();

        var resolution = Resolve(new JsModuleRequest(referrer, specifier, null, JsModuleRequestKind.HostRoot), out var threw);

        if (!resolution.IsResolved)
            return ValueTask.FromException<IJsModule>(ResolveFailure(specifier, referrer, resolution, threw));

        var graph = new GraphLoad(resolution.Key.Value, specifier, referrer, request: null);
        Start(graph);

        // The token ends this wait and not the load, and holds nothing of the map once either is over.
        var completion = graph.Completion.Task;
        return new ValueTask<IJsModule>(cancellationToken.CanBeCanceled ? completion.WaitAsync(cancellationToken) : completion);
    }

    /// <inheritdoc />
    public bool TryGetModule(JsModuleKey key, [NotNullWhen(true)] out IJsModule? module)
    {
        ThrowIfDisposed();
        _realm.ThrowIfInModuleHost();

        if (key.Value is not null && _modules.TryGetValue(key.Value, out var found))
        {
            module = found;
            return true;
        }

        module = null;
        return false;
    }

    /// <inheritdoc />
    /// <remarks>
    /// <para>
    /// The map answers for what it still has in hand: a guest <c>import()</c> it has not handed to the
    /// realm, for whatever reason, and an evaluation promise it gave the host that has not settled, reject
    /// with a <c>TypeError</c>. An import it has handed over is the realm's, and settles as its module's
    /// evaluation does.
    /// </para>
    /// <para>
    /// The map is off the realm before any of that, so a later <c>import()</c> is refused as a module nobody
    /// can find, and a load the host completes late is ignored.
    /// </para>
    /// </remarks>
    public void Dispose()
    {
        _realm.ThrowIfInModuleHost();

        if (_disposed)
            return;

        var imports = _imports.ToArray();
        var evaluations = _awaited.ToArray();

        Detach();

        if (imports.Length != 0 || evaluations.Length != 0)
        {
            try
            {
                _realm.InStep(realm =>
                {
                    foreach (var request in imports)
                        realm.FailModuleRequest(request, JsHostErrorKind.TypeError, "the module map was disposed before the import was loaded");

                    foreach (var module in evaluations)
                    {
                        var error = realm.Error(
                            JsHostErrorKind.TypeError, $"the module map was disposed before '{module.SourceLabel}' finished evaluating");
                        realm.RejectPromise(module.Answer!, error.Thrown);
                    }
                });
            }
            catch (JsEngineException)
            {
                // The realm's instance has ended, so nothing in it will ever settle or be waited for.
            }
        }

        _cancel.Cancel();
    }

    /// <summary>The same when the realm itself is going: nothing in it settles, because no job will run.</summary>
    internal void DisposeWithRealm()
    {
        if (_disposed)
            return;

        Detach();
        _cancel.Cancel();
    }

    /// <summary>Takes the map off the realm and releases what waits for it on the host's side.</summary>
    private void Detach()
    {
        _disposed = true;

        _realm.Sources.Modules = null;
        _realm.Bridge.Loader = null;

        // Only a host's load has a waiter; a fault nobody observes would be reported as one.
        foreach (var graph in _graphs)
        {
            if (graph.Request is null)
                graph.Completion.TrySetException(new ObjectDisposedException(nameof(IJsModuleMap)));
        }

        _graphs.Clear();
        _awaited.Clear();
        _imports.Clear();
        _fetching.Clear();
    }

    // ── guest import() (I12) ───────────────────────────────────────────────────────────────────

    /// <summary>
    /// Takes a guest <c>import()</c> the profile offered, inside the guest's step: resolves it now,
    /// loads its graph through the host, and completes or fails it later from a realm task.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>The referrer is what the calling code was compiled with.</b> A module's code carries its
    /// key; a host or classic script's carries its label, tagged by the source provider
    /// (<see cref="VmSourceProvider.ScriptReferrer"/>) so that it cannot be read as a module key, and
    /// is sent to the host as <see cref="JsModuleReferrer.Script"/> with that label.
    /// </para>
    /// <para>
    /// <b>Refusals stay the profile's.</b> When the map is closed, when the options forbid dynamic
    /// import, or when a script is calling and the options forbid imports from scripts, the import is
    /// answered <see cref="JsHostModuleLoad.Now"/>: the provider holds no permit for it, so it
    /// rejects with the realm's own <c>TypeError</c>. So is an import whose code carries neither,
    /// which is code the profile can attach to no script and no module at all: rather than hand the
    /// host a referrer that is not the caller's, the map leaves the import to the profile. Eval code
    /// and a function the <c>Function</c> constructor made are not such code: the profile compiles
    /// them with the referrer <c>GetActiveScriptOrModule</c> gives them, so they arrive here with the
    /// calling module's key or the calling script's label.
    /// Guest-evaluation permission is not consulted; module loading is not <c>eval</c>.
    /// </para>
    /// </remarks>
    internal JsHostModuleLoad OfferImport(JsHostModuleRequest request)
    {
        if (IsClosed || !_options.AllowDynamicImport)
            return JsHostModuleLoad.Now;

        // A module of this map is calling - linked already, or still being linked by the graph
        // whose evaluation reached this import - or a script is, or code with no referrer is.
        JsModuleReferrer referrer;

        if (_sources.ContainsKey(request.Referrer))
            referrer = JsModuleReferrer.Module(new JsModuleKey(request.Referrer));
        else if (VmSourceProvider.TryReadScriptReferrer(request.Referrer, out var label) && _options.AllowImportFromScripts)
            referrer = JsModuleReferrer.Script(label);
        else
            return JsHostModuleLoad.Now;

        _imports.Add(request);

        var cleanSpecifier = JsFormat.SplitTypedSpecifier(request.Specifier, out var type);
        if (type.Length > 0)
        {
            var failure = new JsModuleException(
                $"'{cleanSpecifier}' from {referrer} carries an import attribute: {JsModuleFailure.UnsupportedAttributes}.",
                JsModulePhase.Resolve, cleanSpecifier, referrer);
            QueueRealmTask(() => FailImport(request, JsHostErrorKind.TypeError, failure.Message));
            return JsHostModuleLoad.Deferred;
        }

        var resolution = Resolve(new JsModuleRequest(referrer, cleanSpecifier, null, JsModuleRequestKind.Dynamic), out var threw);

        if (!resolution.IsResolved)
        {
            var failure = ResolveFailure(cleanSpecifier, referrer, resolution, threw);
            QueueRealmTask(() => FailImport(request, JsHostErrorKind.TypeError, failure.Message));
            return JsHostModuleLoad.Deferred;
        }

        Start(new GraphLoad(resolution.Key.Value, cleanSpecifier, referrer, request));
        return JsHostModuleLoad.Deferred;
    }

    private void FailImport(JsHostModuleRequest request, JsHostErrorKind kind, string message)
    {
        if (_imports.Remove(request))
            _realm.InStep(realm => realm.FailModuleRequest(request, kind, message));
    }

    // ── loading ────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Registers a graph and starts the loads it needs. It never links inline: a graph whose sources
    /// are all present already is linked from a realm task, so every load completes in one.
    /// </summary>
    private void Start(GraphLoad graph)
    {
        _graphs.Add(graph);

        if (Advance(graph, link: false))
            QueueRealmTask(Pump);
    }

    /// <summary>Advances every graph after a load was applied.</summary>
    /// <remarks>Linking an import runs its modules, and what they call may dispose the map or the realm.</remarks>
    private void Pump()
    {
        foreach (var graph in _graphs.ToArray())
        {
            if (IsClosed)
                return;

            Advance(graph, link: true);
        }
    }

    /// <summary>
    /// Walks one graph over the sources present: starts the loads it lacks, resolves each module's
    /// requests once, and fails it at the first failure. Answers whether it is ready to link, and
    /// links it when <paramref name="link"/> allows.
    /// </summary>
    private bool Advance(GraphLoad graph, bool link)
    {
        graph.Edges.Clear();
        graph.Edges[graph.RootKey] = (graph.Specifier, graph.Referrer);
        graph.Awaiting.Clear();

        var order = new List<string>();
        var queue = new Queue<string>();
        queue.Enqueue(graph.RootKey);
        var seen = new HashSet<string>(StringComparer.Ordinal) { graph.RootKey };

        while (queue.Count != 0)
        {
            var key = queue.Dequeue();

            if (!_sources.TryGetValue(key, out var source))
            {
                graph.Awaiting.Add(key);

                if (!_fetching.Contains(key) && !Fetch(graph, key))
                    return false;

                continue;
            }

            if (source.Failure is { } parse)
            {
                Fail(graph, parse(graph.Edges[key]));
                return false;
            }

            order.Add(key);

            foreach (var specifier in source.Specifiers)
            {
                if (!source.Resolutions.TryGetValue(specifier, out var target))
                {
                    var referrer = JsModuleReferrer.Module(new JsModuleKey(key));
                    var resolution = Resolve(new JsModuleRequest(referrer, specifier, null, JsModuleRequestKind.Static), out var threw);

                    if (!resolution.IsResolved)
                    {
                        Fail(graph, ResolveFailure(specifier, referrer, resolution, threw));
                        return false;
                    }

                    target = source.Resolutions[specifier] = resolution.Key.Value;
                }

                if (seen.Add(target))
                {
                    graph.Edges[target] = (specifier, JsModuleReferrer.Module(new JsModuleKey(key)));
                    queue.Enqueue(target);
                }
            }
        }

        if (graph.Awaiting.Count != 0)
            return false;

        if (link)
            Link(graph, order);

        return true;
    }

    /// <summary>Starts the host's load of <paramref name="key"/>; false when the map is full.</summary>
    private bool Fetch(GraphLoad graph, string key)
    {
        if (_sources.Count + _fetching.Count >= _options.MaxModules)
        {
            var (specifier, referrer) = graph.Edges[key];
            Fail(graph, new JsModuleException(
                $"The module map holds its maximum of {_options.MaxModules} modules, so '{key}' cannot be loaded.",
                JsModulePhase.Load, specifier, referrer, new JsModuleKey(key)));
            return false;
        }

        _fetching.Add(key);

        Task<JsModuleSource> loading;

        try
        {
            using (_realm.EnterModuleHost())
                loading = _host.LoadAsync(new JsModuleKey(key), _cancel.Token).AsTask();
        }
        catch (Exception thrown)
        {
            loading = Task.FromException<JsModuleSource>(thrown);
        }

        // APPLIED IN A REALM TASK EVEN WHEN ALREADY COMPLETE: the host's loop decides when a load
        // reaches the realm, never the thread that finished it.
        loading.ContinueWith(
            finished => QueueRealmTask(() => Apply(key, finished)),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        return true;
    }

    /// <summary>Applies one finished host load, then advances every graph.</summary>
    private void Apply(string key, Task<JsModuleSource> finished)
    {
        if (IsClosed || !_fetching.Remove(key))
            return;

        string? failure = null;

        if (!finished.IsCompletedSuccessfully)
            failure = finished.Exception?.InnerException?.Message ?? "the host's load was cancelled";
        else if (finished.Result.IsFailed)
            failure = $"{finished.Result.Failure}: {finished.Result.Message}";
        else if (finished.Result.Text is null)
            failure = "the host answered neither a source nor a failure";

        if (failure is not null)
        {
            // NOT CACHED: every graph waiting for this key fails, and a later load asks the host again.
            foreach (var graph in _graphs.ToArray())
            {
                if (!graph.Awaiting.Contains(key))
                    continue;

                var (specifier, referrer) = graph.Edges[key];
                Fail(graph, new JsModuleException(
                    $"The host could not load '{key}' (requested as '{specifier}' by {referrer}): {failure}",
                    JsModulePhase.Load, specifier, referrer, new JsModuleKey(key),
                    innerException: finished.Exception?.InnerException));
            }
        }
        else
        {
            _sources[key] = Check(key, finished.Result);
        }

        Pump();
    }

    /// <summary>
    /// Reads a source's static requests and checks it under the module goal, alone, before any of its
    /// dependencies is resolved or loaded.
    /// </summary>
    /// <remarks>
    /// <b>An import attribute is a resolution failure of the request that carries it.</b> The VM's
    /// request list does not carry attributes and its front end declines every one as
    /// <c>UnsupportedImportAttribute</c>, positioned at the declaration. The specifier named there is
    /// the first string literal of that declaration that is one of the module's requests; a
    /// declaration where that reading is not certain (an escaped literal, no match) stays the
    /// module's parse failure.
    /// </remarks>
    private ModuleSource Check(string key, JsModuleSource loaded)
    {
        var text = loaded.Text!;
        var label = loaded.Label ?? key;
        var requests = JsCompiler.Requests(text, VmSourceProvider.Module);
        var diagnostic = requests.Succeeded ? null : requests.Diagnostics.FirstOrDefault();

        string? attributed = null;
        var cleanSpecifiers = new List<string>(requests.Specifiers.Count);
        if (requests.Succeeded)
        {
            foreach (var raw in requests.Specifiers)
            {
                var clean = JsFormat.SplitTypedSpecifier(raw, out var type);
                if (attributed is null && (type.Length > 0 || raw.Contains('\0')))
                    attributed = clean;

                cleanSpecifiers.Add(clean);
            }
        }

        if (diagnostic is null && attributed is null)
        {
            var alone = JsCompiler.Compile([], [new JsModuleUnit(key, text, VmSourceProvider.Module, [])], new JsCompileRequest());

            if (!alone.Succeeded)
                diagnostic = alone.Diagnostics.FirstOrDefault();
        }

        var source = new ModuleSource(key, text, label, cleanSpecifiers);

        if (attributed is not null)
        {
            source.Failure = _ => new JsModuleException(
                $"'{attributed}' in '{label}' carries an import attribute: {JsModuleFailure.UnsupportedAttributes}.",
                JsModulePhase.Resolve, attributed, JsModuleReferrer.Module(new JsModuleKey(key)));
        }
        else if (!requests.Succeeded || diagnostic is not null)
        {
            if (diagnostic is { Code: SliceSourceDiagnosticCode.UnsupportedImportAttribute } &&
                AttributedSpecifier(text, diagnostic, source.Specifiers) is { } diagAttributed)
            {
                source.Failure = _ => new JsModuleException(
                    $"'{diagAttributed}' in '{label}' carries an import attribute: {JsModuleFailure.UnsupportedAttributes}. {diagnostic.Message}",
                    JsModulePhase.Resolve, diagAttributed, JsModuleReferrer.Module(new JsModuleKey(key)));
            }
            else
            {
                source.Failure = edge => ParseFailure(key, label, diagnostic, edge);
            }
        }

        return source;
    }

    private JsModuleException ParseFailure(string key, string label, SliceSourceDiagnostic? diagnostic, (string Specifier, JsModuleReferrer Referrer) edge)
    {
        var detail = diagnostic?.ToString() ?? "the module goal refused it";
        var message = $"'{label}' is not a module this profile admits: {detail}";
        var thrown = _realm.InStep(realm => VmMarshal.Wrap(realm.Error(JsHostErrorKind.SyntaxError, message).Thrown));
        var syntax = new JsEngineException(message, thrown)
        {
            SourceLabel = label,
            SourceLine = diagnostic?.Line,
            SourceColumn = diagnostic?.Column,
        };

        return new JsModuleException(message, JsModulePhase.Parse, edge.Specifier, edge.Referrer, new JsModuleKey(key), label, thrown, syntax);
    }

    /// <summary>The first request-valued string literal at or after the diagnostic's position.</summary>
    private static string? AttributedSpecifier(string text, SliceSourceDiagnostic diagnostic, IReadOnlyList<string> specifiers)
    {
        var offset = 0;

        for (var line = 1; line < diagnostic.Line && offset < text.Length; offset++)
        {
            var c = text[offset];

            if (c is '\n' or '\u2028' or '\u2029' || (c == '\r' && (offset + 1 >= text.Length || text[offset + 1] != '\n')))
                line++;
        }

        offset = Math.Min(text.Length, offset + Math.Max(0, diagnostic.Column - 1));

        for (var literals = 0; literals < 3 && offset < text.Length; offset++)
        {
            var quote = text[offset];

            if (quote is not ('\'' or '"'))
            {
                if (quote == ';')
                    return null;

                continue;
            }

            var end = text.IndexOf(quote, offset + 1);

            if (end < 0)
                return null;

            var literal = text[(offset + 1)..end];

            if (literal.Contains('\\'))
                return null;

            if (specifiers.Contains(literal))
                return literal;

            literals++;
            offset = end;
        }

        return null;
    }

    // ── linking ────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// Links a graph whose sources are all present: one artifact rooted at the requested module, whose
    /// link covers every module of it.
    /// </summary>
    private void Link(GraphLoad graph, List<string> order)
    {
        _graphs.Remove(graph);

        if (graph.Request is { } request)
        {
            LinkImport(graph, request, order);
            return;
        }

        try
        {
            graph.Completion.TrySetResult(_realm.InStep(realm => EnsureLinked(realm, graph.RootKey, order)));
        }
        catch (JsEngineException failure)
        {
            var label = _sources[graph.RootKey].Label;
            graph.Completion.TrySetException(new JsModuleException(
                $"The graph rooted at '{graph.RootKey}' does not link: {failure.Message}",
                JsModulePhase.Link, graph.Specifier, graph.Referrer, new JsModuleKey(graph.RootKey), label, failure.Thrown, failure));
        }
    }

    /// <summary>
    /// Completes a deferred guest <c>import()</c>: links its graph, unless the realm holds it already, and has
    /// the profile make the request the import made, which it answers with the module's name. The profile
    /// evaluates the graph from a job, in the context the import was made in, and settles the import when that
    /// is over. A graph that does not link rejects the import with a <c>SyntaxError</c>.
    /// </summary>
    private void LinkImport(GraphLoad graph, JsHostModuleRequest request, List<string> order)
    {
        _realm.InStep(realm =>
        {
            try
            {
                EnsureLinked(realm, graph.RootKey, order);
            }
            catch (JsEngineException failure)
            {
                FailImport(request, JsHostErrorKind.SyntaxError, failure.Message);
                return;
            }

            _imports.Remove(request);

            using (_realm.Sources.EnterModule(request.Referrer, request.Specifier, Naming(graph.RootKey)))
                realm.CompleteModuleRequest(request);
        });
    }

    /// <summary>Has the realm link the graph under <paramref name="rootKey"/>, once, and answers its root.</summary>
    /// <param name="realm">The realm, in a step.</param>
    /// <param name="rootKey">The module the graph is rooted at.</param>
    /// <param name="order">Every module of the graph.</param>
    private VmModule EnsureLinked(JsHostRealm realm, string rootKey, List<string> order)
    {
        if (!_modules.TryGetValue(rootKey, out var root))
        {
            var handle = LoadRoot(realm, rootKey, Compile(rootKey));

            foreach (var key in order)
                _modules.TryAdd(key, new VmModule(this, key, _sources[key].Label));

            root = _modules[rootKey];
            root.Handle = handle;
        }

        return root;
    }

    /// <summary>The profile's handle for a linked module, asked for when something first needs it.</summary>
    private JsHostModule HandleOf(JsHostRealm realm, VmModule module) =>
        module.Handle ??= LoadRoot(realm, module.Key.Value, Naming(module.Key.Value));

    /// <summary>
    /// Links the graph <paramref name="artifact"/> holds, or adopts the instances the realm already has
    /// of it, and answers the handle of its root <paramref name="key"/>.
    /// </summary>
    private JsHostModule LoadRoot(JsHostRealm realm, string key, byte[] artifact)
    {
        try
        {
            using (_realm.Sources.EnterModule(referrer: string.Empty, specifier: key, artifact))
                return realm.LoadModule(key);
        }
        catch (JsHostThrowException thrown)
        {
            throw new JsEngineException(VmThrow.TextOf(thrown), VmMarshal.Wrap(thrown.Thrown), thrown)
            {
                SourceLabel = _sources[key].Label,
            };
        }
    }

    /// <summary>
    /// A program that names a module the realm holds and says nothing else about it. The realm adopts a module by
    /// its key, so this asks for one it has as well as its whole graph would, and leaves nothing to speak of.
    /// </summary>
    private byte[] Naming(string key)
    {
        if (!_naming.TryGetValue(key, out var program))
            _naming[key] = program = Compile(key, [new JsModuleUnit(key, string.Empty, VmSourceProvider.Module, [])]);

        return program;
    }

    /// <summary>The program of the graph rooted at <paramref name="rootKey"/>: every reachable module, root first.</summary>
    private byte[] Compile(string rootKey)
    {
        var units = new List<JsModuleUnit>();
        var queue = new Queue<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { rootKey };
        queue.Enqueue(rootKey);

        while (queue.Count != 0)
        {
            var source = _sources[queue.Dequeue()];
            var resolutions = new List<JsResolvedRequest>();

            foreach (var specifier in source.Specifiers)
            {
                var target = source.Resolutions[specifier];
                resolutions.Add(new JsResolvedRequest(specifier, target));

                if (seen.Add(target))
                    queue.Enqueue(target);
            }

            units.Add(new JsModuleUnit(source.Key, source.Text, VmSourceProvider.Module, resolutions));
        }

        return Compile(rootKey, units);
    }

    private byte[] Compile(string rootKey, List<JsModuleUnit> units)
    {
        var compiled = JsCompiler.Compile([], units, new JsCompileRequest());

        if (!compiled.Succeeded || compiled.Artifact is null)
        {
            throw new JsEngineException(
                $"the graph rooted at '{rootKey}' did not compile: {compiled.Diagnostics.FirstOrDefault()}");
        }

        return _realm.Sources.Form.TryPut(compiled.Artifact, out var program, out var refusal)
            ? program
            : throw new JsEngineException($"the graph rooted at '{rootKey}' cannot be put into the form the realm runs: {refusal}");
    }

    /// <summary>The profile's resolver question, answered from the resolutions the host gave.</summary>
    internal bool Confirms(string referrer, string specifier, string key) =>
        !IsClosed &&
        _sources.TryGetValue(referrer, out var source) &&
        source.Resolutions.TryGetValue(specifier, out var resolved) &&
        string.Equals(resolved, key, StringComparison.Ordinal);

    // ── evaluation ─────────────────────────────────────────────────────────────────────────────

    /// <summary>Starts a module's evaluation, or joins it, and answers the host's promise of it.</summary>
    /// <remarks>
    /// <para>
    /// The promise is the map's own, so that disposing the map can reject it: the realm's settles only when the
    /// module does, and nothing outside the module can make it. It exists before anything runs, because the
    /// module's own code may be what has the host dispose the map.
    /// </para>
    /// <para>
    /// A module that has finished, as part of another one's graph for instance, has nothing left to wait for, so
    /// its promise is settled when it is handed out and its status stays as it was. One that is under way
    /// already needs no asking for.
    /// </para>
    /// <para>
    /// The realm begins at once, unless a module's code is what asks: then it begins from a job, which is
    /// whoever's is speaking and is left out with them like any other (<see cref="IJsJobContexts.Run"/>).
    /// </para>
    /// </remarks>
    internal JsValue Evaluate(VmModule module) =>
        _realm.InStep(realm =>
        {
            if (module.Answer is null)
            {
                module.Answer = realm.NewPromiseCapability();

                if (!TrySettle(realm, module, out var status))
                {
                    _awaited.Add(module);

                    if (status is JsModuleStatus.Linked)
                        realm.EvaluateModule(HandleOf(realm, module));
                }
            }

            return VmMarshal.Wrap(module.Answer.Promise);
        });

    /// <summary>
    /// Settles the host's promise of every evaluation that has finished, and answers whether there was one. This
    /// is part of draining the job queue, and is asked for when a drain has run its jobs.
    /// </summary>
    internal bool SettleFinished(JsHostRealm realm) =>
        _awaited.Count != 0 && _awaited.RemoveAll(module => TrySettle(realm, module, out _)) != 0;

    /// <summary>Whether <see cref="SettleFinished"/> would find something to do.</summary>
    internal bool HasFinished(JsHostRealm realm) =>
        _awaited.Exists(module => IsFinal(Classify(realm, module.Key.Value, out _)));

    /// <summary>
    /// Settles the host's promise of one evaluation if the realm says that it has finished. That runs no guest
    /// code: what has reacted to the promise is queued.
    /// </summary>
    private static bool TrySettle(JsHostRealm realm, VmModule module, out JsModuleStatus status)
    {
        status = Classify(realm, module.Key.Value, out var error);

        if (!IsFinal(status))
            return false;

        if (status is JsModuleStatus.Errored)
            realm.RejectPromise(module.Answer!, error);
        else
            realm.ResolvePromise(module.Answer!, JsHostValue.Undefined);

        return true;
    }

    private static bool IsFinal(JsModuleStatus status) => status is JsModuleStatus.Evaluated or JsModuleStatus.Errored;

    /// <summary>A module's namespace object, the identical one on every call.</summary>
    internal JsValue NamespaceOf(VmModule module)
    {
        // A known handle answers without entering the realm, and is refused where entering it would be.
        _realm.ThrowIfInModuleHost();

        return VmMarshal.Wrap(module.Handle is { } known
            ? known.Namespace
            : _realm.InStep(realm => HandleOf(realm, module).Namespace));
    }

    /// <summary>
    /// A module's state, read from the realm (VM JSD-0024 section 20.1) rather than inferred.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The profile holds the specification's <c>[[Status]]</c>, <c>[[EvaluationError]]</c> (the identical value
    /// every later evaluation rejects with) and <c>[[CycleRoot]]</c> on every module instance and answers them
    /// by key, so nothing here watches evaluation promises or reads a module's text to guess whether it can
    /// await.
    /// </para>
    /// <para>
    /// <b>A module in a cycle is answered for by the root of the cycle</b>, which is what the language does when it
    /// is asked to evaluate one (ModuleEvaluate, step 3): the promise is the root's. By itself a member may say
    /// something else. It is <c>evaluated</c> as soon as its own body ran, whatever the root goes on to do; it
    /// stays <c>evaluating-async</c> for good when the root fails before its turn came; and it may have failed
    /// by itself after the root did, with another error.
    /// </para>
    /// <para>
    /// <b>One rule is the contract's: no module says it has finished before the promise the host holds of it
    /// does.</b> The realm finishes a module in the middle of a step and the promise settles at the end of the
    /// drain, so in between the module is still <see cref="JsModuleStatus.EvaluatingAsync"/>.
    /// </para>
    /// <para>
    /// A key the realm holds no module of is <see cref="JsModuleStatus.Linked"/>: the map asks only
    /// for a module the realm linked, and the specification's <c>unlinked</c> and <c>linking</c> are
    /// never observable (linking runs no guest or host code).
    /// </para>
    /// </remarks>
    internal JsModuleStatus StatusOf(VmModule module) =>
        _realm.InStep(realm =>
        {
            var status = Classify(realm, module.Key.Value, out _);
            return IsFinal(status) && _awaited.Contains(module) ? JsModuleStatus.EvaluatingAsync : status;
        });

    /// <summary>The value a module's evaluation threw, or Missing unless it is errored.</summary>
    internal JsValue ErrorOf(VmModule module) =>
        _realm.InStep(realm =>
            Classify(realm, module.Key.Value, out var error) is JsModuleStatus.Errored && !_awaited.Contains(module)
                ? VmMarshal.Wrap(error)
                : JsValue.Missing);

    /// <summary>What the realm says of one module, in the contract's terms; see <see cref="StatusOf"/>.</summary>
    private static JsModuleStatus Classify(JsHostRealm realm, string key, out JsHostValue error)
    {
        error = JsHostValue.Missing;

        if (!realm.TryGetModuleState(key, out var state))
            return JsModuleStatus.Linked;

        if (state is { Status: JsHostModuleStatus.EvaluatingAsync or JsHostModuleStatus.Evaluated, CycleRoot: { Length: > 0 } root } &&
            !string.Equals(root, key, StringComparison.Ordinal) &&
            realm.TryGetModuleState(root, out var cycle))
        {
            state = cycle;
        }

        switch (state.Status)
        {
            case JsHostModuleStatus.Evaluating:
                return JsModuleStatus.Evaluating;

            case JsHostModuleStatus.EvaluatingAsync:
                return JsModuleStatus.EvaluatingAsync;

            case JsHostModuleStatus.Evaluated when state.HasEvaluationError:
                error = state.EvaluationError;
                return JsModuleStatus.Errored;

            case JsHostModuleStatus.Evaluated:
                return JsModuleStatus.Evaluated;

            default:
                return JsModuleStatus.Linked;
        }
    }

    // ── host calls ─────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// What the host resolves a request to. It is asked once about one specifier from one referrer, however the
    /// request comes, and the answer holds for as long as the map does, as the language has it. A failure is
    /// not kept, so a later request asks again.
    /// </summary>
    private JsModuleResolution Resolve(in JsModuleRequest request, out Exception? threw)
    {
        threw = null;

        if (_resolutions.TryGetValue((request.Referrer, request.Specifier), out var known))
            return known;

        try
        {
            using (_realm.EnterModuleHost())
                known = _host.Resolve(in request);
        }
        catch (Exception exception)
        {
            threw = exception;
            return JsModuleResolution.Failed(JsModuleFailure.Refused, exception.Message);
        }

        if (known.IsResolved)
            _resolutions[(request.Referrer, request.Specifier)] = known;

        return known;
    }

    private static JsModuleException ResolveFailure(string specifier, JsModuleReferrer referrer, JsModuleResolution resolution, Exception? threw) =>
        new(threw is null
                ? $"The host did not resolve '{specifier}' from {referrer}: {resolution.Failure}: {resolution.Message}"
                : $"The host's Resolve threw for '{specifier}' from {referrer}: {threw.Message}",
            JsModulePhase.Resolve, specifier, referrer, innerException: threw);

    private void QueueRealmTask(Action task) =>
        _host.QueueRealmTask(() =>
        {
            if (!IsClosed)
                task();
        });

    /// <summary>
    /// Ends a graph with <paramref name="failure"/>: a host waiter sees the exception, and a deferred
    /// guest <c>import()</c> is rejected from a realm task - a <c>SyntaxError</c> for a module that
    /// did not parse, a <c>TypeError</c> for one nobody could resolve or load, as the profile's own
    /// undeferred import rejects.
    /// </summary>
    private void Fail(GraphLoad graph, JsModuleException failure)
    {
        _graphs.Remove(graph);

        if (graph.Request is not { } request)
        {
            graph.Completion.TrySetException(failure);
            return;
        }

        var kind = failure.Phase is JsModulePhase.Parse ? JsHostErrorKind.SyntaxError : JsHostErrorKind.TypeError;
        QueueRealmTask(() => FailImport(request, kind, failure.Message));
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(IsClosed, typeof(IJsModuleMap));

    /// <summary>One loaded text and what the map learned from it.</summary>
    private sealed class ModuleSource(string key, string text, string label, IReadOnlyList<string> specifiers)
    {
        public string Key { get; } = key;
        public string Text { get; } = text;
        public string Label { get; } = label;
        public IReadOnlyList<string> Specifiers { get; } = specifiers;
        public Dictionary<string, string> Resolutions { get; } = new(StringComparer.Ordinal);

        /// <summary>The failure a graph reaching this module reports, given the edge it reached it by.</summary>
        public Func<(string Specifier, JsModuleReferrer Referrer), JsModuleException>? Failure { get; set; }
    }

    /// <summary>One wait for a graph: a host root load, or a guest import the map deferred.</summary>
    private sealed class GraphLoad(string rootKey, string specifier, JsModuleReferrer referrer, JsHostModuleRequest? request)
    {
        public string RootKey { get; } = rootKey;
        public string Specifier { get; } = specifier;
        public JsModuleReferrer Referrer { get; } = referrer;
        public JsHostModuleRequest? Request { get; } = request;
        public TaskCompletionSource<IJsModule> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Dictionary<string, (string Specifier, JsModuleReferrer Referrer)> Edges { get; } = new(StringComparer.Ordinal);
        public HashSet<string> Awaiting { get; } = new(StringComparer.Ordinal);
    }
}

/// <summary>One linked module record of a <see cref="VmModuleMap"/>.</summary>
internal sealed class VmModule(VmModuleMap map, string key, string label) : IJsModule
{
    /// <inheritdoc />
    public JsModuleKey Key { get; } = new(key);

    /// <inheritdoc />
    public string SourceLabel { get; } = label;

    /// <summary>The profile's handle, once something needed it; see <see cref="VmModuleMap"/>'s remarks.</summary>
    internal JsHostModule? Handle { get; set; }

    /// <summary>The promise <see cref="Evaluate"/> answers, once the host has asked for it.</summary>
    internal JsHostPromiseCapability? Answer { get; set; }

    /// <inheritdoc />
    /// <remarks>Read from the realm; see <see cref="VmModuleMap.StatusOf"/>.</remarks>
    public JsModuleStatus Status
    {
        get
        {
            ThrowIfClosed();
            return map.StatusOf(this);
        }
    }

    /// <inheritdoc />
    public JsValue EvaluationError
    {
        get
        {
            ThrowIfClosed();
            return map.ErrorOf(this);
        }
    }

    /// <inheritdoc />
    public JsValue Evaluate()
    {
        ThrowIfClosed();
        return map.Evaluate(this);
    }

    /// <inheritdoc />
    public JsValue GetNamespace()
    {
        ThrowIfClosed();
        return map.NamespaceOf(this);
    }

    private void ThrowIfClosed() => ObjectDisposedException.ThrowIf(map.IsClosed, typeof(IJsModule));
}
