#if BROILER_VM_JS
using Broiler.JSeal.Vm;
using Broiler.VM;
using Broiler.VM.Abstractions;

namespace Broiler.JSeal.Tests;

/// <summary>
/// What a Broiler.VM realm may spend: anew for every entry into it, and what a host is told when one entry
/// spends more.
/// </summary>
public class VmAllowanceTests
{
    /// <summary>Enough for one of these entries, and not for three of them together.</summary>
    private const ulong Little = 5_000_000;

    private const string Work = "var n = 0; for (let i = 0; i < 100000; i++) n += i; n";
    private const double Worked = 4999950000d;

    public static IEnumerable<object[]> Executions => [[VmExecution.MachineCode], [VmExecution.Interpreted]];

    private static IJsRealm RealmWithLittle(VmExecution execution) =>
        new VmEngineProvider(execution) { InstructionsPerEntry = Little }.CreateRealm(JsRealmOptions.Default);

    /// <summary>
    /// A document lives as long as its tab, so what its tasks spend must not add up: here some forty times
    /// what one entry may have, by every way into a realm.
    /// </summary>
    [Theory]
    [MemberData(nameof(Executions))]
    public void EveryEntryHasAnAllowanceOfItsOwn(VmExecution execution)
    {
        using var realm = RealmWithLittle(execution);
        realm.EvaluateHostScript($"function work() {{ {Work}; return n; }}", "test:allowance");
        var work = realm.GetProperty(realm.Global, "work");

        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(Worked, realm.EvaluateHostScript(Work, "test:allowance").AsNumber);
            Assert.Equal(Worked, realm.EvaluateClassicScript(Work, "test:allowance").AsNumber);
            Assert.Equal(Worked, realm.EvaluateDynamicSource(Work, "test:allowance").AsNumber);
            Assert.Equal(Worked, realm.Invoke(work, JsValue.Undefined).AsNumber);
            realm.EvaluateHostScript("Promise.resolve().then(work)", "test:allowance");
            Assert.True(realm.DrainJobs() > 0);
        }
    }

    [Theory]
    [MemberData(nameof(Executions))]
    public void AScriptThatDoesNotEndEndsItsRealmAndSaysWhy(VmExecution execution)
    {
        using var realm = RealmWithLittle(execution);
        var calls = 0;
        var callback = realm.NewMethod("callback", (in JsCall _) => { calls++; return JsValue.Undefined; });
        realm.EnqueueJob(() => calls++);

        var ended = Assert.Throws<JsEngineException>(() => realm.EvaluateClassicScript("for (;;);", "test:endless"));
        Assert.True(ended.RealmEnded);
        Assert.True(ended.Thrown.IsMissing);
        Assert.Contains("5,000,000 instructions", ended.Message);

        // Nothing runs in it any more, and each attempt says the same: the first cause, not its consequence.
        foreach (var attempt in new Action[]
        {
            () => realm.EvaluateHostScript("1", "test:after-end"),
            () => realm.Invoke(callback, JsValue.Undefined),
            () => realm.GetProperty(realm.Global, "x"),
            () => realm.DrainJobs(),
            () => realm.RunTurn(() => calls++),
        })
        {
            var after = Assert.Throws<JsEngineException>(attempt);
            Assert.True(after.RealmEnded);
            Assert.Equal(ended.Message, after.Message);
        }

        Assert.Equal(0, calls);
        Assert.False(realm.IsEntered);

        // Another realm of the process is none the worse.
        using var other = RealmWithLittle(execution);
        Assert.Equal(Worked, other.EvaluateHostScript(Work, "test:allowance").AsNumber);
    }

    /// <summary>
    /// A host function that catches everything saves nothing: the entry ends all the same, and the host that
    /// made it is told.
    /// </summary>
    [Theory]
    [MemberData(nameof(Executions))]
    public void AHostFunctionThatCatchesEverythingDoesNotSaveTheRealm(VmExecution execution)
    {
        using var realm = RealmWithLittle(execution);
        realm.DefineValue(realm.Global, "run", realm.NewMethod("run", (in JsCall call) =>
        {
            try
            {
                call.Realm.Invoke(call[0], JsValue.Undefined);
            }
            catch (Exception)
            {
                // What a careless binding does.
            }

            return JsValue.Undefined;
        }));

        var ended = Assert.Throws<JsEngineException>(() =>
            realm.EvaluateClassicScript("run(function () { for (;;); }); 'the script went on'", "test:endless"));
        Assert.True(ended.RealmEnded);
        Assert.Contains("instructions", ended.Message);
    }

    /// <summary>A guest's throw and a host's own defect end nothing, and do not say that they did.</summary>
    [Theory]
    [MemberData(nameof(Executions))]
    public void AnOrdinaryFailureEndsNothing(VmExecution execution)
    {
        using var realm = RealmWithLittle(execution);

        var thrown = Assert.Throws<JsEngineException>(() => realm.EvaluateClassicScript("throw 42", "test:ordinary"));
        Assert.False(thrown.RealmEnded);
        Assert.Throws<InvalidOperationException>(() => realm.RunTurn(() => throw new InvalidOperationException()));
        Assert.Equal("RangeError", realm.ToJsString(realm.EvaluateClassicScript(
            "try { (function f() { f(); })(); } catch (e) { e.name }", "test:ordinary")));
        Assert.Equal(Worked, realm.EvaluateHostScript(Work, "test:allowance").AsNumber);
    }

    /// <summary>
    /// What a host gets without asking: instructions end an endless script in seconds, and time does not end
    /// one that waits, because a host function may be waiting for the user.
    /// </summary>
    [Fact]
    public void APagesAllowancesAreWhatTheGuideSays()
    {
        var profile = VmForm.Interpreted.Profile(new VmHostBridge());
        var allowances = VmAllowances.For(profile, VmAllowances.InstructionsPerEntry).ToDictionary(spec => spec.Dimension);

        Assert.Equal(10_000_000_000UL, allowances[VmBudgetDimension.Fuel].ExplicitValue);
        Assert.Equal(TimeSpan.FromHours(1).TotalMilliseconds, allowances[VmBudgetDimension.WallClock].ExplicitValue);

        // Of what an entry spends nothing adds up; what a realm holds is one amount for all of its life.
        foreach (var spec in allowances.Values)
        {
            Assert.Equal(
                (spec.Dimension, VmBudgetDimensions.ClassOf(spec.Dimension) is VmBudgetClass.Allowance),
                (spec.Dimension, spec.AllowanceMode is VmAllowanceMode.Replenishing));
        }
    }
}
#endif
