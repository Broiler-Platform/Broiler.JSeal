using System.Runtime.CompilerServices;

using Broiler.VM.Profile.JavaScript;

namespace Broiler.JSeal.Vm;

/// <summary>Takes what host code raises into the guest as its throw, and a guest's throw out to the host.</summary>
/// <remarks>
/// <para>
/// <b>The profile carries the thrown value through guest frames and not what the host said of it.</b> A throw
/// made by <see cref="JsHostRealm.Throw"/> has the same words whatever the value, and they are what the host
/// gets back if no script catches it. So the text is kept here, by the value's identity, from the moment the
/// value is thrown.
/// </para>
/// <para>
/// <b>Nothing is read from the value</b>, whose <c>message</c> and <c>toString</c> may be the page's own code.
/// The text is used only where the profile's words come back. A script that catches the value and throws it
/// again has the profile read it there, and that reading stands: the script may have changed the value.
/// </para>
/// <para>
/// A thrown primitive has no identity to keep a text by, and keeps the profile's words.
/// </para>
/// </remarks>
internal static class VmThrow
{
    // Weak, as VmMarshal's boxes are: an entry lives as long as the guest object does.
    private static readonly ConditionalWeakTable<JsHostRef, Said> Texts = new();

    /// <summary>What the host said of a value it threw, and what the profile says of it instead.</summary>
    private sealed record Said(string Text, string Profile);

    /// <summary>The exception that has the guest see <paramref name="raised"/>'s value thrown.</summary>
    internal static JsHostThrowException ToGuest(JsHostRealm realm, JsEngineException raised)
    {
        var thrown = realm.Throw(VmMarshal.Unwrap(raised.Thrown));

        // The last throw of a value is the one that is on its way out, so it replaces an earlier one's text.
        if (thrown.Thrown.AsRef() is { } identity)
            Texts.AddOrUpdate(identity, new Said(raised.Message, thrown.Message));

        return thrown;
    }

    /// <summary>What a throw that reached the host says.</summary>
    internal static string TextOf(JsHostThrowException thrown) =>
        thrown.Thrown.AsRef() is { } identity && Texts.TryGetValue(identity, out var said) && thrown.Message == said.Profile
            ? said.Text
            : thrown.Message;
}
