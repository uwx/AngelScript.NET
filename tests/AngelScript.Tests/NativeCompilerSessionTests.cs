using System.Text;
using AngelScript.NativeCompiler;

namespace AngelScript.Tests;

public sealed class NativeCompilerSessionTests
{
    [Fact]
    public void CompilesWithoutRunningGlobalsAndPreservesEarlierModulesAfterErrors()
    {
        using var session = new NativeCompilerSession();
        session.Register(Request(writer =>
        {
            writer.Write(1u); writer.Write(1u);
            writer.Write(3u); writer.Write(0ul); writer.Write(1ul);
            WriteString(writer, ""); WriteString(writer, "int host()");
        }));
        session.Compile(Compile("one", "int value = host(); int f() { return value; }"));
        var error = Assert.Throws<NativeCompilerFailure>(() => session.Compile(Compile("bad", "int broken( {")));
        Assert.Equal(2, error.Status);
        Assert.Contains("error", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(3, Assert.Throws<NativeCompilerFailure>(() => session.Compile(Compile("one", "int f() { return 1; }"))).Status);
        session.Compile(Compile("bad", "int f() { return 1; }"));
        session.DiscardModule("bad"u8);
        session.Compile(Compile("bad", "int f() { return 2; }"));
        Assert.Equal(3, Assert.Throws<NativeCompilerFailure>(() => session.Compile(Compile("one", "int f() { return 1; }"))).Status);
    }

    [Fact]
    public void CompilerDiagnosticsPreserveSectionAndLocationAfterSessionDisposal()
    {
        const string section = "odd):\nsection";
        NativeCompilerFailure error;
        using (var session = new NativeCompilerSession())
        {
            byte[] request = Request(writer =>
            {
                writer.Write(1u); WriteString(writer, "bad"); writer.Write(1u);
                WriteString(writer, section); WriteString(writer, "int broken( {");
            });
            error = Assert.Throws<NativeCompilerFailure>(() => session.Compile(request));
            session.Compile(Compile("good", "int f() { return 1; }"));
        }
        ScriptCompilationException publicError = error;
        var diagnostic = publicError.Diagnostics.First(d => d.Severity == ScriptDiagnosticSeverity.Error && d.Section == section);
        Assert.Equal(1, diagnostic.Line);
        Assert.True(diagnostic.Column > 0);
        Assert.NotEmpty(diagnostic.Message);
    }

    [Fact]
    public void CopiesCompleteLongDiagnosticsWithoutRepeatingCompilation()
    {
        using var session = new NativeCompilerSession();
        var source = string.Join('\n', Enumerable.Range(0, 100).Select(i => $"int value{i} = ;"));
        var error = Assert.Throws<NativeCompilerFailure>(() => session.Compile(Compile("bad", source)));
        Assert.Equal(2, error.Status);
        Assert.True(Encoding.UTF8.GetByteCount(error.Message) > 1024);
        Assert.Contains("error", error.Message, StringComparison.OrdinalIgnoreCase);
        session.Compile(Compile("bad", "int f() { return 1; }"));
    }

    [Fact]
    public void IndependentCompilersCanRegisterAndCompileInParallel()
    {
        Parallel.For(0, 32, index =>
        {
            using var session = new NativeCompilerSession();
            session.Register(Request(writer =>
            {
                writer.Write(1u); writer.Write(1u);
                writer.Write(6u); writer.Write(0ul); writer.Write(0ul);
                WriteString(writer, ""); WriteString(writer, "");
            }));
            session.Compile(Compile("parallel", $"string text = \"value{index}\"; uint size() {{ return text.length(); }}"));
            byte[] snapshot = session.GetSnapshot("parallel"u8);
            Assert.True(snapshot.AsSpan(0, 4).SequenceEqual("ASNM"u8));
            var reference = NativeReference.Execute($"int size() {{ string text=\"value{index}\"; return text.length(); }}", "int size()", []);
            Assert.Equal(0, reference.State);
            Assert.Equal((ulong)$"value{index}".Length, reference.Value);
        });
    }

    [Fact]
    public void SnapshotCopiesRawConstantsAndSurvivesCompilerDisposal()
    {
        byte[] image;
        ulong fingerprint;
        using (var session = new NativeCompilerSession())
        {
            session.Register(Request(writer =>
            {
                writer.Write(1u); writer.Write(1u);
                writer.Write(6u); writer.Write(0ul); writer.Write(0ul);
                WriteString(writer, ""); WriteString(writer, "");
            }));
            session.Compile(Compile("strings", "string value = \"é\\0x\"; uint size() { return value.length(); }"));
            var validated = session.ReadImage("strings"u8, static (kind, id) => kind is >= 1 and <= 3 && id != 0);
            Assert.Equal("strings", validated.Module);
            Assert.Contains(validated.Constants, bytes => bytes.SequenceEqual(new byte[] { 0xc3, 0xa9, 0, (byte)'x' }));
            Assert.Throws<InvalidDataException>(() => session.ReadImage("strings"u8, static (_, _) => false));
            fingerprint = session.RegistrationFingerprint;
            image = session.GetSnapshot("strings"u8);
        }

        using var reader = new BinaryReader(new MemoryStream(image), Encoding.UTF8);
        Assert.Equal("ASNM", Encoding.ASCII.GetString(reader.ReadBytes(4)));
        Assert.Equal(1u, reader.ReadUInt32());
        Assert.Equal(23800u, reader.ReadUInt32());
        Assert.Equal("c81df254037524b18cd41a57805cfec76acd05bf", Encoding.ASCII.GetString(reader.ReadBytes(40)));
        Assert.Equal(8u, reader.ReadUInt32());
        Assert.Equal(1u, reader.ReadUInt32());
        Assert.Equal(1u, reader.ReadUInt32());
        Assert.True(reader.ReadUInt32() > 0);
        Assert.NotEqual(0ul, reader.ReadUInt64());
        Assert.Equal(fingerprint, reader.ReadUInt64());
        Assert.Equal("strings", Encoding.UTF8.GetString(ReadBlob(reader)));
        Assert.Single(ReadIds(reader));
        Assert.Single(ReadIds(reader));
        Assert.Empty(ReadIds(reader));
        Assert.NotEmpty(ReadRecords(reader));
        Assert.NotEmpty(ReadRecords(reader));
        Assert.Single(ReadRecords(reader));
        var constants = ReadRecords(reader);
        Assert.Contains(constants, value => value.SequenceEqual(new byte[] { 0xC3, 0xA9, 0, (byte)'x' }));
        Assert.Equal(reader.BaseStream.Length, reader.BaseStream.Position);
    }

    private static byte[] ReadBlob(BinaryReader reader)
    {
        int length = checked((int)reader.ReadUInt32());
        byte[] result = reader.ReadBytes(length);
        Assert.Equal(length, result.Length);
        return result;
    }

    private static uint[] ReadIds(BinaryReader reader) =>
        Enumerable.Range(0, checked((int)reader.ReadUInt32())).Select(_ => reader.ReadUInt32()).ToArray();

    private static byte[][] ReadRecords(BinaryReader reader) =>
        Enumerable.Range(0, checked((int)reader.ReadUInt32())).Select(_ => ReadBlob(reader)).ToArray();

    private static byte[] Compile(string module, string source) => Request(writer =>
    {
        writer.Write(1u); WriteString(writer, module); writer.Write(1u);
        WriteString(writer, "test"); WriteString(writer, source);
    });

    private static byte[] Request(Action<BinaryWriter> write)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true)) write(writer);
        return stream.ToArray();
    }

    private static void WriteString(BinaryWriter writer, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        writer.Write((uint)bytes.Length);
        writer.Write(bytes);
    }
}
