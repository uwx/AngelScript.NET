# Engine comparison benchmarks

BenchmarkDotNet harness comparing AngelScript.NET against four other embeddable
scripting stacks and a raw C# baseline on identical workloads.

| Engine | Version | Execution |
|---|---|---|
| `RawDotNet` | .NET 10 | hand-written C#, no interpreter |
| `AngelScriptManaged` | this repo | managed VM (`Switch` dispatch), bytecode compiled by the pinned native compiler |
| `AngelScriptNative` | AngelScript 2.38.0 | upstream native VM through the test-only `angelscript_net_reference` oracle |
| `LuaCSharp` | 0.5.8 | managed Lua 5.2 (`nuskey8/Lua-CSharp`) |
| `MoonSharp` | 2.0.0 | managed Lua 5.2 |
| `NLua` | 1.7.9 | native Lua 5.4 via KeraLua |

## Workloads

Seven functions, each mirroring a fixture from
`benchmarks/AngelScript.Benchmarks/Program.cs` (same loop counts and expected
results):

| Fixture | Work | Expected result |
|---|---|---:|
| `arithmetic` | 200 iterations of `x += i*3` | 59700 |
| `calls` | 100 calls to a script function | 100 |
| `recursion` | depth-50 recursion | 50 |
| `objects` | 50 interface-dispatched method calls on one object | 350 |
| `strings` | 20 string concatenations | 25 |
| `arrays` | sort a 5-element array, sum it | 15 |
| `hostcall` | 1000 calls into a C# function | 1000 |

`GlobalSetup` runs every fixture on the selected engine and throws if the
result differs, so a mistranslated workload fails instead of silently
benchmarking different work.

## What is measured

Only the call itself. Each engine compiles its module and resolves its
functions in setup; the benchmark body is one `Prepare`/`Execute` pair (or the
engine equivalent) plus return-value read. That is deliberate: it is the
per-call price an embedder pays. Compilation and startup are excluded, so this
does not measure engine load time.

`MemoryDiagnoser` reports managed allocation per call. `AngelScriptNative`
allocates nothing managed by design — it crosses a `LibraryImport` boundary —
so its `Allocated` column measures only the benchmark's own scaffolding.

## Running

```sh
dotnet run --project benchmarks/AngelScript.EngineComparison -c Release -- --filter '*' --exporters json
```

Filter one engine or one workload:

```sh
dotnet run --project benchmarks/AngelScript.EngineComparison -c Release -- --filter '*Engine=NLua*'
dotnet run --project benchmarks/AngelScript.EngineComparison -c Release -- --filter '*HostCall*'
```

Requires `angelscript_net.dll` and `angelscript_net_reference.dll` from
`artifacts/native/Release` (build them with
`cmake --build artifacts/native --config Release`) and the win-x64 `lua54.dll`
shipped by the NLua package. Results land in
`artifacts/bench-engine-comparison/`.

## Interpreting the numbers

Call setup costs roughly 50–80 ns per invocation (measured on a focused probe,
`Prepare` plus `Execute` of `int run(int)`). For fixtures whose script bodies
are only tens of instructions, a meaningful share of the measurement is that
fixed cost plus the harness's own dispatch, not interpretation.

The arithmetic fixture runs 200 loop iterations, which is on the order of a
thousand bytecode instructions. Compare the interpreter columns against each
other on that fixture; the raw .NET column collapses to a constant and is only
a ceiling.

Note: calling `Execute()` again on an already-finished context returns
immediately, so any "execute-only" micro-probe must re-prepare first or it
measures nothing.

### Measuring small effects

BenchmarkDotNet medians on a shared desktop drifted by up to 23% between runs
of the *same* binary, which is larger than any of the dispatch optimizations
below. For single-digit percentage changes, prefer a minimum-of-N probe:
warm the fixture for a few hundred milliseconds so tiered JIT promotes the
dispatcher, then time many short batches and report the fastest. Interference
can only make a batch slower, so the minimum is stable to a few percent while
the median is not.

Script opcode mix matters more than the language. In these fixtures the
compiler emits a safepoint (`SUSPEND`) every few instructions — 7 of 17
instructions in `arithmetic`, 11 of 32 in `branches` — and each one only
advances the program counter and polls for abort/suspend.

## Caveats

- `RawDotNet` is fully JIT-optimized: `Add`/`AddOne` inline and the `calls` loop
  collapses to a constant. It is the ceiling (what the same work costs with no
  interpreter and no dynamic dispatch), not a naive-interpreter baseline.
- The native AngelScript numbers run through a C ABI callback and a `LibraryImport`
  boundary for `hostcall`; an embedder using the C++ API directly would avoid
  part of that overhead.
- NLua marshals `hostcall` through `Func<double,double>`; the other engines use
  the narrowest native integer type available. Lua has one numeric type (double),
  so all Lua-side arithmetic is floating point.
- Lua's `table.sort` and AngelScript's `sortAsc` sort the same five values, but
  they are different algorithms on different value representations.
- Short runs on a shared machine are noisy; use the default job (`--job default`)
  or more iterations before drawing conclusions within ~10%.
