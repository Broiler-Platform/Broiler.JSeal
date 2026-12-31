namespace Broiler.JSeal.Tests;

/// <summary>
/// I18: structured clone as shared provider cases - cycles, the brands every provider supports,
/// uncloneable values, transfer failure atomicity and source detachment for
/// <see cref="JsCapabilities.StructuredClone"/>, and destination-realm ownership and foreign-engine
/// rejection for <see cref="JsCapabilities.WorkerRealms"/>.
/// </summary>
/// <remarks>
/// The algorithm is each engine's own; these cases state what the contract lets a host rely on, and
/// read results back through the realm's own script so that a brand is judged by the realm's
/// intrinsics rather than by a handle's kind.
/// </remarks>
public partial class JsealConformanceTests
{
    /// <summary>
    /// Clone cases a provider is known to answer wrongly, and why. Such a row must still FAIL, so a
    /// fixed provider cannot keep a stale entry; see <see cref="AssertCloneCase"/>.
    /// </summary>
    private static readonly IReadOnlyDictionary<(string Engine, string Case), string> CloneGaps =
        new Dictionary<(string, string), string>
        {
            [("broiler-js", nameof(EverySharedBrandSurvivesACloneAsTheRealmsOwn))] =
                "the pinned Broiler.JavaScript 0.1.0-preview.3 structured clone rebuilds a RangeError as a plain Error " +
                "(HTML keeps the name of the six native error types); an upstream Broiler.JS clone fix and pin update",
            [("broiler-js", nameof(UncloneableValuesAreRefusedRatherThanCopiedInPart))] =
                "the pinned Broiler.JavaScript 0.1.0-preview.3 structured clone copies a Symbol, and copies a WeakMap, a WeakSet, " +
                "a Proxy and a Promise as plain objects, instead of raising DataCloneError; an upstream Broiler.JS clone fix and pin update",
            [("broiler-js", nameof(ACloneKeepsHolesAccessorValuesWrappersAndArrayProperties))] =
                "the pinned Broiler.JavaScript 0.1.0-preview.3 structured clone compacts an array's holes (shortening it), drops " +
                "accessor properties instead of reading them, drops an array's non-index properties, and copies Boolean, Number " +
                "and String objects as empty plain objects; an upstream Broiler.JS clone fix and pin update",
            [("broiler-js", nameof(ABigIntSurvivesAStructuredClone))] =
                "the pinned Broiler.JavaScript 0.1.0-preview.3 structured clone copies a BigInt object as a plain object " +
                "(no [[BigIntData]] slot, not on BigInt.prototype) where HTML rebuilds a BigInt object; a BigInt primitive survives. " +
                "An upstream Broiler.JS clone fix and pin update",
        };

    /// <summary>Runs a case, or, for a recorded gap, requires the case's own assertions to fail.</summary>
    private static void AssertCloneCase(string engine, string contractCase, Action run)
    {
        if (!CloneGaps.TryGetValue((engine, contractCase), out var gap))
        {
            run();
            return;
        }

        var failure = Record.Exception(run);
        Assert.True(failure is not null, $"'{engine}' / {contractCase} now passes; remove its gap ({gap}).");
        Assert.IsAssignableFrom<Xunit.Sdk.XunitException>(failure);
    }

    [Theory]
    [MemberData(nameof(EnginesDeclaring), JsCapabilities.StructuredClone | JsCapabilities.HostScriptSource)]
    public void ACloneKeepsCyclesAndSharedReferences(string engine)
    {
        using var realm = NewRealm(engine);
        AssertHas(realm, JsCapabilities.StructuredClone | JsCapabilities.HostScriptSource);

        var original = realm.EvaluateHostScript(
            "(function () { var shared = { n: 1 }; var o = { a: shared, b: shared, list: [shared] }; o.self = o; return o; })()",
            "test:clone-cycle");
        realm.DefineValue(realm.Global, "cloneOriginal", original);
        realm.DefineValue(realm.Global, "cloneCopy", realm.Clone(original));

        Assert.Equal(
            "true,true,true,false,false,1",
            Eval(realm,
                "[cloneCopy.self === cloneCopy, cloneCopy.a === cloneCopy.b, cloneCopy.list[0] === cloneCopy.a," +
                " cloneCopy === cloneOriginal, cloneCopy.a === cloneOriginal.a, cloneCopy.a.n].join()",
                "test:clone-cycle-read"));
    }

    [Theory]
    [MemberData(nameof(EnginesDeclaring), JsCapabilities.StructuredClone | JsCapabilities.HostScriptSource)]
    public void EverySharedBrandSurvivesACloneAsTheRealmsOwn(string engine)
    {
        using var realm = NewRealm(engine);
        AssertHas(realm, JsCapabilities.StructuredClone | JsCapabilities.HostScriptSource);

        var original = realm.EvaluateHostScript(
            "(function () {" +
            " var buffer = new ArrayBuffer(4); var bytes = new Uint8Array(buffer); bytes[0] = 9; bytes[3] = 7;" +
            " return { date: new Date(5), re: /a+/gi, map: new Map([[1, 'x']]), set: new Set(['y'])," +
            "  error: new RangeError('range'), buffer: buffer, bytes: bytes, list: [1, 'two', true, null]," +
            "  nested: { deeper: { value: -0 } } };" +
            "})()",
            "test:clone-brands");
        realm.DefineValue(realm.Global, "brandCopy", realm.Clone(original));
        realm.DefineValue(realm.Global, "brandOriginal", original);

        AssertCloneCase(engine, nameof(EverySharedBrandSurvivesACloneAsTheRealmsOwn), () => Assert.Equal(
            "true,5,a+:gi,x,true,RangeError:range:true,9:7:true,1:two:true::null,true",
            Eval(realm,
                "[brandCopy.date instanceof Date, brandCopy.date.getTime()," +
                " brandCopy.re.source + ':' + brandCopy.re.flags," +
                " brandCopy.map instanceof Map ? brandCopy.map.get(1) : 'no map'," +
                " brandCopy.set instanceof Set && brandCopy.set.has('y')," +
                " brandCopy.error.name + ':' + brandCopy.error.message + ':' + (brandCopy.error instanceof RangeError)," +
                " brandCopy.bytes[0] + ':' + brandCopy.bytes[3] + ':' + (brandCopy.bytes.buffer === brandCopy.buffer)," +
                " brandCopy.list.join(':') + ':' + String(brandCopy.list[3])," +
                " Object.is(brandCopy.nested.deeper.value, -0)].join()",
                "test:clone-brands-read")));

        // Copies, not views of the original: every one is a new object of this realm.
        Assert.Equal(
            "false,false,false,true",
            Eval(realm,
                "[brandCopy.buffer === brandOriginal.buffer, brandCopy.map === brandOriginal.map, brandCopy.date === brandOriginal.date," +
                " Object.getPrototypeOf(brandCopy) === Object.prototype].join()",
                "test:clone-brands-identity"));
    }

    [Theory]
    [MemberData(nameof(EnginesDeclaring), JsCapabilities.StructuredClone | JsCapabilities.HostScriptSource)]
    public void ACloneKeepsHolesAccessorValuesWrappersAndArrayProperties(string engine)
    {
        using var realm = NewRealm(engine);
        AssertHas(realm, JsCapabilities.StructuredClone | JsCapabilities.HostScriptSource);

        // StructuredSerializeInternal keeps an array's length and non-index properties, reads an
        // accessor's value through [[Get]], and keeps a primitive wrapper's brand and value.
        var original = realm.EvaluateHostScript(
            "(function () { var list = [1, , 3]; list.extra = 'e';" +
            " return { list: list, get read() { return 'got'; }, flag: new Boolean(false), count: new Number(3), text: new String('s') }; })()",
            "test:clone-shapes");
        realm.DefineValue(realm.Global, "shapeCopy", realm.Clone(original));

        AssertCloneCase(engine, nameof(ACloneKeepsHolesAccessorValuesWrappersAndArrayProperties), () => Assert.Equal(
            "3,false,3,e,got,Boolean:false,Number:3,String:s",
            Eval(realm,
                "[shapeCopy.list.length, 1 in shapeCopy.list, shapeCopy.list[2], shapeCopy.list.extra, shapeCopy.read," +
                " Object.prototype.toString.call(shapeCopy.flag).slice(8, -1) + ':' + shapeCopy.flag.valueOf()," +
                " Object.prototype.toString.call(shapeCopy.count).slice(8, -1) + ':' + shapeCopy.count.valueOf()," +
                " Object.prototype.toString.call(shapeCopy.text).slice(8, -1) + ':' + shapeCopy.text.valueOf()].join()",
                "test:clone-shapes-read")));
    }

    /// <summary>
    /// <see cref="JsValue.Missing"/> is handed to the engine as <c>undefined</c>, as everywhere else,
    /// so it clones as <c>undefined</c> and a transfer-list entry of it is the engine's refusal of a
    /// non-buffer - never a host argument exception.
    /// </summary>
    /// <remarks>
    /// The Broiler.VM profile began refusing its own <c>Missing</c> marker with an
    /// <see cref="ArgumentException"/> (VM-FIX-H); a provider passing the marker through would leak
    /// that exception to the host.
    /// </remarks>
    [Theory]
    [MemberData(nameof(EnginesDeclaring), JsCapabilities.StructuredClone)]
    public void AMissingValueClonesAsUndefinedAndIsNotTransferable(string engine)
    {
        using var realm = NewRealm(engine);
        AssertHas(realm, JsCapabilities.StructuredClone);

        Assert.Equal(JsValueKind.Undefined, realm.Clone(JsValue.Missing).Kind);
        Assert.Equal(JsValueKind.Undefined, realm.Clone(JsValue.Undefined).Kind);
        Assert.Throws<JsEngineException>(() => realm.Clone(JsValue.Number(1d), [JsValue.Missing]));
        Assert.Throws<JsEngineException>(() => realm.Clone(JsValue.Number(1d), [JsValue.Undefined]));
    }

    [Theory]
    [MemberData(nameof(EnginesDeclaring), JsCapabilities.StructuredClone | JsCapabilities.HostScriptSource)]
    public void UncloneableValuesAreRefusedRatherThanCopiedInPart(string engine)
    {
        using var realm = NewRealm(engine);
        AssertHas(realm, JsCapabilities.StructuredClone | JsCapabilities.HostScriptSource);

        var cloned = new List<string>();

        foreach (var source in new[]
        {
            "Symbol('s')",
            "(function () {})",
            "new WeakMap()",
            "new WeakSet()",
            "new Proxy({ a: 1 }, {})",
            "Promise.resolve(1)",
            "({ keep: 1, lose: function () {} })",
            "[1, Symbol('in an array')]",
        })
        {
            var value = realm.EvaluateHostScript(source, "test:clone-refused");
            var refused = Record.Exception(() => realm.Clone(value));
            if (refused is not JsEngineException)
                cloned.Add($"{source} ({refused?.GetType().Name ?? "cloned"})");
        }

        AssertCloneCase(engine, nameof(UncloneableValuesAreRefusedRatherThanCopiedInPart),
            () => Assert.True(cloned.Count == 0, "Not refused: " + string.Join("; ", cloned)));
    }

    [Theory]
    [MemberData(nameof(EnginesDeclaring), JsCapabilities.StructuredClone | JsCapabilities.HostScriptSource)]
    public void AFailedTransferDetachesNothing(string engine)
    {
        using var realm = NewRealm(engine);
        AssertHas(realm, JsCapabilities.StructuredClone | JsCapabilities.HostScriptSource);

        var kept = realm.EvaluateHostScript("(function () { var b = new ArrayBuffer(3); new Uint8Array(b)[1] = 5; return b; })()", "test:transfer-kept");
        var spent = realm.EvaluateHostScript("new ArrayBuffer(2)", "test:transfer-spent");
        realm.Clone(JsValue.Undefined, [spent]);
        Assert.Equal(JsTransferKind.Detached, realm.ClassifyTransferable(spent));

        // An already-detached entry, and an uncloneable value, each fail the whole clone before the
        // good entry is detached.
        var payload = realm.NewObject();
        realm.DefineValue(payload, "kept", kept);
        Assert.Throws<JsEngineException>(() => realm.Clone(payload, [kept, spent]));
        Assert.Equal(JsTransferKind.Transferable, realm.ClassifyTransferable(kept));

        realm.DefineValue(payload, "function", realm.NewMethod("f", static (in _) => JsValue.Undefined));
        Assert.Throws<JsEngineException>(() => realm.Clone(payload, [kept]));
        Assert.Equal(JsTransferKind.Transferable, realm.ClassifyTransferable(kept));

        Assert.True(realm.TryGetArrayBufferBytes(kept, out var bytes));
        Assert.Equal(new byte[] { 0, 5, 0 }, bytes);
    }

    [Theory]
    [MemberData(nameof(EnginesDeclaring), JsCapabilities.WorkerRealms | JsCapabilities.HostScriptSource)]
    public void AnAdoptedValueIsBuiltFromTheAdoptingRealmsIntrinsics(string engine)
    {
        var provider = Provider(engine);
        using var sender = provider.CreateRealm(JsRealmOptions.Default);
        using var receiver = provider.CreateRealm(JsRealmOptions.Default);
        AssertHas(receiver, JsCapabilities.WorkerRealms | JsCapabilities.HostScriptSource);

        var carrier = sender.Detach(sender.EvaluateHostScript("({ list: [1, 2], when: new Date(3), inner: { n: 4 } })", "test:adopt-source"));
        receiver.DefineValue(receiver.Global, "adopted", receiver.Adopt(carrier));

        Assert.Equal(
            "true,true,true,4",
            Eval(receiver,
                "[Object.getPrototypeOf(adopted) === Object.prototype, adopted.list instanceof Array," +
                " adopted.when instanceof Date, adopted.inner.n].join()",
                "test:adopt-read"));
        Assert.True(sender.GetProperty(sender.Global, "adopted").IsUndefined);
    }

    [Theory]
    [MemberData(nameof(EnginesDeclaring), JsCapabilities.WorkerRealms | JsCapabilities.HostScriptSource)]
    public void AMessageOutlivesTheRealmThatSentIt(string engine)
    {
        var provider = Provider(engine);
        JsDetachedValue sent;

        using (var page = provider.CreateRealm(JsRealmOptions.Default))
        {
            sent = page.Detach(page.EvaluateHostScript(
                "(function () { var o = { text: 'from the page', when: new Date(8) }; o.self = o; return o; })()",
                "test:message-send"));
        }

        var received = OnAThreadOfItsOwn(() =>
        {
            using var worker = provider.CreateRealm(JsRealmOptions.Default);
            worker.DefineValue(worker.Global, "inbound", worker.Adopt(sent));
            return Eval(worker,
                "[inbound.text, inbound.self === inbound, inbound.when instanceof Date, Object.getPrototypeOf(inbound) === Object.prototype].join()",
                "test:message-read");
        });

        Assert.Equal("from the page,true,true,true", received);
    }

    [Theory]
    [MemberData(nameof(EnginesDeclaring), JsCapabilities.WorkerRealms | JsCapabilities.HostScriptSource)]
    public void ATransferIsAdoptedOnce(string engine)
    {
        var provider = Provider(engine);
        using var sender = provider.CreateRealm(JsRealmOptions.Default);
        using var receiver = provider.CreateRealm(JsRealmOptions.Default);
        var message = sender.EvaluateHostScript(
            "(function () { var b = new ArrayBuffer(2); new Uint8Array(b)[0] = 4; return { b: b, list: [1] }; })()", "test:transfer-once");
        var buffer = sender.GetProperty(message, "b");

        var carrier = sender.Detach(message, [buffer]);
        Assert.Equal(JsTransferKind.Detached, sender.ClassifyTransferable(buffer));

        Assert.True(receiver.TryGetArrayBufferBytes(receiver.GetProperty(receiver.Adopt(carrier), "b"), out var bytes));
        Assert.Equal(new byte[] { 4, 0 }, bytes);

        // What was transferred is with its one receiver. Neither it nor anyone else gets a second copy.
        foreach (var late in new[] { receiver, sender })
        {
            var refusal = Assert.Throws<JsEngineException>(() => late.Adopt(carrier));
            Assert.True(refusal.Thrown.IsMissing);
        }

        // The refusal ends nothing, and a message without a transfer still reaches as many as it is given to.
        var repeatable = sender.Detach(sender.GetProperty(message, "list"));
        Assert.False(receiver.Adopt(repeatable) == receiver.Adopt(repeatable));
        Assert.Equal(1d, sender.GetIndex(sender.Adopt(repeatable), 0).AsNumber);
    }

    [Theory]
    [MemberData(nameof(EnginesDeclaring), JsCapabilities.WorkerRealms | JsCapabilities.HostScriptSource)]
    public void OfSeveralThreadsAdoptingOneTransferOneHasIt(string engine)
    {
        const int threads = 6;
        var provider = Provider(engine);
        using var sender = provider.CreateRealm(JsRealmOptions.Default);

        for (var round = 0; round < 5; round++)
        {
            var buffer = sender.NewArrayBuffer([1, 2, 3]);
            var carrier = sender.Detach(buffer, [buffer]);
            using var together = new Barrier(threads);
            var got = new int[threads];

            Parallel.For(0, threads, new ParallelOptions { MaxDegreeOfParallelism = threads }, index =>
                got[index] = OnAThreadOfItsOwn(() =>
                {
                    using var realm = provider.CreateRealm(JsRealmOptions.Default);
                    together.SignalAndWait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
                    try
                    {
                        return realm.TryGetArrayBufferBytes(realm.Adopt(carrier), out var bytes) ? bytes.Length : -1;
                    }
                    catch (JsEngineException)
                    {
                        return 0;
                    }
                }));

            Assert.Equal([0, 0, 0, 0, 0, 3], got.Order());
        }
    }

    /// <summary>Realms on threads of their own run at the same time, each seeing only what it is sent.</summary>
    [Theory]
    [MemberData(nameof(EnginesDeclaring), JsCapabilities.WorkerRealms | JsCapabilities.HostScriptSource)]
    public void WorkersRunAtTheSameTimeAndAnswerTheirOwnMessages(string engine)
    {
        const int workers = 4;
        const int messages = 25;
        var provider = Provider(engine);
        using var page = provider.CreateRealm(JsRealmOptions.Default);
        var toWorker = Enumerable.Range(0, workers).Select(_ => new System.Collections.Concurrent.BlockingCollection<JsDetachedValue>()).ToArray();
        using var toPage = new System.Collections.Concurrent.BlockingCollection<(int Worker, JsDetachedValue Message)>();
        var ended = TestContext.Current.CancellationToken;

        var running = Enumerable.Range(0, workers).Select(index => new Thread(() =>
        {
            using var realm = provider.CreateRealm(JsRealmOptions.Default);
            var handle = realm.EvaluateHostScript(
                "var seen = 0; (function (m) { seen++; return { sum: m.list.reduce(function (a, b) { return a + b; }, 0) + m.id, seen: seen }; })",
                "test:worker-main");

            foreach (var message in toWorker[index].GetConsumingEnumerable(ended))
                toPage.Add((index, realm.Detach(realm.Invoke(handle, JsValue.Undefined, [realm.Adopt(message)]))), ended);
        }) { IsBackground = true }).ToArray();

        foreach (var worker in running)
            worker.Start();

        for (var n = 0; n < messages; n++)
        {
            for (var index = 0; index < workers; index++)
                toWorker[index].Add(page.Detach(page.EvaluateHostScript($"({{ list: [1, 2, {n}], id: {index * 1000} }})", "test:worker-message")), ended);
        }

        foreach (var queue in toWorker)
            queue.CompleteAdding();

        var seen = new int[workers];
        for (var n = 0; n < workers * messages; n++)
        {
            Assert.True(toPage.TryTake(out var answer, 30_000, ended), "a worker did not answer");
            var value = page.Adopt(answer.Message);
            Assert.Equal(3 + seen[answer.Worker] + (answer.Worker * 1000), page.GetProperty(value, "sum").AsNumber);
            Assert.Equal(++seen[answer.Worker], page.GetProperty(value, "seen").AsNumber);
        }

        Assert.All(running, worker => Assert.True(worker.Join(TimeSpan.FromSeconds(30)), "a worker did not finish"));
        Assert.True(page.GetProperty(page.Global, "seen").IsUndefined);
    }

    /// <summary>Runs <paramref name="body"/> on a new thread and answers what it answered, or throws what it threw.</summary>
    private static T OnAThreadOfItsOwn<T>(Func<T> body)
    {
        var result = default(T)!;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                result = body();
            }
            catch (Exception raised)
            {
                failure = raised;
            }
        });

        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(30)), "the thread did not finish");
        Assert.Null(failure);
        return result;
    }

#if BROILER_VM_JS
    [Fact]
    public void ACarrierFromTheOtherEngineIsRefusedByBothProviders()
    {
        using var vm = Provider("broiler-vm").CreateRealm(JsRealmOptions.Default);
        using var js = Provider("broiler-js").CreateRealm(JsRealmOptions.Default);

        var fromVm = vm.Detach(vm.NewObject());
        var fromJs = js.Detach(js.NewObject());

        Assert.Throws<JsEngineException>(() => js.Adopt(fromVm));
        Assert.Throws<JsEngineException>(() => vm.Adopt(fromJs));

        // A carrier that names this engine but carries another engine's graph is the profile's own
        // ForeignCarrier refusal.
        Assert.Throws<JsEngineException>(() => vm.Adopt(Broiler.JSeal.Providers.JsProviderClone.Detached(vm.EngineName, new object())));
    }
#endif
}
