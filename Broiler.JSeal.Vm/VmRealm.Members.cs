using Broiler.VM.Profile.JavaScript;

namespace Broiler.JSeal.Vm;

/// <summary>
/// <see cref="IJsMembers"/>: installing, reading and removing members, and the prototype link.
/// </summary>
/// <remarks>
/// <b>The flags are a permutation and nothing else.</b> Both sides carry the same three questions -
/// is it walked by an enumeration, may it be redefined, may it be assigned to - in a different bit
/// order, so this maps them one for one rather than approximating. Which of value or accessor a
/// member is stays out of the flags on both sides, because it is decided by which method installs
/// it.
/// </remarks>
internal partial class VmRealm
{
    /// <inheritdoc />
    public void DefineValue(
        JsValue target, string name, JsValue value, JsPropertyFlags flags = JsPropertyFlags.Default) =>
        InStep(
            (target: VmMarshal.Unwrap(target), name, value: VmMarshal.Unwrap(value), flags),
            static (realm, s) => realm.DefineValue(s.target, s.name, s.value, Attributes(s.flags)));

    /// <inheritdoc />
    public void DefineAccessor(
        JsValue target,
        string name,
        JsNativeFunction getter,
        JsNativeFunction? setter,
        JsPropertyFlags flags = JsPropertyFlags.Default)
    {
        ArgumentNullException.ThrowIfNull(getter);

        InStep(
            (target: VmMarshal.Unwrap(target), name, getter: Trampoline(getter), setter: setter is null ? null : Trampoline(setter), flags),
            static (realm, s) => realm.DefineAccessor(s.target, s.name, s.getter, s.setter, Attributes(s.flags)));
    }

    /// <inheritdoc />
    public void DefineIndex(
        JsValue target, uint index, JsValue value, JsPropertyFlags flags = JsPropertyFlags.Default) =>
        InStep(
            (target: VmMarshal.Unwrap(target), index, value: VmMarshal.Unwrap(value), flags),
            static (realm, s) => realm.DefineIndex(s.target, s.index, s.value, Attributes(s.flags)));

    /// <inheritdoc />
    public JsValue GetProperty(JsValue target, string name) =>
        InStep((target: VmMarshal.Unwrap(target), name), static (realm, s) => VmMarshal.Wrap(realm.GetProperty(s.target, s.name)));

    /// <inheritdoc />
    public JsValue GetIndex(JsValue target, uint index) =>
        InStep((target: VmMarshal.Unwrap(target), index), static (realm, s) => VmMarshal.Wrap(realm.GetIndex(s.target, s.index)));

    /// <inheritdoc />
    public void SetProperty(JsValue target, string name, JsValue value) =>
        InStep(
            (target: VmMarshal.Unwrap(target), name, value: VmMarshal.Unwrap(value)),
            static (realm, s) => realm.SetProperty(s.target, s.name, s.value));

    /// <inheritdoc />
    public bool HasProperty(JsValue target, string name) =>
        InStep((target: VmMarshal.Unwrap(target), name), static (realm, s) => realm.HasProperty(s.target, s.name));

    /// <inheritdoc />
    public bool DeleteProperty(JsValue target, string name) =>
        InStep((target: VmMarshal.Unwrap(target), name), static (realm, s) => realm.DeleteProperty(s.target, s.name));

    /// <inheritdoc />
    public IReadOnlyList<string> OwnPropertyNames(JsValue target) =>
        InStep(VmMarshal.Unwrap(target), static (realm, target) => realm.OwnPropertyNames(target));

    /// <inheritdoc />
    public void SetPrototype(JsValue target, JsValue prototype) =>
        InStep(
            (target: VmMarshal.Unwrap(target), prototype: VmMarshal.Unwrap(prototype)),
            static (realm, s) => realm.SetPrototype(s.target, s.prototype));

    /// <inheritdoc />
    public JsValue GetPrototype(JsValue target) =>
        InStep(VmMarshal.Unwrap(target), static (realm, target) => VmMarshal.Wrap(realm.GetPrototype(target)));

    /// <summary>JSEAL's attribute bits as the VM realm spells them.</summary>
    private static JsHostPropertyFlags Attributes(JsPropertyFlags flags)
    {
        var mapped = JsHostPropertyFlags.None;

        if ((flags & JsPropertyFlags.Enumerable) != 0)
            mapped |= JsHostPropertyFlags.Enumerable;

        if ((flags & JsPropertyFlags.Configurable) != 0)
            mapped |= JsHostPropertyFlags.Configurable;

        if ((flags & JsPropertyFlags.Writable) != 0)
            mapped |= JsHostPropertyFlags.Writable;

        return mapped;
    }
}

