using System.Diagnostics;
using AngelScript;
using AngelScript.NativeCompiler;

using var engine = new ScriptEngine();
engine.RegisterStandardLibrary();
using var compiler = new NativeScriptCompiler(engine);
using var module = compiler.Compile("p", new ScriptSection("p", """
    int noop() { return 1; }
    int one() { return 1+1; }
    int loop10() { int x=0; for(int i=0;i<10;i++) x+=i; return x; }
    int arith() { int x=0; for(int i=0;i<200;i++) x+=i*3; return x; }
    """));
using var ctx = engine.CreateContext();

foreach (var name in new[]{"noop","one","loop10","arith"})
{
    var fn = module.GetFunction($"int {name}()");
    ctx.Prepare(fn); ctx.Execute(); ctx.GetReturnValue<int>();
    const int n = 200_000;
    for (int w = 0; w < 2; w++) {
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < n; i++) { ctx.Prepare(fn); ctx.Execute(); ctx.GetReturnValue<int>(); }
        sw.Stop();
        if (w == 1) Console.WriteLine($"{name,-8} {sw.Elapsed.TotalNanoseconds / n,10:F1} ns/call");
    }
}
// isolate Prepare cost: prepare once per iteration on an already-prepared context
{
    var fn = module.GetFunction("int noop()");
    const int n = 200_000;
    var sw = Stopwatch.StartNew();
    for (int i = 0; i < n; i++) { ctx.Prepare(fn); }
    sw.Stop();
    Console.WriteLine($"prepare-only {sw.Elapsed.TotalNanoseconds / n,10:F1} ns/call");
}
{
    var fn = module.GetFunction("int loop10()");
    const int n = 1_000_000;
    ctx.Prepare(fn); ctx.Execute();
    var sw = Stopwatch.StartNew();
    for (int i = 0; i < n; i++) { ctx.Execute(); ctx.GetReturnValue<int>(); }
    sw.Stop();
    Console.WriteLine($"execute-only(noop-ish loop10) {sw.Elapsed.TotalNanoseconds / n,10:F1} ns/call");
}
