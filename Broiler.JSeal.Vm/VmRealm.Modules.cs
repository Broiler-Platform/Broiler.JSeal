using Broiler.VM.Profile.JavaScript;

namespace Broiler.JSeal.Vm;

/// <summary>
/// <see cref="IJsModules"/>: the one map a realm may open, and the rule that keeps the host out of the
/// realm while it is resolving or loading.
/// </summary>
internal partial class VmRealm
{
    private VmModuleMap? _moduleMap;
    private bool _moduleMapOpened;
    private int _moduleHostCalls;

    /// <summary>Whether the realm has been disposed, for work that must quietly do nothing afterwards.</summary>
    internal bool IsDisposed => _disposed;

    /// <summary>The bridge, for the map's captured intrinsic and its own loader identity.</summary>
    internal VmHostBridge Bridge => _bridge;

    /// <summary>The source provider, which answers the map's module requests.</summary>
    internal VmSourceProvider Sources => _sources;

    /// <inheritdoc />
    public IJsModuleMap OpenModuleMap(IJsModuleHost host, JsModuleOptions options)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(options);
        ThrowIfDisposed();
        ThrowIfInModuleHost();

        if (_moduleMapOpened)
            throw new InvalidOperationException("This realm already opened its module map; a realm has at most one.");

        _moduleMapOpened = true;
        _moduleMap = new VmModuleMap(this, host, options);
        _sources.Modules = _moduleMap;
        _bridge.Loader = _moduleMap;
        return _moduleMap;
    }

    /// <summary>
    /// Marks a call into the host's <see cref="IJsModuleHost"/>. While one is on the stack, every realm
    /// operation throws <see cref="InvalidOperationException"/> instead of entering the VM.
    /// </summary>
    internal ModuleHostCall EnterModuleHost() => new(this);

    internal void ThrowIfInModuleHost()
    {
        if (_moduleHostCalls != 0)
        {
            throw new InvalidOperationException(
                "The module host called back into the realm from Resolve or LoadAsync. Queue the work " +
                "with IJsModuleHost.QueueRealmTask instead.");
        }
    }

    internal readonly struct ModuleHostCall : IDisposable
    {
        private readonly VmRealm _realm;

        internal ModuleHostCall(VmRealm realm)
        {
            _realm = realm;
            realm._moduleHostCalls++;
        }

        public void Dispose() => _realm._moduleHostCalls--;
    }
}
