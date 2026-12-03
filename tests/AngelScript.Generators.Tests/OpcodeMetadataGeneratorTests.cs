using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using AngelScript.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace AngelScript.Generators.Tests;

public sealed class OpcodeMetadataGeneratorTests
{
    private static string Header => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "angelscript.h"));

    [Fact]
    public void GeneratedConsumerDecodesInstructionsAndStackEffects()
    {
        const string consumer = """
            using AngelScript.Execution;
            public static class Consumer
            {
                public static string Run()
                {
                    if (VmOpcodeMetadata.PointerSizeInDwords != 2 || VmOpcodeMetadata.ExecutableOpcodeCount != 201)
                        return "contract";
                    // Operand DWORDs deliberately have invalid opcode bytes: a wrong width cannot accidentally pass.
                    uint[] code = { (uint)VmOpcode.PshGPtr, 255, 255, (uint)VmOpcode.PshC4, 255,
                        (uint)VmOpcode.PopPtr, (uint)VmOpcode.PshC8, 255, 255,
                        (uint)VmOpcode.ALLOC, 255, 255, 255, (uint)VmOpcode.RET };
                    int[] sizes = { 3, 2, 1, 3, 4, 1 };
                    int[] deltas = { 2, 1, -2, 2, 0xffff, 0xffff };
                    VmOperandFormat[] formats = { VmOperandFormat.QW_ARG, VmOperandFormat.DW_ARG,
                        VmOperandFormat.NO_ARG, VmOperandFormat.QW_ARG, VmOperandFormat.QW_DW_ARG,
                        VmOperandFormat.W_ARG };
                    int pc = 0;
                    for (int i = 0; i < sizes.Length; i++)
                    {
                        if (!VmOpcodeMetadata.TryGet((byte)code[pc], out var info)) return "unknown " + pc;
                        if (info.Size != sizes[i] || info.StackDelta != deltas[i] || info.Format != formats[i])
                            return "metadata " + i;
                        pc += info.Size;
                    }
                    if (pc != code.Length || (byte)VmOpcode.PshGPtr != 1 || (byte)VmOpcode.ALLOC != 64)
                        return "boundary";
                    for (int i = 0; i < 201; i++)
                        if (!VmOpcodeMetadata.TryGet((byte)i, out var info) || info.Size < 1)
                            return "missing " + i;
                    if (VmOpcodeMetadata.TryGet(201, out _)) return "dummy";
                    return "ok";
                }
            }
            """;
        var run = Generate(consumer, Header);
        Assert.Empty(run.GeneratorDiagnostics.Where(d => d.Severity == DiagnosticSeverity.Error));
        using var stream = new MemoryStream();
        var emit = run.Compilation.Emit(stream);
        Assert.True(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        stream.Position = 0;
        var context = new AssemblyLoadContext("opcode-consumer", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(stream);
            Assert.Equal("ok", assembly.GetType("Consumer")!.GetMethod("Run")!.Invoke(null, null));
        }
        finally { context.Unload(); }
    }

    [Fact]
    public void HandlerValidationReportsMissingDuplicateAndUnknownHandlers()
    {
        const string source = """
            using AngelScript.Execution;
            [assembly: ValidateVmOpcodeHandlers]
            class Handlers
            {
                [VmOpcode("PopPtr")] static void First() { }
                [VmOpcode("PopPtr")] static void Duplicate() { }
                [VmOpcode("not_an_opcode")] static void Unknown() { }
                [VmOpcode("MAXBYTECODE")] static void Sentinel() { }
            }
            """;
        var diagnostics = Generate(source, Header).GeneratorDiagnostics;
        Assert.Single(diagnostics.Where(d => d.Id == "ASNET102" && d.GetMessage().Contains("PopPtr")));
        Assert.Equal(2, diagnostics.Count(d => d.Id == "ASNET103"));
        var missing = diagnostics.Where(d => d.Id == "ASNET101").ToArray();
        Assert.Equal(200, missing.Length);
        Assert.DoesNotContain(missing, d => d.GetMessage().Contains("'PopPtr'"));
        Assert.Contains(missing, d => d.GetMessage().Contains("'PshGPtr'"));
        Assert.All(diagnostics, d => Assert.Equal(DiagnosticSeverity.Error, d.Severity));
    }

    [Fact]
    public void CompleteHandlerSetPassesValidation()
    {
        var header = Header;
        var start = header.IndexOf("enum asEBCInstr", StringComparison.Ordinal);
        var end = header.IndexOf("};", start, StringComparison.Ordinal);
        Assert.True(start >= 0 && end > start);
        var names = System.Text.RegularExpressions.Regex.Matches(header[start..end],
                @"asBC_(\w+)\s*=\s*(\d+)")
            .Cast<System.Text.RegularExpressions.Match>()
            .Where(m => int.Parse(m.Groups[2].Value) < 201)
            .Select(m => m.Groups[1].Value).ToArray();
        Assert.Equal(201, names.Length);
        var methods = string.Join("\n", names.Select((name, i) =>
            $"[VmOpcode(\"{name}\")] static void Handler{i}() {{ }}"));
        var source = "using AngelScript.Execution; [assembly: ValidateVmOpcodeHandlers] class Handlers { " + methods + " }";
        var result = Generate(source, header);
        Assert.Empty(result.GeneratorDiagnostics);
        Assert.DoesNotContain(result.Compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void MissingHandlersAreOptInButInvalidRegisteredHandlersAreStillRejected()
    {
        const string source = """
            using AngelScript.Execution;
            class Handlers
            {
                [VmOpcode("PopPtr")] static void One() { }
                [VmOpcode("PopPtr")] static void Two() { }
                [VmOpcode("bogus")] static void Three() { }
            }
            """;
        var diagnostics = Generate(source, Header).GeneratorDiagnostics;
        Assert.DoesNotContain(diagnostics, d => d.Id == "ASNET101");
        Assert.Single(diagnostics.Where(d => d.Id == "ASNET102"));
        Assert.Single(diagnostics.Where(d => d.Id == "ASNET103"));
    }

    [Fact]
    public void DisabledGeneratorNeedsNoHeaderAndProducesNoDiagnosticsOrSources()
    {
        var result = Generate("public class Consumer { }", null, enabled: false);
        Assert.Empty(result.GeneratorDiagnostics);
        Assert.Empty(result.RunResult.Results.SelectMany(r => r.GeneratedSources));
    }

    [Fact]
    public void MissingOrMultipleHeadersAreErrors()
    {
        Assert.Contains(Generate("", null).GeneratorDiagnostics, d => d.Id == "ASNET100");
        Assert.Contains(Generate("", Header, extraHeader: Header).GeneratorDiagnostics, d => d.Id == "ASNET100");
    }

    [Fact]
    public void MalformedHeadersAreErrors()
    {
        var header = Header;
        string[] malformed =
        {
            "not a header",
            header.Replace("asBC_PshGPtr\t\t= 1", "asBC_PshGPtr\t\t= 0"),
            header.Replace("#define AS_PTR_SIZE 2", "#define AS_PTR_SIZE 1"),
            header.Replace("asBCINFO(PopPtr,\tNO_ARG,\t\t\t-AS_PTR_SIZE)", "asBCINFO(PopPtr, NO_ARG, unsupported)"),
            header.Replace("asBCINFO(ALLOC,\t\tPTR_DW_ARG", "asBCINFO(ALLOC, MISSING_FORMAT"),
        };
        foreach (var invalid in malformed)
        {
            Assert.NotEqual(header, invalid);
            var result = Generate("", invalid);
            Assert.Contains(result.GeneratorDiagnostics, d => d.Id == "ASNET100" && d.Severity == DiagnosticSeverity.Error);
            Assert.Empty(result.RunResult.Results.SelectMany(r => r.GeneratedSources));
        }
    }

    private static TestResult Generate(string source, string? header, bool enabled = true, string? extraHeader = null)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator).Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create("Consumer_" + Guid.NewGuid().ToString("N"),
            new[] { CSharpSyntaxTree.ParseText(source) }, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var files = new List<AdditionalText>();
        if (header is not null) files.Add(new HeaderText("angelscript.h", header));
        if (extraHeader is not null) files.Add(new HeaderText("other/angelscript.h", extraHeader));
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: new[] { new OpcodeMetadataGenerator().AsSourceGenerator() },
            additionalTexts: files.ToImmutableArray(),
            optionsProvider: new TestOptionsProvider(enabled));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        return new TestResult(output, diagnostics, driver.GetRunResult());
    }

    private sealed record TestResult(Microsoft.CodeAnalysis.Compilation Compilation, ImmutableArray<Diagnostic> GeneratorDiagnostics, GeneratorDriverRunResult RunResult);

    private sealed class HeaderText(string path, string content) : AdditionalText
    {
        public override string Path => path;
        public override SourceText GetText(CancellationToken cancellationToken = default) => SourceText.From(content, Encoding.UTF8);
    }

    private sealed class TestOptionsProvider(bool enabled) : AnalyzerConfigOptionsProvider
    {
        private readonly AnalyzerConfigOptions options = new TestOptions(enabled);
        public override AnalyzerConfigOptions GlobalOptions => options;
        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => options;
        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => options;
    }

    private sealed class TestOptions(bool enabled) : AnalyzerConfigOptions
    {
        public override bool TryGetValue(string key, out string value)
        {
            if (key == "build_property.AngelScriptGenerateOpcodeMetadata")
            {
                value = enabled ? "true" : "false";
                return true;
            }
            value = null!;
            return false;
        }
    }
}
