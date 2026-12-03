namespace AngelScript.Tests;

public sealed class ScriptEngineOptionsTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void StackAndDepthLimitsRejectNonPositiveValues(int value)
    {
        var options = new ScriptEngineOptions();
        Assert.Throws<ArgumentOutOfRangeException>(() => options.MaxStackBytes = value);
        Assert.Throws<ArgumentOutOfRangeException>(() => options.MaxCallDepth = value);
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Auto)]
    [InlineData(ScriptDispatchMode.Switch)]
    [InlineData(ScriptDispatchMode.Threaded)]
    public void DocumentedDispatchModesExecuteAndAgree(ScriptDispatchMode mode)
    {
        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        using var compiler = new AngelScript.NativeCompiler.NativeScriptCompiler(engine);
        using var module = compiler.Compile("auto_mode", new ScriptSection("test", "int run() { int total=0; for(int i=0;i<100;i++) total+=i; return total; }"));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(4950, context.GetReturnValue<int>());
    }

    [Fact]
    public void DispatchRejectsUndefinedModes()
    {
        var options = new ScriptEngineOptions();
        Assert.Throws<ArgumentOutOfRangeException>(() => options.DispatchMode = (ScriptDispatchMode)42);
    }
}
