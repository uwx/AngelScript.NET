namespace AngelScript;

/// <summary>Severity of a compiler diagnostic.</summary>
public enum ScriptDiagnosticSeverity { Error, Warning, Information }

/// <summary>A compiler diagnostic and its source location.</summary>
public readonly record struct ScriptDiagnostic(
    string Section, int Line, int Column, ScriptDiagnosticSeverity Severity, string Message);

/// <summary>Reports a script compilation failure and its diagnostics.</summary>
public class ScriptCompilationException : Exception
{
    public ScriptCompilationException(string message, IEnumerable<ScriptDiagnostic> diagnostics)
        : base(message)
    {
        ArgumentNullException.ThrowIfNull(diagnostics);
        Diagnostics = Array.AsReadOnly(diagnostics.ToArray());
    }

    public IReadOnlyList<ScriptDiagnostic> Diagnostics { get; }
}
