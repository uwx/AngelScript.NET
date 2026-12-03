using System.Text;
using System.Runtime.InteropServices;
using AngelScript.StandardLibrary;
using AngelScript.Compilation;
using AngelScript.Execution;
using AngelScript.NativeCompiler;
using AngelScript.Memory;

namespace AngelScript.Tests;

public sealed unsafe class StandardStringTests
{
    private const int SlotSize = 32;

    [Fact]
    public void StringBufferAccountingBalancesAfterReplacementAndDispose()
    {
        var allocations = new NativeAllocationTracker();
        using var strings = new Utf8StringStorage(allocations);
        byte* slot = stackalloc byte[SlotSize];
        Utf8StringStorage.Initialize(slot, SlotSize);
        strings.Assign(slot, "hello"u8);
        Assert.True(allocations.LiveBytes > 5);
        strings.Resize(slot, 20);
        Assert.True(allocations.TotalFreedBytes > 0);
        strings.Destroy(slot);
        Assert.Equal(0UL, allocations.LiveBytes);
        Assert.Equal(allocations.TotalAllocatedBytes, allocations.TotalFreedBytes);
    }

    [Fact]
    public void NativeCompiledStringsCopyConcatenateAndIndexUtf8Bytes()
    {
        using var engine = new ScriptEngine();
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("strings", new ScriptSection("strings", """
            int run() {
                string original = "é\0z";
                string copy = original;
                copy[1] = 128;
                string joined = copy + original;
                original = joined;
                return int(original.length()) * 100000 + int(original[1]) * 1000 + int(original[2]) * 100 + int(original[5]);
            }
            """));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(928169, context.GetReturnValue<int>());
    }

    [Fact]
    public void HostThunkUsesSharedUtf8StorageForArgumentsAndReturns()
    {
        const int stringId = 0x04000001;
        var type = new ImageType(stringId, 0, "string", "", 0, SlotSize, 0, false, "", -1,
            [], [], [], [], [], [], [], [], [], false, false, -1, [], [], null, -1, -1);
        var system = new ImageSystem(1, 1, 0, 0, false, false, 0, 0, false, false, 0, false, [], []);
        var parameter = new ImageParameter(new ImageDataType(stringId, 1), 1, "value", null);
        var function = new ImageFunction(1, "", -1, 0, -1, "convert", "", "string convert(const string &in)",
            new ImageDataType(stringId, 0), 0, [parameter], 0, 0, 2, 0, false, true, false, -1,
            [], [], system, null, -1, null);
        var image = new ModuleImage(new ImageAbi(8, 1, 1, 0, 0, 0, static (_, _) => true), "", [], [], [],
            [type], [function], [], []);
        using var strings = new Utf8StringStorage();
        using var linker = new RuntimeImageLinker(new StringTestServices(strings));
        var linkedImage = new LinkedImage(linker, image, [], [], [], []);
        var linkedFunction = new LinkedFunction(1, 0, 0, 0, 0, function, image);
        using var vm = new VmMachine(linkedImage, linkedFunction, 65536, 16);
        byte* input = stackalloc byte[SlotSize];
        byte* output = stackalloc byte[SlotSize];
        Utf8StringStorage.Initialize(input, SlotSize);
        Utf8StringStorage.Initialize(output, SlotSize);
        strings.Assign(input, "é\0猫"u8);
        uint* arguments = stackalloc uint[4];
        VmState.Write(arguments, (nint)output);
        VmState.Write(arguments + 2, (nint)input);
        vm.State.StackPointer = arguments;
        var binding = new VmHostBinding(&HostBindingTarget.Dispatch, new HostBindingTarget(&ConvertString, null), strings: strings);
        var call = new VmHostCall(vm, vm.State, linkedFunction, binding);
        HostBindingTarget.Dispatch(ref call);
        Assert.Equal("é\0猫!"u8.ToArray(), strings.AsBytes(output).ToArray());
        Assert.Equal("é\0猫"u8.ToArray(), strings.AsBytes(input).ToArray());
        Assert.Equal(2, strings.ActiveBuffers);
        strings.Destroy(input);
        strings.Destroy(output);
        Assert.Equal(0, strings.ActiveBuffers);
    }

    private static void ConvertString(ref HostCall call)
    {
        string value = call.GetStringArgument(0);
        call.SetStringReturn("temporary");
        call.SetStringReturn(value + "!");
    }

    private sealed class StringTestServices(Utf8StringStorage strings) : IRuntimeImageServices
    {
        public int ResolveSystem(ImageSystem system) => checked((int)system.Id - 1);
        public nint CreateStringConstant(ReadOnlySpan<byte> bytes)
        {
            void* slot = NativeMemory.AllocZeroed(SlotSize);
            if (slot == null) throw new OutOfMemoryException();
            try { strings.Assign(slot, bytes); return (nint)slot; }
            catch { NativeMemory.Free(slot); throw; }
        }
        public void DestroyStringConstant(nint address)
        {
            strings.Destroy((void*)address);
            NativeMemory.Free((void*)address);
        }
    }

    [Fact]
    public void BytesAreUtf8AndMayContainNulAndBeMutated()
    {
        using var strings = new Utf8StringStorage();
        byte* slot = stackalloc byte[SlotSize];
        Utf8StringStorage.Initialize(slot, SlotSize);
        strings.Assign(slot, Encoding.UTF8.GetBytes("é\0z"));
        Assert.Equal(4, strings.Length(slot));
        Assert.Equal(new byte[] { 0xc3, 0xa9, 0, (byte)'z' }, strings.AsBytes(slot).ToArray());
        ref byte character = ref strings.At(slot, 1);
        Assert.True(strings.Contains((nuint)UnsafeAddress(ref character), 1));
        character = 0x80;
        Assert.Equal(new byte[] { 0xc3, 0x80, 0, (byte)'z' }, strings.AsBytes(slot).ToArray());
        strings.Destroy(slot);
        Assert.Equal(0, strings.ActiveBuffers);
    }

    private static void* UnsafeAddress(ref byte value) => System.Runtime.CompilerServices.Unsafe.AsPointer(ref value);

    [Fact]
    public void CopyAssignmentAndConcatenationOwnIndependentStorageAndSupportAliasing()
    {
        using var strings = new Utf8StringStorage();
        byte* a = stackalloc byte[SlotSize];
        byte* b = stackalloc byte[SlotSize];
        Utf8StringStorage.Initialize(a, SlotSize);
        Utf8StringStorage.Initialize(b, SlotSize);
        strings.Assign(a, "a\0b"u8);
        strings.Copy(b, a);
        strings.At(a, 0) = (byte)'x';
        Assert.Equal("a\0b"u8.ToArray(), strings.AsBytes(b).ToArray());
        void* originalAddress = UnsafeAddress(ref strings.At(b, 0));
        strings.Copy(b, b);
        Assert.Equal((nuint)originalAddress, (nuint)UnsafeAddress(ref strings.At(b, 0)));
        strings.Concatenate(a, a, b);
        Assert.Equal("x\0ba\0b"u8.ToArray(), strings.AsBytes(a).ToArray());
        strings.Insert(b, 1, b);
        Assert.Equal("aa\0b\0b"u8.ToArray(), strings.AsBytes(b).ToArray());
        strings.Destroy(a);
        Assert.Equal(1, strings.ActiveBuffers);
        Assert.Equal("aa\0b\0b"u8.ToArray(), strings.AsBytes(b).ToArray());
        strings.Destroy(b);
        strings.Destroy(b);
        Assert.Equal(0, strings.ActiveBuffers);
    }

    [Fact]
    public void ResizeSubstringAndEraseFollowNativeByteRules()
    {
        using var strings = new Utf8StringStorage();
        byte* a = stackalloc byte[SlotSize];
        byte* b = stackalloc byte[SlotSize];
        Utf8StringStorage.Initialize(a, SlotSize);
        Utf8StringStorage.Initialize(b, SlotSize);
        strings.Assign(a, "abcdef"u8);
        strings.Resize(a, 2);
        strings.Resize(a, 5);
        Assert.Equal(new byte[] { (byte)'a', (byte)'b', 0, 0, 0 }, strings.AsBytes(a).ToArray());
        strings.Substring(b, a, 1, -4);
        Assert.Equal(new byte[] { (byte)'b', 0, 0, 0 }, strings.AsBytes(b).ToArray());
        strings.Substring(b, b, 1, 2);
        Assert.Equal(new byte[] { 0, 0 }, strings.AsBytes(b).ToArray());
        strings.Substring(b, a, 99);
        Assert.Empty(strings.AsBytes(b).ToArray());
        strings.Erase(a, 1, -1);
        Assert.Equal("a"u8.ToArray(), strings.AsBytes(a).ToArray());
        strings.Erase(a, 1);
        Assert.Equal("a"u8.ToArray(), strings.AsBytes(a).ToArray());
        strings.Destroy(a);
        strings.Destroy(b);
    }

    [Fact]
    public void SearchUsesBytePositionsAndNativeStartConventions()
    {
        using var strings = new Utf8StringStorage();
        byte* a = stackalloc byte[SlotSize];
        byte* b = stackalloc byte[SlotSize];
        Utf8StringStorage.Initialize(a, SlotSize);
        Utf8StringStorage.Initialize(b, SlotSize);
        strings.Assign(a, new byte[] { 0xc3, 0xa9, 0, 0xc3, 0xa9 });
        strings.Assign(b, new byte[] { 0xc3, 0xa9 });
        Assert.Equal(0, strings.FindFirst(a, b));
        Assert.Equal(3, strings.FindFirst(a, b, 1));
        Assert.Equal(3, strings.FindLast(a, b));
        Assert.Equal(0, strings.FindLast(a, b, 2));
        Assert.Equal(1, strings.FindFirstOf(a, b, 1));
        Assert.Equal(4, strings.FindLastOf(a, b));
        Assert.Equal(2, strings.FindFirstOf(a, b, invert: true));
        Assert.Equal(2, strings.FindLastOf(a, b, invert: true));
        strings.Assign(b, ReadOnlySpan<byte>.Empty);
        Assert.Equal(5, strings.FindFirst(a, b, 5));
        Assert.Equal(-1, strings.FindFirst(a, b, 6));
        Assert.Equal(5, strings.FindLast(a, b));
        Assert.Equal(2, strings.FindLast(a, b, 2));
        Assert.Equal(-1, strings.FindFirstOf(a, b));
        Assert.Equal(0, strings.FindFirstOf(a, b, invert: true));
        strings.Destroy(a);
        strings.Destroy(b);
    }

    [Fact]
    public void RegexSearchUsesByteRangesAndSubstringRelativePositions()
    {
        using var strings = new Utf8StringStorage();
        byte* value = stackalloc byte[SlotSize];
        byte* pattern = stackalloc byte[SlotSize];
        Utf8StringStorage.Initialize(value, SlotSize);
        Utf8StringStorage.Initialize(pattern, SlotSize);
        strings.Assign(value, Encoding.UTF8.GetBytes("é\0ab12"));

        strings.Assign(pattern, "..\\x00"u8);
        Assert.Equal(0, strings.RegexFind(value, pattern, 0, out uint length));
        Assert.Equal(3u, length);
        strings.Assign(pattern, "[[:alpha:]]+"u8);
        Assert.Equal(3, strings.RegexFind(value, pattern, 0, out length));
        Assert.Equal(2u, length);
        Assert.Equal(1, strings.RegexFind(value, pattern, 2, out length));
        Assert.Equal(2u, length);
        strings.Assign(pattern, "^[[:digit:]]+"u8);
        Assert.Equal(0, strings.RegexFind(value, pattern, 5, out length));
        Assert.Equal(2u, length);
        Assert.Equal(-1, strings.RegexFind(value, pattern, 7, out length));
        Assert.Equal(0u, length);
        Assert.Equal(-1, strings.RegexFind(value, pattern, uint.MaxValue, out length));
        Assert.Equal(0u, length);
        strings.Assign(pattern, "z"u8);
        Assert.Equal(-1, strings.RegexFind(value, pattern, 0, out length));
        Assert.Equal(0u, length);
        strings.Assign(pattern, ""u8);
        Assert.Equal(0, strings.RegexFind(value, pattern, 0, out length));
        Assert.Equal(0u, length);
        strings.Destroy(value);
        strings.Destroy(pattern);
    }

    [Theory]
    [InlineData("abc123", "[a-z]+", 0u)]
    [InlineData("abc123", "[[:digit:]]+", 2u)]
    [InlineData("abc123", "^c[0-9]+", 2u)]
    [InlineData("abc123", "z+", 0u)]
    [InlineData("abc123", "[[:alnum:]]+", 1u)]
    [InlineData("abc123", "[^[:digit:]]+", 0u)]
    [InlineData("abc123", "[[:xdigit:]]+", 0u)]
    [InlineData("abc123", "[[:w:]]+", 0u)]
    [InlineData("_abc", "[[:w:]]+", 0u)]
    [InlineData("abc123", "[[:d:]]+", 0u)]
    [InlineData("  abc", "[[:s:]]+", 0u)]
    [InlineData("abc123", "[[:s:]]+", 0u)]
    [InlineData("abc123", "(?:ab)c", 0u)]
    [InlineData("abc123", "a(?=b)", 0u)]
    [InlineData("abc123", "a(?!z)", 0u)]
    [InlineData("abc123", "", 6u)]
    public void RegexMatchesNativeForBytePatterns(string text, string expression, uint start)
    {
        using var strings = new Utf8StringStorage();
        byte* value = stackalloc byte[SlotSize];
        byte* pattern = stackalloc byte[SlotSize];
        Utf8StringStorage.Initialize(value, SlotSize);
        Utf8StringStorage.Initialize(pattern, SlotSize);
        strings.Assign(value, Encoding.UTF8.GetBytes(text));
        strings.Assign(pattern, Encoding.UTF8.GetBytes(expression));
        int position = strings.RegexFind(value, pattern, start, out uint length);
        string source = $"int run() {{ string s=\"{text}\"; uint length=0; int p=s.regexFind(\"{expression}\",{start},length); return p*100+int(length); }}";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal(unchecked((int)(uint)native.Value), position * 100 + (int)length);
        strings.Destroy(value);
        strings.Destroy(pattern);
    }

    [Theory]
    [InlineData("[]", 0u)]
    [InlineData("[]?", 0u)]
    [InlineData("[]+", 1u)]
    [InlineData("[^]", 0u)]
    [InlineData("[^]+", 0u)]
    [InlineData("[^]", 1u)]
    public void RegexEmptyClassesMatchNativeAtByteBoundaries(string expression, uint start)
    {
        using var strings = new Utf8StringStorage();
        byte* value = stackalloc byte[SlotSize];
        byte* pattern = stackalloc byte[SlotSize];
        Utf8StringStorage.Initialize(value, SlotSize);
        Utf8StringStorage.Initialize(pattern, SlotSize);
        strings.Assign(value, new byte[] { 0, 255, (byte)']' });
        strings.Assign(pattern, Encoding.ASCII.GetBytes(expression));
        int position = strings.RegexFind(value, pattern, start, out uint length);
        string source = $"int run() {{ string s=\"xxx\"; s[0]=0; s[1]=255; s[2]=93; uint n=0; return s.regexFind(\"{expression}\",{start},n)*100+int(n); }}";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal(unchecked((int)(uint)native.Value), position * 100 + (int)length);
        strings.Destroy(value);
        strings.Destroy(pattern);
    }

    [Fact]
    public void RegexUnmatchedBackreferenceMatchesNative()
    {
        using var strings = new Utf8StringStorage();
        byte* value = stackalloc byte[SlotSize];
        byte* pattern = stackalloc byte[SlotSize];
        Utf8StringStorage.Initialize(value, SlotSize);
        Utf8StringStorage.Initialize(pattern, SlotSize);
        strings.Assign(value, "b"u8);
        strings.Assign(pattern, "(?:(a)|b)\\1"u8);
        int position = strings.RegexFind(value, pattern, 0, out uint length);
        const string source = "int run() { uint n=0; return string(\"b\").regexFind(\"(?:(a)|b)\\\\1\",0,n)*100+int(n); }";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal(unchecked((int)native.Value), position * 100 + (int)length);
        strings.Destroy(value);
        strings.Destroy(pattern);
    }

    [Theory]
    [InlineData(0x20)]
    [InlineData(0x85)]
    [InlineData(0xa0)]
    public void RegexWhitespaceUsesNativeByteClasses(byte character)
    {
        using var strings = new Utf8StringStorage();
        byte* value = stackalloc byte[SlotSize];
        byte* pattern = stackalloc byte[SlotSize];
        Utf8StringStorage.Initialize(value, SlotSize);
        Utf8StringStorage.Initialize(pattern, SlotSize);
        strings.Assign(value, new ReadOnlySpan<byte>(&character, 1));
        strings.Assign(pattern, "\\s"u8);
        int position = strings.RegexFind(value, pattern, 0, out uint length);
        string source = $"int run() {{ string s=\"x\"; s[0]=uint8({character}); uint n=0; return s.regexFind(\"\\\\s\",0,n)*100+int(n); }}";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal(unchecked((int)native.Value), position * 100 + (int)length);
        strings.Destroy(value);
        strings.Destroy(pattern);
    }

    [Theory]
    [InlineData("e", 27)]
    [InlineData("A", 65)]
    [InlineData("Z", 90)]
    [InlineData("z", 122)]
    public void RegexIdentityEscapesMatchNative(string escape, int character)
    {
        string source = $"int run() {{ string s=\"xX\"; s[1]=uint8({character}); uint n=0; return s.regexFind(\"\\\\{escape}\",0,n)*100+int(n); }}";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        using var engine = new ScriptEngine();
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("identity_escape", new ScriptSection("test", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)native.Value), context.GetReturnValue<int>());
    }

    [Theory]
    [InlineData(ScriptDispatchMode.Switch, false)]
    [InlineData(ScriptDispatchMode.Threaded, false)]
    [InlineData(ScriptDispatchMode.Switch, true)]
    [InlineData(ScriptDispatchMode.Threaded, true)]
    public void RegexIdentityEscapeAUsesNativeByteSemantics(ScriptDispatchMode mode, bool characterClass)
    {
        string expression = characterClass ? "[\\\\a]" : "\\\\a";
        string source = $"int run() {{ string s=\"xa\"; s[0]=7; uint n=0; int p=s.regexFind(\"{expression}\",0,n); return p*100+int(n); }}";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal(101, unchecked((int)(uint)native.Value));

        using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("regex_identity", new ScriptSection("test", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
        Assert.Equal(unchecked((int)(uint)native.Value), context.GetReturnValue<int>());
    }

    [Fact]
    public void RegexDotMatchesNativeCarriageReturnBehavior()
    {
        using var strings = new Utf8StringStorage();
        byte* value = stackalloc byte[SlotSize];
        byte* pattern = stackalloc byte[SlotSize];
        Utf8StringStorage.Initialize(value, SlotSize);
        Utf8StringStorage.Initialize(pattern, SlotSize);
        strings.Assign(value, "a\rb"u8);
        strings.Assign(pattern, "a.b"u8);
        int position = strings.RegexFind(value, pattern, 0, out uint length);
        const string source = "int run() { string s=\"a\\rb\"; uint n=0; return s.regexFind(\"a.b\",0,n)*100+int(n); }";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal(unchecked((int)native.Value), position * 100 + (int)length);
        strings.Destroy(value);
        strings.Destroy(pattern);
    }

    [Theory]
    [InlineData("(?i)a")]
    [InlineData("(?<name>a)")]
    [InlineData("(?>a)")]
    public void DotNetOnlyRegexGroupsFailLikeNative(string expression)
    {
        string source = $"int run() {{ string s=\"A\"; uint n=0; return s.regexFind(\"{expression}\",0,n); }}";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(3, native.State);
        using var engine = new ScriptEngine();
        engine.RegisterStandardLibrary();
        using var compiler = new NativeScriptCompiler(engine);
        using var module = compiler.Compile("invalid_regex", new ScriptSection("test", source));
        using var context = engine.CreateContext();
        context.Prepare(module.GetFunction("int run()"));
        Assert.Equal(ScriptExecutionStatus.Exception, context.Execute());
    }

    [Fact]
    public void RegexEndAnchorDoesNotMatchBeforeFinalNewline()
    {
        using var strings = new Utf8StringStorage();
        byte* value = stackalloc byte[SlotSize];
        byte* pattern = stackalloc byte[SlotSize];
        Utf8StringStorage.Initialize(value, SlotSize);
        Utf8StringStorage.Initialize(pattern, SlotSize);
        strings.Assign(value, "a\n"u8);
        strings.Assign(pattern, "a$"u8);
        int position = strings.RegexFind(value, pattern, 0, out uint length);
        var native = NativeReference.Execute("int run() { uint n=0; int p=string(\"a\\n\").regexFind(\"a$\",0,n); return p*100+int(n); }", "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal(unchecked((int)(uint)native.Value), position * 100 + (int)length);
        strings.Destroy(value);
        strings.Destroy(pattern);
    }

    [Fact]
    public void RegexMatchesNativeAcrossUtf8AndEmbeddedNul()
    {
        using var strings = new Utf8StringStorage();
        byte* value = stackalloc byte[SlotSize];
        byte* pattern = stackalloc byte[SlotSize];
        Utf8StringStorage.Initialize(value, SlotSize);
        Utf8StringStorage.Initialize(pattern, SlotSize);
        strings.Assign(value, Encoding.UTF8.GetBytes("é\0ab12"));
        strings.Assign(pattern, "[[:alpha:]]+"u8);
        int position = strings.RegexFind(value, pattern, 2, out uint length);
        const string source = "int run() { string s=\"é\\0ab12\"; uint n=0; int p=s.regexFind(\"[[:alpha:]]+\",2,n); return p*100+int(n); }";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        Assert.Equal(unchecked((int)(uint)native.Value), position * 100 + (int)length);
        strings.Destroy(value);
        strings.Destroy(pattern);
    }

    [Fact]
    public void RegexPosixClassesUseCLocaleAndInvalidPatternsThrow()
    {
        using var strings = new Utf8StringStorage();
        byte* value = stackalloc byte[SlotSize];
        byte* pattern = stackalloc byte[SlotSize];
        Utf8StringStorage.Initialize(value, SlotSize);
        Utf8StringStorage.Initialize(pattern, SlotSize);
        strings.Assign(value, new byte[] { 0xe9, 0, 9, (byte)'!', (byte)'F', (byte)'7' });
        strings.Assign(pattern, "[[:alpha:]]"u8);
        Assert.Equal(4, strings.RegexFind(value, pattern, 0, out uint length));
        Assert.Equal(1u, length);
        strings.Assign(pattern, "[[:cntrl:]]+[[:punct:]][[:xdigit:]]+"u8);
        Assert.Equal(1, strings.RegexFind(value, pattern, 0, out length));
        Assert.Equal(5u, length);
        strings.Assign(pattern, "[^[:space:]]"u8);
        Assert.Equal(0, strings.RegexFind(value, pattern, 0, out length));
        strings.Assign(pattern, "("u8);
        bool threw = false;
        try { strings.RegexFind(value, pattern, 0, out _); }
        catch (ArgumentException) { threw = true; }
        Assert.True(threw);
        // Native returns before compiling the pattern for an out-of-range start.
        Assert.Equal(-1, strings.RegexFind(value, pattern, 6, out length));
        Assert.Equal(0u, length);
        strings.Assign(pattern, "[[:notaclass:]]"u8);
        threw = false;
        try { strings.RegexFind(value, pattern, 0, out _); }
        catch (ArgumentException) { threw = true; }
        Assert.True(threw);
        strings.Destroy(value);
        strings.Destroy(pattern);
    }

    [Fact]
    public void BoundsAndDisposalAreExplicit()
    {
        var strings = new Utf8StringStorage();
        byte* slot = stackalloc byte[SlotSize];
        Utf8StringStorage.Initialize(slot, SlotSize);
        strings.Assign(slot, "x"u8);
        bool threw = false;
        try { _ = strings.At(slot, 1); }
        catch (IndexOutOfRangeException error) { threw = true; Assert.Equal("Out of range", error.Message); }
        Assert.True(threw);
        threw = false;
        try { strings.Insert(slot, 2, slot); }
        catch (ArgumentOutOfRangeException) { threw = true; }
        Assert.True(threw);
        threw = false;
        try { strings.Erase(slot, 2); }
        catch (ArgumentOutOfRangeException) { threw = true; }
        Assert.True(threw);
        strings.Dispose();
        Assert.Equal(0, strings.ActiveBuffers);
        strings.Dispose();
        threw = false;
        try { _ = strings.Length(slot); }
        catch (ObjectDisposedException) { threw = true; }
        Assert.True(threw);
    }
}
