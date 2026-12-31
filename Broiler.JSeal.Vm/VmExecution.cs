namespace Broiler.JSeal.Vm;

/// <summary>How the realms of a <see cref="VmEngineProvider"/> run their programs.</summary>
public enum VmExecution
{
    /// <summary>An interpreter reads the program's universal bytecode. It runs in any process.</summary>
    Interpreted,

    /// <summary>
    /// The processor runs machine code the VM writes from that bytecode as it verifies a program. It needs
    /// an x86-64 or ARM64 process that may make memory it has written executable.
    /// </summary>
    MachineCode,
}
