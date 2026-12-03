namespace AngelScript;

[AttributeUsage(AttributeTargets.Struct, Inherited = false)]
public sealed class ScriptValueTypeAttribute(string name) : Attribute
{
    public string Name { get; } = name;
}

[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class ScriptModuleAttribute : Attribute;

[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class ScriptExportAttribute(string? declaration = null) : Attribute
{
    public string? Declaration { get; } = declaration;
}

[AttributeUsage(AttributeTargets.Property, Inherited = false)]
public sealed class ScriptPropertyAttribute(string? name = null) : Attribute
{
    public string? Name { get; } = name;
}

[AttributeUsage(AttributeTargets.Field | AttributeTargets.Constructor, Inherited = false)]
public sealed class ScriptIgnoreAttribute : Attribute;
