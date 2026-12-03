using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using AngelScript.Compilation;
using AngelScript.Execution;
using AngelScript.NativeCompiler;

namespace AngelScript.Tests;

public sealed unsafe class RuntimeImageLinkerTests
{
    [Fact]
    public void LinkedAllocationAccountingRollsBackAndDisposes()
    {
        using var compiler = new NativeCompilerSession();
        var image = Compile(compiler, "allocation_accounting", "int value; int run() { return value; }");
        using var services = new RuntimeServices();
        using var linker = new RuntimeImageLinker(services);
        using (var transaction = linker.Prepare(image)) Assert.True(linker.Heap.Allocations.LiveBytes > 0);
        Assert.Equal(0UL, linker.Heap.Allocations.LiveBytes);
        using (var transaction = linker.Prepare(image)) transaction.Commit();
        Assert.True(linker.Heap.Allocations.LiveBytes > 0);
        linker.Dispose();
        Assert.Equal(0UL, linker.Heap.Allocations.LiveBytes);
        Assert.Equal(linker.Heap.Allocations.TotalAllocatedBytes, linker.Heap.Allocations.TotalFreedBytes);
    }

    [Fact]
    public void RelocationsUseOwnedStorageAndSurviveCompilerDisposal()
    {
        ModuleImage image;
        using (var compiler = new NativeCompilerSession())
        {
            image = Compile(compiler, "relocations", "interface I {} class Box : I { int n; } int value; int callee(int n) { return n + value; } int run() { Box b; b.n = callee(value); return b.n; } Box@ convert(I@ obj) { return cast<Box@>(obj); }");
        }

        using var services = new RuntimeServices();
        using var linker = new RuntimeImageLinker(services);
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();

        var global = Assert.Single(image.Globals, g => g.Name == "value");
        nint globalAddress = linked.GetGlobalAddress(global.Id);
        Assert.NotEqual((nint)0, globalAddress);
        Assert.Equal(0, *(int*)globalAddress);
        *(int*)globalAddress = 123456;
        Assert.Equal(123456, *(int*)linked.GetGlobalAddress(global.Id));

        int globalPointers = 0, functionReferences = 0, typePointers = 0;
        foreach (var function in image.Functions.Where(f => f.Code != null))
        {
            var code = function.Code!;
            var linkedFunction = linked.GetFunction(function.Id);
            Assert.Equal(code.Words.Length, linkedFunction.CodeWords);
            Assert.NotEqual((nint)0, linkedFunction.Code);
            Assert.NotEqual((nint)0, linkedFunction.Cell);
            Assert.True(linkedFunction.DenseId > 0);
            Assert.Equal(function.Id, linkedFunction.Image.Id);
            Assert.Same(linkedFunction, linked.DenseFunctions[linkedFunction.DenseId]);
            Assert.Equal(linkedFunction.DenseId, *(int*)linkedFunction.Cell);
            foreach (var relocation in code.Relocations)
            {
                int offset = checked((int)(relocation.InstructionOffset + relocation.OperandOffset));
                uint* operand = (uint*)linkedFunction.Code + offset;
                ulong actual = relocation.Width == 2 ? (ulong)operand[0] | ((ulong)operand[1] << 32) : operand[0];
                switch (relocation.Kind)
                {
                    case 0 when relocation.Width == 1:
                        uint raw = checked((uint)relocation.Target);
                        uint bare = raw & ~0x60000000u;
                        uint expected = unchecked((int)raw) is -2 or -3
                            ? (uint)linked.DenseTypes.Single(t => t?.Image.Id == unchecked((int)raw))!.DenseId
                            : bare <= 11 ? raw : (uint)linked.DenseTypes.Single(t => t?.Image.Id == (int)bare)!.DenseId | (raw & 0x60000000u);
                        Assert.Equal(expected, (uint)actual);
                        break;
                    case 0 when relocation.Width == 2:
                        Assert.Equal(unchecked((ulong)linked.GetTypeCell(unchecked((int)relocation.Target))), actual);
                        typePointers++;
                        break;
                    case 1:
                        var target = linked.GetFunction(unchecked((int)relocation.Target));
                        Assert.Equal(relocation.Width == 2 ? unchecked((ulong)target.Cell) : (ulong)target.DenseId, actual);
                        functionReferences++;
                        break;
                    case 2:
                        Assert.Equal(unchecked((ulong)linked.GetGlobalAddress(checked((uint)relocation.Target))), actual);
                        globalPointers++;
                        break;
                }
            }
        }
        Assert.True(globalPointers > 0);
        Assert.True(functionReferences > 0);
        Assert.True(typePointers > 0);
        foreach (var type in image.Types)
        {
            var dense = Assert.Single(linked.DenseTypes, t => t?.Image.Id == type.Id)!;
            Assert.Equal(dense.Cell, linked.GetTypeCell(type.Id));
            Assert.Equal(dense.DenseId, *(int*)dense.Cell);
        }
    }

    [Fact]
    public void TypePointerRelocationRejectsPrimitiveId()
    {
        using var compiler = new NativeCompilerSession();
        var image = Compile(compiler, "badtype", "enum E { A } class Box { int n; } class Other {} int run() { Box b; return b.n; }");
        var function = Assert.Single(image.Functions, f => f.Name == "run");
        var code = function.Code!;
        int index = Array.FindIndex(code.Relocations, r => r.Kind == 0 && r.Width == 2);
        Assert.True(index >= 0);
        var relocations = (ImageRelocation[])code.Relocations.Clone();
        relocations[index] = relocations[index] with { Target = 4 };
        var modified = function with { Code = code with { Relocations = relocations } };
        var invalid = image with { Functions = image.Functions.Select(f => f.Id == function.Id ? modified : f).ToArray() };
        var error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalid));
        Assert.Contains("invalid relocation target or width", error.Message);
        var allocator = image.Functions.First(f => f.Code?.Relocations.Any(r => r.Kind == 0 && (VmOpcode)(byte)f.Code.Words[r.InstructionOffset] == VmOpcode.ALLOC) == true);
        var allocatorCode = allocator.Code!;
        int allocIndex = Array.FindIndex(allocatorCode.Relocations, r => r.Kind == 0 && (VmOpcode)(byte)allocatorCode.Words[r.InstructionOffset] == VmOpcode.ALLOC);
        relocations = (ImageRelocation[])allocatorCode.Relocations.Clone();
        relocations[allocIndex] = relocations[allocIndex] with { Target = (uint)Assert.Single(image.Types, t => t.Name == "E").Id };
        var modifiedAllocator = allocator with { Code = allocatorCode with { Relocations = relocations } };
        invalid = image with { Functions = image.Functions.Select(f => f.Id == allocator.Id ? modifiedAllocator : f).ToArray() };
        error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalid));
        Assert.Contains("invalid relocation target or width", error.Message);
        relocations[allocIndex] = relocations[allocIndex] with { Target = (uint)Assert.Single(image.Types, t => t.Name == "Other").Id };
        modifiedAllocator = allocator with { Code = allocatorCode with { Relocations = relocations } };
        invalid = image with { Functions = image.Functions.Select(f => f.Id == allocator.Id ? modifiedAllocator : f).ToArray() };
        error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalid));
        Assert.Contains("invalid relocation target or width", error.Message);
        var free = Assert.Single(code.Relocations, r => (VmOpcode)(byte)code.Words[r.InstructionOffset] == VmOpcode.FREE);
        modified = function with { Code = code with { Relocations = code.Relocations.Where(r => r != free).ToArray() } };
        invalid = image with { Functions = image.Functions.Select(f => f.Id == function.Id ? modified : f).ToArray() };
        error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(invalid));
        Assert.Contains("missing relocation", error.Message);
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(0x40000000u)]
    [InlineData(0x60000000u)]
    public void TypeIdRelocationsPreserveHandleAndConstModifiers(uint modifiers)
    {
        using var compiler = new NativeCompilerSession();
        var image = Compile(compiler, "typeids",
            "interface I {} class Box : I {} funcdef int F(); int f() { return 1; } int use() { F@ h=@f; return h(); } Box@ convert(I@ obj) { return cast<Box@>(obj); }");
        var function = Assert.Single(image.Functions, f => f.Name == "convert");
        var code = function.Code!;
        int index = Array.FindIndex(code.Relocations, r => r.Kind == 0 && r.Width == 1 &&
            (r.Target & ~0x60000000ul) > 11 && (r.Target & ~0x60000000ul) < int.MaxValue);
        Assert.True(index >= 0);
        var original = code.Relocations[index];
        if (modifiers == 0)
        {
            var bad = (ImageRelocation[])code.Relocations.Clone();
            bad[index] = original with { Target = 4 };
            var badFunction = function with { Code = code with { Relocations = bad } };
            var badImage = image with { Functions = image.Functions.Select(f => f.Id == function.Id ? badFunction : f).ToArray() };
            var error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(badImage));
            Assert.Contains("invalid relocation target or width", error.Message);
            Assert.Contains(image.Types, t => t.Id == -2);
            bad[index] = original with { Target = unchecked((uint)-2) };
            badFunction = function with { Code = code with { Relocations = bad } };
            badImage = image with { Functions = image.Functions.Select(f => f.Id == function.Id ? badFunction : f).ToArray() };
            error = Assert.Throws<InvalidDataException>(() => ImageValidation.Validate(badImage));
            Assert.Contains("invalid relocation target or width", error.Message);
        }
        uint nativeId = (uint)original.Target & ~0x60000000u;
        var relocations = (ImageRelocation[])code.Relocations.Clone();
        relocations[index] = original with { Target = nativeId | modifiers };
        var changedFunction = function with { Code = code with { Relocations = relocations } };
        var changedImage = image with { Functions = image.Functions.Select(f => f.Id == function.Id ? changedFunction : f).ToArray() };
        using var services = new RuntimeServices();
        using var linker = new RuntimeImageLinker(services);
        using var transaction = linker.Prepare(changedImage);
        var linked = transaction.Image;
        var type = Assert.Single(linked.DenseTypes, t => t?.Image.Id == (int)nativeId)!;
        int offset = checked((int)(original.InstructionOffset + original.OperandOffset));
        Assert.Equal((uint)type.DenseId | modifiers, ((uint*)linked.GetFunction(function.Id).Code)[offset]);
        transaction.Commit();
    }

    [Fact]
    public void SharedEngineIdentitiesAreCanonicalAcrossImagesAndRepeatedLinks()
    {
        using var compiler = new NativeCompilerSession();
        var first = Compile(compiler, "first", "shared class Shared { int n; int get() { return n; } } int value; int read() { return value; }");
        var second = Compile(compiler, "second", "shared class Shared { int n; int get() { return n; } } int other() { Shared s; return s.get(); }");
        using var services = new RuntimeServices();
        using var linker = new RuntimeImageLinker(services);
        using var firstTransaction = linker.Prepare(first);
        var a = firstTransaction.Image;
        firstTransaction.Commit();
        int previousCount = a.DenseFunctions.Length;
        using (var canceled = linker.Prepare(second))
            Assert.True(a.DenseFunctions.Length > previousCount);
        Assert.Equal(previousCount, a.DenseFunctions.Length);
        using var secondTransaction = linker.Prepare(second);
        var b = secondTransaction.Image;
        secondTransaction.Commit();
        var other = b.GetFunction(Assert.Single(second.Functions, f => f.Name == "other").Id);
        Assert.Same(other, a.DenseFunctions[other.DenseId]);

        var shared = Assert.Single(first.Types, t => t.Name == "Shared");
        Assert.Contains(second.Types, t => t.Id == shared.Id);
        Assert.NotEqual((nint)0, a.GetTypeCell(shared.Id));
        Assert.Equal(a.GetTypeCell(shared.Id), b.GetTypeCell(shared.Id));
        var commonFunctions = first.Functions.Join(second.Functions, x => x.Id, x => x.Id, (x, _) => x).ToArray();
        Assert.NotEmpty(commonFunctions);
        foreach (var function in commonFunctions)
        {
            Assert.Equal(a.GetFunction(function.Id).Cell, b.GetFunction(function.Id).Cell);
            Assert.Equal(a.GetFunction(function.Id).DenseId, b.GetFunction(function.Id).DenseId);
        }

        using var repeated = linker.Prepare(first);
        var c = repeated.Image;
        repeated.Commit();
        var global = Assert.Single(first.Globals, g => g.Name == "value");
        Assert.Equal(a.GetGlobalAddress(global.Id), c.GetGlobalAddress(global.Id));
        Assert.Equal(a.GetTypeCell(shared.Id), c.GetTypeCell(shared.Id));
    }

    [Fact]
    public void ImportsBindOnlyAfterMatchingProviderIsPublished()
    {
        using var compiler = new NativeCompilerSession();
        var consumer = Compile(compiler, "consumer", "import int supplied(int) from 'provider'; int run(int x) { return supplied(x); }");
        var provider = Compile(compiler, "provider", "int supplied(int value) { return value+1; }");
        using var services = new RuntimeServices();
        using var linker = new RuntimeImageLinker(services);
        using var consumerTransaction = linker.Prepare(consumer);
        var linkedConsumer = consumerTransaction.Image;
        var imported = linkedConsumer.GetFunction(Assert.Single(consumer.RootImports));
        Assert.Equal(0, imported.ImportTarget);
        consumerTransaction.Commit();
        var run = linkedConsumer.GetFunction(Assert.Single(consumer.Functions, f => f.Name == "run").Id);
        using var vm = new VmMachine(linkedConsumer, run, 128 * 1024, 64);
        vm.Prepare(run);
        vm.State.FramePointer[0] = 9;
        Assert.Equal(VmRunStatus.Exception, vm.Execute());
        Assert.Equal("Unbound function called", vm.State.ExceptionDescription);
        using (var abandoned = linker.Prepare(provider))
            Assert.Equal(0, imported.ImportTarget);
        Assert.Equal(0, imported.ImportTarget);
        using var providerTransaction = linker.Prepare(provider);
        var linkedProvider = providerTransaction.Image;
        var supplied = linkedProvider.GetFunction(Assert.Single(provider.Functions, f => f.Name == "supplied").Id);
        Assert.Equal(0, imported.ImportTarget);
        providerTransaction.Commit();
        Assert.Equal(supplied.DenseId, imported.ImportTarget);
        Assert.Same(supplied, linkedConsumer.DenseFunctions[imported.ImportTarget]);
        vm.Prepare(run);
        vm.State.FramePointer[0] = 9;
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(10u, vm.State.Low32);
    }

    [Fact]
    public void PublishedProviderIsAvailableDuringConsumerInitializationAndRetry()
    {
        using var compiler = new NativeCompilerSession();
        var provider = Compile(compiler, "provider", "int supplied(int value) { return value + 3; }");
        var consumer = Compile(compiler, "consumer", "import int supplied(int) from 'provider'; int result = supplied(7); int read() { return result; }");
        using var services = new RuntimeServices();
        using var linker = new RuntimeImageLinker(services);
        using (var transaction = linker.Prepare(provider)) transaction.Commit();

        for (int attempt = 0; attempt < 2; ++attempt)
        {
            using var transaction = linker.Prepare(consumer);
            var linked = transaction.Image;
            var imported = linked.GetFunction(Assert.Single(consumer.RootImports));
            Assert.NotEqual(0, imported.ImportTarget);
            var initializer = linked.GetFunction(Assert.Single(consumer.Globals, g => g.Name == "result").Initializer);
            using var vm = new VmMachine(linked, initializer, 128 * 1024, 64);
            vm.Prepare(initializer);
            Assert.Equal(VmRunStatus.Finished, vm.Execute());
            var read = linked.GetFunction(Assert.Single(consumer.Functions, f => f.Name == "read").Id);
            vm.Prepare(read);
            Assert.Equal(VmRunStatus.Finished, vm.Execute());
            Assert.Equal(10u, vm.State.Low32);
            if (attempt == 1) transaction.Commit();
        }
    }

    [Fact]
    public void PendingModuleCanResolveItsOwnImportBeforeInitialization()
    {
        using var compiler = new NativeCompilerSession();
        var compiled = Compile(compiler, "self", "import int supplied(int) from 'other'; int local(int n) { return n + 2; } int result = supplied(8); int read() { return result; }");
        var imported = Assert.Single(compiled.Functions, f => f.Id == Assert.Single(compiled.RootImports));
        // The compiler normally rejects a same-name import and definition in one namespace.
        // Retarget a native-compiled import to exercise the image linker's pending-module path.
        var selfImport = imported with { Name = "local", ImportModule = compiled.Module };
        var image = compiled with { Functions = compiled.Functions.Select(f => f.Id == imported.Id ? selfImport : f).ToArray() };
        using var services = new RuntimeServices();
        using var linker = new RuntimeImageLinker(services);
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        var local = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "local" && f.Kind == 1).Id);
        Assert.Equal(local.DenseId, linked.GetFunction(imported.Id).ImportTarget);
        var initializer = linked.GetFunction(Assert.Single(image.Globals, g => g.Name == "result").Initializer);
        using var vm = new VmMachine(linked, initializer, 128 * 1024, 64);
        vm.Prepare(initializer);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        transaction.Commit();
        var read = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "read").Id);
        vm.Prepare(read);
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(10u, vm.State.Low32);
    }

    [Fact]
    public void ImportedHostTargetUsesManagedBinding()
    {
        using var compiler = new NativeCompilerSession();
        using var registration = new MemoryStream();
        using (var writer = new BinaryWriter(registration, Encoding.UTF8, true))
        {
            writer.Write(1u); writer.Write(1u); writer.Write(3u); writer.Write(0ul); writer.Write(1ul);
            Text(writer, ""); Text(writer, "int nativeAdd(int, int)");
        }
        compiler.Register(registration.ToArray());
        var image = Compile(compiler, "consumer", "import int add(int,int) from 'provider'; int direct(int n) { return nativeAdd(n,1); } int run(int n) { return add(n,2); }");
        using var services = new RuntimeServices();
        using var linker = new RuntimeImageLinker(services);
        using var transaction = linker.Prepare(image);
        var linked = transaction.Image;
        transaction.Commit();
        var imported = linked.GetFunction(Assert.Single(image.RootImports));
        var host = linked.GetFunction(Assert.Single(image.Functions, f => f.System?.Kind == 1).Id);
        imported.ImportTarget = host.DenseId;
        var run = linked.GetFunction(Assert.Single(image.Functions, f => f.Name == "run").Id);
        VmHostBinding[] bindings = new VmHostBinding[host.SystemTarget + 1];
        bindings[host.SystemTarget] = new(&AddImported, null);
        using var vm = new VmMachine(linked, run, 128 * 1024, 64, bindings);
        vm.Prepare(run);
        vm.State.FramePointer[0] = 8;
        Assert.Equal(VmRunStatus.Finished, vm.Execute());
        Assert.Equal(10u, vm.State.Low32);
    }

    private static void AddImported(ref VmHostCall call)
    {
        int result = call.GetArgument<int>(0) + call.GetArgument<int>(1);
        call.SetReturnValue(in result);
    }

    [Fact]
    public void FailedGlobalInitializationRollsBackWithoutDamagingPublishedModule()
    {
        using var compiler = new NativeCompilerSession();
        var good = Compile(compiler, "good", "int saved=7; int read() { return saved; }");
        var bad = Compile(compiler, "bad", "int divisor=0; int broken=1/divisor;");
        using var services = new RuntimeServices();
        using var linker = new RuntimeImageLinker(services);
        using var goodTransaction = linker.Prepare(good);
        var linkedGood = goodTransaction.Image;
        var goodInit = linkedGood.GetFunction(Assert.Single(good.Globals, g => g.Name == "saved").Initializer);
        using var goodVm = new VmMachine(linkedGood, goodInit, 128 * 1024, 64);
        goodVm.Prepare(goodInit);
        Assert.Equal(VmRunStatus.Finished, goodVm.Execute());
        goodTransaction.Commit();

        using (var badTransaction = linker.Prepare(bad))
        {
            var linkedBad = badTransaction.Image;
            var broken = Assert.Single(bad.Globals, g => g.Name == "broken");
            var first = linkedBad.GetFunction(broken.Initializer);
            using var badVm = new VmMachine(linkedBad, first, 128 * 1024, 64);
            foreach (uint id in bad.RootGlobals)
            {
                var global = Assert.Single(bad.Globals, g => g.Id == id);
                if (global.Initializer < 0) continue;
                badVm.Prepare(linkedBad.GetFunction(global.Initializer));
                if (badVm.Execute() == VmRunStatus.Exception) break;
            }
            Assert.Equal(VmRunStatus.Exception, badVm.State.Status);
            Assert.Equal("Divide by zero", badVm.State.ExceptionDescription);
        }

        var read = linkedGood.GetFunction(Assert.Single(good.Functions, f => f.Name == "read").Id);
        goodVm.Prepare(read);
        Assert.Equal(VmRunStatus.Finished, goodVm.Execute());
        Assert.Equal(7u, goodVm.State.Low32);
    }

    [Fact]
    public void RollbackDestroysConstantsAndDoesNotPublishIdentities()
    {
        using var compiler = new NativeCompilerSession();
        RegisterStandardLibrary(compiler);
        var image = Compile(compiler, "strings", "string value = \"é\\0x\"; uint size() { return value.length(); }");
        int constantIndex = Array.FindIndex(image.Constants, bytes => bytes.SequenceEqual(new byte[] { 0xc3, 0xa9, 0, (byte)'x' }));
        Assert.True(constantIndex >= 0);
        using var services = new RuntimeServices();
        using var linker = new RuntimeImageLinker(services);
        using (var transaction = linker.Prepare(image))
        {
            nint address = transaction.Image.GetConstantAddress(constantIndex);
            Assert.NotEqual((nint)0, address);
            Assert.Equal(image.Constants[constantIndex], new ReadOnlySpan<byte>((void*)address, image.Constants[constantIndex].Length).ToArray());
            var constantReferences = image.Functions.Where(f => f.Code != null)
                .SelectMany(f => f.Code!.Relocations.Where(r => r.Kind == 3).Select(r => (Function: f, Relocation: r)))
                .ToArray();
            Assert.NotEmpty(constantReferences);
            foreach (var (function, relocation) in constantReferences)
            {
                uint* code = (uint*)transaction.Image.GetFunction(function.Id).Code;
                int offset = checked((int)(relocation.InstructionOffset + relocation.OperandOffset));
                ulong actual = code[offset] | ((ulong)code[offset + 1] << 32);
                Assert.Equal(unchecked((ulong)transaction.Image.GetConstantAddress(checked((int)relocation.Target))), actual);
            }
            Assert.Throws<InvalidOperationException>(() => linker.Prepare(image));
        }
        Assert.Empty(services.LiveConstants);
        Assert.True(services.DestroyedConstants > 0);

        LinkedImage committed;
        using (var transaction = linker.Prepare(image))
        {
            committed = transaction.Image;
            Assert.Equal(image.Constants[constantIndex], new ReadOnlySpan<byte>((void*)committed.GetConstantAddress(constantIndex), image.Constants[constantIndex].Length).ToArray());
            transaction.Commit();
        }
        Assert.NotEmpty(services.LiveConstants);
        var literalFunction = image.Functions.First(f => f.Code?.Relocations.Any(r => r.Kind == 3) == true);
        var literalRelocation = literalFunction.Code!.Relocations.First(r => r.Kind == 3);
        nint codeAddress = committed.GetFunction(literalFunction.Id).Code;
        int operandOffset = checked((int)(literalRelocation.InstructionOffset + literalRelocation.OperandOffset));
        uint* codeWords = (uint*)codeAddress;
        ulong literalAddress = codeWords[operandOffset] | ((ulong)codeWords[operandOffset + 1] << 32);
        using (var repeated = linker.Prepare(image))
            Assert.Equal(codeAddress, repeated.Image.GetFunction(literalFunction.Id).Code);
        Assert.Contains(unchecked((nint)literalAddress), services.LiveConstants);
        Assert.Equal(literalAddress, codeWords[operandOffset] | ((ulong)codeWords[operandOffset + 1] << 32));
        var originalLiteral = image.Constants[checked((int)literalRelocation.Target)];
        Assert.Equal(originalLiteral, new ReadOnlySpan<byte>((void*)unchecked((nint)literalAddress), originalLiteral.Length).ToArray());
        linker.Dispose();
        Assert.Empty(services.LiveConstants);
    }

    [Fact]
    public void ConstantAllocationFailureReleasesOnlyPendingImageStorage()
    {
        using var compiler = new NativeCompilerSession();
        RegisterStandardLibrary(compiler);
        var first = Compile(compiler, "first", "string value = \"kept\";");
        var second = Compile(compiler, "second", "string a = \"first\"; string b = \"second\";");
        Assert.True(second.Constants.Length >= 2);
        using var services = new RuntimeServices();
        using var linker = new RuntimeImageLinker(services);
        using var initial = linker.Prepare(first);
        var linked = initial.Image;
        initial.Commit();
        var live = services.LiveConstants.ToArray();
        Assert.NotEmpty(live);
        services.FailConstantCreationAfter = 1;
        Assert.Throws<InvalidOperationException>(() => linker.Prepare(second));
        Assert.Equal(live.OrderBy(x => x), services.LiveConstants.OrderBy(x => x));
        int kept = Array.FindIndex(first.Constants, bytes => bytes.SequenceEqual("kept"u8.ToArray()));
        Assert.True(kept >= 0);
        Assert.Equal("kept"u8.ToArray(), new ReadOnlySpan<byte>((void*)linked.GetConstantAddress(kept), 4).ToArray());
        services.FailConstantCreationAfter = -1;
        using var retry = linker.Prepare(second);
        retry.Commit();
    }

    [Fact]
    public void FailedSystemResolutionCanBeRetriedWithoutLeakingConstants()
    {
        using var compiler = new NativeCompilerSession();
        RegisterStandardLibrary(compiler);
        var image = Compile(compiler, "resolution", "string value = \"hello\"; uint size() { return value.length(); }");
        Assert.Contains(image.Functions, f => f.System != null);
        using var services = new RuntimeServices { FailResolution = true };
        using var linker = new RuntimeImageLinker(services);
        Assert.Throws<InvalidOperationException>(() => linker.Prepare(image));
        Assert.Empty(services.LiveConstants);
        services.FailResolution = false;
        using var retry = linker.Prepare(image);
        foreach (var function in image.Functions.Where(f => f.System != null))
            Assert.Equal(services.ResolveSystem(function.System!), retry.Image.GetFunction(function.Id).SystemTarget);
        retry.Commit();
    }

    [Fact]
    public void FunctionPointerUsesSignatureOfActiveReusedSlot()
    {
        using var compiler = new NativeCompilerSession();
        var image = Compile(compiler, "reuse", "funcdef int One(int); funcdef int Two(int,int); int calc() { Two@ b; return b(1,2); }");
        var function = Assert.Single(image.Functions, f => f.Name == "calc");
        var code = function.Code!;
        var local = Assert.Single(code.Locals, l => l.Name == "b");
        var other = Assert.Single(image.Types, t => t.Name == "One");
        var stale = local with { Name = "old", Type = new ImageDataType(other.Id | 0x40000000, 4), DeclaredAt = 0 };
        var lifetime = code.Lifetimes.Concat(new[] { new ImageLifetime(0, 0, 2), new ImageLifetime(0, local.Offset, 4), new ImageLifetime(1, 0, 3) })
            .OrderBy(e => e.Position).ToArray();
        var current = local with { DeclaredAt = 2 };
        var locals = code.Locals.Select(l => l == local ? current : l).Prepend(stale).ToArray();
        var modified = function with { Code = code with { Locals = locals, Lifetimes = lifetime } };
        var changed = image with { Functions = image.Functions.Select(f => f.Id == function.Id ? modified : f).ToArray() };
        using var services = new RuntimeServices();
        using var linker = new RuntimeImageLinker(services);
        using var transaction = linker.Prepare(changed);
        var linked = transaction.Image.GetFunction(function.Id);
        int pc = Array.FindIndex(code.Words, word => (VmOpcode)(byte)word == VmOpcode.CallPtr);
        Assert.True(pc >= 0);
        int expected = transaction.Image.GetFunction(Assert.Single(image.Types, t => t.Name == "Two").Funcdef).DenseId;
        Assert.Equal(expected, linked.IndirectCallSignatures![pc]);
    }

    [Fact]
    public void ConflictingDuplicateIdentityFailsWithoutDamagingCommittedImage()
    {
        using var compiler = new NativeCompilerSession();
        var image = Compile(compiler, "identity", "int value; int read() { return value; }");
        using var services = new RuntimeServices();
        using var linker = new RuntimeImageLinker(services);
        using var initial = linker.Prepare(image);
        var linked = initial.Image;
        initial.Commit();
        var global = Assert.Single(image.Globals, g => g.Name == "value");
        nint address = linked.GetGlobalAddress(global.Id);
        *(int*)address = 42;
        var changed = global with { Name = global.Name + "_different" };
        var conflict = image with { Globals = image.Globals.Select(g => g.Id == global.Id ? changed : g).ToArray() };
        Assert.Throws<InvalidDataException>(() => linker.Prepare(conflict));
        Assert.Equal(42, *(int*)linked.GetGlobalAddress(global.Id));
        var function = Assert.Single(image.Functions, f => f.Name == "read");
        var changedFunction = function with { Declaration = function.Declaration + " changed" };
        var functionConflict = image with { Functions = image.Functions.Select(f => f.Id == function.Id ? changedFunction : f).ToArray() };
        Assert.Throws<InvalidDataException>(() => linker.Prepare(functionConflict));
        using var retry = linker.Prepare(image);
        Assert.Equal(address, retry.Image.GetGlobalAddress(global.Id));
        retry.Commit();
    }

    private static ModuleImage Compile(NativeCompilerSession compiler, string name, string source)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
        {
            writer.Write(1u); Text(writer, name); writer.Write(1u); Text(writer, "test"); Text(writer, source);
        }
        compiler.Compile(stream.ToArray());
        byte[] bytes = compiler.GetSnapshot(Encoding.UTF8.GetBytes(name));
        var abi = new ImageAbi((uint)IntPtr.Size, 1, 1, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(64)),
            OptionsFingerprint(), compiler.RegistrationFingerprint, static (kind, id) => kind is >= 1 and <= 3 && id != 0);
        return ImageReader.Read(bytes, abi);
    }

    private static void RegisterStandardLibrary(NativeCompilerSession compiler)
    {
        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
        {
            writer.Write(1u); writer.Write(1u); writer.Write(6u); writer.Write(0ul); writer.Write(0ul);
            Text(writer, ""); Text(writer, "");
        }
        compiler.Register(stream.ToArray());
    }

    private static void Text(BinaryWriter writer, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        writer.Write((uint)bytes.Length);
        writer.Write(bytes);
    }

    private static ulong OptionsFingerprint()
    {
        ulong hash = 14695981039346656037ul;
        void Add(byte b) => hash = unchecked((hash ^ b) * 1099511628211ul);
        foreach (byte b in "asnet-safe-pod-inout-jump-tables-v3"u8) Add(b);
        foreach (var (key, value) in new (uint, ulong)[] { (9, 0), (12, 0), (2, 1), (8, 0), (1, 0), (3, 1) })
        {
            for (int i = 0; i < 4; i++) Add((byte)(key >> (i * 8)));
            for (int i = 0; i < 8; i++) Add((byte)(value >> (i * 8)));
        }
        return hash;
    }

    private sealed class RuntimeServices : IRuntimeImageServices, IDisposable
    {
        private readonly Dictionary<(byte, ulong), int> targets = [];
        internal readonly HashSet<nint> LiveConstants = [];
        internal int DestroyedConstants;
        internal bool FailResolution;
        internal int FailConstantCreationAfter = -1;
        public int ResolveSystem(ImageSystem system)
        {
            if (FailResolution) throw new InvalidOperationException("System resolution failed");
            var key = (system.Kind, system.Id);
            if (!targets.TryGetValue(key, out int target))
                targets.Add(key, target = targets.Count + 1);
            return target;
        }
        public nint CreateStringConstant(ReadOnlySpan<byte> bytes)
        {
            if (FailConstantCreationAfter == 0) throw new InvalidOperationException("Constant allocation failed");
            if (FailConstantCreationAfter > 0) --FailConstantCreationAfter;
            nint address = (nint)NativeMemory.Alloc((nuint)Math.Max(bytes.Length, 1));
            if (address == 0) throw new OutOfMemoryException();
            bytes.CopyTo(new Span<byte>((void*)address, bytes.Length));
            Assert.True(LiveConstants.Add(address));
            return address;
        }
        public void DestroyStringConstant(nint address)
        {
            Assert.True(LiveConstants.Remove(address));
            DestroyedConstants++;
            NativeMemory.Free((void*)address);
        }
        public void Dispose()
        {
            foreach (nint address in LiveConstants) NativeMemory.Free((void*)address);
            LiveConstants.Clear();
        }
    }
}
