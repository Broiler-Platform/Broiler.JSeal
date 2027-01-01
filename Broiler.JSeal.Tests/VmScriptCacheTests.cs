#if BROILER_VM_JS
using Broiler.JSeal.Vm;
using Broiler.VM.Profile.JavaScript.Compiler;
using Broiler.VM.Profile.JavaScript.Format;

namespace Broiler.JSeal.Tests;

/// <summary>
/// Which programs the Broiler.VM provider keeps for the process's later realms, and for how long.
/// </summary>
/// <remarks>
/// That a realm runs a kept program instead of compiling is shown by keeping one that says something else
/// than the text it is kept for.
/// </remarks>
public class VmScriptCacheTests
{
    private const string Label = "test:kept";

    [Fact]
    public void AHostScriptIsCompiledOnceForEveryRealmOfTheProcess()
    {
        var kept = new VmScriptCache(1 << 20);

        Assert.Equal("compiled", InANewRealm(kept, realm => realm.EvaluateHostScript("('compiled')", Label)));
        Assert.Equal(1, kept.Count);
        Assert.NotNull(kept.Find(Request("('compiled')")));

        kept.Keep(Request("('compiled')"), Program("('kept')"));
        Assert.Equal("kept", InANewRealm(kept, realm => realm.EvaluateHostScript("('compiled')", Label)));
        Assert.Equal(1, kept.Count);
    }

    [Fact]
    public void ThePagesOwnScriptsAreNeitherKeptNorAnsweredFromWhatIs()
    {
        // How long a script takes to load is something a page can measure, so a page must not find the
        // programs of the pages before it.
        var kept = new VmScriptCache(1 << 20);

        Assert.Equal("a page's", InANewRealm(kept, realm => realm.EvaluateClassicScript("(\"a page's\")", Label)));
        Assert.Equal("a page's", InANewRealm(kept, realm => realm.EvaluateDynamicSource("(\"a page's\")", Label)));
        Assert.Equal("a page's", InANewRealm(kept, realm => realm.EvaluateClassicScript("eval('(\"a page\\'s\")')", Label)));
        Assert.Equal(0, kept.Count);

        kept.Keep(Request("(\"a page's\")"), Program("('kept')"));
        Assert.Equal("a page's", InANewRealm(kept, realm => realm.EvaluateClassicScript("(\"a page's\")", Label)));

        // Nor is what a host script asks to have compiled at run time, which may hold anything.
        Assert.Equal("3", InANewRealm(kept, realm => realm.EvaluateHostScript("eval('1 + 2')", Label)));
        Assert.Equal(2, kept.Count);
        Assert.NotNull(kept.Find(Request("eval('1 + 2')")));
    }

    [Fact]
    public void TheNameAndTheStrictnessOfAScriptArePartOfWhatIsKept()
    {
        const string Text = "(function () { return this === undefined ? 'strict' : 'sloppy'; })()";
        var kept = new VmScriptCache(1 << 20);

        Assert.Equal("sloppy", InANewRealm(kept, realm => realm.EvaluateHostScript(Text, Label)));
        Assert.Equal(
            "strict",
            InANewRealm(kept, realm => realm.EvaluateHostScript(Text, Label), new JsRealmOptions { ForceStrictMode = true }));
        Assert.Equal("sloppy", InANewRealm(kept, realm => realm.EvaluateHostScript(Text, "test:another-name")));
        Assert.Equal(3, kept.Count);
    }

    [Fact]
    public void AScriptThatDoesNotCompileIsReportedWithItsPositionEveryTime()
    {
        var kept = new VmScriptCache(1 << 20);

        for (var i = 0; i < 2; i++)
        {
            var failure = Assert.Throws<JsEngineException>(() =>
                InANewRealm(kept, realm => realm.EvaluateHostScript("var ok = 1;\nvar 2bad;", Label)));

            Assert.Equal(Label, failure.SourceLabel);
            Assert.Equal(2, failure.SourceLine);
        }

        Assert.Equal(0, kept.Count);
    }

    [Fact]
    public void TheLeastRecentlyUsedProgramsMakeRoom()
    {
        var kept = new VmScriptCache(100);
        kept.Keep(Request("a"), new byte[40]);
        kept.Keep(Request("b"), new byte[40]);
        Assert.NotNull(kept.Find(Request("a")));

        kept.Keep(Request("c"), new byte[40]);
        Assert.NotNull(kept.Find(Request("a")));
        Assert.Null(kept.Find(Request("b")));
        Assert.NotNull(kept.Find(Request("c")));

        // One that would leave room for nothing else is not kept, and what is there stays.
        kept.Keep(Request("d"), new byte[101]);
        Assert.Null(kept.Find(Request("d")));
        Assert.Equal(2, kept.Count);

        // One kept again replaces what it was, size included.
        kept.Keep(Request("a"), new byte[60]);
        Assert.Equal(60, kept.Find(Request("a"))!.Length);
        Assert.Equal(2, kept.Count);
        kept.Keep(Request("e"), new byte[1]);
        Assert.Null(kept.Find(Request("c")));
        Assert.Equal(2, kept.Count);
    }

    private static string InANewRealm(VmScriptCache kept, Func<IJsRealm, JsValue> evaluate, JsRealmOptions? options = null)
    {
        using var realm = new VmEngineProvider(VmForm.Interpreted) { Scripts = kept }.CreateRealm(options ?? JsRealmOptions.Default);
        return realm.ToJsString(evaluate(realm));
    }

    /// <summary>What the profile sends for a host script that is not forced strict.</summary>
    private static VmScriptCache.Key Request(string text) =>
        VmScriptCache.KeyOf(JsFormat.ScriptRequest(JsFormat.ScriptRequestFlags.None, Label, text));

    private static byte[] Program(string text)
    {
        var compiled = JsCompiler.Compile([new JsScriptUnit("main", text, SliceParseOptions.Script)]).Artifact!;
        Assert.True(VmForm.Interpreted.TryPut(compiled, out var program, out var refusal), refusal);
        return program;
    }
}
#endif
