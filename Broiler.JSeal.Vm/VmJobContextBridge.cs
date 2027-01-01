using Broiler.VM.Profile.JavaScript;

namespace Broiler.JSeal.Vm;

/// <summary>The bridge of a realm whose host says which context each job of the guest's runs in.</summary>
/// <remarks>
/// A type of its own, because the profile asks a surface of this kind about every callback a guest
/// registers, and recognises one when the realm is handed over. A realm whose host has nothing to say is not
/// asked, and does not pay for it.
/// </remarks>
internal sealed class VmJobContextBridge(IJsJobContexts contexts) : VmHostBridge, IJsHostJobContexts
{
    /// <inheritdoc />
    /// <remarks>
    /// The profile ends the operation when this raises, and tells it only that the embedder did. The host's
    /// exception is kept for the crossing that made the operation, which says so (<see cref="VmHostBridge.Raised"/>).
    /// </remarks>
    public object? CaptureJobContext(JsHostRealm realm)
    {
        try
        {
            return contexts.Capture();
        }
        catch (Exception raised)
        {
            Raised = raised;
            throw;
        }
    }

    /// <inheritdoc />
    public void RunInJobContext(JsHostRealm realm, object? context, Action job) => contexts.Run(context, job);
}
