namespace Broiler.JSeal.Tests;

/// <summary>
/// What a host may not do while it resolves or loads, and what is left once a map or its realm is gone
/// (<c>docs/jseal.modules.md</c>, rules 12 and 13), as module contract cases registered in
/// <see cref="ModuleContractCases"/>.
/// </summary>
public partial class JsealConformanceTests
{
    /// <summary>Operations of the realm, the map and a module, none of which a host may call from Resolve or LoadAsync.</summary>
    private static (string Name, Action Run)[] ProhibitedInAModuleHost(IJsRealm realm, IJsModuleMap map, IJsModule module)
    {
        var target = realm.NewObject();
        var function = realm.NewMethod("late", (in JsCall _) => JsValue.Undefined);

        return
        [
            ("map.LoadAsync", () => map.LoadAsync("./main", JsModuleReferrer.Host(null))),
            ("map.TryGetModule", () => map.TryGetModule(module.Key, out _)),
            ("map.Dispose", map.Dispose),
            ("module.Status", () => _ = module.Status),
            ("module.EvaluationError", () => _ = module.EvaluationError),
            ("module.Evaluate", () => module.Evaluate()),
            ("module.GetNamespace", () => module.GetNamespace()),
            ("realm.DrainJobs", () => realm.DrainJobs()),
            ("realm.RunTurn", () => realm.RunTurn(() => { })),
            ("realm.EvaluateHostScript", () => realm.EvaluateHostScript("1", "test:late")),
            ("realm.EvaluateClassicScript", () => realm.EvaluateClassicScript("1", "test:late")),
            ("realm.GetProperty", () => realm.GetProperty(target, "x")),
            ("realm.SetProperty", () => realm.SetProperty(target, "x", JsValue.Null)),
            ("realm.Invoke", () => realm.Invoke(function, JsValue.Undefined)),
            ("realm.NewObject", () => realm.NewObject()),
            ("realm.NewPromise", () => realm.NewPromise(out _, out _)),
        ];
    }

    /// <summary>
    /// Runs one operation from the host's Resolve or LoadAsync, during whatever <paramref name="during"/>
    /// starts, and answers what the host's own code saw.
    /// </summary>
    private static Exception? SeenByTheHost(MemoryModuleHost host, JsModulePhase phase, Action operation, Action during)
    {
        Exception? seen = null;

        void Attempt()
        {
            try
            {
                operation();
            }
            catch (Exception refusal)
            {
                seen = refusal;
                throw;
            }
        }

        if (phase is JsModulePhase.Resolve)
            host.ResolveFirst = _ => { Attempt(); return null; };
        else
            host.LoadFirst = _ => Attempt();

        during();
        host.ResolveFirst = null;
        host.LoadFirst = null;
        return seen;
    }

    private static async Task TheHostIsRefusedTheRealmWhileItResolvesOrLoads(IJsEngineProvider provider)
    {
        var host = new MemoryModuleHost().With("main", "export const ok = 1;").With("other", "export const ok = 2;");
        var (realm, map, _) = OpenModules(provider, host);
        using var owned = realm;

        var main = await LoadRoot(realm, map, host, "./main");
        Assert.Equal("fulfilled", Settlement(realm, host, main.Evaluate()).State);

        foreach (var phase in new[] { JsModulePhase.Resolve, JsModulePhase.Load })
        {
            foreach (var (name, operation) in ProhibitedInAModuleHost(realm, map, main))
            {
                ValueTask<IJsModule> loading = default;
                var seen = SeenByTheHost(host, phase, operation, () =>
                {
                    loading = map.LoadAsync("./other", JsModuleReferrer.Host(null));
                    RunUntilIdle(realm, host);
                });

                Assert.True(seen is InvalidOperationException, $"{name} in {phase}: the host saw {seen}");
                var failure = await Assert.ThrowsAsync<JsModuleException>(async () => await loading);
                Assert.Equal((name, phase), (name, failure.Phase));
                Assert.Same(seen, failure.InnerException);
            }
        }

        // Nothing it tried took effect, and a host that behaves is answered in the same realm.
        var other = await LoadRoot(realm, map, host, "./other");
        Assert.Equal("fulfilled", Settlement(realm, host, other.Evaluate()).State);
        Assert.Equal(JsModuleStatus.Evaluated, main.Status);
    }

    private static async Task AGuestImportMeetsThatRefusalAsATypeError(IJsEngineProvider provider)
    {
        var host = new MemoryModuleHost()
            .With("dep", "export const unused = 0;")
            .With("other", "export const ok = 2;")
            .With("main", LoaderModule);
        var (realm, map, _) = OpenModules(provider, host);
        using var owned = realm;

        var main = await LoadRoot(realm, map, host, "./main");
        Assert.Equal("fulfilled", Settlement(realm, host, main.Evaluate()).State);

        // Here guest code is on the stack: import() has not returned when the host is asked.
        foreach (var phase in new[] { JsModulePhase.Resolve, JsModulePhase.Load })
        {
            foreach (var (name, operation) in ProhibitedInAModuleHost(realm, map, main))
            {
                JsValue importing = default;
                var seen = SeenByTheHost(host, phase, operation, () => importing = Load(realm, main, "./other"));

                Assert.True(seen is InvalidOperationException, $"{name} in {phase}: the host saw {seen}");
                var (state, reason) = Settlement(realm, host, importing);
                Assert.Equal((name, "rejected"), (name, state));
                Assert.Equal((name, "TypeError"), (name, ErrorName(realm, reason)));
            }
        }

        var (later, ns) = Settlement(realm, host, Load(realm, main, "./other"));
        Assert.Equal("fulfilled", later);
        Assert.Equal(2d, realm.GetProperty(ns, "ok").AsNumber);
    }

    private static async Task AnEvaluatedModuleStaysEvaluatedWhenItsPromiseIsAskedForLater(IJsEngineProvider provider)
    {
        var (realm, map, host) = OpenModules(provider, new MemoryModuleHost()
            .With("dep", "globalThis.depRuns = (globalThis.depRuns || 0) + 1; export const x = 1;")
            .With("boom", "throw new RangeError('boom');")
            .With("main", "import { x } from './dep'; export const y = x;")
            .With("second", "import * as boom from './boom';"));
        using var owned = realm;

        var main = await LoadRoot(realm, map, host, "./main");
        Assert.Equal("fulfilled", Settlement(realm, host, main.Evaluate()).State);

        // dep ran as main's, and nobody has asked for its own promise yet. Asking starts nothing over.
        var dep = Module(map, "dep");
        Assert.Equal(JsModuleStatus.Evaluated, dep.Status);
        var promise = dep.Evaluate();
        Assert.Equal(JsModuleStatus.Evaluated, dep.Status);
        Assert.Equal(promise, dep.Evaluate());
        Assert.Equal("fulfilled", Settlement(realm, host, promise).State);
        Assert.Equal(1d, realm.GetProperty(realm.Global, "depRuns").AsNumber);

        var second = await LoadRoot(realm, map, host, "./second");
        var thrown = Settlement(realm, host, second.Evaluate()).Value;
        var boom = Module(map, "boom");
        Assert.Equal(JsModuleStatus.Errored, boom.Status);
        promise = boom.Evaluate();
        Assert.Equal(JsModuleStatus.Errored, boom.Status);
        Assert.Equal(("rejected", thrown), Settlement(realm, host, promise));
    }

    private static async Task DisposingTheMapRejectsAnEvaluationThatHasNotSettled(IJsEngineProvider provider)
    {
        var (realm, map, host) = OpenModules(provider, new MemoryModuleHost()
            .With("done", "export const x = 1;")
            .With("main", "await new Promise(resolve => { globalThis.finish = resolve; }); globalThis.finished = true;"));
        using var owned = realm;

        var done = await LoadRoot(realm, map, host, "./done");
        var settled = done.Evaluate();
        Assert.Equal("fulfilled", Settlement(realm, host, settled).State);

        var main = await LoadRoot(realm, map, host, "./main");
        var evaluating = main.Evaluate();
        Assert.Equal("pending", Settlement(realm, host, evaluating).State);

        map.Dispose();
        var (state, reason) = Settlement(realm, host, evaluating);
        Assert.Equal("rejected", state);
        Assert.Equal("TypeError", ErrorName(realm, reason));
        Assert.Equal("fulfilled", Settlement(realm, host, settled).State);

        // The module itself is the realm's and goes on; the answer about it does not change again.
        realm.EvaluateHostScript("finish();", "test:after-map-disposal");
        RunUntilIdle(realm, host);
        Assert.True(realm.GetProperty(realm.Global, "finished").AsBoolean);
        Assert.Equal(("rejected", reason), Settlement(realm, host, evaluating));

        // Again is nothing.
        map.Dispose();
    }

    private static async Task DisposingTheMapRejectsAnImportWhoseFailureWasNotDeliveredYet(IJsEngineProvider provider)
    {
        var host = new MemoryModuleHost()
            .With("dep", "export const unused = 0;")
            .With("broken", "export const = 1;")
            .With("main", LoaderModule + " export function withType() { return import('./dep', { with: { type: 'json' } }); }");
        var (realm, map, _) = OpenModules(provider, host);
        using var owned = realm;

        var main = await LoadRoot(realm, map, host, "./main");
        Assert.Equal("fulfilled", Settlement(realm, host, main.Evaluate()).State);

        // Each of these is refused by now, or will be by a task the host has queued and not run.
        host.ResolveFirst = static request => request.Specifier == "./denied"
            ? JsModuleResolution.Failed(JsModuleFailure.Refused, "policy")
            : null;
        (string Name, JsValue Promise)[] imports =
        [
            ("unresolved", Load(realm, main, "./denied")),
            ("not found", Load(realm, main, "./missing")),
            ("does not parse", Load(realm, main, "./broken")),
            ("has an attribute", realm.Invoke(Export(realm, main, "withType"), JsValue.Undefined)),
        ];

        map.Dispose();

        foreach (var (name, promise) in imports)
        {
            var (state, reason) = Settlement(realm, host, promise);
            Assert.Equal((name, "rejected"), (name, state));
            Assert.Equal((name, "TypeError"), (name, ErrorName(realm, reason)));
        }
    }

    private static async Task AfterDisposalAModuleAnswersOnlyItsKeyAndLabel(IJsEngineProvider provider)
    {
        foreach (var disposeRealm in new[] { false, true })
        {
            var host = new MemoryModuleHost().With("main", "export const ok = 1;");
            host.Labels["mem:/main"] = "main.js (test label)";
            var (realm, map, _) = OpenModules(provider, host);
            using var owned = realm;

            var main = await LoadRoot(realm, map, host, "./main");
            Assert.Equal("fulfilled", Settlement(realm, host, main.Evaluate()).State);

            if (disposeRealm)
                realm.Dispose();
            else
                map.Dispose();

            Assert.Equal("mem:/main", main.Key.Value);
            Assert.Equal("main.js (test label)", main.SourceLabel);

            foreach (var (name, operation) in new (string, Action)[]
            {
                ("Status", () => _ = main.Status),
                ("EvaluationError", () => _ = main.EvaluationError),
                ("Evaluate", () => main.Evaluate()),
                ("GetNamespace", () => main.GetNamespace()),
                ("LoadAsync", () => map.LoadAsync("./main", JsModuleReferrer.Host(null))),
                ("TryGetModule", () => map.TryGetModule(main.Key, out _)),
            })
            {
                var error = Record.Exception(operation);
                Assert.True(error is ObjectDisposedException, $"{name} after disposing the {(disposeRealm ? "realm" : "map")}: {error}");
            }
        }
    }
}
