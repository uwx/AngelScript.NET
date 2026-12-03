using System.Collections.Immutable;
using System.Runtime.Loader;
using AngelScript.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace AngelScript.Generators.Tests;

public sealed class VmDispatchGeneratorTests
{
    [Fact]
    public void BothDispatchersExecuteSharedHandlersAndBoundChunks()
    {
        const string source = """
            using System;
            namespace AngelScript.Execution
            {
                [AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
                internal sealed class VmOpcodeAttribute : Attribute { public VmOpcodeAttribute(string name) { } }
                internal enum VmOpcode : byte { Add, Branch, Stop, SUSPEND }
                internal enum VmExit { Continue, Stop }
                internal enum VmRunStatus { Running, Stopped }
                internal sealed class VmState
                {
                    internal VmMachine Machine;
                    internal byte Instruction;
                    internal VmRunStatus Status;
                    internal int Pc;
                    internal VmState(VmMachine machine) { Machine = machine; }
                }
                internal sealed unsafe partial class VmMachine
                {
                    private readonly VmState state;
                    private int count, finishes, prepares, firstDepth, maxDepth, suspends;
                    private bool stopped;
                    private bool singleStep;
                    internal VmMachine() { state = new VmState(this); }
                    [VmOpcode("Add"), VmOpcode("Branch")]
                    private void Advance(VmOpcode opcode)
                    {
                        ++count;
                        if (count == 1) firstDepth = new System.Diagnostics.StackTrace().FrameCount;
                        if (count == 64 || count == 65 || count == 128)
                            maxDepth = Math.Max(maxDepth, new System.Diagnostics.StackTrace().FrameCount);
                        state.Instruction = (byte)(opcode == VmOpcode.Add ? VmOpcode.Branch : VmOpcode.Add);
                    }
                    [VmOpcode("Stop")]
                    private void Stop(VmOpcode opcode) { stopped = true; state.Status = VmRunStatus.Stopped; }
                    // The generated SUSPEND fast path advances Pc itself and only
                    // queries this hook; FinishInstruction is still the sole stop.
                    internal bool CheckRequests() { ++suspends; return false; }
                    private bool FinishInstruction() { ++finishes; return !stopped; }
                    // Generated loops consult this cheap predicate before the
                    // preparation call; always true keeps every boundary observed.
                    private bool NeedsPreparation() => true;
                    private bool PrepareNextInstruction() { ++prepares; return true; }
                    private Exception UnknownOpcode() => new InvalidOperationException();
                    internal static string Run(bool threaded)
                    {
                        var machine = new VmMachine();
                        for (int chunk = 0; chunk < 2; ++chunk)
                        {
                            var exit = threaded ? DispatchThreaded(machine.state, 64) : DispatchSwitch(machine.state, 64);
                            if (exit != VmExit.Continue || machine.count != (chunk + 1) * 64) return "budget";
                        }
                        if (machine.finishes != 0 || machine.prepares != 126) return "boundaries";
                        if (machine.maxDepth - machine.firstDepth > 140) return "stack";
                        machine.state.Instruction = (byte)VmOpcode.Stop;
                        var stopped = threaded ? DispatchThreaded(machine.state, 64) : DispatchSwitch(machine.state, 64);
                        return stopped == VmExit.Stop && machine.finishes == 1 && machine.prepares == 126 ? "ok" : "stop";
                    }
                }
            }
            public static class Consumer
            {
                public static string Run() => AngelScript.Execution.VmMachine.Run(false) + "/" + AngelScript.Execution.VmMachine.Run(true);
            }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("DispatchConsumer_" + Guid.NewGuid().ToString("N"),
            new[] { CSharpSyntaxTree.ParseText(source) }, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(new VmDispatchGenerator().AsSourceGenerator());
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        Assert.Empty(diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        var generated = Assert.Single(driver.GetRunResult().Results).GeneratedSources.Single().SourceText.ToString();
        Assert.Contains("return Thread_Add(state, remaining)", generated);
        Assert.Contains("return DispatchThreaded(state, remaining)", generated);
        using var stream = new MemoryStream();
        var emit = output.Emit(stream);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        stream.Position = 0;
        var context = new AssemblyLoadContext("dispatch-consumer", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(stream);
            Assert.Equal("ok/ok", assembly.GetType("Consumer")!.GetMethod("Run")!.Invoke(null, null));
        }
        finally { context.Unload(); }
    }
}
