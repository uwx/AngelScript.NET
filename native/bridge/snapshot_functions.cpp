#include "snapshot_graph.h"
#include "system_identity.h"

#include "as_scriptengine.h"
#include "as_module.h"
#include "as_scriptfunction.h"
#include "as_typeinfo.h"
#include "as_objecttype.h"
#include "as_callfunc.h"
#include "as_property.h"
#include "as_namespace.h"

#include <stdexcept>
#include <string>
#include <unordered_set>

namespace asnet_snapshot_detail {
namespace {
std::string text(const char *s) { return s ? std::string(s) : std::string(); }

std::string section_name(asCScriptEngine *engine, int index) {
    if (index < 0) return {};
    if (static_cast<asUINT>(index) >= engine->scriptSectionNames.GetLength() || !engine->scriptSectionNames[index])
        throw std::runtime_error("Invalid script section index in function metadata");
    return text(engine->scriptSectionNames[index]->AddressOf());
}

void write_pattern(snapshot_graph &graph, binary_writer &out, asSListPatternNode *node) {
    std::unordered_set<asSListPatternNode *> seen;
    std::vector<asSListPatternNode *> nodes;
    for (; node; node = node->next) {
        if (!seen.insert(node).second) throw std::runtime_error("Cyclic function list pattern");
        nodes.push_back(node);
    }
    if (nodes.size() > UINT32_MAX) throw std::length_error("Function list pattern is too large");
    out.u32(static_cast<uint32_t>(nodes.size()));
    for (auto *item : nodes) {
        if (item->type < asLPT_REPEAT || item->type > asLPT_TYPE)
            throw std::runtime_error("Unknown function list pattern node");
        out.u32(static_cast<uint32_t>(item->type));
        if (item->type == asLPT_TYPE)
            graph.write_datatype(out, static_cast<asSListPatternDataTypeNode *>(item)->dataType);
    }
}

void write_system(snapshot_graph &graph, binary_writer &out, asCScriptFunction *function) {
    if (function->funcType != asFUNC_SYSTEM) { out.byte(0); return; }
    if (!graph.identities || !function->sysFuncIntf)
        throw std::runtime_error("Missing system function identity or call layout: " + text(function->GetDeclaration()));
    const auto identity = graph.identities->classify(function);
    const auto &sys = *function->sysFuncIntf;
    out.byte(static_cast<uint8_t>(identity.kind));
    out.u64(identity.id);
    out.i32(static_cast<int32_t>(sys.callConv));
    out.i32(sys.baseOffset);
    out.byte(sys.hostReturnInMemory); out.byte(sys.hostReturnFloat);
    out.i32(sys.hostReturnSize); out.i32(sys.paramSize);
    out.byte(sys.takesObjByVal); out.byte(sys.returnAutoHandle);
    out.i32(sys.compositeOffset); out.byte(sys.isCompositeIndirect);
    out.u32(sys.paramAutoHandles.GetLength());
    for (asUINT i = 0; i < sys.paramAutoHandles.GetLength(); ++i) out.byte(sys.paramAutoHandles[i]);
    out.u32(sys.cleanArgs.GetLength());
    for (asUINT i = 0; i < sys.cleanArgs.GetLength(); ++i) {
        const auto &entry = sys.cleanArgs[i];
        out.i32(graph.add_type(entry.ot)); out.i32(entry.op); out.i32(entry.off);
    }
}

void write_import(snapshot_graph &graph, binary_writer &out, asCScriptFunction *function) {
    if (function->funcType != asFUNC_IMPORTED) { out.byte(0); return; }
    if (!function->module) throw std::runtime_error("Imported function has no module: " + text(function->GetDeclaration()));
    sBindInfo *binding = nullptr;
    for (asUINT i = 0; i < function->module->m_bindInformations.GetLength(); ++i) {
        auto *candidate = function->module->m_bindInformations[i];
        if (candidate && candidate->importedFunctionSignature == function) {
            if (binding) throw std::runtime_error("Duplicate imported function binding");
            binding = candidate;
        }
    }
    if (!binding) throw std::runtime_error("Missing imported function binding: " + text(function->GetDeclaration()));
    out.byte(1);
    out.text(text(binding->importFromModule.AddressOf()));
    asCScriptFunction *bound = nullptr;
    if (binding->boundFunctionId >= 0) {
        bound = static_cast<asCScriptFunction *>(graph.engine->GetFunctionById(binding->boundFunctionId));
        if (!bound) throw std::runtime_error("Invalid imported function binding: " + text(function->GetDeclaration()));
    }
    out.i32(graph.add_function(bound));
}
}

void write_function_record(snapshot_graph &graph, asCScriptFunction *function, binary_writer &out) {
    if (!function) throw std::invalid_argument("Null function record");
    if (function->funcType == asFUNC_DELEGATE)
        throw std::runtime_error("Cannot snapshot a live delegate object: " + text(function->GetDeclaration()));
    const std::string declaration = text(function->GetDeclaration(true, true, true));
    out.i32(graph.add_function(function));
    out.text(text(function->GetModuleName()));
    out.i32(graph.add_type(function->objectType));
    out.u32(static_cast<uint32_t>(function->funcType));
    out.i32(graph.add_type(function->funcdefType));
    out.text(text(function->GetName())); out.text(text(function->GetNamespace())); out.text(declaration);
    graph.write_datatype(out, function->returnType);
    // GetReturnTypeId assigns an engine type ID, which corrupts the synthetic
    // function-behaviour type used as the delegate factory's return type.
    const asDWORD returnFlags = function->returnType.IsReference()
        ? asTM_INOUTREF | (function->returnType.IsReadOnly() ? asTM_CONST : 0)
        : asTM_NONE;
    out.u32(returnFlags);
    out.u32(function->parameterTypes.GetLength());
    for (asUINT i = 0; i < function->parameterTypes.GetLength(); ++i) {
        graph.write_datatype(out, function->parameterTypes[i]);
        const uint32_t modifiers = i < function->inOutFlags.GetLength() ? static_cast<uint32_t>(function->inOutFlags[i]) : 0;
        out.u32(modifiers | (function->parameterTypes[i].IsReadOnly() ? asTM_CONST : 0));
        out.text(i < function->parameterNames.GetLength() ? text(function->parameterNames[i].AddressOf()) : std::string());
        const auto *arg = i < function->defaultArgs.GetLength() ? function->defaultArgs[i] : nullptr;
        out.byte(arg != nullptr); if (arg) out.text(text(arg->AddressOf()));
    }
    uint32_t traits = 0;
    for (unsigned bit = 0; bit <= 12; ++bit)
        if (function->traits.GetTrait(static_cast<asEFuncTrait>(1u << bit))) traits |= 1u << bit;
    out.u32(traits); out.u32(function->accessMask);
    out.i32(function->GetSpaceNeededForArguments()); out.i32(function->GetSpaceNeededForReturnValue());
    out.byte(function->objectType != nullptr); out.byte(function->DoesReturnOnStack());
    out.byte(function->dontCleanUpOnException); out.i32(function->vfTableIdx);
    out.u32(function->templateSubTypes.GetLength());
    for (asUINT i = 0; i < function->templateSubTypes.GetLength(); ++i) graph.write_datatype(out, function->templateSubTypes[i]);
    write_pattern(graph, out, function->listPattern);
    write_system(graph, out, function);
    write_import(graph, out, function);

    auto *data = function->scriptData;
    if (function->funcType == asFUNC_SCRIPT && !data)
        throw std::runtime_error("Script function has no executable metadata: " + declaration);
    out.byte(data != nullptr);
    if (!data) return;
    out.u32(data->variableSpace); out.i32(data->stackNeeded);
    auto code = relocate_bytecode(declaration.c_str(), data->byteCode.GetLength() ? &data->byteCode[0] : nullptr,
                                  data->byteCode.GetLength(), snapshot_graph::resolve_callback, &graph);
    out.u32(static_cast<uint32_t>(code.words.size()));
    for (auto word : code.words) out.u32(word);
    if (data->jumpTableInfo.GetLength() & 1)
        throw std::runtime_error("Malformed jump table metadata: " + declaration);
    std::unordered_set<uint32_t> jumpTables;
    std::unordered_set<uint32_t> instructionOffsets;
    for (size_t pos = 0; pos < code.words.size();) {
        instructionOffsets.insert(static_cast<uint32_t>(pos));
        pos += asBCTypeSize[asBCInfo[code.words[pos] & 0xffu].type];
    }
    out.u32(data->jumpTableInfo.GetLength() / 2);
    for (asUINT i = 0; i < data->jumpTableInfo.GetLength(); i += 2) {
        uint32_t position = data->jumpTableInfo[i], count = data->jumpTableInfo[i + 1];
        if (!count || !instructionOffsets.count(position) || !jumpTables.insert(position).second ||
            (code.words[position] & 0xffu) != asBC_JMPP ||
            uint64_t(position) + 1 + uint64_t(count) * 2 > code.words.size())
            throw std::runtime_error("Invalid jump table metadata: " + declaration);
        for (uint32_t j = 0; j < count; ++j)
            if ((code.words[position + 1 + size_t(j) * 2] & 0xffu) != asBC_JMP)
                throw std::runtime_error("Invalid jump table entry: " + declaration);
        out.u32(position); out.u32(count);
    }
    for (uint32_t pos : instructionOffsets)
        if ((code.words[pos] & 0xffu) == asBC_JMPP && !jumpTables.count(pos))
            throw std::runtime_error("Missing jump table metadata: " + declaration);
    out.u32(static_cast<uint32_t>(code.relocations.size()));
    for (const auto &reloc : code.relocations) {
        out.u32(reloc.instruction_offset); out.u32(reloc.operand_offset); out.byte(reloc.operand_width);
        out.byte(static_cast<uint8_t>(reloc.kind)); out.u64(reloc.target_id);
    }
    out.u32(data->variables.GetLength());
    for (asUINT i = 0; i < data->variables.GetLength(); ++i) {
        auto *var = data->variables[i];
        if (!var) throw std::runtime_error("Null local variable metadata: " + declaration);
        out.text(text(var->name.AddressOf())); graph.write_datatype(out, var->type);
        out.i32(var->stackOffset); out.byte(var->onHeap); out.u32(var->declaredAtProgramPos);
    }
    out.u32(data->objVariableInfo.GetLength());
    for (asUINT i = 0; i < data->objVariableInfo.GetLength(); ++i) {
        const auto &entry = data->objVariableInfo[i];
        out.u32(entry.programPos); out.i32(entry.variableOffset); out.u32(static_cast<uint32_t>(entry.option));
    }
    out.u32(data->tryCatchInfo.GetLength());
    for (asUINT i = 0; i < data->tryCatchInfo.GetLength(); ++i) {
        const auto &entry = data->tryCatchInfo[i];
        out.u32(entry.tryPos); out.u32(entry.catchPos); out.u32(entry.stackSize);
    }
    if ((data->lineNumbers.GetLength() & 1) || (data->sectionIdxs.GetLength() & 1))
        throw std::runtime_error("Malformed function source map: " + declaration);
    out.text(section_name(graph.engine, data->scriptSectionIdx)); out.i32(data->declaredAt);
    out.u32(data->lineNumbers.GetLength() / 2);
    for (asUINT i = 0; i < data->lineNumbers.GetLength(); i += 2) {
        out.i32(data->lineNumbers[i]); out.i32(data->lineNumbers[i + 1]);
    }
    out.u32(data->sectionIdxs.GetLength() / 2);
    for (asUINT i = 0; i < data->sectionIdxs.GetLength(); i += 2) {
        out.i32(data->sectionIdxs[i]); out.text(section_name(graph.engine, data->sectionIdxs[i + 1]));
    }
}

void write_global_record(snapshot_graph &graph, asCGlobalProperty *global, binary_writer &out) {
    if (!global) throw std::invalid_argument("Null global record");
    asCModule *owner = nullptr;
    int order = -1;
    for (asUINT i = 0; i < graph.engine->scriptModules.GetLength(); ++i) {
        auto *module = graph.engine->scriptModules[i];
        if (!module) continue;
        for (auto it = module->m_scriptGlobals.List(); it; it++) {
            if (*it == global) {
                if (owner && owner != module) throw std::runtime_error("Global belongs to multiple modules: " + text(global->name.AddressOf()));
                owner = module; order = it.GetIndex();
            }
        }
    }
    if (!owner) throw std::runtime_error("Registered or orphan global cannot be exported: " + text(global->name.AddressOf()));
    out.u32(graph.add_global(global)); out.text(text(owner->m_name.AddressOf()));
    out.text(text(global->name.AddressOf()));
    out.text(global->nameSpace ? text(global->nameSpace->name.AddressOf()) : std::string());
    out.text(text(owner->GetGlobalVarDeclaration(static_cast<asUINT>(order), true)));
    graph.write_datatype(out, global->type);
    out.i32(global->type.GetSizeOnStackDWords()); out.i32(global->type.GetSizeInMemoryBytes());
    out.byte(global->type.IsObject() && !global->type.IsObjectHandle());
    out.u32(global->accessMask); out.i32(order);
    out.i32(graph.add_function(global->GetInitFunc()));
}
}
