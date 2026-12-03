#include "../bridge/asnet.h"
#include "../bridge/snapshot_graph.h"
#include "../vendor/sdk/angelscript/source/as_scriptengine.h"
#include "../vendor/sdk/angelscript/source/as_module.h"
#include "../vendor/sdk/angelscript/source/as_scriptfunction.h"
#include "../vendor/sdk/angelscript/source/as_property.h"

#include <cstdint>
#include <cstring>
#include <iostream>
#include <map>
#include <set>
#include <stdexcept>
#include <string>
#include <vector>

using namespace asnet_snapshot_detail;
namespace {
using bytes = std::vector<uint8_t>;
void require(bool condition, const char *message) { if (!condition) throw std::runtime_error(message); }
void u32(bytes &out, uint32_t v) { for (unsigned i = 0; i != 4; ++i) out.push_back(static_cast<uint8_t>(v >> (8*i))); }
void u64(bytes &out, uint64_t v) { for (unsigned i = 0; i != 8; ++i) out.push_back(static_cast<uint8_t>(v >> (8*i))); }
void text(bytes &out, const std::string &v) { u32(out, static_cast<uint32_t>(v.size())); out.insert(out.end(), v.begin(), v.end()); }
void check(int status, const asnet_diagnostic &d) {
    if (status != ASNET_OK) throw std::runtime_error("bridge status " + std::to_string(status) + ": " +
        std::string(reinterpret_cast<const char *>(d.data), d.length < d.capacity ? d.length : d.capacity));
}
struct reader {
    const uint8_t *p, *end;
    reader(const uint8_t *data, size_t size) : p(data), end(data + size) {}
    void skip(size_t n) { require(n <= static_cast<size_t>(end-p), "truncated snapshot"); p += n; }
    uint8_t byte() { require(p != end, "truncated byte"); return *p++; }
    uint32_t dword() { uint32_t v = 0; for (unsigned i=0; i<4; ++i) v |= uint32_t(byte()) << (8*i); return v; }
    uint64_t qword() { uint64_t lo = dword(), hi = dword(); return lo | hi << 32; }
    std::string string() { uint32_t n = dword(); require(n <= static_cast<size_t>(end-p), "truncated string"); std::string s(reinterpret_cast<const char *>(p), n); p += n; return s; }
    reader record() { uint32_t n = dword(); require(n <= static_cast<size_t>(end-p), "truncated record"); reader r(p,n); p += n; return r; }
};
struct image {
    std::string name;
    std::vector<uint32_t> globals, functions, imports;
    std::map<uint32_t, std::string> types, funcs;
    std::map<uint32_t, std::pair<std::string, int32_t>> globalRecords;
    std::map<uint32_t, std::pair<std::string, int32_t>> importRecords;
    std::set<uint8_t> systemKinds;
    std::map<uint32_t, int32_t> baseTypes;
    std::map<uint32_t, std::vector<uint32_t>> interfaces;
    std::map<uint32_t, uint32_t> propertyCounts;
    std::vector<std::string> constants;
};
std::vector<uint32_t> ids(reader &r) { std::vector<uint32_t> result; uint32_t n=r.dword(); while (n--) result.push_back(r.dword()); return result; }
image parse(const uint8_t *data, size_t size) {
    reader r(data,size); require(size >= 4 && std::memcmp(data,"ASNM",4)==0, "bad snapshot magic"); r.skip(4);
    require(r.dword()==1 && r.dword()==ANGELSCRIPT_VERSION, "bad snapshot version"); r.skip(40);
    require(r.dword()==sizeof(void *), "bad pointer width"); r.skip(12); r.qword(); r.qword();
    image result; result.name=r.string(); result.globals=ids(r); result.functions=ids(r); result.imports=ids(r);
    uint32_t n=r.dword(); while(n--) {
        reader t=r.record(); uint32_t id=t.dword(), category=t.dword(); std::string name=t.string();
        t.string(); t.qword(); t.dword(); t.dword(); t.byte(); t.string();
        if(category==1) {
            result.baseTypes[id]=static_cast<int32_t>(t.dword()); uint32_t count=t.dword();
            auto &interfaces=result.interfaces[id];
            while(count--) { interfaces.push_back(t.dword()); t.dword(); }
            result.propertyCounts[id]=t.dword();
        }
        require(result.types.emplace(id,name).second,"duplicate type id");
    }
    n=r.dword(); while(n--) {
        reader f=r.record(); uint32_t id=f.dword(); f.string(); f.dword(); f.dword(); f.dword();
        std::string name=f.string(); f.string(); f.string(); f.dword(); f.dword(); f.dword();
        uint32_t params=f.dword(); while(params--) { f.dword(); f.dword(); f.dword(); f.string(); if(f.byte()) f.string(); }
        f.dword(); f.dword(); f.dword(); f.dword(); f.byte(); f.byte(); f.byte(); f.dword();
        uint32_t subtypes=f.dword(); while(subtypes--) { f.dword(); f.dword(); }
        uint32_t pattern=f.dword(); while(pattern--) { uint32_t kind=f.dword(); if(kind==asLPT_TYPE) { f.dword(); f.dword(); } }
        uint8_t system=f.byte();
        if(system) {
            result.systemKinds.insert(system); f.qword(); f.dword(); f.dword(); f.byte(); f.byte();
            f.dword(); f.dword(); f.byte(); f.byte(); f.dword(); f.byte();
            uint32_t handles=f.dword(); while(handles--) f.byte();
            uint32_t clean=f.dword(); while(clean--) { f.dword(); f.dword(); f.dword(); }
        }
        if(f.byte()) { std::string module=f.string(); int32_t bound=static_cast<int32_t>(f.dword()); result.importRecords.emplace(id,std::make_pair(module,bound)); }
        require(result.funcs.emplace(id,name).second,"duplicate function id");
    }
    n=r.dword(); while(n--) {
        reader g=r.record(); uint32_t id=g.dword(); g.string(); std::string name=g.string(); g.string(); g.string();
        g.dword(); g.dword(); g.dword(); g.dword(); g.byte(); g.dword(); g.dword(); int32_t init=static_cast<int32_t>(g.dword());
        require(g.p==g.end,"unexpected global record length"); require(result.globalRecords.emplace(id,std::make_pair(name,init)).second,"duplicate global id");
    }
    n=r.dword(); while(n--) result.constants.push_back(r.string());
    require(r.p==r.end,"trailing snapshot data"); return result;
}
bytes request(const std::string &module, const std::string &source) {
    bytes b; u32(b,1); text(b,module); u32(b,1); text(b,"fixture"); text(b,source); return b;
}
image snapshot(asnet_compiler *c, const char *name, asnet_diagnostic &d) {
    asnet_snapshot *s=nullptr; const uint8_t *data=nullptr; uint32_t size=0;
    check(asnet_get_snapshot(c,reinterpret_cast<const uint8_t *>(name),static_cast<uint32_t>(std::strlen(name)),&s,&data,&size,&d),d);
    try { image result=parse(data,size); check(asnet_free_snapshot(s,&d),d); return result; }
    catch (...) { asnet_free_snapshot(s,nullptr); throw; }
}
}
int main() {
    asnet_compiler *compiler=nullptr; uint8_t diagnostics[16384]{}; asnet_diagnostic d{diagnostics,sizeof(diagnostics),0};
    try {
        check(asnet_create(&compiler,&d),d);
        bytes reg; u32(reg,1); u32(reg,2); u32(reg,6); u64(reg,0); u64(reg,0); text(reg,""); text(reg,"");
        u32(reg,3); u64(reg,0); u64(reg,42); text(reg,""); text(reg,"int host(int)");
        check(asnet_register(compiler,reg.data(),static_cast<uint32_t>(reg.size()),&d),d);
        auto compile=[&](const char *name,const char *source) { auto b=request(name,source); check(asnet_compile(compiler,b.data(),static_cast<uint32_t>(b.size()),&d),d); };
        compile("provider", "shared interface I { int value(); } shared class Base : I { int n; int value() { return n; } } int sourceGlobal=7; int supplied(int x) { return x+sourceGlobal; }");
        compile("consumer", "import int supplied(int) from 'provider'; shared interface I { int value(); } shared class Base : I { int n; int value() { return n; } } class Derived : Base { int value() { return n+1; } } int first=4; string message='alpha\\0beta'; int second=first+1; int run() { Derived d; I@ i=d; array<int> a={3,1,2}; a.sortAsc(); return host(supplied(i.value()+a[0]+message.length()+second)); }");
        compile("nested", "int nested() { array<array<int>> a = {{1,2},{3,4}}; return a[1][0]; }");
        compile("switches", "int choose(int n) { switch(n) { case 0: return 10; case 1: return 20; case 2: return 30; case 3: return 40; case 4: return 50; case 5: return 60; default: return 99; } }");
        auto nested=snapshot(compiler,"nested",d);
        unsigned arrays=0; for (const auto &t : nested.types) if (t.second=="array") ++arrays;
        require(arrays >= 2, "nested array template identities were not exported");
        auto *engine=static_cast<asCScriptEngine *>(asnet_internal_engine(compiler));
        auto *provider=static_cast<asCModule *>(asnet_internal_module(compiler,"provider"));
        auto *consumer=static_cast<asCModule *>(asnet_internal_module(compiler,"consumer"));
        require(provider && consumer,"missing compiled modules");
        auto *switchModule=static_cast<asCModule *>(asnet_internal_module(compiler,"switches"));
        auto *choose=static_cast<asCScriptFunction *>(switchModule->GetFunctionByDecl("int choose(int)"));
        require(choose && choose->scriptData && choose->scriptData->jumpTableInfo.GetLength()==2,"switch fixture has no jump table");
        auto &tables=choose->scriptData->jumpTableInfo;
        const asDWORD tablePosition=tables[0], tableCount=tables[1];
        auto exportError=[&]() {
            try {
                snapshot_graph candidate(compiler,engine,switchModule,asnet_internal_identities(compiler));
                binary_writer record;
                write_function_record(candidate,choose,record);
                return std::string();
            } catch (const std::runtime_error &error) { return std::string(error.what()); }
        };
        tables.PushLast(tablePosition); tables.PushLast(tableCount);
        auto duplicateError=exportError();
        tables.PopLast(); tables.PopLast();
        require(duplicateError.find("Invalid jump table metadata")!=std::string::npos,"duplicate jump table accepted");
        tables.PopLast(); tables.PopLast();
        auto missingError=exportError();
        tables.PushLast(tablePosition); tables.PushLast(tableCount);
        require(missingError.find("Missing jump table metadata")!=std::string::npos,"missing jump table accepted");
        snapshot(compiler,"switches",d);
        auto before=snapshot(compiler,"consumer",d);
        require(before.name=="consumer" && before.globals.size()==3 && before.imports.size()==1,"incorrect module roots");
        std::vector<uint32_t> nativeGlobals;
        for (auto it=consumer->m_scriptGlobals.List(); it; it++) nativeGlobals.push_back((*it)->id);
        require(before.globals==nativeGlobals,"global order differs from native CallInit/CallExit");
        for (auto id : before.globals) { auto found=before.globalRecords.find(id); require(found!=before.globalRecords.end(),"missing global record"); require(found->second.second>=0 && before.funcs.count(static_cast<uint32_t>(found->second.second)),"missing global initializer"); }
        require(before.funcs.count(before.imports[0]) && before.funcs.at(before.imports[0])=="supplied","missing import signature");
        require(before.importRecords.count(before.imports[0]) && before.importRecords.at(before.imports[0]).first=="provider" &&
                before.importRecords.at(before.imports[0]).second==-1,"incorrect unbound import metadata");
        require(before.systemKinds.count(1) && before.systemKinds.count(2) && before.systemKinds.count(3),"missing system identity category");
        bool base=false, derived=false, interfaceType=false, array=false, stringType=false;
        for (const auto &t : before.types) { base |= t.second=="Base"; derived |= t.second=="Derived"; interfaceType |= t.second=="I"; array |= t.second=="array"; stringType |= t.second=="string"; }
        uint32_t baseId=0, derivedId=0, interfaceId=0;
        for (const auto &t : before.types) { if(t.second=="Base") baseId=t.first; if(t.second=="Derived") derivedId=t.first; if(t.second=="I") interfaceId=t.first; }
        require(before.baseTypes.at(derivedId)==static_cast<int32_t>(baseId),"incorrect derived type identity");
        bool implements=false; for(auto id : before.interfaces.at(baseId)) implements |= id==interfaceId;
        require(implements && before.propertyCounts.at(baseId)>0,"missing interface or property metadata");
        require(base && derived && interfaceType && array && stringType,"missing reachable class or template type");
        bool literal=false; for (const auto &s : before.constants) if (s==std::string("alpha\0beta",10)) literal=true;
        require(literal,"literal bytes including NUL were not preserved");
        require(consumer->BindAllImportedFunctions()>=0,"failed to bind imported function");
        auto after=snapshot(compiler,"consumer",d); auto source=snapshot(compiler,"provider",d);
        require(after.imports==before.imports && after.globals==before.globals,"unstable identities across exports");
        auto *supplied=provider->GetFunctionByDecl("int supplied(int)"); require(supplied && after.funcs.count(static_cast<uint32_t>(supplied->GetId())),"bound import target not reachable");
        require(after.importRecords.at(after.imports[0]).second==supplied->GetId(),"incorrect bound import identity");
        require(source.funcs.count(static_cast<uint32_t>(supplied->GetId())),"provider function identity differs");
        snapshot_graph graph(compiler,engine,consumer,asnet_internal_identities(compiler));
        for (asUINT i=0;i<consumer->m_scriptFunctions.GetLength();++i) graph.add_function(consumer->m_scriptFunctions[i]);
        for (auto it=consumer->m_scriptGlobals.List(); it; it++) graph.add_function((*it)->GetInitFunc());
        bool sawImport=false,sawGlobal=false,sawString=false,sawFunction=false,sawType=false;
        for (size_t i=0;i<graph.functions.size();++i) {
            auto *fn=graph.functions[i]; if (!fn->scriptData) continue;
            auto code=relocate_bytecode(fn->GetDeclaration(),fn->scriptData->byteCode.AddressOf(),fn->scriptData->byteCode.GetLength(),snapshot_graph::resolve_callback,&graph);
            for (const auto &rel : code.relocations) {
                require(rel.instruction_offset+rel.operand_offset+rel.operand_width<=code.words.size(),"relocation outside code");
                for (unsigned j=0;j<rel.operand_width;++j) require(code.words[rel.instruction_offset+rel.operand_offset+j]==0,"native operand not removed");
                switch (rel.kind) {
                case target_kind::type: sawType=true; require(before.types.count(static_cast<uint32_t>(rel.target_id) & ~(asTYPEID_OBJHANDLE|asTYPEID_HANDLETOCONST)) || rel.target_id<=asTYPEID_DOUBLE,"unknown relocated type"); break;
                case target_kind::function: sawFunction=true; require(after.funcs.count(static_cast<uint32_t>(rel.target_id)),"unknown relocated function"); sawImport |= rel.target_id==before.imports[0]; break;
                case target_kind::global: sawGlobal=true; require(after.globalRecords.count(static_cast<uint32_t>(rel.target_id)),"unknown relocated global"); break;
                case target_kind::string_constant: sawString=true; require(rel.target_id<graph.constants.size(),"unknown relocated string"); break;
                }
            }
        }
        require(sawImport && sawGlobal && sawString && sawFunction && sawType,"missing relocation kind");
        check(asnet_destroy(compiler,&d),d); compiler=nullptr; return 0;
    } catch (const std::exception &error) { std::cerr << error.what() << '\n'; if (compiler) asnet_destroy(compiler,nullptr); return 1; }
}
