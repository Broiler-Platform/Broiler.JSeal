namespace Broiler.JSeal.Tests;

/// <summary>
/// <see cref="IJsRealm.RunTurn"/>, which makes one entry of many operations and must change nothing else,
/// and <see cref="IJsRealm.IsEntered"/>.
/// </summary>
public partial class JsealConformanceTests
{
    [Theory]
    [MemberData(nameof(Engines))]
    public void ATurnGivesEveryOperationTheAnswerItWouldHaveGiven(string engine)
    {
        using var realm = NewRealm(engine);
        var seen = new List<string>();

        realm.RunTurn(() =>
        {
            var node = realm.NewObject();
            for (var i = 0; i < 50; i++)
                realm.DefineValue(node, "m" + i, JsValue.Number(i));

            realm.DefineValue(realm.Global, "node", node);
            realm.DefineValue(node, "note", realm.NewMethod("note", (in JsCall call) =>
            {
                seen.Add(call.Realm.ToJsString(call[0]));
                return JsValue.Undefined;
            }, 1));

            Assert.Equal("1225", Eval(realm, "var sum = 0; for (var i = 0; i < 50; i++) sum += node['m' + i]; String(sum)"));

            // The queue is the host's to drain, in a turn as out of one.
            realm.EvaluateHostScript("Promise.resolve('reaction').then(node.note)", "test:turn");
            realm.EnqueueJob(() => seen.Add("host job"));
            Assert.Empty(seen);
            Assert.True(realm.HasPendingJobs);
        });

        Assert.Empty(seen);
        Assert.Equal(2, realm.DrainJobs());
        Assert.Equal(["reaction", "host job"], seen);
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public void WhatATurnThrowsLeavesItAsItWasThrown(string engine)
    {
        using var realm = NewRealm(engine);

        var defect = new InvalidOperationException("a defect of the host's");
        Assert.Same(defect, Assert.Throws<InvalidOperationException>(() => realm.RunTurn(() => throw defect)));

        var guest = Assert.Throws<JsEngineException>(() =>
            realm.RunTurn(() => realm.EvaluateHostScript("throw 42", "test:turn")));
        Assert.Equal(42d, guest.Thrown.AsNumber);
        Assert.Equal("test:turn", guest.SourceLabel);

        // And the realm is as usable as before either.
        Assert.False(realm.IsEntered);
        realm.RunTurn(() => Assert.Equal("3", Eval(realm, "String(1 + 2)")));
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public void ARealmIsEnteredByItsScriptAndByATurnAndByNothingElse(string engine)
    {
        using var realm = NewRealm(engine);
        using var other = NewRealm(engine);
        var seen = new List<string>();

        realm.DefineValue(realm.Global, "look", realm.NewMethod("look", (in JsCall _) =>
        {
            seen.Add($"in a host function: {realm.IsEntered}, the other: {other.IsEntered}");

            // Nested, a turn is only its body.
            realm.RunTurn(() => seen.Add($"in a turn in it: {realm.IsEntered}"));
            seen.Add($"after that turn: {realm.IsEntered}");

            // It is asked about a thread: this one is inside and that one is not.
            var elsewhere = new Thread(() => seen.Add($"on another thread meanwhile: {realm.IsEntered}"));
            elsewhere.Start();
            elsewhere.Join();
            return JsValue.Undefined;
        }));

        seen.Add($"before: {realm.IsEntered}");
        realm.EvaluateHostScript("look()", "test:entered");
        seen.Add($"after a script: {realm.IsEntered}");
        realm.RunTurn(() => realm.RunTurn(() => seen.Add($"in a turn in a turn: {realm.IsEntered}")));
        realm.EnqueueJob(() => seen.Add($"in a job: {realm.IsEntered}"));
        realm.DrainJobs();
        seen.Add($"after a drain: {realm.IsEntered}");

        Assert.Equal(
            [
                "before: False",
                "in a host function: True, the other: False",
                "in a turn in it: True",
                "after that turn: True",
                "on another thread meanwhile: False",
                "after a script: False",
                "in a turn in a turn: True",
                "in a job: True",
                "after a drain: False",
            ],
            seen);
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public void ATurnHasItsCallersExecutionContext(string engine)
    {
        using var realm = NewRealm(engine);
        var flowing = new AsyncLocal<string?> { Value = "the caller's" };
        string? inside = null;

        // The body may run on another thread than this one, which waits for it.
        realm.RunTurn(() => inside = flowing.Value);

        Assert.Equal("the caller's", inside);
    }

    [Theory]
    [MemberData(nameof(Engines))]
    public void ADisposedRealmTakesNoTurnAndIsEnteredByNobody(string engine)
    {
        using var realm = NewRealm(engine);
        var ran = false;
        realm.Dispose();

        Assert.Throws<ObjectDisposedException>(() => realm.RunTurn(() => ran = true));
        Assert.Throws<ObjectDisposedException>(() => realm.IsEntered);
        Assert.False(ran);
        Assert.Throws<ArgumentNullException>(() => NewRealm(engine).RunTurn(null!));
    }
}
