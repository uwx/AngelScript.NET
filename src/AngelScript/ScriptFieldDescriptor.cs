namespace AngelScript;

/// <summary>A script-visible field declaration and its managed byte offset.</summary>
public readonly record struct ScriptFieldDescriptor(string Declaration, int Offset);
