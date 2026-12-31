using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Broiler.JSeal.Vm;

/// <summary>Programs compiled from host script, kept so that the process compiles each once.</summary>
/// <remarks>
/// <para>
/// A host installs the same script of its own in every document's realm, and compiling it takes longer
/// than running it. A program is bytes that a realm verifies, runs and never writes to, and it depends on
/// nothing but the request that asked for it: the text, its name and whether it is forced strict.
/// </para>
/// <para>
/// <b>A page's scripts are not kept.</b> Every realm of the process shares this, and a page can measure how
/// long a script takes to load; from kept programs it could tell which scripts, and so which sites, had
/// been loaded before it.
/// </para>
/// <para>
/// A host may also put a script's text together at run time, so what is kept is bounded, and the least
/// recently used programs make room for new ones.
/// </para>
/// </remarks>
/// <param name="capacity">How many bytes of programs are kept.</param>
internal sealed class VmScriptCache(long capacity)
{
    /// <summary>What the process's realms share.</summary>
    internal static VmScriptCache Shared { get; } = new(16 * 1024 * 1024);

    private readonly Lock _gate = new();
    private readonly Dictionary<Key, LinkedListNode<(Key Key, byte[] Program)>> _programs = [];
    private readonly LinkedList<(Key Key, byte[] Program)> _byUse = new();
    private long _size;

    /// <summary>The SHA-256 of a request.</summary>
    internal readonly record struct Key(UInt128 First, UInt128 Second);

    internal static Key KeyOf(ReadOnlySpan<byte> request)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(request, hash);
        return MemoryMarshal.Read<Key>(hash);
    }

    /// <summary>How many programs are kept.</summary>
    internal int Count
    {
        get
        {
            lock (_gate)
                return _programs.Count;
        }
    }

    /// <summary>The program kept for a request, or <see langword="null"/>.</summary>
    internal byte[]? Find(Key key)
    {
        lock (_gate)
        {
            if (!_programs.TryGetValue(key, out var kept))
                return null;

            _byUse.Remove(kept);
            _byUse.AddFirst(kept);
            return kept.Value.Program;
        }
    }

    /// <summary>Keeps the program compiled for a request, unless it alone would exceed the capacity.</summary>
    internal void Keep(Key key, byte[] program)
    {
        if (program.Length > capacity)
            return;

        lock (_gate)
        {
            if (_programs.TryGetValue(key, out var previous))
                Forget(previous);

            _programs.Add(key, _byUse.AddFirst((key, program)));
            _size += program.Length;

            while (_size > capacity)
                Forget(_byUse.Last!);
        }
    }

    private void Forget(LinkedListNode<(Key Key, byte[] Program)> kept)
    {
        _byUse.Remove(kept);
        _programs.Remove(kept.Value.Key);
        _size -= kept.Value.Program.Length;
    }
}
