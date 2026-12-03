using AngelScript.Compilation;

namespace AngelScript;

/// <summary>A published script module. Existing contexts retain its runtime storage.</summary>
public sealed class ScriptModule : IDisposable
{
    private readonly ScriptEngine engine;
    private bool disposed;
    private Action? discardCompilerModule;
    internal LinkedImage Linked { get; }
    internal int ContextLeases { get; set; }
    internal bool GlobalsCleaned { get; set; }
    internal int[]? CleanupImportTargets { get; set; }
    internal ScriptModule(ScriptEngine engine, LinkedImage linked, Action? discardCompilerModule = null)
    { this.engine = engine; Linked = linked; this.discardCompilerModule = discardCompilerModule; }
    internal void DiscardCompilerModule()
    {
        var discard = discardCompilerModule;
        discardCompilerModule = null;
        discard?.Invoke();
    }
    public string Name => Linked.Image.Module;
    internal ScriptEngine Engine => engine;
    internal void EnsureAvailable() { engine.EnsureAlive(); ObjectDisposedException.ThrowIf(disposed, this); }
    public ScriptFunction GetFunction(string declaration)
    {
        EnsureAvailable();
        ArgumentException.ThrowIfNullOrWhiteSpace(declaration);
        string requested = Canonical(declaration, []);
        LinkedFunction? match = null;
        foreach (int id in Linked.Image.RootFunctions)
        {
            var candidate = Linked.GetFunction(id);
            if (Canonical(candidate.Image.Declaration, candidate.Image.Parameters) != requested) continue;
            if (match != null) throw new ArgumentException($"Ambiguous function: {declaration}", nameof(declaration));
            match = candidate;
        }
        return new ScriptFunction(this, match ?? throw new ArgumentException($"Function not found: {declaration}", nameof(declaration)));
    }
    private static string Canonical(string declaration, ImageParameter[] parameters)
    {
        foreach (var parameter in parameters)
        {
            if (string.IsNullOrEmpty(parameter.Name)) continue;
            string needle = " " + parameter.Name;
            int position = 0;
            while ((position = declaration.IndexOf(needle, position, StringComparison.Ordinal)) >= 0)
            {
                int end = position + needle.Length;
                int next = end;
                while (next < declaration.Length && char.IsWhiteSpace(declaration[next])) next++;
                if (next < declaration.Length && declaration[next] is ',' or ')' or '=')
                { declaration = declaration.Remove(position, needle.Length); break; }
                position = end;
            }
        }
        return string.Concat(declaration.Where(c => !char.IsWhiteSpace(c)));
    }
    public void Dispose() { if (disposed) return; engine.EnsureAlive(); disposed = true; engine.Remove(this); }
}

/// <summary>A function identity belonging to a module.</summary>
public sealed class ScriptFunction
{
    internal ScriptFunction(ScriptModule module, LinkedFunction function) { Module = module; Linked = function; }
    internal LinkedFunction Linked { get; }
    public ScriptModule Module { get; }
    public string Declaration => Linked.Image.Declaration;
}
