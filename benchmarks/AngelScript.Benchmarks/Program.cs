// Benchmark entrypoint.
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AngelScript;
using AngelScript.NativeCompiler;

return Bench.Run(args);

internal static partial class Bench
{
    // Semantically identical to kSource in native/tests/bench_worker.cpp (same
    // functions, same values); line endings may differ. The native worker is a
    // separate process because CLR/JIT private bytes would make native-process
    // memory growth unmeasurable in this process.
    const string Source = """
        int arithmetic() { int x=0; for(int i=0;i<200;i++) x+=i*3; return x; }
        int branches() { int x=0; for(int i=0;i<200;i++) { if(i%3==0) x+=i; else if(i%3==1) x-=i; else x+=2; } return x; }
        int add(int x) { return x+1; }
        int calls() { int x=0; for(int i=0;i<100;i++) x=add(x); return x; }
        int recurse(int n) { if(n==0) return 0; return 1+recurse(n-1); }
        int recursion() { return recurse(100); }
        interface Counter { int get(); }
        class Number : Counter { int value; Number(int x) { value=x; } int get() { return value; } }
        int objects() { Counter@ c=Number(7); int x=0; for(int i=0;i<50;i++) x+=c.get(); return x; }
        int interop() { Vec3 v; v.x=1; v.y=2; v.z=3; for(int i=0;i<100;i++) { v=Shift(v); BumpVector(v); } return int(v.x+v.y+v.z); }
        int strings() { string s="hello"; for(int i=0;i<20;i++) s+="x"; return int(s.length()); }
        int arrays() { array<int> a={3,1,2,5,4}; a.sortAsc(); int x=0; for(uint i=0;i<a.length();i++) x+=a[i]; return x; }
        """;
    internal static readonly string[] Fixtures = ["arithmetic", "branches", "calls", "recursion", "objects", "interop", "strings", "arrays"];
    static long checksum;
    static long? nativeProcessPrivateStart, nativeProcessPrivateEnd;

    // Managed bytes and tracked native live-byte deltas are only meaningful
    // for the managed backends; the native worker reports process private
    // bytes because its allocator counter is partial.
    record struct Result(string Backend, string Fixture, double Ns, double? ManagedBytes,
        double? TrackedNativeGrowth, ulong? FixtureChecksum, double? NativeGrowth, int Value);

    public static int Run(string[] args)
    {
        try
        {
            string backend = "all"; string? json = null; int warmup = 10, samples = 20;
            for (int i = 0; i < args.Length; i++)
            {
                if (i + 1 == args.Length) throw new ArgumentException($"Missing value for {args[i]}");
                string key = args[i], value = args[++i];
                switch (key)
                {
                    case "--backend": backend = value; break;
                    case "--warmup": warmup = int.Parse(value, CultureInfo.InvariantCulture); break;
                    case "--samples": samples = int.Parse(value, CultureInfo.InvariantCulture); break;
                    case "--json": json = value; break;
                    default: throw new ArgumentException($"Unknown option {key}");
                }
            }
            if (backend is not ("all" or "switch" or "threaded" or "native") || warmup < 0 || samples <= 0)
                throw new ArgumentException("Usage: --backend switch|threaded|native|all --warmup nonnegative --samples positive --json path");
            var results = new List<Result>();
            var referenceResults = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (string name in backend == "all" ? new[] { "switch", "threaded", "native" } : new[] { backend })
            {
                if (name == "native") { RunNative(warmup, samples, results, referenceResults); continue; }
                using IBackend runner = new ManagedBackend(name == "switch" ? ScriptDispatchMode.Switch : ScriptDispatchMode.Threaded);
                foreach (string fixture in Fixtures)
                {
                    runner.Select(fixture);
                    int result = runner.Invoke();
                    Validate(fixture, name, result, referenceResults);
                    for (int i = 0; i < warmup; i++) Sample(runner);
                    long before = checksum;
                    var times = new double[samples]; var allocations = new double[samples]; var growth = new double[samples];
                    for (int i = 0; i < samples; i++) (times[i], allocations[i], growth[i]) = Sample(runner);
                    ulong fixtureChecksum = unchecked((ulong)(checksum - before));
                    Array.Sort(times); Array.Sort(allocations); Array.Sort(growth);
                    double ns = Median(times), bytes = Median(allocations), tracked = Median(growth);
                    results.Add(new(name, fixture, ns, bytes, tracked, fixtureChecksum, null, result));
                    Console.WriteLine($"{name,-8} {fixture,-10} {ns,12:F1} ns/op {1_000_000_000d / ns,12:F0} op/s {bytes,10:F2} managed B/op; partial tracked native net live-byte change {tracked:F0} B/sample (not total native memory growth)");
                }
            }
            // The checksum covers only sampled invocations and is consumed by
            // the reported value; it proves the measured work was not dead code.
            ulong checksumTotal = 0;
            foreach (var result in results)
                if (result.FixtureChecksum is ulong fixtureChecksum)
                    checksumTotal = unchecked(checksumTotal + fixtureChecksum);
            Console.WriteLine($"Checksum: {checksumTotal}");
            if (json is not null)
            {
                string? directory = Path.GetDirectoryName(Path.GetFullPath(json));
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                using var stream = File.Create(json); using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
                writer.WriteStartObject();
                writer.WriteNumber("checksum", checksumTotal);
                writer.WriteString("nativeMemoryGrowthSource", "process private bytes (GetProcessMemoryInfo PrivateUsage) delta per sample, measured in the native worker process");
                if (nativeProcessPrivateStart is long privateStart && nativeProcessPrivateEnd is long privateEnd)
                {
                    writer.WriteStartObject("nativeWorkerProcess");
                    writer.WriteNumber("processPrivateBytesAtStart", privateStart);
                    writer.WriteNumber("processPrivateBytesAtEnd", privateEnd);
                    writer.WriteNumber("processPrivateBytesTotalGrowth", privateEnd - privateStart);
                    writer.WriteString("measurement", "process private bytes; includes DLL image/heap/CRT/OS allocator effects, not AngelScript allocator accounting");
                    writer.WriteEndObject();
                }
                writer.WriteStartArray("results");
                foreach (var r in results)
                {
                    writer.WriteStartObject();
                    writer.WriteString("backend", r.Backend); writer.WriteString("fixture", r.Fixture);
                    writer.WriteNumber("medianNsPerOperation", r.Ns); writer.WriteNumber("operationsPerSecond", 1_000_000_000d / r.Ns);
                    if (r.FixtureChecksum is ulong fixtureChecksum) writer.WriteNumber("checksum", fixtureChecksum); else writer.WriteNull("checksum");
                    if (r.ManagedBytes is double managed) writer.WriteNumber("managedBytesPerOperation", managed); else writer.WriteNull("managedBytesPerOperation");
                    if (r.NativeGrowth is double nativeGrowth) writer.WriteNumber("nativeMemoryGrowthBytes", nativeGrowth); else writer.WriteNull("nativeMemoryGrowthBytes");
                    writer.WriteString("nativeMemoryGrowthSource", r.Backend == "native"
                        ? "process private bytes (GetProcessMemoryInfo PrivateUsage) delta per sample in the native worker process"
                        : "not measurable in this managed process: CLR/JIT private bytes dominate; use trackedNativeGrowthBytesPerSample");
                    if (r.TrackedNativeGrowth is double tracked) writer.WriteNumber("trackedNativeGrowthBytesPerSample", tracked); else writer.WriteNull("trackedNativeGrowthBytesPerSample");
                    writer.WriteString("nativeTrackingCoverage", r.Backend == "native"
                        ? "process private bytes delta in the native worker process; includes DLL/heap/OS allocator effects and is not AngelScript allocator bytes"
                        : "net live runtime-tracked requested bytes; excludes allocator overhead and untracked allocations");
                    writer.WriteNumber("scriptResult", r.Value);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray(); writer.WriteEndObject();
            }
            return 0;
        }
        catch (Exception error) { Console.Error.WriteLine(error); return 1; }
    }

    static void Validate(string fixture, string backend, int result, Dictionary<string, int> referenceResults)
    {
        if (fixture == "interop" && result != 606) throw new InvalidOperationException($"{backend} vector interop returned {result}, expected 606.");
        if (referenceResults.TryGetValue(fixture, out int expected) && result != expected)
            throw new InvalidOperationException($"{backend} {fixture} returned {result}, expected {expected} from another backend.");
        referenceResults[fixture] = result;
    }

    static void RunNative(int warmup, int samples, List<Result> results, Dictionary<string, int> referenceResults)
    {
        var report = NativeWorker.Run(warmup, samples);
        nativeProcessPrivateStart = report.ProcessPrivateBytesAtStart;
        nativeProcessPrivateEnd = report.ProcessPrivateBytesAtEnd;
        var nativeResults = report.Measurements;
        if (nativeResults.Count != Fixtures.Length)
            throw new InvalidOperationException($"Native worker reported {nativeResults.Count} fixtures, expected {Fixtures.Length}.");
        var byFixture = new Dictionary<string, NativeWorker.Measurement>(StringComparer.Ordinal);
        foreach (var measurement in nativeResults)
        {
            if (!byFixture.TryAdd(measurement.Fixture, measurement))
                throw new InvalidOperationException($"Native worker reported fixture {measurement.Fixture} more than once.");
            if (Array.IndexOf(Fixtures, measurement.Fixture) < 0)
                throw new InvalidOperationException($"Native worker reported an unknown fixture {measurement.Fixture}.");
        }
        foreach (string fixture in Fixtures)
        {
            if (!byFixture.TryGetValue(fixture, out var measurement))
                throw new InvalidOperationException($"Native worker did not report fixture {fixture}.");
            Validate(fixture, "native", measurement.Value, referenceResults);
            results.Add(new("native", fixture, measurement.NanosecondsPerOperation, null, null,
                measurement.Checksum, measurement.PrivateByteGrowth, measurement.Value));
            Console.WriteLine($"{"native",-8} {fixture,-10} {measurement.NanosecondsPerOperation,12:F1} ns/op {measurement.OperationsPerSecond,12:F0} op/s {"n/a",10} managed B/op; process private bytes growth {measurement.PrivateByteGrowth,10:F0} B/sample (not allocator bytes)");
        }
        Console.WriteLine($"native   worker process private bytes: {report.ProcessPrivateBytesAtStart} -> {report.ProcessPrivateBytesAtEnd} ({report.ProcessPrivateBytesAtEnd - report.ProcessPrivateBytesAtStart:+0;-0;0} B total, includes loader/heap effects)");
    }

    static (double, double, double) Sample(IBackend backend)
    {
        ulong nativeBefore = backend.TrackedNativeLiveBytes();
        long bytes = GC.GetAllocatedBytesForCurrentThread(), start = Stopwatch.GetTimestamp(), count = 0, sum = 0;
        do { for (int i = 0; i < 16; i++) { sum = unchecked(sum + backend.Invoke()); count++; } }
        while (Stopwatch.GetElapsedTime(start).TotalMilliseconds < 100);
        long elapsed = Stopwatch.GetTimestamp() - start; bytes = GC.GetAllocatedBytesForCurrentThread() - bytes; checksum = unchecked(checksum + sum);
        ulong nativeAfter = backend.TrackedNativeLiveBytes();
        double growth = nativeAfter >= nativeBefore ? nativeAfter - nativeBefore : -(double)(nativeBefore - nativeAfter);
        return (elapsed * (1_000_000_000d / Stopwatch.Frequency) / count, (double)bytes / count, growth);
    }
    static double Median(double[] a) => a.Length % 2 == 0 ? (a[a.Length / 2 - 1] + a[a.Length / 2]) / 2 : a[a.Length / 2];
    interface IBackend : IDisposable { void Select(string name); int Invoke(); ulong TrackedNativeLiveBytes(); }
    sealed class ManagedBackend : IBackend
    {
        readonly ScriptEngine engine; readonly ScriptModule module; readonly ScriptContext context; ScriptFunction function = null!;
        public ManagedBackend(ScriptDispatchMode mode)
        {
            engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode }); engine.RegisterStandardLibrary();
            BenchmarkVec3.RegisterBindings(engine);
            BenchmarkVectorApi.RegisterBindings(engine);
            using var compiler = new NativeScriptCompiler(engine);
            module = compiler.Compile("bench", new ScriptSection("bench", Source)); context = engine.CreateContext();
        }
        public void Select(string name) => function = module.GetFunction($"int {name}()");
        public ulong TrackedNativeLiveBytes() => module.Linked.Heap.Allocations.LiveBytes;
        public int Invoke()
        {
            context.Prepare(function); var status = context.Execute();
            if (status != ScriptExecutionStatus.Finished) throw new InvalidOperationException($"Script returned {status}: {context.Exception}");
            return context.GetReturnValue<int>();
        }
        public void Dispose() { context.Dispose(); module.Dispose(); engine.Dispose(); }
    }
}

// Native measurement runs in a separate native process so CLR/JIT private
// bytes never contaminate the process-private-bytes growth metric. The worker
// executable is built from native/tests/bench_worker.cpp.
internal static class NativeWorker
{
    internal readonly record struct Measurement(string Fixture, double NanosecondsPerOperation,
        double OperationsPerSecond, ulong Checksum, double PrivateByteGrowth, int Value);

    internal readonly record struct Report(IReadOnlyList<Measurement> Measurements,
        long ProcessPrivateBytesAtStart, long ProcessPrivateBytesAtEnd);

    const string WorkerName = "asnet_bench_worker.exe";

    internal static Report Run(int warmup, int samples)
    {
        string executable = Locate();
        string output = Path.Combine(Path.GetTempPath(), $"asnet-bench-{Guid.NewGuid():N}.json");
        try
        {
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add("--backend"); start.ArgumentList.Add("native");
            start.ArgumentList.Add("--warmup"); start.ArgumentList.Add(warmup.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add("--samples"); start.ArgumentList.Add(samples.ToString(CultureInfo.InvariantCulture));
            start.ArgumentList.Add("--json"); start.ArgumentList.Add(output);
            using var process = StartWorker(start, executable);
            // Drain both pipes concurrently; a synchronous ReadToEnd would block
            // forever on a hung worker and defeat the timeout below.
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            // Every worker sample runs at least 100 ms, for eight fixtures, so the
            // budget below only expires if the worker is genuinely stuck.
            int budgetMilliseconds = checked((int)Math.Min(int.MaxValue,
                (warmup + (long)samples) * Bench.Fixtures.Length * 100L + 120_000L));
            if (!process.WaitForExit(budgetMilliseconds))
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception killError) when (killError is InvalidOperationException or System.ComponentModel.Win32Exception) { }
                throw new TimeoutException($"Native benchmark worker did not finish within {budgetMilliseconds} ms: {executable}");
            }
            string standardOutput = outputTask.GetAwaiter().GetResult();
            string standardError = errorTask.GetAwaiter().GetResult();
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"Native benchmark worker exited with code {process.ExitCode}." +
                    (string.IsNullOrWhiteSpace(standardError) ? "" : $"\n{standardError.Trim()}") +
                    (string.IsNullOrWhiteSpace(standardOutput) ? "" : $"\n{standardOutput.Trim()}"));
            if (string.IsNullOrWhiteSpace(standardError) is false) Console.Error.WriteLine(standardError.Trim());
            return Parse(output);
        }
        finally
        {
            try { File.Delete(output); }
            catch (Exception deleteError) when (deleteError is IOException or UnauthorizedAccessException) { }
        }
    }

    static Process StartWorker(ProcessStartInfo start, string executable)
    {
        try
        {
            return Process.Start(start)
                ?? throw new InvalidOperationException($"Unable to start native benchmark worker: {executable}");
        }
        catch (Exception startError) when (startError is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            throw new InvalidOperationException(
                $"Unable to start the native benchmark worker at {executable}. " +
                "It needs angelscript_net_reference.dll beside it; rebuild with " +
                "cmake --build artifacts/native --config Release.", startError);
        }
    }

    static Report Parse(string path)
    {
        if (!File.Exists(path))
            throw new InvalidOperationException("Native benchmark worker completed without writing its JSON report.");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var root = document.RootElement;
        if (root.GetProperty("backend").GetString() != "native")
            throw new InvalidOperationException("Native benchmark worker reported a non-native backend.");
        var measurements = new List<Measurement>();
        foreach (var entry in root.GetProperty("results").EnumerateArray())
        {
            string fixture = entry.GetProperty("fixture").GetString() ?? throw new InvalidOperationException("Native worker fixture name missing.");
            double ns = entry.GetProperty("medianNsPerOperation").GetDouble();
            double rate = entry.GetProperty("operationsPerSecond").GetDouble();
            ulong checksum = entry.GetProperty("checksum").GetUInt64();
            double growth = entry.GetProperty("nativeMemoryGrowthBytes").GetDouble();
            int value = entry.GetProperty("result").GetInt32();
            if (!(ns > 0) || double.IsInfinity(ns)) throw new InvalidOperationException($"Native worker reported an invalid duration for {fixture}.");
            double expectedRate = 1_000_000_000d / ns;
            if (!(rate > 0) || double.IsInfinity(rate) || Math.Abs(rate - expectedRate) > expectedRate * 0.001)
                throw new InvalidOperationException($"Native worker reported an inconsistent throughput for {fixture}: {rate} vs {expectedRate}.");
            measurements.Add(new Measurement(fixture, ns, rate, checksum, growth, value));
        }
        ulong fixtureSum = 0;
        foreach (var measurement in measurements) fixtureSum = unchecked(fixtureSum + measurement.Checksum);
        ulong reported = root.GetProperty("checksum").GetUInt64();
        if (fixtureSum != reported)
            throw new InvalidOperationException($"Native worker checksum mismatch: fixtures sum to {fixtureSum}, root reports {reported}.");
        if (fixtureSum == 0)
            throw new InvalidOperationException("Native worker produced a zero checksum; the measured work was not consumed.");
        // The worker always reports these; a missing field means an incompatible
        // worker build, and inventing totals would misreport native memory.
        long start = root.GetProperty("processPrivateBytesAtStart").GetInt64();
        long end = root.GetProperty("processPrivateBytesAtEnd").GetInt64();
        return new Report(measurements, start, end);
    }

    static string Locate()
    {
        string? configured = Environment.GetEnvironmentVariable("ASNET_BENCH_WORKER");
        if (!string.IsNullOrWhiteSpace(configured))
            return File.Exists(configured) ? Path.GetFullPath(configured)
                : throw new FileNotFoundException($"ASNET_BENCH_WORKER points to a missing file: {configured}");
        // Prefer a copy published beside the app, then walk up toward the
        // repository's artifacts/native/Release output.
        string copy = Path.Combine(AppContext.BaseDirectory, WorkerName);
        if (File.Exists(copy)) return copy;
        foreach (var root in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory })
        {
            var directory = new DirectoryInfo(root);
            while (directory is not null)
            {
                string candidate = Path.Combine(directory.FullName, "artifacts", "native", "Release", WorkerName);
                if (File.Exists(candidate)) return candidate;
                directory = directory.Parent;
            }
        }
        foreach (string entry in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (entry.Length == 0) continue;
            string candidate = Path.Combine(entry, WorkerName);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException(
            $"The native benchmark backend requires {WorkerName}, which was not found. " +
            "Build it with: cmake --build artifacts/native --config Release " +
            "(target asnet_bench_worker, built from native/tests/bench_worker.cpp), " +
            "or set ASNET_BENCH_WORKER to its path. Native measurements are never fabricated.");
    }
}

[ScriptValueType("Vec3")]
public partial struct BenchmarkVec3 { public float x, y, z; }

[ScriptModule]
public static partial class BenchmarkVectorApi
{
    [ScriptExport] public static BenchmarkVec3 Shift(BenchmarkVec3 value) { value.x++; value.y++; value.z++; return value; }
    [ScriptExport] public static void BumpVector(ref BenchmarkVec3 value) { value.x++; value.y++; value.z++; }
}
