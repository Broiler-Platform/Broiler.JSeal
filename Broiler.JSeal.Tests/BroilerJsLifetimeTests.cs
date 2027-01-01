using Broiler.JavaScript.Engine;
using Broiler.JavaScript.Runtime;
using Broiler.JSeal.BroilerJs;

namespace Broiler.JSeal.Tests;

// Adoption is optional and only Broiler.JS exposes it; engine ownership belongs in this suite.
public class BroilerJsLifetimeTests
{
    [Fact]
    public void DisposingAnAdoptedRealmLeavesItsContextUsableAndRemovesItsPolicy()
    {
        using var context = new JSContext();
        var provider = new BroilerJsEngineProvider();
        Assert.True(provider.TryAdopt(context, new JsRealmOptions { AllowGuestEval = false }, out var adopted));
        using var realm = adopted;
        var ran = 0;
        realm.EnqueueJob(() => ran++);
        realm.Dispose();
        realm.Dispose();

        Assert.Throws<ObjectDisposedException>(() => realm.EvaluateHostScript("42", "test:disposed-adoption"));
        Assert.Throws<ObjectDisposedException>(() => realm.DrainJobs());
        Assert.Equal(0, ran);
        Assert.Equal(42, context.Eval("eval('42')").DoubleValue);
    }

    [Fact]
    public void AdoptingAnUnsupportedRealmAnswersFalseWithNoWrapper()
    {
        var provider = new BroilerJsEngineProvider();

        // IJsRealmAdoption.TryAdopt is [NotNullWhen(true)]: false must come with a null result.
        Assert.False(provider.TryAdopt(new object(), JsRealmOptions.Default, out var realm));
        Assert.Null(realm);
    }

    /// <summary>
    /// A host that needs its jobs told apart must hear that this engine cannot, adopting a context as when
    /// creating one: a realm that did not ask would run a frame's callbacks as the page.
    /// </summary>
    [Fact]
    public void AContextIsNotAdoptedForAHostThatNeedsItsJobsToldApart()
    {
        using var context = new JSContext();
        var options = new JsRealmOptions { JobContexts = new NoContexts() };

        var refusal = Assert.Throws<JsCapabilityUnavailableException>(() =>
            new BroilerJsEngineProvider().TryAdopt(context, options, out _));
        Assert.Equal(JsCapabilities.JobContexts, refusal.Missing);
    }

    private sealed class NoContexts : IJsJobContexts
    {
        public object? Capture() => null;
        public void Run(object? context, Action job) => job();
    }

    [Fact]
    public void DisposingAPermissiveWrapperDoesNotRemoveAnotherWrappersPolicy()
    {
        using var context = new JSContext();
        var provider = new BroilerJsEngineProvider();
        Assert.True(provider.TryAdopt(context, new JsRealmOptions { AllowGuestEval = false }, out var restricted));
        using var owner = restricted;
        Assert.True(provider.TryAdopt(context, JsRealmOptions.Default, out var permissive));
        using var wrapper = permissive;
        wrapper.Dispose();

        Assert.Throws<JsEngineException>(() => owner.EvaluateClassicScript("eval('42')", "test:retained-policy"));
        owner.Dispose();
        Assert.Equal(42, context.Eval("eval('42')").DoubleValue);
    }

    [Fact]
    public void DisposingAnAdoptedRealmPreservesTheHostsPromiseQueue()
    {
        var pump = new HostPump();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(pump);
        try
        {
            using var context = new JSContext(pump);
            var provider = new BroilerJsEngineProvider();
            Assert.True(provider.TryAdopt(context, JsRealmOptions.Default, out var adopted));
            using var realm = adopted;
            realm.EvaluateClassicScript("var settled = 0; Promise.resolve().then(function () { settled = 42; });", "test:host-queue");
            Assert.False(realm.HasPendingJobs);
            Assert.NotEmpty(pump.Jobs);

            realm.Dispose();
            Assert.Same(pump, SynchronizationContext.Current);
            Assert.Equal(0, context.Eval("settled").DoubleValue);
            while (pump.Jobs.TryDequeue(out var job)) job();
            Assert.Equal(42, context.Eval("settled").DoubleValue);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    /// <summary>
    /// An adopted realm never implements the module contract, even over an engine module context and
    /// even from a provider instance with the module gate set: the context keeps its own resolution
    /// and its pre-registered <c>module</c> specifier, which JSEAL cannot route through a host.
    /// </summary>
    [Fact]
    public void AnAdoptedModuleContextIsNotAModuleRealm()
    {
        using var context = new Broiler.JavaScript.Modules.JSModuleContext(null, enableClrIntegration: false);
        var provider = new BroilerJsEngineProvider { EnableModuleContract = true };

        Assert.True(provider.TryAdopt(context, JsRealmOptions.Default, out var adopted));
        using var realm = adopted!;
        Assert.False(realm is IJsModules);
        Assert.False(realm.Capabilities.HasFlag(JsCapabilities.Modules));

        // The created realm from the same instance does implement it, and still claims no flag.
        using var created = provider.CreateRealm(JsRealmOptions.Default);
        Assert.True(created is IJsModules);
        Assert.Equal(new BroilerJsEngineProvider().Capabilities, created.Capabilities);
    }

    private sealed class HostPump : SynchronizationContext, IJSJobPump
    {
        public Queue<Action> Jobs { get; } = new();
        public override void Post(SendOrPostCallback callback, object? state) => Jobs.Enqueue(() => callback(state));
    }
}
