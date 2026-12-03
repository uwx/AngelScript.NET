using AngelScript.NativeCompiler;
using AngelScript.StandardLibrary;

namespace AngelScript.Tests;

// Table-driven native differential corpus for the managed standard string and
// array add-ons. Every row executes the same script against the pinned native
// reference engine and the managed VM in both dispatch modes.
public sealed class StandardLibraryCorpusTests
{
    public static TheoryData<string, string> StringRows => new()
    {
        { "construct-copy-destruct", "string a=\"ab\"; { string b=a; b+=\"c\"; } return int(a.length());" },
        { "assign", "string a=\"x\"; string b=\"yz\"; a=b; return int(a.length());" },
        { "add-assign", "string a=\"x\"; a+=\"yz\"; return int(a.length())*10+int(a[1]);" },
        { "op-add", "string a=\"x\"; string b=\"yz\"; string c=a+b; return int(c.length())*10+int(c[0]);" },
        { "index-read", "string a=\"abc\"; return int(a[1]);" },
        { "index-mutate", "string a=\"abc\"; a[1]=uint8(90); return int(a[1]);" },
        { "length", "string a=\"a\\0b\"; return int(a.length());" },
        { "op-equals", "string a=\"ab\"; string b=\"ab\"; string c=\"a\"; return (a==b?1:0)*10+(a==c?1:0);" },
        { "op-compare", "string a=\"ab\"; string b=\"ac\"; return (a<b?-1:a>b?1:0)+10;" },
        { "is-empty", "string a; string b=\"x\"; return (a.isEmpty()?1:0)*10+(b.isEmpty()?1:0);" },
        { "resize", "string a=\"abc\"; a.resize(5); return int(a.length())*100+int(a[4]);" },
        { "resize-shrink", "string a=\"abcdef\"; a.resize(2); return int(a.length());" },
        { "substr", "string a=\"abcdef\"; string b=a.substr(2,3); return int(b.length())*100+int(b[0]);" },
        { "substr-defaults", "string a=\"abcdef\"; string b=a.substr(); string c=a.substr(4); return int(b.length())*10+int(c.length());" },
        { "find-first", "string a=\"abcabc\"; return a.findFirst(\"bc\")*10+a.findFirst(\"bc\",3);" },
        { "find-last", "string a=\"abcabc\"; return a.findLast(\"bc\")*10+a.findLast(\"bc\",3);" },
        { "find-first-of", "string a=\"abcabc\"; return a.findFirstOf(\"cb\")*10+a.findFirstOf(\"cb\",2);" },
        { "find-first-not-of", "string a=\"aab\"; return a.findFirstNotOf(\"a\")*10+a.findFirstNotOf(\"b\",0);" },
        { "find-last-of", "string a=\"abcabc\"; return a.findLastOf(\"ab\")*10+a.findLastOf(\"ab\",2);" },
        { "find-last-not-of", "string a=\"abcc\"; return a.findLastNotOf(\"c\")*10+a.findLastNotOf(\"a\",3);" },
        { "insert", "string a=\"ac\"; a.insert(1,\"b\"); return int(a.length())*100+int(a[1]);" },
        { "erase", "string a=\"abcdef\"; a.erase(1,3); return int(a.length())*100+int(a[1]);" },
        { "erase-default", "string a=\"abcdef\"; a.erase(3); return int(a.length());" },
        { "regex-find", "string s=\"xxab\"; uint n=0; int p=s.regexFind(\"a.\",1,n); return p*100+int(n);" },
        { "regex-find-miss", "string s=\"ab\"; uint n=7; int p=s.regexFind(\"z\",0,n); return p*100+int(n);" },
        { "valid-index-boundary", "string a=\"a\\0b\"; return int(a[1]);" },
    };

    public static TheoryData<string, string> InvalidStringRows => new()
    {
        { "insert-out-of-range", "string a=\"ab\"; a.insert(5,\"x\"); return 0;" },
        { "erase-out-of-range", "string a=\"ab\"; a.erase(5); return 0;" },
        { "invalid-regex", "string a=\"a\"; a.regexFind(\"(\",0); return 0;" },
    };

    public static TheoryData<string, string> ArrayRows => new()
    {
        { "factory-empty", "array<int> a; return int(a.length());" },
        { "factory-length", "array<int> a(4); return int(a.length())*10+int(a[0]);" },
        { "factory-value", "array<int> a(3,7); return int(a.length())*10+a[2];" },
        { "list-factory", "array<int> a={3,1,2}; return a[0]*100+a[1]*10+a[2];" },
        { "list-factory-empty", "array<int> a={}; return int(a.isEmpty()?1:0);" },
        { "index-set", "array<int> a={1,2}; a[1]=9; return a[0]*10+a[1];" },
        { "assign", "array<int> a={1,2,3}; array<int> b={4}; b=a; b[0]=7; return a[0]*10+b[0];" },
        { "handle-addref-release", "array<int>@ a=array<int>(1,5); { array<int>@ b=a; @b=null; } return a[0];" },
        { "insert", "array<int> a={1,3}; a.insertAt(1,2); return a[0]*100+a[1]*10+a[2];" },
        { "insert-array", "array<int> a={1,4}; array<int> b={2,3}; a.insertAt(1,b); return a[0]*1000+a[1]*100+a[2]*10+a[3];" },
        { "insert-self", "array<int> a={1,2}; a.insertAt(1,a); return a[0]*1000+a[1]*100+a[2]*10+a[3];" },
        { "insert-last", "array<int> a={1}; a.insertLast(2); return a[0]*10+a[1];" },
        { "remove-at", "array<int> a={1,2,3}; a.removeAt(1); return int(a.length())*100+a[0]*10+a[1];" },
        { "remove-last", "array<int> a={1,2}; a.removeLast(); return int(a.length())*10+a[0];" },
        { "remove-range", "array<int> a={1,2,3,4}; a.removeRange(1,2); return int(a.length())*100+a[0]*10+a[1];" },
        { "remove-range-clamped", "array<int> a={1,2,3}; a.removeRange(1,100); return int(a.length());" },
        { "length", "array<int> a={1,2,3}; return int(a.length());" },
        { "reserve-grow", "array<int> a={1}; a.reserve(10); return int(a.length())*10+a[0];" },
        { "resize-grow", "array<int> a={1}; a.resize(3); return int(a.length())*100+a[0]*10+a[2];" },
        { "resize-shrink", "array<int> a={1,2,3}; a.resize(1); return int(a.length())*10+a[0];" },
        { "sort-asc", "array<int> a={3,1,2}; a.sortAsc(); return a[0]*100+a[1]*10+a[2];" },
        { "sort-asc-range", "array<int> a={1,4,3,2}; a.sortAsc(1,3); return a[0]*1000+a[1]*100+a[2]*10+a[3];" },
        { "sort-desc", "array<int> a={1,3,2}; a.sortDesc(); return a[0]*100+a[1]*10+a[2];" },
        { "sort-desc-range", "array<int> a={1,4,2,3}; a.sortDesc(1,3); return a[0]*1000+a[1]*100+a[2]*10+a[3];" },
        { "sort-callback", "bool less(const int &in a, const int &in b) { return a<b; } int run() { array<int> a={3,1,2}; a.sort(less); return a[0]*100+a[1]*10+a[2]; }" },
        { "reverse", "array<int> a={1,2,3}; a.reverse(); return a[0]*100+a[1]*10+a[2];" },
        { "find", "array<int> a={1,2,3,2}; return a.find(2)*10+a.find(9);" },
        { "find-from", "array<int> a={2,1,2}; return a.find(1,2)*10+a.find(2,1);" },
        { "find-by-ref", "array<int> a={1,2,3}; int x=2; return a.findByRef(x);" },
        { "find-by-ref-from", "array<int> a={2,1,2}; int x=2; return a.findByRef(0,x)*10+a.findByRef(1,x);" },
        { "op-equals", "array<int> a={1,2}; array<int> b={1,2}; array<int> c={1,3}; return (a==b?1:0)*10+(a==c?1:0);" },
        { "is-empty", "array<int> a; array<int> b={1}; return (a.isEmpty()?1:0)*10+(b.isEmpty()?1:0);" },
        { "foreach-value", "array<int> a={3,1,2}; int s=0; foreach (auto v : a) s=s*10+v; return s;" },
        { "foreach-value-index", "array<int> a={3,1,2}; int s=0; foreach (auto v, auto i : a) s=s*10+v+int(i); return s;" },
        { "string-elements", "array<string> a={\"b\",\"a\"}; a.sortAsc(); a.insertAt(1,\"z\"); return int(a[0][0])*100+int(a[1][0])*10+int(a[2][0]);" },
        { "string-equality", "array<string> a={\"a\",\"b\"}; array<string> b={\"a\",\"b\"}; return a==b?1:0;" },
        { "nested-elements", "array<array<int>> a={{1,2},{3,4}}; array<array<int>> b=a; b[0][1]=9; return a[0][1]*100+b[0][1]*10+a[1][0];" },
        { "handle-elements", "class Node { int value; } int run() { array<Node@> a; Node@ n=Node(); n.value=3; a.insertLast(n); a.insertLast(n); @a[0]=null; return a[1].value*10+a.findByRef(n); }" },
        { "object-elements", "class Node { int value; int opCmp(const Node &in o) const { return value-o.value; } } int run() { array<Node> a(2); a[0].value=2; a[1].value=1; a.sortAsc(); return a[0].value*10+a[1].value; }" },
        { "uint8-elements", "array<uint8> a={1,2,3,4}; a.insertAt(1,uint8(8)); a.removeRange(2,2); return int(a[0])*100+int(a[1])*10+int(a[2]);" },
        { "slice-spelling", "int[] a={3,1,2}; a.sortAsc(); a.insertLast(4); return a[0]*1000+a[3]*100+int(a.length());" },
        { "double-elements", "array<double> a={2.0,1.0,3.0}; a.sortDesc(); return int(a[0])*100+int(a[1])*10+int(a[2]);" },
    };

    public static TheoryData<string, string> InvalidArrayRows => new()
    {
        { "index-out-of-bounds", "array<int> a={1}; return a[1];" },
        { "insert-out-of-bounds", "array<int> a={1}; a.insertAt(5,2); return 0;" },
        { "remove-out-of-bounds", "array<int> a={1}; a.removeAt(3); return 0;" },
        { "resize-out-of-bounds-sort", "array<int> a={1,2}; a.sortAsc(1,5); return 0;" },
        { "sort-out-of-bounds", "array<int> a={1,2}; a.sortDesc(2,4); return 0;" },
    };

    // Primitive conversion overloads registered by VmStringNumericOperations,
    // one row per (type, operation) combination.
    public static TheoryData<string, string> NumericRows => new()
    {
        { "assign-double", "string s; s=1.25; return s==\"1.25\"?1:0;" },
        { "addassign-double", "string s=\"x\"; s+=1.25; return s==\"x1.25\"?1:0;" },
        { "opadd-double", "string s=\"a\"+1.25; return s==\"a1.25\"?1:0;" },
        { "opadd-r-double", "string s=1.25+\"a\"; return s==\"1.25a\"?1:0;" },
        { "assign-float", "string s; s=float(1.5); return s==\"1.5\"?1:0;" },
        { "addassign-float", "string s=\"\"; s+=float(-2.5); return s==\"-2.5\"?1:0;" },
        { "opadd-float", "string s=\"v\"+float(2.5); return s==\"v2.5\"?1:0;" },
        { "opadd-r-float", "string s=float(2.5)+\"v\"; return s==\"2.5v\"?1:0;" },
        { "assign-int64", "string s; s=int64(-42); return s==\"-42\"?1:0;" },
        { "addassign-int64", "string s=\"n\"; s+=int64(7); return s==\"n7\"?1:0;" },
        { "opadd-int64", "string s=\"n\"+int64(-7); return s==\"n-7\"?1:0;" },
        { "opadd-r-int64", "string s=int64(-7)+\"n\"; return s==\"-7n\"?1:0;" },
        { "assign-uint64", "string s; s=uint64(42); return s==\"42\"?1:0;" },
        { "addassign-uint64", "string s=\"n\"; s+=uint64(18446744073709551615); return s==\"n18446744073709551615\"?1:0;" },
        { "opadd-uint64", "string s=\"n\"+uint64(7); return s==\"n7\"?1:0;" },
        { "opadd-r-uint64", "string s=uint64(7)+\"n\"; return s==\"7n\"?1:0;" },
        { "assign-bool", "string s; s=true; return s==\"true\"?1:0;" },
        { "addassign-bool", "string s=\"x\"; s+=false; return s==\"xfalse\"?1:0;" },
        { "opadd-bool", "string s=\"v\"+true; return s==\"vtrue\"?1:0;" },
        { "opadd-r-bool", "string s=true+\"v\"; return s==\"truev\"?1:0;" },
    };

    // Global helpers registered by VmStringUtilityDispatch.
    public static TheoryData<string, string> UtilityRows => new()
    {
        { "formatInt", "return (formatInt(255)==\"255\"?1:0)+(formatInt(-123,\"+0\",8)==\"-0000123\"?10:0);" },
        { "formatUInt", "return (formatUInt(uint64(48879),\"H\",6)==\"  BEEF\"?1:0)+(formatUInt(uint64(7))==\"7\"?10:0);" },
        { "formatFloat", "string a=formatFloat(12.375,\"\",0,2); string b=formatFloat(2.0); return (a==\"12.38\"?1:0)+(b==\"2\"?10:0);" },
        { "parseInt", "uint n=0; int64 v=parseInt(\"42x\",10,n); uint m=0; int64 w=parseInt(\"ff\",16,m); int64 d=parseInt(\"7\"); return int(v)*10000+int(n)*100+int(w)*10+int(m)+int(d)*1000000;" },
        { "parseInt-base-out-of-range", "uint n=99; int64 v=parseInt(\"42\",3,n); return int(v)*100+int(n);" },
        { "parseUInt", "uint n=0; uint64 v=parseUInt(\"ffz\",16,n); return int(v)*100+int(n);" },
        { "parseFloat", "uint n=0; double d=parseFloat(\"12.5tail\",n); return int(d*100)+int(n);" },
    };

    // Variadic format/scan registered by VmStringVariadic.
    public static TheoryData<string, string> VariadicRows => new()
    {
        { "format-placeholders", "string s=format(\"{}:{}\",12,34); return s==\"12:34\"?1:0;" },
        { "format-braces-and-string", "string s=format(\"{{{}}}\",\"x\"); return s==\"{x}\"?1:0;" },
        { "scan-two-values", "int a=0,b=0; uint n=scan(\"12 34\",a,b); return int(n)*10000+a*100+b;" },
        { "scan-stops-at-invalid", "int a=0; uint n=scan(\"12 x\",a); return int(n)*100+a;" },
    };

    public static TheoryData<string, string> InvalidVariadicRows => new()
    {
        { "format-missing-argument", "string s=format(\"{}{}\",1); return 0;" },
        { "format-unterminated-brace", "string s=format(\"{\",1); return 0;" },
    };

    [Theory]
    [MemberData(nameof(StringRows))]
    [MemberData(nameof(ArrayRows))]
    [MemberData(nameof(NumericRows))]
    [MemberData(nameof(UtilityRows))]
    [MemberData(nameof(VariadicRows))]
    public void OperationsMatchNative(string name, string body)
    {
        string source = body.Contains("int run()", StringComparison.Ordinal) ? body : $"int run() {{ {body} }}";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(0, native.State);
        foreach (var mode in new[] { ScriptDispatchMode.Switch, ScriptDispatchMode.Threaded })
        {
            using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
            engine.RegisterStandardLibrary();
            using var compiler = new NativeScriptCompiler(engine);
            using var module = compiler.Compile("corpus", new ScriptSection("corpus", source));
            using var context = engine.CreateContext();
            context.Prepare(module.GetFunction("int run()"));
            Assert.Equal(ScriptExecutionStatus.Finished, context.Execute());
            Assert.True(unchecked((int)native.Value) == context.GetReturnValue<int>(),
                $"{name} ({mode}): native {unchecked((int)native.Value)} != managed {context.GetReturnValue<int>()}");
        }
    }

    [Theory]
    [MemberData(nameof(InvalidStringRows))]
    [MemberData(nameof(InvalidArrayRows))]
    [MemberData(nameof(InvalidVariadicRows))]
    public void InvalidOperationsRaiseScriptExceptionsInBothEngines(string name, string body)
    {
        string source = $"int run() {{ {body} }}";
        var native = NativeReference.Execute(source, "int run()", []);
        Assert.Equal(3, native.State);
        foreach (var mode in new[] { ScriptDispatchMode.Switch, ScriptDispatchMode.Threaded })
        {
            using var engine = new ScriptEngine(new ScriptEngineOptions { DispatchMode = mode });
            engine.RegisterStandardLibrary();
            using var compiler = new NativeScriptCompiler(engine);
            using var module = compiler.Compile("corpus_invalid", new ScriptSection("corpus", source));
            using var context = engine.CreateContext();
            context.Prepare(module.GetFunction("int run()"));
            Assert.True(context.Execute() == ScriptExecutionStatus.Exception, $"{name} ({mode}) did not raise a script exception");
        }
    }

    // Internal GC behaviours ($beh9-$beh13) and the compiler-only template
    // callback cannot be invoked directly from script; they are exercised by the
    // collector, handle-lifetime and template-validation tests instead.
    [Fact]
    public void InternalGcAndTemplateBehavioursAreCoveredElsewhere() =>
        Assert.True(VmArrayOperations.IsCompilerOnly(0xbf48403ed4ed129bUL));
}
