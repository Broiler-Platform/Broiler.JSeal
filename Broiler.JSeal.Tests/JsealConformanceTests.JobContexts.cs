namespace Broiler.JSeal.Tests;

/// <summary>
/// <see cref="IJsJobContexts"/>: whose a guest's job is when a realm speaks for a page and for the frames in it.
/// </summary>
/// <remarks>
/// The guest asks <c>who()</c>, which answers from the state such a host keeps: who is speaking now. A job
/// that ran as anyone but the party that registered it would answer with the wrong name. A build that
/// registers Broiler.JS alone has no engine to ask, and reports these as skipped.
/// </remarks>
public partial class JsealConformanceTests
{
    private const JsCapabilities JobContextsObserved = JsCapabilities.JobContexts | JsCapabilities.HostScriptSource;

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(EnginesDeclaring), JobContextsObserved)]
    public void AJobRunsInTheContextItsCallbackWasRegisteredIn(string engine)
    {
        var parties = new Parties();
        using var realm = parties.Realm(engine);
        AssertHas(realm, JobContextsObserved);
        realm.EvaluateHostScript(
            "var open; var pending = new Promise(function (resolve) { open = resolve; });" +
            "function register(name) {" +
            "  Promise.resolve().then(function () { note(name + ' then: ' + who()); });" +
            "  (async function () { await null; note(name + ' await: ' + who()); await null; note(name + ' second await: ' + who()); })();" +
            "  pending.then(function () { note(name + ' settled by the page: ' + who()); });" +
            "  Promise.resolve({ then(done) { note(name + ' thenable: ' + who()); done(); } });" +
            "  Promise.reject(1).catch(function () { note(name + ' catch: ' + who()); }).finally(function () { note(name + ' finally: ' + who()); });" +
            "}",
            "test:parties");

        foreach (var party in new[] { "frame", "other", "page" })
            parties.As(party, () => realm.EvaluateClassicScript($"register('{party}')", "test:" + party));

        // Nothing has run, and by the time it does the page is speaking.
        realm.EvaluateClassicScript("open()", "test:page");
        Assert.Empty(parties.Seen);
        Assert.Equal("page", parties.Speaking);
        while (realm.DrainJobs() != 0) ;

        Assert.Equal(3 * 7, parties.Seen.Count);
        Assert.All(parties.Seen, line => Assert.Equal(line.Split(' ')[0], line.Split(": ")[1]));
        Assert.Equal("page", parties.Speaking);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(EnginesDeclaring), JobContextsObserved)]
    public void AJobLeftOutDoesNothingAndHoldsUpNothing(string engine)
    {
        var parties = new Parties();
        using var realm = parties.Realm(engine);

        parties.As("frame", () => realm.EvaluateClassicScript(
            "var chained = Promise.resolve().then(function () { note('the frame ran'); });" +
            "(async function () { note('begun by ' + who()); await null; note('the frame went on'); })();",
            "test:frame"));
        realm.EvaluateClassicScript(
            "chained.then(function () { note('the frame settled'); }); Promise.resolve().then(function () { note('the page ran'); });",
            "test:page");

        // The frame shows another document by now.
        parties.Gone.Add("frame");
        while (realm.DrainJobs() != 0) ;

        Assert.Equal(["begun by frame", "the page ran"], parties.Seen);
        Assert.False(realm.HasPendingJobs);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(EnginesDeclaring), JobContextsObserved)]
    public void AJobOfTheHostsIsItsOwnAndIsNotAskedAbout(string engine)
    {
        var parties = new Parties();
        using var realm = parties.Realm(engine);

        parties.As("frame", () => realm.EnqueueJob(() =>
        {
            parties.Seen.Add("the host's: " + parties.Speaking);

            // What it calls is the guest's, and a callback registered there is asked about as ever.
            parties.As("frame", () => realm.EvaluateClassicScript(
                "Promise.resolve().then(function () { note('from it: ' + who()); });", "test:frame"));
        }));

        Assert.Equal(0, parties.Captured);
        parties.Gone.Add("page");
        while (realm.DrainJobs() != 0) ;
        Assert.Equal(["the host's: page", "from it: frame"], parties.Seen);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(EnginesDeclaring), JobContextsObserved | JsCapabilities.DynamicImport)]
    public async Task WhatAnImportLeadsToRunsInTheContextOfTheImport(string engine)
    {
        var parties = new Parties();
        using var realm = parties.Realm(engine);
        var host = new MemoryModuleHost()
            .With("dep", "note('dep: ' + who()); export const x = 1;")
            .With("late", "import { x } from './dep'; await null; note('late: ' + who()); export { x };")
            .With("main", "note('main: ' + who()); export {};");
        var map = Assert.IsAssignableFrom<IJsModules>(realm).OpenModuleMap(host, new JsModuleOptions());

        parties.As("frame", () => realm.EvaluateClassicScript(
            "import('./late').then(function () { note('imported: ' + who()); });", "test:frame"));
        RunUntilIdle(realm, host);
        Assert.Equal(["dep: frame", "late: frame", "imported: frame"], parties.Seen);

        // The host's own evaluation is whoever's the host says it is.
        parties.Seen.Clear();
        var main = await LoadRoot(realm, map, host, "./main");
        parties.As("other", () => main.Evaluate());
        RunUntilIdle(realm, host);
        Assert.Equal(["main: other"], parties.Seen);
        Assert.Equal(JsModuleStatus.Evaluated, main.Status);

        // A document that is gone by the time its import has loaded runs no module, and neither does anyone
        // else for it. Asked for by somebody who is there, the module runs then, as that one's.
        parties.Seen.Clear();
        host.With("abandoned", "note('abandoned: ' + who()); export {};");
        parties.As("frame", () => realm.EvaluateClassicScript("import('./abandoned')", "test:frame"));
        parties.Gone.Add("frame");
        RunUntilIdle(realm, host);
        Assert.Empty(parties.Seen);
        Assert.Equal(JsModuleStatus.Linked, Module(map, "abandoned").Status);

        parties.As("other", () => Module(map, "abandoned").Evaluate());
        RunUntilIdle(realm, host);
        Assert.Equal(["abandoned: other"], parties.Seen);
        Assert.Equal(JsModuleStatus.Evaluated, Module(map, "abandoned").Status);
    }

    /// <summary>
    /// Which modules have finished is a fact about the realm, whoever had them evaluated and wherever that
    /// one has gone since.
    /// </summary>
    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(EnginesDeclaring), JobContextsObserved | JsCapabilities.Modules)]
    public async Task AModuleThatFinishedSaysSoWhoeverHasGone(string engine)
    {
        var parties = new Parties();
        using var realm = parties.Realm(engine);
        var host = new MemoryModuleHost()
            .With("shared", "export const x = 1;")
            .With("boom", "throw new RangeError('boom');")
            .With("frame", "import { x } from './shared'; export { x };")
            .With("broken", "import './boom';")
            .With("page", "import { x } from './shared'; export const y = x + 1;");
        var map = Assert.IsAssignableFrom<IJsModules>(realm).OpenModuleMap(host, new JsModuleOptions());

        var frame = await LoadRoot(realm, map, host, "./frame");
        var broken = await LoadRoot(realm, map, host, "./broken");
        parties.As("frame", () => { frame.Evaluate(); broken.Evaluate(); });

        // Both have run by now, and the frame is gone before anybody was told.
        parties.Gone.Add("frame");
        RunUntilIdle(realm, host);
        Assert.Equal(JsModuleStatus.Evaluated, frame.Status);
        Assert.Equal(JsModuleStatus.Evaluated, Module(map, "shared").Status);
        Assert.Equal(JsModuleStatus.Errored, broken.Status);
        Assert.Equal(JsModuleStatus.Errored, Module(map, "boom").Status);

        var page = await LoadRoot(realm, map, host, "./page");
        Assert.Equal("fulfilled", Settlement(realm, host, page.Evaluate()).State);
        Assert.Equal(JsModuleStatus.Evaluated, page.Status);
        Assert.Equal(2d, Export(realm, page, "y").AsNumber);
        Assert.Equal("RangeError", ErrorName(realm, Settlement(realm, host, broken.Evaluate()).Value));

        // One that is still waiting for something when the frame goes is no more finished than it was, and is
        // reported as soon as it is: by then it is the page that asks.
        parties.Gone.Clear();
        host.With("slow", "await new Promise(resolve => { globalThis.finish = resolve; }); export const z = 3;")
            .With("needy", "import { z } from './slow'; export { z };");
        parties.As("page", () => realm.EvaluateClassicScript("globalThis.needy = import('./needy');", "test:page"));
        RunUntilIdle(realm, host);
        var slow = Module(map, "slow");
        parties.As("frame", () => slow.Evaluate());
        parties.Gone.Add("frame");
        RunUntilIdle(realm, host);
        Assert.Equal(JsModuleStatus.EvaluatingAsync, slow.Status);
        var evaluating = slow.Evaluate();
        Assert.Equal("pending", Settlement(realm, host, evaluating).State);

        realm.EvaluateClassicScript("finish()", "test:page");
        Assert.Equal("fulfilled", Settlement(realm, host, evaluating).State);
        Assert.Equal(JsModuleStatus.Evaluated, slow.Status);
        Assert.Empty(parties.Seen);
    }

    /// <summary>
    /// What the module map does for the host with the realm's promises runs none of the guest's code, which
    /// would be whoever's happens to speak then, and is no job the host could answer for.
    /// </summary>
    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(EnginesDeclaring), JobContextsObserved | JsCapabilities.Modules | JsCapabilities.DynamicImport)]
    public async Task TheMapsOwnWorkRunsNoGuestCodeAndIsNobodysJob(string engine)
    {
        var parties = new Parties();
        using var realm = parties.Realm(engine);
        var host = new MemoryModuleHost()
            .With("main", "export const x = 1;")
            .With("late", "note('late: ' + who()); export const y = 2;");
        var map = Assert.IsAssignableFrom<IJsModules>(realm).OpenModuleMap(host, new JsModuleOptions());
        var main = await LoadRoot(realm, map, host, "./main");

        // A then reads its promise's constructor, and one script can make that a getter for all of them.
        parties.As("frame", () => realm.EvaluateClassicScript(
            "import('./late'); globalThis.Before = Promise.prototype.constructor;" +
            "Object.defineProperty(Promise.prototype, 'constructor', { configurable: true, get() { note('read as ' + who()); throw new Error('planted'); } });",
            "test:frame"));

        // Loading and linking go on in the host's own tasks, when nobody is speaking and a host could not say who.
        parties.Unknown = new InvalidOperationException("nobody is speaking");
        while (host.RunQueued()) ;
        Assert.Equal(JsModuleStatus.Linked, Module(map, "late").Status);

        // A module that awaits nothing registers nothing either, and its promise is the map's own affair.
        var evaluating = main.Evaluate();
        parties.Unknown = null;
        RunUntilIdle(realm, host);
        Assert.Equal(["late: frame"], parties.Seen);
        Assert.Equal(JsModuleStatus.Evaluated, main.Status);
        Assert.Equal(JsModuleStatus.Evaluated, Module(map, "late").Status);

        realm.EvaluateHostScript("Object.defineProperty(Promise.prototype, 'constructor', { value: Before });", "test:restored");
        Assert.Equal("fulfilled", Settlement(realm, host, evaluating).State);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(EnginesDeclaring), JobContextsObserved)]
    public void AHostThatCannotSayWhoIsSpeakingEndsWhatAskedAndNotTheRealm(string engine)
    {
        var parties = new Parties { Unknown = new InvalidOperationException("nobody knows") };
        using var realm = parties.Realm(engine);

        // Going on would have to run the callback as somebody, so nothing goes on, a catch included.
        var failure = Assert.Throws<JsEngineException>(() => realm.EvaluateClassicScript(
            "try { Promise.resolve().then(function () { note('ran'); }); note('went on'); } catch (e) { note('caught'); }",
            "test:unknown"));
        Assert.False(failure.RealmEnded);
        Assert.Same(parties.Unknown, failure.InnerException);
        Assert.Contains("nobody knows", failure.Message);

        parties.Unknown = null;
        while (realm.DrainJobs() != 0) ;
        Assert.Empty(parties.Seen);
        realm.EvaluateClassicScript("Promise.resolve().then(function () { note('later: ' + who()); });", "test:page");
        while (realm.DrainJobs() != 0) ;
        Assert.Equal(["later: page"], parties.Seen);
    }

    [Theory(SkipTestWithoutData = true)]
    [MemberData(nameof(EnginesDeclaring), JobContextsObserved)]
    public void AHostsOwnErrorAroundAJobReachesWhoeverDrainsAsItIs(string engine)
    {
        var parties = new Parties();
        using var realm = parties.Realm(engine);
        realm.EvaluateClassicScript("Promise.resolve().then(function () { note('ran'); });", "test:page");
        parties.Defect = new InvalidOperationException("a defect of the host's");

        Assert.Same(parties.Defect, Assert.Throws<InvalidOperationException>(() => realm.DrainJobs()));

        parties.Defect = null;
        realm.EvaluateClassicScript("Promise.resolve().then(function () { note('and on'); });", "test:page");
        while (realm.DrainJobs() != 0) ;
        Assert.Equal("and on", parties.Seen.Last());
    }

    /// <summary>A host whose realm speaks for a page and its frames: who is speaking is a name it keeps.</summary>
    private sealed class Parties : IJsJobContexts
    {
        internal string Speaking { get; private set; } = "page";
        internal HashSet<string> Gone { get; } = [];
        internal List<string> Seen { get; } = [];
        internal int Captured { get; private set; }
        internal Exception? Unknown { get; set; }
        internal Exception? Defect { get; set; }

        public object? Capture()
        {
            Captured++;
            return Unknown is null ? Speaking : throw Unknown;
        }

        public void Run(object? context, Action job)
        {
            if (Defect is not null)
                throw Defect;

            var party = Assert.IsType<string>(context);
            if (!Gone.Contains(party))
                As(party, job);
        }

        internal void As(string party, Action action)
        {
            var previous = Speaking;
            Speaking = party;
            try
            {
                action();
            }
            finally
            {
                Speaking = previous;
            }
        }

        /// <summary>A realm that asks this host, and in which script can ask who is speaking and note a line.</summary>
        internal IJsRealm Realm(string engine)
        {
            var realm = NewRealm(engine, new JsRealmOptions { JobContexts = this });
            realm.DefineValue(realm.Global, "who", realm.NewMethod("who", (in JsCall _) => JsValue.String(Speaking)));
            realm.DefineValue(realm.Global, "note", realm.NewMethod("note", (in JsCall call) =>
            {
                Seen.Add(call[0].AsString!);
                return JsValue.Undefined;
            }, 1));
            return realm;
        }
    }
}
