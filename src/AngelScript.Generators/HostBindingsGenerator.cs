using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace AngelScript.Generators;

[Generator]
public sealed class HostBindingsGenerator : IIncrementalGenerator
{
    private static readonly DiagnosticDescriptor Layout = Error("ASNET001", "Unsupported value layout", "Cannot export '{0}': {1}");
    private static readonly DiagnosticDescriptor Signature = Error("ASNET002", "Unsupported export signature", "Cannot export '{0}': {1}");
    private static readonly DiagnosticDescriptor Partial = Error("ASNET003", "Partial declaration required", "Cannot export '{0}': {1}");
    private static readonly DiagnosticDescriptor Duplicate = Error("ASNET004", "Duplicate script declaration", "Duplicate script declaration '{0}' in '{1}'");

    private static DiagnosticDescriptor Error(string id, string title, string message) =>
        new(id, title, message, "AngelScript.Bindings", DiagnosticSeverity.Error, true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var values = context.SyntaxProvider.ForAttributeWithMetadataName("AngelScript.ScriptValueTypeAttribute",
            static (node, _) => node is TypeDeclarationSyntax,
            static (ctx, _) => CreateModel((INamedTypeSymbol)ctx.TargetSymbol, true))
            .WithTrackingName("ValueBindingModel");
        var modules = context.SyntaxProvider.ForAttributeWithMetadataName("AngelScript.ScriptModuleAttribute",
            static (node, _) => node is TypeDeclarationSyntax,
            static (ctx, _) => CreateModel((INamedTypeSymbol)ctx.TargetSymbol, false))
            .WithTrackingName("ModuleBindingModel");
        context.RegisterSourceOutput(values, static (spc, model) => model.Publish(spc));
        context.RegisterSourceOutput(modules, static (spc, model) => model.Publish(spc));
    }

    // The model owns no symbols. Equality compares the complete emitted source and
    // declaration text (the latter includes layout attributes that affect the
    // measured runtime layout even when the emitted source is unchanged).
    // Diagnostics are deliberately never reused: their locations belong to the
    // current compilation's syntax trees.
    private sealed class BindingModel : IEquatable<BindingModel>
    {
        internal string? Hint;
        internal string? Source;
        internal string Declaration = "";
        internal readonly List<Diagnostic> Diagnostics = new();

        public bool Equals(BindingModel? other) => ReferenceEquals(this, other) ||
            (other is not null && Diagnostics.Count == 0 && other.Diagnostics.Count == 0 &&
             Hint == other.Hint && Source == other.Source && Declaration == other.Declaration);
        public override bool Equals(object? obj) => Equals(obj as BindingModel);
        public override int GetHashCode() => Hint?.GetHashCode() ?? 0;

        internal void Publish(SourceProductionContext context)
        {
            foreach (var diagnostic in Diagnostics) context.ReportDiagnostic(diagnostic);
            if (Hint is not null) context.AddSource(Hint, SourceText.From(Source!, Encoding.UTF8));
        }
    }

    private static BindingModel CreateModel(INamedTypeSymbol type, bool value)
    {
        var model = new BindingModel
        {
            Declaration = string.Join("\n", type.DeclaringSyntaxReferences.Select(r => r.GetSyntax().ToString()))
        };
        Generate(model, type, value);
        return model;
    }

    private static bool Has(ISymbol symbol, string name) => symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == "AngelScript." + name + "Attribute");
    private static string? AttributeArgument(ISymbol symbol, string name) => symbol.GetAttributes()
        .FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == "AngelScript." + name + "Attribute")?
        .ConstructorArguments.FirstOrDefault().Value as string;
    private static string TypeName(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    private static string Identifier(string name) => "@" + name;
    private static string Literal(string text) => SymbolDisplay.FormatLiteral(text, true);

    private static string? ScriptType(ITypeSymbol type)
    {
        // Enums use their actual integer representation, not a script enum name.
        // Resolve it at generation time so generated code needs no reflection.
        if (type.TypeKind == TypeKind.Enum)
        {
            var underlying = (type as INamedTypeSymbol)?.EnumUnderlyingType;
            return underlying != null && underlying.SpecialType is SpecialType.System_SByte or SpecialType.System_Byte or
                SpecialType.System_Int16 or SpecialType.System_UInt16 or SpecialType.System_Int32 or SpecialType.System_UInt32 or
                SpecialType.System_Int64 or SpecialType.System_UInt64 ? ScriptType(underlying) : null;
        }
        switch (type.SpecialType)
        {
            case SpecialType.System_Void: return "void";
            case SpecialType.System_Boolean: return "bool";
            case SpecialType.System_SByte: return "int8";
            case SpecialType.System_Byte: return "uint8";
            case SpecialType.System_Int16: return "int16";
            case SpecialType.System_UInt16: case SpecialType.System_Char: return "uint16";
            case SpecialType.System_Int32: return "int";
            case SpecialType.System_UInt32: return "uint";
            case SpecialType.System_Int64: return "int64";
            case SpecialType.System_UInt64: return "uint64";
            case SpecialType.System_Single: return "float";
            case SpecialType.System_Double: return "double";
            case SpecialType.System_String: return "string";
            // The compiler/runtime image contract currently accepts only 64-bit targets.
            case SpecialType.System_IntPtr: return "int64";
            case SpecialType.System_UIntPtr: return "uint64";
        }
        return type is INamedTypeSymbol named && named.IsUnmanagedType ? AttributeArgument(named, "ScriptValueType") : null;
    }

    private static void Generate(BindingModel model, INamedTypeSymbol type, bool value)
    {
        bool invalid = false;
        void Fail(DiagnosticDescriptor descriptor, ISymbol symbol, string reason)
        {
            invalid = true;
            model.Diagnostics.Add(Diagnostic.Create(descriptor, symbol.Locations.FirstOrDefault(), symbol.ToDisplayString(), reason));
        }
        if (type.ContainingType != null || type.Arity != 0 || type.IsFileLocal || type.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is RecordDeclarationSyntax) || !type.DeclaringSyntaxReferences.All(r =>
            r.GetSyntax() is TypeDeclarationSyntax syntax && syntax.Modifiers.Any(SyntaxKind.PartialKeyword)))
            Fail(Partial, type, "a non-file-local, non-record, non-generic top-level partial type is required");
        if (value && (!type.IsUnmanagedType || type.IsRefLikeType || type.GetAttributes().Any(a =>
            a.AttributeClass?.ToDisplayString() == "System.Runtime.InteropServices.StructLayoutAttribute" &&
            a.ConstructorArguments.Length != 0 && Convert.ToInt32(a.ConstructorArguments[0].Value) == 3)))
            Fail(Layout, type, "the type must be an unmanaged sequential or explicit-layout struct");
        if (!value && (type.IsAbstract && !type.IsStatic)) Fail(Signature, type, "abstract service types are not supported");
        string? valueName = value ? AttributeArgument(type, "ScriptValueType") : null;
        if (value && string.IsNullOrWhiteSpace(valueName)) Fail(Layout, type, "a script type name is required");

        var fields = new List<IFieldSymbol>();
        if (value)
        {
            foreach (var field in type.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic && f.DeclaredAccessibility == Accessibility.Public && !f.IsImplicitlyDeclared && !Has(f, "ScriptIgnore")))
            {
                if (field.IsFixedSizeBuffer) continue;
                if (ScriptType(field.Type) == null || field.Type.SpecialType == SpecialType.System_String)
                    Fail(Signature, field, "the field type has no unmanaged script representation");
                else fields.Add(field);
            }
        }

        var bindings = new List<Binding>();
        foreach (var method in type.GetMembers().OfType<IMethodSymbol>())
        {
            bool ctor = value && method.MethodKind == MethodKind.Constructor && !method.IsImplicitlyDeclared && method.DeclaredAccessibility == Accessibility.Public && !Has(method, "ScriptIgnore");
            if (!ctor && !Has(method, "ScriptExport")) continue;
            bool isOperator = method.MethodKind == MethodKind.UserDefinedOperator;
            bool explicitInterface = method.MethodKind == MethodKind.ExplicitInterfaceImplementation;
            if (!ctor && method.MethodKind != MethodKind.Ordinary && !isOperator && !(explicitInterface && !value && !method.IsStatic && method.ExplicitInterfaceImplementations.Length == 1)) { Fail(Signature, method, "only ordinary methods, service instance interface implementations, and supported unary or binary operators are supported"); continue; }
            if (isOperator && (!value || string.IsNullOrWhiteSpace(AttributeArgument(method, "ScriptExport")) || OperatorReceiver(method, type, AttributeArgument(method, "ScriptExport")!) < 0))
            { Fail(Signature, method, "operator declaration must match a supported operator, its operand and return types, and its receiver semantics"); continue; }
            if (method.IsGenericMethod || method.IsAsync || method.IsVararg || method.ReturnsByRefReadonly || method.Parameters.Any(p => p.IsParams || p.RefKind == RefKind.RefReadOnlyParameter) ||
                (!ctor && value && method.IsStatic && !isOperator) || (!ctor && !value && type.IsStatic && !method.IsStatic))
            { Fail(Signature, method, "generic, async, vararg, readonly-ref, params, or incompatible static methods are unsupported"); continue; }
            if (!ValidReturn(method.ReturnType, method.ReturnsByRef) || method.Parameters.Any(p => !ValidParameter(p)))
            { Fail(Signature, method, "a parameter or return type is unsupported"); continue; }
            string methodName = explicitInterface ? method.ExplicitInterfaceImplementations[0].Name : method.Name;
            string declaration = AttributeArgument(method, "ScriptExport") ?? (ctor ? "void f" : ScriptType(method.ReturnType) + (method.ReturnsByRef ? "& " : " ") + methodName) + "(" + string.Join(", ", method.Parameters.Select(ParameterDeclaration)) + ")";
            bindings.Add(new Binding(method, null, ctor ? Kind.Constructor : isOperator ? Kind.Operator : Kind.Method, declaration));
        }
        foreach (var property in type.GetMembers().OfType<IPropertySymbol>().Where(p => Has(p, "ScriptProperty")))
        {
            if (property.IsIndexer || property.ReturnsByRef || property.ReturnsByRefReadonly || property.SetMethod?.IsInitOnly == true || !ValidReturn(property.Type, false) || property.Type.SpecialType == SpecialType.System_Void || (value && property.IsStatic))
            { Fail(Signature, property, "the property type or receiver is unsupported"); continue; }
            string name = AttributeArgument(property, "ScriptProperty") ?? property.Name;
            string scriptType = ScriptType(property.Type)!;
            if (property.GetMethod?.DeclaredAccessibility == Accessibility.Public) bindings.Add(new Binding(null, property, Kind.Get, scriptType + " get_" + name + "() property"));
            if (property.SetMethod?.DeclaredAccessibility == Accessibility.Public) bindings.Add(new Binding(null, property, Kind.Set, "void set_" + name + "(" + scriptType + ") property"));
        }
        foreach (var group in bindings.GroupBy(b => b.Declaration, StringComparer.Ordinal).Where(g => g.Count() > 1))
        {
            invalid = true;
            model.Diagnostics.Add(Diagnostic.Create(Duplicate, type.Locations.FirstOrDefault(), group.Key, type.ToDisplayString()));
        }
        if (invalid) return;

        var sb = new StringBuilder("// <auto-generated/>\n#nullable enable\n");
        if (!type.ContainingNamespace.IsGlobalNamespace) sb.Append("namespace ").Append(type.ContainingNamespace.ToDisplayString()).Append(";\n");
        sb.Append(type.DeclaredAccessibility == Accessibility.Public ? "public " : "internal ");
        if (type.IsStatic) sb.Append("static ");
        if (type.IsReadOnly) sb.Append("readonly ");
        sb.Append("partial ").Append(value ? "struct " : "class ").Append(Identifier(type.Name)).Append("\n{\n");
        sb.Append("    public ").Append(value || type.IsStatic ? "static " : "").Append("unsafe void RegisterBindings(global::AngelScript.ScriptEngine engine)\n    {\n");
        if (value)
        {
            if (fields.Count != 0) sb.Append("        ").Append(TypeName(type)).Append(" __value = default;\n");
            sb.Append("        engine.RegisterValueType<").Append(TypeName(type)).Append(">(").Append(Literal(valueName!)).Append(", ");
            if (fields.Count == 0) sb.Append("global::System.ReadOnlySpan<global::AngelScript.ScriptFieldDescriptor>.Empty");
            else
            {
                sb.Append("new global::AngelScript.ScriptFieldDescriptor[] {\n");
                foreach (var field in fields)
                    sb.Append("            new global::AngelScript.ScriptFieldDescriptor(").Append(Literal(ScriptType(field.Type) + " " + field.Name)).Append(", checked((int)global::System.Runtime.CompilerServices.Unsafe.ByteOffset(ref global::System.Runtime.CompilerServices.Unsafe.As<").Append(TypeName(type)).Append(", byte>(ref __value), ref global::System.Runtime.CompilerServices.Unsafe.As<").Append(TypeName(field.Type)).Append(", byte>(ref global::System.Runtime.CompilerServices.Unsafe.AsRef(in __value.").Append(Identifier(field.Name)).Append("))))),\n");
                sb.Append("        }");
            }
            sb.Append(");\n");
        }
        for (int i = 0; i < bindings.Count; i++)
        {
            var binding = bindings[i];
            sb.Append("        engine.");
            if (binding.Kind == Kind.Constructor) sb.Append("RegisterValueConstructor<").Append(TypeName(type)).Append(">");
            else if (value) sb.Append("RegisterMethod<").Append(TypeName(type)).Append(">");
            else sb.Append("RegisterFunction");
            sb.Append('(').Append(Literal(binding.Declaration)).Append(", &__asnet_binding_").Append(i);
            if (!value && !type.IsStatic && !(binding.Method?.IsStatic ?? binding.Property!.IsStatic)) sb.Append(", this");
            sb.Append(");\n");
        }
        void EmitDependency(ITypeSymbol dependency, string member)
        {
            if (dependency.TypeKind == TypeKind.Enum || dependency.SpecialType != SpecialType.None || dependency is not INamedTypeSymbol named) return;
            string? name = AttributeArgument(named, "ScriptValueType");
            if (name == null) return;
            sb.Append("        engine.RegisterGeneratedTypeDependency<").Append(TypeName(dependency)).Append(">(")
                .Append(Literal(name)).Append(", ").Append(Literal(member)).Append(");\n");
        }
        foreach (var field in fields) EmitDependency(field.Type, field.ToDisplayString());
        foreach (var binding in bindings)
        {
            if (binding.Method is { } method)
            {
                if (binding.Kind != Kind.Constructor) EmitDependency(method.ReturnType, method.ToDisplayString() + " return");
                foreach (var parameter in method.Parameters) EmitDependency(parameter.Type, method.ToDisplayString() + " parameter " + parameter.Name);
            }
            if (binding.Property is { } property) EmitDependency(property.Type, property.ToDisplayString());
        }
        sb.Append("    }\n");
        for (int i = 0; i < bindings.Count; i++) EmitThunk(sb, type, value, bindings[i], i);
        sb.Append("}\n");
        model.Hint = type.ToDisplayString().Replace('.', '_') + (value ? ".ValueBindings.g.cs" : ".ModuleBindings.g.cs");
        model.Source = sb.ToString();
    }

    private static bool ValidReturn(ITypeSymbol type, bool byRef) => ScriptType(type) != null && (!byRef || (type.IsUnmanagedType && type.SpecialType != SpecialType.System_Void));
    private static bool ValidParameter(IParameterSymbol p) => ScriptType(p.Type) != null && p.Type.SpecialType != SpecialType.System_Void && (p.RefKind == RefKind.None || p.Type.IsUnmanagedType);
    private static string ParameterDeclaration(IParameterSymbol p) => ScriptType(p.Type) + (p.RefKind == RefKind.None ? "" : p.RefKind == RefKind.In ? "&in" : p.RefKind == RefKind.Out ? "&out" : "&inout");
    private enum Kind { Method, Constructor, Operator, Get, Set }
    private static string? OperatorToken(IMethodSymbol method) => method.MetadataName switch
    {
        "op_UnaryPlus" => "+", "op_UnaryNegation" => "-", "op_LogicalNot" => "!", "op_OnesComplement" => "~", "op_Increment" => "++", "op_Decrement" => "--",
        "op_Addition" => "+", "op_Subtraction" => "-", "op_Multiply" => "*", "op_Division" => "/", "op_Modulus" => "%",
        "op_BitwiseAnd" => "&", "op_BitwiseOr" => "|", "op_ExclusiveOr" => "^", "op_LeftShift" => "<<", "op_RightShift" => ">>", "op_UnsignedRightShift" => ">>>",
        "op_Equality" => "==", "op_Inequality" => "!=", "op_LessThan" => "<", "op_GreaterThan" => ">", "op_LessThanOrEqual" => "<=", "op_GreaterThanOrEqual" => ">=",
        _ => null
    };
    private static int OperatorReceiver(IMethodSymbol method, INamedTypeSymbol type, string declaration)
    {
        int count = method.Parameters.Length;
        if ((count != 1 && count != 2) || method.Parameters.Any(p => p.RefKind != RefKind.None) || method.ReturnsByRef || method.ReturnsByRefReadonly) return -1;
        var match = System.Text.RegularExpressions.Regex.Match(declaration, @"^\s*(?<return>[\w:]+)\s+(?<name>\w+)\s*\((?<args>[^()]*)\)\s*(?<const>const\s*)?$");
        if (!match.Success || match.Groups["return"].Value != ScriptType(method.ReturnType)) return -1;
        string name = match.Groups["name"].Value;
        string? expected = method.MetadataName switch
        {
            "op_UnaryNegation" => "opNeg", "op_OnesComplement" => "opCom",
            "op_Increment" => name == "opPostInc" ? "opPostInc" : "opPreInc",
            "op_Decrement" => name == "opPostDec" ? "opPostDec" : "opPreDec",
            "op_Addition" => "opAdd", "op_Subtraction" => "opSub", "op_Multiply" => "opMul",
            "op_Division" => "opDiv", "op_Modulus" => "opMod", "op_BitwiseAnd" => "opAnd",
            "op_BitwiseOr" => "opOr", "op_ExclusiveOr" => "opXor", "op_LeftShift" => "opShl",
            "op_RightShift" => "opShr", "op_UnsignedRightShift" => "opUShr", "op_Equality" => "opEquals",
            _ => null
        };
        if (expected == null || OperatorToken(method) == null) return -1;
        bool reverse = count == 2 && name == expected + "_r";
        if (name != expected && !reverse) return -1;
        int receiver = reverse ? 1 : 0;
        if (!SymbolEqualityComparer.Default.Equals(method.Parameters[receiver].Type, type)) return -1;
        bool mutates = method.MetadataName == "op_Increment" || method.MetadataName == "op_Decrement";
        if (mutates && (match.Groups["const"].Success || !SymbolEqualityComparer.Default.Equals(method.ReturnType, type))) return -1;
        string args = match.Groups["args"].Value.Trim();
        if (count == 1) return args.Length == 0 ? receiver : -1;
        string? argumentType = ScriptType(method.Parameters[1 - receiver].Type);
        if (argumentType == null) return -1;
        // Explicit declarations may name the parameter and pass it by value or const input reference.
        string pattern = @"^(?:const\s+)?" + System.Text.RegularExpressions.Regex.Escape(argumentType) + @"(?:\s*&\s*in)?(?:\s+\w+)?$";
        return System.Text.RegularExpressions.Regex.IsMatch(args, pattern) ? receiver : -1;
    }
    private sealed class Binding(IMethodSymbol? method, IPropertySymbol? property, Kind kind, string declaration)
    {
        internal IMethodSymbol? Method { get; } = method;
        internal IPropertySymbol? Property { get; } = property;
        internal Kind Kind { get; } = kind;
        internal string Declaration { get; } = declaration;
    }
    private static string Argument(ITypeSymbol type, int index, RefKind kind = RefKind.None)
    {
        if (type.TypeKind == TypeKind.Enum)
        {
            var underlying = ((INamedTypeSymbol)type).EnumUnderlyingType!;
            if (kind == RefKind.None)
                return "(" + TypeName(type) + ")call.GetArgument<" + TypeName(underlying) + ">(" + index + ")";
            string modifier = kind == RefKind.Ref ? "ref " : kind == RefKind.Out ? "out " : "in ";
            return modifier + "global::System.Runtime.CompilerServices.Unsafe.As<" + TypeName(underlying) + ", " + TypeName(type) + ">(ref call.GetArgumentReference<" + TypeName(underlying) + ">(" + index + "))";
        }
        if (type.SpecialType == SpecialType.System_String) return "call.GetStringArgument(" + index + ")";
        string getter = kind == RefKind.None ? "GetArgument" : "GetArgumentReference";
        string prefix = kind == RefKind.Ref ? "ref " : kind == RefKind.Out ? "out " : kind == RefKind.In ? "in " : "";
        return prefix + "call." + getter + "<" + TypeName(type) + ">(" + index + ")";
    }
    private static void EmitThunk(StringBuilder sb, INamedTypeSymbol type, bool value, Binding binding, int index)
    {
        sb.Append("    private static void __asnet_binding_").Append(index).Append("(ref global::AngelScript.HostCall call)\n    {\n");
        var method = binding.Method;
        var property = binding.Property;
        bool isStatic = method?.IsStatic ?? property?.IsStatic ?? false;
        string receiver = value ? "call.GetReceiver<" + TypeName(type) + ">()" : isStatic ? TypeName(type) : "((" + TypeName(type) + ")call.Target!)";
        string expression;
        ITypeSymbol result;
        bool byRef = false;
        if (binding.Kind == Kind.Constructor)
        {
            expression = "new " + TypeName(type) + "(" + string.Join(", ", method!.Parameters.Select((p, i) => Argument(p.Type, i, p.RefKind))) + ")";
            sb.Append("        ").Append(receiver).Append(" = ").Append(expression).Append(";\n    }\n");
            return;
        }
        if (binding.Kind == Kind.Operator)
        {
            var operatorMethod = method!;
            int receiverIndex = OperatorReceiver(operatorMethod, type, binding.Declaration);
            string Operand(int i) => i == receiverIndex ? receiver : Argument(operatorMethod.Parameters[i].Type, 0);
            string token = OperatorToken(operatorMethod)!;
            if (operatorMethod.Parameters.Length == 1 && (token == "++" || token == "--"))
            {
                bool post = binding.Declaration.IndexOf("opPost", StringComparison.Ordinal) >= 0;
                sb.Append("        var __old = ").Append(receiver).Append(";\n");
                sb.Append("        var __updated = __old;\n        ").Append(token).Append("__updated;\n        ").Append(receiver).Append(" = __updated;\n");
                expression = post ? "__old" : "__updated";
            }
            else expression = operatorMethod.Parameters.Length == 1 ? "(" + token + Operand(0) + ")" : "(" + Operand(0) + " " + token + " " + Operand(1) + ")";
            result = operatorMethod.ReturnType;
        }
        else if (binding.Kind == Kind.Method)
        {
            var explicitMethod = method!.ExplicitInterfaceImplementations.FirstOrDefault();
            if (explicitMethod != null) receiver = "((" + TypeName(explicitMethod.ContainingType) + ")call.Target!)";
            expression = receiver + "." + Identifier(explicitMethod?.Name ?? method.Name) + "(" + string.Join(", ", method.Parameters.Select((p, i) => Argument(p.Type, i, p.RefKind))) + ")";
            result = method.ReturnType;
            byRef = method.ReturnsByRef;
        }
        else
        {
            expression = receiver + "." + Identifier(property!.Name);
            result = property.Type;
            if (binding.Kind == Kind.Set)
            {
                sb.Append("        ").Append(expression).Append(" = ").Append(Argument(result, 0)).Append(";\n    }\n");
                return;
            }
        }
        if (result.SpecialType == SpecialType.System_Void) sb.Append("        ").Append(expression).Append(";\n");
        else if (result.SpecialType == SpecialType.System_String) sb.Append("        call.SetStringReturn(").Append(expression).Append(");\n");
        else if (result.TypeKind == TypeKind.Enum)
        {
            string underlying = TypeName(((INamedTypeSymbol)result).EnumUnderlyingType!);
            if (byRef) sb.Append("        call.SetReturnReference(ref global::System.Runtime.CompilerServices.Unsafe.As<").Append(TypeName(result)).Append(", ").Append(underlying).Append(">(ref ").Append(expression).Append("));\n");
            else sb.Append("        var __result = (").Append(underlying).Append(")").Append(expression).Append(";\n        call.SetReturnValue(in __result);\n");
        }
        else if (byRef) sb.Append("        call.SetReturnReference(ref ").Append(expression).Append(");\n");
        else sb.Append("        var __result = ").Append(expression).Append(";\n        call.SetReturnValue(in __result);\n");
        sb.Append("    }\n");
    }
}
