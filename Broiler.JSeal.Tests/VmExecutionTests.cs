#if BROILER_VM_JS
using Broiler.JSeal.Vm;
using Broiler.VM.Ubc;

namespace Broiler.JSeal.Tests;

/// <summary>How the Broiler.VM provider's realms run their programs, and what a host is told of it.</summary>
/// <remarks>
/// That both ways give the same answers is the shared cases' to show, which run on "broiler-vm" and on
/// "broiler-vm-interpreted". Here is that the first really is machine code.
/// </remarks>
public class VmExecutionTests
{
    /// <summary>
    /// The systems this suite runs on let a process run code it has written. Where one does not, the shared
    /// cases would run interpreted twice, and that should be seen rather than pass for coverage.
    /// </summary>
    [Fact]
    public void TheRegisteredProviderRunsMachineCodeHere()
    {
        Assert.True(VmEngineProvider.CanRunMachineCode);

        var registered = Assert.IsType<VmEngineProvider>(JsEngineRegistry.Find("broiler-vm"));
        Assert.Equal(VmExecution.MachineCode, registered.Execution);
        Assert.Contains("machine code", registered.Description);
        Assert.Equal(VmExecution.MachineCode, new VmEngineProvider(VmExecution.MachineCode).Execution);
    }

    [Fact]
    public void AHostGetsTheWayItAsksFor()
    {
        var interpreted = new VmEngineProvider(VmExecution.Interpreted);
        Assert.Equal(VmExecution.Interpreted, interpreted.Execution);
        Assert.Contains("interpreted", interpreted.Description);
        Assert.Throws<ArgumentOutOfRangeException>(() => new VmEngineProvider((VmExecution)7));

        // The programs one form keeps are nothing the other can run.
        Assert.NotSame(VmForm.Interpreted.Scripts, VmForm.MachineCode!.Scripts);
    }

    /// <summary>
    /// Every way a program reaches a realm reaches the processor. An instruction is counted by what executed
    /// it: emitted code, a routine emitted code called for it, or a loop that read it to find out what to do.
    /// </summary>
    [Fact]
    public async Task EveryKindOfProgramRunsAsMachineCode()
    {
        const string Loop = "var sum = 0; for (let i = 0; i < 20000; i++) sum = (sum + i * 3) % 1000003;";
        var host = new BroilerJsModuleAdapterTests.Host { ["mem:/main"] = Loop + " export { sum };", ["mem:/late"] = Loop + " export { sum };" };

        (string Name, Func<IJsRealm, IJsModuleMap, Task> Run)[] programs =
        [
            ("host script", (realm, _) => Task.FromResult(realm.EvaluateHostScript(Loop, "test:machine"))),
            ("classic script", (realm, _) => Task.FromResult(realm.EvaluateClassicScript(Loop, "test:machine"))),
            ("dynamic source", (realm, _) => Task.FromResult(realm.EvaluateDynamicSource(Loop, "test:machine"))),
            ("eval", (realm, _) => Task.FromResult(realm.EvaluateClassicScript($"eval('{Loop}')", "test:machine"))),
            ("Function", (realm, _) => Task.FromResult(realm.EvaluateClassicScript($"Function('{Loop}')()", "test:machine"))),
            ("job", (realm, _) =>
            {
                realm.EvaluateClassicScript($"Promise.resolve().then(() => {{ {Loop} }})", "test:machine");
                return Task.FromResult(realm.DrainJobs());
            }),
            ("module", async (realm, map) => (await host.Load(realm, map, "./main")).Evaluate()),
            ("import()", (realm, _) =>
            {
                realm.EvaluateClassicScript("import('./late')", "test:machine");
                host.RunUntilIdle(realm);
                return Task.CompletedTask;
            }),
        ];

        foreach (var (name, run) in programs)
        {
            var counts = new UbcInstructionCounts();
            using var realm = new VmEngineProvider(VmForm.Counting(counts)!).CreateRealm(JsRealmOptions.Default);
            using var map = ((IJsModules)realm).OpenModuleMap(host, new JsModuleOptions());

            await run(realm, map);

            Assert.True(
                counts.Emitted > 100_000 && counts.Dispatched < counts.Emitted / 100,
                $"{name}: emitted {counts.Emitted}, routines {counts.Routines}, dispatched {counts.Dispatched}");
        }
    }
}
#endif
