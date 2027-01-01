#if BROILER_VM_JS
using System.Runtime.CompilerServices;

using Broiler.JSeal.Vm;

using Host = Broiler.JSeal.Tests.BroilerJsModuleAdapterTests.Host;

namespace Broiler.JSeal.Tests;

/// <summary>
/// The Broiler.VM module adapter's own behavior beside the shared contract cases: the map's bound,
/// re-entry from the host, what a graph costs and how large it may be, and a realm without a map.
/// </summary>
/// <remarks>
/// Engine-specific, like <see cref="BroilerJsModuleAdapterTests"/>, whose in-memory host these share.
/// The contract itself is asserted by the provider-neutral cases in
/// <c>JsealConformanceTests.Modules.cs</c>.
/// </remarks>
public class VmModuleAdapterTests
{
    [Fact]
    public void AGuestImportInARealmWithoutAMapRejectsWithATypeError()
    {
        using var realm = new VmEngineProvider().CreateRealm(JsRealmOptions.Default);
        realm.EvaluateHostScript(
            "globalThis.outcome = 'pending'; import('./anything').then(() => { outcome = 'loaded'; }, e => { outcome = e.name; });",
            "test:vm-import-without-map");
        realm.DrainJobs();

        Assert.Equal("TypeError", realm.GetProperty(realm.Global, "outcome").AsString);
    }

    [Fact]
    public async Task AGraphThatKeepsGrowingStopsAtMaxModulesDuringTheLoad()
    {
        // Every module imports a new one, so the graph never finishes loading by itself.
        var host = new Host { OnLoad = key => $"import * as next from './{key.Value[5..]}x';" };
        using var realm = new VmEngineProvider().CreateRealm(JsRealmOptions.Default);
        var map = ((IJsModules)realm).OpenModuleMap(host, new JsModuleOptions { MaxModules = 5 });

        var failure = await Assert.ThrowsAsync<JsModuleException>(() => host.Load(realm, map, "./m"));
        Assert.Equal(JsModulePhase.Load, failure.Phase);
        Assert.Contains("maximum of 5 modules", failure.Message);
        Assert.Equal(5, host.Loads);
    }

    [Fact]
    public async Task AHostThatReentersTheRealmFromResolveFailsThatRequestOnly()
    {
        var host = new Host { ["mem:/main"] = "export const ok = 1;" };
        using var realm = ModuleRealm(out var map, host);
        host.OnResolve = () => realm.EvaluateHostScript("1", "test:reentry");

        var failure = await Assert.ThrowsAsync<JsModuleException>(() => host.Load(realm, map, "./main"));
        Assert.Equal(JsModulePhase.Resolve, failure.Phase);
        Assert.IsType<InvalidOperationException>(failure.InnerException);

        // The realm and the map stay usable, and the next request asks the host again.
        host.OnResolve = null;
        var main = await host.Load(realm, map, "./main");
        Assert.Equal(JsModuleStatus.Linked, main.Status);
        Assert.Equal(1d, realm.EvaluateHostScript("1", "test:after-reentry").AsNumber);
    }

    [Fact]
    public async Task ARealmOpensAtMostOneMapAndEachRealmItsOwn()
    {
        var host = new Host();
        using var realm = ModuleRealm(out _, host);
        Assert.Throws<InvalidOperationException>(() => ((IJsModules)realm).OpenModuleMap(host, new JsModuleOptions()));

        // A module and its namespace come from the realm's own module graph, linked on load.
        host["mem:/dep"] = "export const x = 41;";
        using var second = ModuleRealm(out var map, host);
        var dep = await host.Load(second, map, "./dep");
        Assert.True(dep.GetNamespace().IsObject);
        dep.Evaluate();
        host.RunUntilIdle(second);
        Assert.Equal(JsModuleStatus.Evaluated, dep.Status);
        Assert.Equal(41d, second.GetProperty(dep.GetNamespace(), "x").AsNumber);
    }

    /// <summary>
    /// A graph is linked by one artifact, however deep it is, and a dependency's handle is asked for when
    /// something needs it.
    /// </summary>
    /// <remarks>
    /// Asking for every module's handle as the graph linked compiled and verified the graph under each,
    /// which cost its size squared: this chain exhausted the realm's lifetime allowance and did not load.
    /// </remarks>
    [Fact]
    public async Task ADeepGraphLinksWithinTheRealmsAllowance()
    {
        const int depth = 150;
        var body = string.Concat(Enumerable.Range(0, 20).Select(n => $"function f{n}(a, b) {{ return a * {n} + b; }}\n"));
        var host = new Host();
        for (var n = 0; n < depth; n++)
        {
            var import = n + 1 < depth ? $"import {{ v as next }} from './m{n + 1}';\n" : "const next = 0;\n";
            host[$"mem:/m{n}"] = import + body + "export const v = next + 1;";
        }

        using var realm = ModuleRealm(out var map, host);
        var root = await host.Load(realm, map, "./m0");
        root.Evaluate();
        host.RunUntilIdle(realm);
        Assert.Equal(JsModuleStatus.Evaluated, root.Status);
        Assert.Equal(depth, realm.GetProperty(root.GetNamespace(), "v").AsNumber);

        // Asked for only now, after the graph ran, and still the instance the graph linked.
        Assert.True(map.TryGetModule(new JsModuleKey($"mem:/m{depth - 1}"), out var leaf));
        Assert.Equal(JsModuleStatus.Evaluated, leaf.Status);
        Assert.Equal(1d, realm.GetProperty(leaf.GetNamespace(), "v").AsNumber);
        Assert.True(leaf.GetNamespace() == leaf.GetNamespace());
    }

    /// <summary>
    /// The realm keeps every program it was given for good, so it is given a graph once: neither importing a
    /// module again nor asking for one of its dependencies brings the graph a second time.
    /// </summary>
    /// <remarks>
    /// A click handler that imports its dialog did, and ten clicks held ten copies of everything under it.
    /// </remarks>
    [Fact]
    public async Task AGraphIsHandedToTheRealmOnce()
    {
        var host = new Host
        {
            ["mem:/vendor"] = string.Concat(Enumerable.Range(0, 400).Select(n => $"export function f{n}(a, b) {{ return a * {n} + b; }}\n")),
            ["mem:/dialog"] = "import { f3 } from './vendor'; export const shown = f3(2, 1);",
            ["mem:/main"] = "export const open = () => import('./dialog');",
        };
        using var realm = ModuleRealm(out var map, host);
        var main = await host.Load(realm, map, "./main");
        main.Evaluate();
        host.RunUntilIdle(realm);
        var open = realm.GetProperty(main.GetNamespace(), "open");
        var sources = ((VmRealm)realm).Sources;

        long BytesFor(Action asking)
        {
            var before = sources.ModuleBytes;
            asking();
            host.RunUntilIdle(realm);
            return sources.ModuleBytes - before;
        }

        var graph = BytesFor(() => realm.Invoke(open, JsValue.Undefined));
        Assert.InRange(graph, 20_000, long.MaxValue);
        Assert.InRange(BytesFor(() => { for (var i = 0; i < 10; i++) realm.Invoke(open, JsValue.Undefined); }), 1, graph / 2);

        Assert.True(map.TryGetModule(new JsModuleKey("mem:/dialog"), out var dialog));
        Assert.Equal(JsModuleStatus.Evaluated, dialog.Status);
        Assert.Equal(7d, realm.GetProperty(dialog.GetNamespace(), "shown").AsNumber);
        Assert.True(map.TryGetModule(new JsModuleKey("mem:/vendor"), out var vendor));
        Assert.InRange(BytesFor(() => { vendor.Evaluate(); vendor.GetNamespace(); }), 1, graph / 10);
    }

    /// <summary>
    /// The promise of an evaluation settles when a drain is over, so a drain that a throwing job cut short still
    /// has something to do, and says so.
    /// </summary>
    [Fact]
    public async Task AnEvaluationThatFinishedIsPendingUntilADrainHasSettledIt()
    {
        var host = new Host { ["mem:/main"] = "export {};" };
        using var realm = ModuleRealm(out var map, host);
        var main = await host.Load(realm, map, "./main");
        Assert.False(realm.HasPendingJobs);
        var evaluated = main.Evaluate();
        realm.SetProperty(realm.Global, "evaluated", evaluated);
        realm.EvaluateHostScript("evaluated.then(() => { globalThis.told = true; });", "test:pending");
        realm.EnqueueJob(() => throw new InvalidOperationException("a job of the host's"));

        Assert.True(realm.HasPendingJobs);
        Assert.ThrowsAny<Exception>(() => realm.DrainJobs());
        Assert.True(realm.HasPendingJobs);
        Assert.Equal(JsModuleStatus.EvaluatingAsync, main.Status);

        Assert.Equal(1, realm.DrainJobs());
        Assert.False(realm.HasPendingJobs);
        Assert.Equal(JsModuleStatus.Evaluated, main.Status);
        Assert.True(realm.GetProperty(realm.Global, "told").AsBoolean);
    }

    /// <summary>A dependency nobody asked about says that it has finished, whatever its importer still waits for.</summary>
    [Fact]
    public async Task ADependencyNeedsNoPromiseToSayThatItFinished()
    {
        var host = new Host
        {
            ["mem:/util"] = "export const x = 1;",
            ["mem:/slow"] = "await null; export const y = 2;",
            ["mem:/main"] = "import './util'; import './slow'; await new Promise(() => {}); export {};",
        };
        using var realm = ModuleRealm(out var map, host);
        var main = await host.Load(realm, map, "./main");
        main.Evaluate();

        string Statuses() => string.Join(", ", new[] { "util", "slow", "main" }.Select(name =>
            map.TryGetModule(new JsModuleKey("mem:/" + name), out var module) ? $"{name} {module.Status}" : name + " is missing"));

        Assert.Equal("util Evaluated, slow EvaluatingAsync, main EvaluatingAsync", Statuses());
        host.RunUntilIdle(realm);
        Assert.Equal("util Evaluated, slow Evaluated, main EvaluatingAsync", Statuses());
    }

    /// <summary>A host that asks a module for its namespace from <c>Resolve</c> is refused, linked or not.</summary>
    [Fact]
    public async Task ANamespaceIsRefusedWhileTheHostIsResolving()
    {
        var host = new Host { ["mem:/main"] = "export const ok = 1;", ["mem:/other"] = "export const ok = 2;" };
        using var realm = ModuleRealm(out var map, host);
        var main = await host.Load(realm, map, "./main");
        Assert.True(main.GetNamespace().IsObject);

        host.OnResolve = () => main.GetNamespace();
        var failure = await Assert.ThrowsAsync<JsModuleException>(() => host.Load(realm, map, "./other"));
        Assert.IsType<InvalidOperationException>(failure.InnerException);
    }

    /// <summary>
    /// A graph is one artifact, whose format holds 65,535 constants, so two modules that each compile can be
    /// too much together. The host's load fails to link and a guest's import rejects; neither is left waiting.
    /// </summary>
    [Fact]
    public async Task AGraphThatCompilesOnlyInPartsFailsBothWaysToReachIt()
    {
        static string Strings(string prefix) =>
            "export const all = [" + string.Join(",", Enumerable.Range(0, 33_000).Select(n => $"'{prefix}{n}'")) + "];";

        var host = new Host { ["mem:/a"] = Strings("a"), ["mem:/main"] = "import './a';" + Strings("b") };
        using var realm = ModuleRealm(out var map, host);
        realm.EvaluateHostScript(
            "globalThis.outcome = 'pending'; import('./main').then(() => { outcome = 'loaded'; }, e => { outcome = e.name; });",
            "test:too-many-constants");
        host.RunUntilIdle(realm);
        Assert.Equal("SyntaxError", realm.GetProperty(realm.Global, "outcome").AsString);

        var failure = await Assert.ThrowsAsync<JsModuleException>(() => host.Load(realm, map, "./main"));
        Assert.Equal(JsModulePhase.Link, failure.Phase);
        Assert.Contains("65,535", failure.Message);

        // Alone, the other module is as good as ever.
        Assert.Equal(JsModuleStatus.Linked, (await host.Load(realm, map, "./a")).Status);
    }

    /// <summary>
    /// A realm whose instance has ended answers nothing any more, and its map can still be disposed: what
    /// waited in the realm has nobody left to wait for it.
    /// </summary>
    [Fact]
    public async Task TheMapOfARealmThatHasEndedCanBeDisposed()
    {
        var host = new Host { ["mem:/main"] = "await new Promise(() => {});", ["mem:/other"] = "export {};" };
        using var realm = ModuleRealm(out var map, host);
        var main = await host.Load(realm, map, "./main");
        main.Evaluate();
        realm.EvaluateHostScript("import('./other');", "test:ended");

        Assert.ThrowsAny<Exception>(() => realm.EvaluateHostScript("for (;;);", "test:ended"));
        Assert.ThrowsAny<Exception>(() => realm.EvaluateHostScript("1", "test:ended"));

        map.Dispose();
        Assert.Throws<ObjectDisposedException>(() => main.Status);
    }

    /// <summary>
    /// A finished load leaves nothing of the map on the token its caller passed, which may be a token that
    /// outlives the realm.
    /// </summary>
    [Fact]
    public void AFinishedLoadIsNotKeptAliveByItsCallersToken()
    {
        using var caller = new CancellationTokenSource();
        var module = LoadAndDispose(caller.Token);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(module.IsAlive);
        GC.KeepAlive(caller);
    }

    // Not inlined, so that nothing in the test's own frame keeps the module reachable.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference LoadAndDispose(CancellationToken cancellationToken)
    {
        var host = new Host { ["mem:/main"] = "export const ok = 1;" };
        using var realm = ModuleRealm(out var map, host);
        var loading = map.LoadAsync("./main", JsModuleReferrer.Host(null), cancellationToken).AsTask();
        host.RunUntilIdle(realm);
        return new WeakReference(loading.GetAwaiter().GetResult());
    }

    private static IJsRealm ModuleRealm(out IJsModuleMap map, Host host)
    {
        var realm = new VmEngineProvider().CreateRealm(JsRealmOptions.Default);
        map = ((IJsModules)realm).OpenModuleMap(host, new JsModuleOptions());
        return realm;
    }
}
#endif
