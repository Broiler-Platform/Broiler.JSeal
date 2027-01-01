using System.Runtime.CompilerServices;
using Broiler.JSeal.BroilerJs;
using Broiler.JSeal.Vm;

namespace Broiler.JSeal.Tests;

/// <summary>
/// Names the Broiler.VM JSEAL provider so this build's conformance run includes it, once as a host gets it,
/// running machine code, and once interpreted, as an engine of its own: every shared case runs both ways.
/// </summary>
internal static class VmProviderRegistration
{
    [ModuleInitializer]
    internal static void Register()
    {
        BroilerJsEngineProvider.Register();
        VmEngineProvider.Register();
        JsEngineRegistry.Register(new VmEngineProvider(VmExecution.Interpreted) { Name = "broiler-vm-interpreted" });
    }
}

