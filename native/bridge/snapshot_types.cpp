#include "snapshot_graph.h"
#include "../vendor/sdk/angelscript/source/as_scriptengine.h"
#include "../vendor/sdk/angelscript/source/as_module.h"
#include "../vendor/sdk/angelscript/source/as_objecttype.h"
#include "../vendor/sdk/angelscript/source/as_typeinfo.h"

#include <string>
#include <unordered_set>

namespace asnet_snapshot_detail {
namespace {
void text(binary_writer &out, const asCString &value) {
    out.blob(value.AddressOf(), value.GetLength());
}

int32_t function_id(snapshot_graph &graph, int id) {
    if (!id) return graph.add_function(nullptr);
    asCScriptFunction *function = graph.engine->GetScriptFunction(id);
    if (!function)
        throw std::runtime_error("Type metadata refers to missing function ID " + std::to_string(id));
    return graph.add_function(function);
}

void functions(snapshot_graph &graph, binary_writer &out, const asCArray<int> &ids) {
    out.u32(ids.GetLength());
    for (asUINT i = 0; i < ids.GetLength(); ++i) out.i32(function_id(graph, ids[i]));
}

void pattern(snapshot_graph &graph, binary_writer &out, asSListPatternNode *node) {
    // A linked list is used upstream, including explicit start/end nesting nodes.
    std::unordered_set<asSListPatternNode *> seen;
    binary_writer nodes;
    uint32_t count = 0;
    while (node) {
        if (!seen.insert(node).second) throw std::runtime_error("Cyclic list pattern in type metadata");
        if (count == UINT32_MAX) throw std::length_error("List pattern is too large");
        ++count;
        nodes.u32(static_cast<uint32_t>(node->type));
        switch (node->type) {
        case asLPT_TYPE:
            graph.write_datatype(nodes, static_cast<asSListPatternDataTypeNode *>(node)->dataType);
            break;
        case asLPT_REPEAT: case asLPT_REPEAT_SAME: case asLPT_START: case asLPT_END:
            break;
        default:
            throw std::runtime_error("Unknown list pattern node in type metadata");
        }
        node = node->next;
    }
    out.u32(count);
    out.bytes(nodes.data.data(), nodes.data.size());
}
}

void write_type_record(snapshot_graph &graph, asCTypeInfo *type, binary_writer &out) {
    if (!type) throw std::invalid_argument("Cannot write a null type record");
    asCObjectType *object = CastToObjectType(type);
    asCEnumType *enumeration = CastToEnumType(type);
    asCTypedefType *alias = CastToTypedefType(type);
    asCFuncdefType *funcdef = CastToFuncdefType(type);
    // Template subtype placeholders are plain asCTypeInfo, not asCObjectType.
    uint32_t category = object ? 1u : enumeration ? 2u : alias ? 3u : funcdef ? 4u :
                        (type->flags & asOBJ_TEMPLATE_SUBTYPE) ? 5u : 0u;
    if (!category) throw std::runtime_error("Unsupported native type category: " + std::string(type->GetName()));

    out.i32(graph.add_type(type));
    out.u32(category);
    text(out, type->name);
    out.text(type->GetNamespace() ? type->GetNamespace() : "");
    out.u64(type->flags);
    out.i32(type->size);
    out.u32(type->accessMask);
    out.byte(type->module ? 1 : 0);
    out.text(type->module ? type->module->GetName() : "");

    if (object) {
        out.i32(graph.add_type(object->derivedFrom));
        if (!object->IsInterface() && object->interfaces.GetLength() != object->interfaceVFTOffsets.GetLength())
            throw std::runtime_error("Interface vtable offsets missing for type " + std::string(type->GetName()));
        out.u32(object->interfaces.GetLength());
        for (asUINT i = 0; i < object->interfaces.GetLength(); ++i) {
            out.i32(graph.add_type(object->interfaces[i]));
            // Interface inheritance has no vtable offset in native metadata.
            out.i32(object->IsInterface() ? -1 : static_cast<int32_t>(object->interfaceVFTOffsets[i]));
        }
        out.u32(object->properties.GetLength());
        for (asUINT i = 0; i < object->properties.GetLength(); ++i) {
            const asCObjectProperty *property = object->properties[i];
            if (!property) throw std::runtime_error("Null object property in type metadata");
            text(out, property->name);
            graph.write_datatype(out, property->type);
            out.i32(property->byteOffset);
            out.i32(property->compositeOffset);
            out.u32(property->accessMask);
            out.byte(property->isCompositeIndirect ? 1 : 0);
            out.byte(property->isPrivate ? 1 : 0);
            out.byte(property->isProtected ? 1 : 0);
            out.byte(property->isInherited ? 1 : 0);
        }
        functions(graph, out, object->methods);
        out.u32(object->virtualFunctionTable.GetLength());
        for (asUINT i = 0; i < object->virtualFunctionTable.GetLength(); ++i)
            out.i32(graph.add_function(object->virtualFunctionTable[i]));
        const asSTypeBehaviour &b = object->beh;
        const int behaviours[] = {b.factory, b.listFactory, b.copyfactory, b.construct, b.copyconstruct,
            b.destruct, b.copy, b.addref, b.release, b.templateCallback, b.gcGetRefCount,
            b.gcSetFlag, b.gcGetFlag, b.gcEnumReferences, b.gcReleaseAllReferences, b.getWeakRefFlag};
        for (int id : behaviours) out.i32(function_id(graph, id));
        functions(graph, out, b.factories);
        functions(graph, out, b.constructors);
        out.u32(object->childFuncDefs.GetLength());
        for (asUINT i = 0; i < object->childFuncDefs.GetLength(); ++i)
            out.i32(graph.add_type(object->childFuncDefs[i]));
        out.u32(object->templateSubTypes.GetLength());
        for (asUINT i = 0; i < object->templateSubTypes.GetLength(); ++i)
            graph.write_datatype(out, object->templateSubTypes[i]);
        out.byte(object->acceptValueSubType ? 1 : 0);
        out.byte(object->acceptRefSubType ? 1 : 0);
        asCObjectType *patternOwner = object;
        if (object->flags & asOBJ_LIST_PATTERN) {
            if (object->templateSubTypes.GetLength() != 1 ||
                !(patternOwner = CastToObjectType(object->templateSubTypes[0].GetTypeInfo())))
                throw std::runtime_error("Invalid list pattern owner in type metadata");
        }
        asCScriptFunction *listFactory = patternOwner->beh.listFactory ?
            graph.engine->GetScriptFunction(patternOwner->beh.listFactory) : nullptr;
        if (patternOwner->beh.listFactory && !listFactory)
            throw std::runtime_error("Missing list factory in type metadata");
        if ((object->flags & asOBJ_LIST_PATTERN) && (!listFactory || !listFactory->listPattern))
            throw std::runtime_error("Missing list pattern in type metadata");
        out.i32(graph.add_function(listFactory));
        pattern(graph, out, listFactory ? listFactory->listPattern : nullptr);
    } else if (enumeration) {
        out.u32(enumeration->enumValues.GetLength());
        for (asUINT i = 0; i < enumeration->enumValues.GetLength(); ++i) {
            const asSEnumValue *entry = enumeration->enumValues[i];
            if (!entry) throw std::runtime_error("Null enum entry in type metadata");
            text(out, entry->name);
            out.i32(entry->value);
        }
    } else if (alias) {
        graph.write_datatype(out, alias->aliasForType);
    } else if (funcdef) {
        if (!funcdef->funcdef) throw std::runtime_error("Missing funcdef signature in type metadata");
        out.i32(graph.add_function(funcdef->funcdef));
        out.i32(graph.add_type(funcdef->parentClass));
    }
}
}
