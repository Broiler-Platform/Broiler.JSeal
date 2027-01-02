namespace Broiler.JSeal.Tests;

/// <summary>
/// What <see cref="JsEngineException"/>'s message says of an error that no script caught. For many hosts it is
/// all they log of one.
/// </summary>
public partial class JsealConformanceTests
{
    private const string IllegalInvocation = "Failed to execute 'nodeType' on 'Node': Illegal invocation";

    /// <summary>A way for an error that a host function raises to leave the script, and what then lets it out.</summary>
    private static readonly Dictionary<string, Action<IJsRealm>> WaysOut = new()
    {
        ["script"] = static realm => realm.EvaluateClassicScript("fail()", "test:uncaught"),
        ["host script"] = static realm => realm.EvaluateHostScript("fail()", "test:uncaught"),
        ["dynamic source"] = static realm => realm.EvaluateDynamicSource("fail()", "test:uncaught"),
        ["host function, called by the host"] = static realm => realm.Invoke(realm.GetProperty(realm.Global, "fail"), JsValue.Undefined),
        ["listener"] = static realm => realm.Invoke(Function(realm, "function () { fail(); }"), JsValue.Undefined),
        ["constructor"] = static realm => realm.Construct(Function(realm, "function () { fail(); }")),
        ["host constructor"] = static realm => realm.EvaluateClassicScript("new Failing()", "test:uncaught"),
        ["accessor"] = static realm => realm.EvaluateClassicScript("accessor.value", "test:uncaught"),
        ["getter, read by the host"] = static realm => realm.GetProperty(realm.EvaluateClassicScript("({ get x() { return fail(); } })", "test:uncaught"), "x"),
        ["coercion"] = static realm => realm.ToJsString(realm.EvaluateClassicScript("({ toString() { return fail(); } })", "test:uncaught")),
        ["nested calls"] = static realm => realm.EvaluateClassicScript("call(function () { call(function () { fail(); }); })", "test:uncaught"),
        ["nested calls and a finally"] = static realm => realm.EvaluateClassicScript(
            "call(function () { try { call(fail); } finally { try { failOtherwise(); } catch (other) { } } })", "test:uncaught"),
        ["caught and thrown again"] = static realm => realm.EvaluateClassicScript("try { fail(); } catch (error) { call(function () { throw error; }); }", "test:uncaught"),
        ["job"] = static realm =>
        {
            realm.EvaluateClassicScript("queue(function () { fail(); })", "test:uncaught");
            realm.DrainJobs();
        },
        ["job queued by a promise reaction"] = static realm =>
        {
            realm.EvaluateClassicScript("Promise.resolve().then(function () { queue(function () { call(fail); }); })", "test:uncaught");
            realm.DrainJobs();
        },
        ["job of the host's own"] = static realm =>
        {
            realm.EnqueueJob(() => realm.Invoke(realm.GetProperty(realm.Global, "fail"), JsValue.Undefined));
            realm.DrainJobs();
        },
    };

    public static IEnumerable<object[]> UncaughtHostErrors =>
        from engine in Engines
        from way in WaysOut.Keys
        from error in new[] { "TypeError", "NotFoundError" }
        // Broiler.JS has the engine raise a DOMException anew when a script throws one, and gives its message
        // alone, as it does for every error of a script's.
        where way != "caught and thrown again" || error == "TypeError"
        select new object[] { engine[0], way, error };

    [Theory]
    [MemberData(nameof(UncaughtHostErrors))]
    public void AnErrorAHostFunctionRaisesReachesTheHostWithItsKindAndMessage(string engine, string way, string error)
    {
        using var realm = NewRealm(engine);

        InstallHostFunctions(realm, error == "TypeError"
            ? static realm => realm.Error(JsErrorKind.TypeError, IllegalInvocation)
            : static realm => realm.DomError("NotFoundError", IllegalInvocation));

        var failure = Assert.Throws<JsEngineException>(() => WaysOut[way](realm));

        Assert.Equal($"{error}: {IllegalInvocation}", failure.Message);
        Assert.Equal(error, realm.ToJsString(realm.GetProperty(failure.Thrown, "name")));
    }

    public static IEnumerable<object[]> ErrorKinds =>
        from engine in Engines
        from kind in Enum.GetValues<JsErrorKind>()
        select new object[] { engine[0], kind };

    [Theory]
    [MemberData(nameof(ErrorKinds))]
    public void EveryKindOfErrorIsNamedInTheMessage(string engine, JsErrorKind kind)
    {
        using var realm = NewRealm(engine);

        realm.DefineValue(realm.Global, "fail", realm.NewMethod("fail", (in JsCall call) =>
            throw call.Realm.Error(kind, call.Arguments.Length == 0 ? string.Empty : "refused")));

        Assert.Equal($"{kind}: refused", Uncaught(realm, "fail(1)"));
        Assert.Equal($"{kind}", Uncaught(realm, "fail()"));
    }

    /// <summary>A page may supply any <c>DOMException</c>, of which the message takes nothing.</summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public void ADomErrorIsNamedWhateverTheRealmsDomExceptionIs(string engine)
    {
        using var realm = NewRealm(engine);

        realm.DefineValue(realm.Global, "fail", realm.NewMethod("fail", static (in JsCall call) =>
            throw call.Realm.DomError("NotFoundError", "no such node")));

        // Without one the two providers throw different things, which both say what was raised.
        var bare = Uncaught(realm, "fail()");
        Assert.Contains("NotFoundError", bare);
        Assert.Contains("no such node", bare);

        foreach (var constructor in new[]
        {
            "function (message, name) { this.message = message; this.name = name; }",
            "class extends Error { #name; constructor(message, name) { super(message); this.#name = name; } get name() { return this.#name; } }",
            "function () { }",
        })
        {
            realm.EvaluateHostScript($"globalThis.DOMException = {constructor};", "test:domexception");
            Assert.Equal("NotFoundError: no such node", Uncaught(realm, "fail()"));
        }
    }

    public static IEnumerable<object[]> RaisingHandlers =>
        from engine in Engines
        from hook in new[]
        {
            nameof(IJsExotic.TryGetNamed), nameof(IJsExotic.TrySetNamed), nameof(IJsExotic.TryGetIndex),
            nameof(IJsExotic.SupportedNames), nameof(IJsExotic.IndexedLength),
            nameof(IJsExoticDelete.TryDeleteNamed), nameof(IJsExoticIndexedSet.TrySetIndex),
        }
        select new object[] { engine[0], hook };

    [Theory]
    [MemberData(nameof(RaisingHandlers))]
    public void AnErrorAnExoticHandlerRaisesReachesTheHostWithItsKindAndMessage(string engine, string hook)
    {
        using var realm = NewRealm(engine);

        AssertHas(realm, JsCapabilities.ExoticObjects);
        InstallHostFunctions(realm, static realm => realm.Error(JsErrorKind.Error, "unused"));

        var (handler, expected) = hook switch
        {
            nameof(IJsExoticDelete.TryDeleteNamed) => ((IJsExotic)new RefusingDeleteExotic(realm), "TypeError: locked"),
            nameof(IJsExoticIndexedSet.TrySetIndex) => (new RefusingIndexedSetExotic(realm), "TypeError: not an option"),
            _ => (new RefusingExotic(realm, hook), $"TypeError: {hook} refused"),
        };

        realm.DefineValue(realm.Global, "area", realm.NewExotic(handler));

        var use = hook switch
        {
            nameof(IJsExotic.TryGetNamed) => "area.key",
            nameof(IJsExotic.TrySetNamed) => "area.key = 1",
            nameof(IJsExotic.TryGetIndex) => "area[0]",
            nameof(IJsExoticDelete.TryDeleteNamed) => "delete area.key",
            nameof(IJsExoticIndexedSet.TrySetIndex) => "area[0] = {}",
            _ => "Object.keys(area)",
        };

        Assert.Equal(expected, Uncaught(realm, use));
        Assert.Equal(expected, Uncaught(realm, $"call(function () {{ {use}; }})"));
    }

    /// <summary>
    /// The text is the one the error was raised with. Reading it from the error would run the page's code where
    /// the host only means to log.
    /// </summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public void TheMessageOfAHostErrorRunsNoCodeOfThePages(string engine)
    {
        using var realm = NewRealm(engine);

        // Made before the page's code is there: Broiler.JS reads an inherited message as it makes an error.
        var error = realm.Error(JsErrorKind.TypeError, IllegalInvocation);

        InstallHostFunctions(realm, _ => error);
        realm.EvaluateClassicScript(
            """
            var ran = [];
            TypeError.prototype.toString = function () { ran.push('toString'); return 'overridden'; };
            TypeError.prototype[Symbol.toPrimitive] = function () { ran.push('toPrimitive'); return 'overridden'; };
            Object.defineProperty(TypeError.prototype, 'name', { get() { ran.push('name'); return 'overridden'; } });
            Object.defineProperty(TypeError.prototype, 'message', { get() { ran.push('message'); return 'overridden'; } });
            """,
            "test:overrides");

        Assert.Equal($"TypeError: {IllegalInvocation}", Uncaught(realm, "fail()"));
        Assert.Equal($"TypeError: {IllegalInvocation}", Uncaught(realm, "call(function () { call(fail); })"));
        Assert.Equal(string.Empty, Eval(realm, "ran.join()"));
    }

    /// <summary>An error that the host raises once more says what it was raised with this time.</summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public void AnErrorRaisedAgainSaysWhatItWasLastRaisedWith(string engine)
    {
        using var realm = NewRealm(engine);

        InstallHostFunctions(realm, static realm => realm.Error(JsErrorKind.TypeError, IllegalInvocation));
        realm.DefineValue(realm.Global, "raise", realm.NewMethod("raise", static (in JsCall call) =>
            throw new JsEngineException(call[1].AsString!, call[0])));

        realm.EvaluateClassicScript("var kept; try { fail(); } catch (error) { kept = error; }", "test:keep");

        Assert.Equal("first", Uncaught(realm, "raise(kept, 'first')"));
        Assert.Equal("second", Uncaught(realm, "call(function () { raise(kept, 'second'); })"));

        // A script's own throw of it is read from the error, which the script may have changed.
        Assert.Equal(GuestText(engine, "TypeError", "changed"), Uncaught(realm, "kept.message = 'changed'; throw kept"));
    }

    /// <summary>What a script throws itself keeps the text its engine has always given it.</summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public void AnErrorAScriptThrowsKeepsItsEnginesMessage(string engine)
    {
        using var realm = NewRealm(engine);

        InstallHostFunctions(realm, static realm => realm.Error(JsErrorKind.TypeError, IllegalInvocation));

        Assert.Equal(GuestText(engine, "RangeError", "own"), Uncaught(realm, "throw new RangeError('own')"));
        Assert.Equal("42", Uncaught(realm, "throw 42"));
        Assert.Equal("text", Uncaught(realm, "throw 'text'"));
        Assert.Equal("[object Object]", Uncaught(realm, "throw {}"));
        Assert.Equal("custom", Uncaught(realm, "throw { toString() { return 'custom'; } }"));

        // The script changed the host's error, so what it says is the script's.
        Assert.Equal(
            GuestText(engine, "TypeError", "changed"),
            Uncaught(realm, "try { fail(); } catch (error) { error.message = 'changed'; throw error; }"));
    }

    /// <summary>It has the same text when it came through a host function, which passed it on.</summary>
    [Theory]
    [MemberData(nameof(Engines))]
    public void AnErrorAScriptThrowsThroughAHostFunctionKeepsItsMessage(string engine)
    {
        using var realm = NewRealm(engine);

        InstallHostFunctions(realm, static realm => realm.Error(JsErrorKind.TypeError, IllegalInvocation));

        Assert.Equal(GuestText(engine, "RangeError", "own"), Uncaught(realm, "call(function () { throw new RangeError('own'); })"));
        Assert.Equal("custom", Uncaught(realm, "call(function () { throw { toString() { return 'custom'; } }; })"));
        Assert.Equal(
            GuestText(engine, "TypeError", "changed"),
            Uncaught(realm, "call(function () { try { fail(); } catch (error) { error.message = 'changed'; throw error; } })"));
    }

    /// <summary>
    /// The reason a text was refused, which only the host is told, comes back to it once through the script
    /// whose host function evaluated the text. A script that catches the error is not told, and does not pass
    /// the reason on by throwing the error again.
    /// </summary>
    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(VmEngines))]
    public void TheReasonForARefusedTextReachesTheHostThroughTheScriptThatLoadedIt(string engine)
    {
        using var realm = NewRealm(engine);

        InstallHostFunctions(realm, static realm => realm.Error(JsErrorKind.Error, "unused"));
        realm.DefineValue(realm.Global, "load", realm.NewMethod("load", static (in JsCall call) =>
            call.Realm.EvaluateClassicScript("var x = ;", "test:loaded")));

        const string refused = "SyntaxError: the host script test:loaded is not a program this profile admits";
        const string reported = $"{refused}: 2101:UnexpectedToken at 1:9: {NoSemicolonHere}";

        Assert.Equal(reported, Uncaught(realm, "load()"));
        Assert.Equal(reported, Uncaught(realm, "call(function () { call(load); })"));
        Assert.Equal(refused, Eval(realm, "(function () { try { load(); } catch (error) { return String(error); } })()"));
        Assert.Equal(refused, Uncaught(realm, "try { load(); } catch (error) { throw error; }"));
    }

    /// <summary>An error of a script's in the words of its engine: Broiler.JS leaves the name out.</summary>
    private static string GuestText(string engine, string name, string message) =>
        IsVm(engine) ? $"{name}: {message}" : message;

    private static string Uncaught(IJsRealm realm, string source) =>
        Assert.Throws<JsEngineException>(() => realm.EvaluateClassicScript(source, "test:uncaught")).Message;

    private static JsValue Function(IJsRealm realm, string source) =>
        realm.EvaluateClassicScript($"({source})", "test:function");

    /// <summary>
    /// The host functions of these tests: <c>fail</c> and its kin raise <paramref name="error"/>,
    /// <c>call</c> invokes its argument and <c>queue</c> has a job do so.
    /// </summary>
    private static void InstallHostFunctions(IJsRealm realm, Func<IJsRealm, Exception> error)
    {
        realm.EvaluateHostScript(
            "globalThis.DOMException = class DOMException extends Error { constructor(message, name) { super(message); this.name = name; } };",
            "test:domexception");

        JsValue Fail(in JsCall call) => throw error(call.Realm);

        Define("fail", realm.NewMethod("fail", Fail));
        Define("Failing", realm.NewConstructor("Failing", Fail));
        Define("failOtherwise", realm.NewMethod("failOtherwise", static (in JsCall call) =>
            throw call.Realm.Error(JsErrorKind.RangeError, "another error")));
        Define("call", realm.NewMethod("call", static (in JsCall call) => call.Realm.Invoke(call[0], JsValue.Undefined)));
        Define("queue", realm.NewMethod("queue", static (in JsCall call) =>
        {
            var (host, job) = (call.Realm, call[0]);
            host.EnqueueJob(() => host.Invoke(job, JsValue.Undefined));
            return JsValue.Undefined;
        }));

        var accessor = realm.NewObject();
        realm.DefineAccessor(accessor, "value", Fail, null);
        Define("accessor", accessor);

        void Define(string name, JsValue value) => realm.DefineValue(realm.Global, name, value);
    }

    private sealed class RefusingIndexedSetExotic(IJsRealm realm) : IJsExotic, IJsExoticIndexedSet
    {
        public bool TryGetNamed(string name, out JsValue value)
        {
            value = JsValue.Missing;
            return false;
        }

        public bool TryGetIndex(uint index, out JsValue value)
        {
            value = JsValue.Missing;
            return false;
        }

        public bool TrySetNamed(string name, JsValue value) => false;

        public bool TrySetIndex(uint index, JsValue value) => throw realm.Error(JsErrorKind.TypeError, "not an option");

        public IReadOnlyList<string> SupportedNames => [];

        public uint IndexedLength => 0;
    }
}
