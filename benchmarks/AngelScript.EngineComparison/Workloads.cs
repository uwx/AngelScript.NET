// Shared script sources. Each engine implements the same eight workloads with
// the same numeric results; the raw .NET baseline mirrors them in C#.
internal static class Workloads
{
    public static readonly string[] Names =
        ["arithmetic", "calls", "recursion", "objects", "strings", "arrays", "hostcall"];

    // Mirrors the fixtures in benchmarks/AngelScript.Benchmarks/Program.cs so the
    // numbers are comparable with the existing Switch/Threaded/native runs, with
    // two deliberate differences: recursion depth is 50 and hostcall is its own
    // 1000-iteration fixture exercising a C# host callback. Every engine's setup
    // asserts the exact result of each workload, so a mistranslation fails loudly.
    public const string AngelScript = """
        int arithmetic() { int x=0; for(int i=0;i<200;i++) x+=i*3; return x; }
        int add(int x) { return x+1; }
        int calls() { int x=0; for(int i=0;i<100;i++) x=add(x); return x; }
        int recurse(int n) { if(n==0) return 0; return 1+recurse(n-1); }
        int recursion() { return recurse(50); }
        interface Counter { int get(); }
        class Number : Counter { int value; Number(int x) { value=x; } int get() { return value; } }
        int objects() { Counter@ c=Number(7); int x=0; for(int i=0;i<50;i++) x+=c.get(); return x; }
        int strings() { string s="hello"; for(int i=0;i<20;i++) s+="x"; return int(s.length()); }
        int arrays() { array<int> a={3,1,2,5,4}; a.sortAsc(); int x=0; for(uint i=0;i<a.length();i++) x+=a[i]; return x; }
        int hostcall() { int x=0; for(int i=0;i<1000;i++) x=AddOne(x); return x; }
        """;

    public const string Lua = """
        function arithmetic() local x=0 for i=0,199 do x=x+i*3 end return x end
        function add(x) return x+1 end
        function calls() local x=0 for i=1,100 do x=add(x) end return x end
        function recurse(n) if n==0 then return 0 end return 1+recurse(n-1) end
        function recursion() return recurse(50) end
        function objects() local C={} C.__index=C function C.new(v) return setmetatable({value=v},C) end function C:get() return self.value end local c=C.new(7) local x=0 for i=1,50 do x=x+c:get() end return x end
        function strings() local s="hello" for i=1,20 do s=s.."x" end return #s end
        function arrays() local a={3,1,2,5,4} table.sort(a) local x=0 for i=1,#a do x=x+a[i] end return x end
        function hostcall() local x=0 for i=1,1000 do x=addone(x) end return x end
        """;
}
