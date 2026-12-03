namespace AngelScript;

/// <summary>Controls limits and interpreter dispatch for an engine.</summary>
public sealed class ScriptEngineOptions
{
    private long maxStackBytes = 64 * 1024 * 1024;
    private int maxCallDepth = 65536;
    private ScriptDispatchMode dispatchMode;

    /// <summary>Maximum total unmanaged stack capacity for one context.</summary>
    public long MaxStackBytes
    {
        get => maxStackBytes;
        set => maxStackBytes = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    /// <summary>Maximum number of simultaneously active script frames.</summary>
    public int MaxCallDepth
    {
        get => maxCallDepth;
        set => maxCallDepth = value > 0 ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }

    /// <summary>Selects the interpreter dispatcher.</summary>
    public ScriptDispatchMode DispatchMode
    {
        get => dispatchMode;
        set => dispatchMode = value is >= ScriptDispatchMode.Auto and <= ScriptDispatchMode.Threaded
            ? value : throw new ArgumentOutOfRangeException(nameof(value));
    }
}

/// <summary>Interpreter dispatch strategy.</summary>
public enum ScriptDispatchMode { Auto, Switch, Threaded }

/// <summary>A named source section supplied to the compiler.</summary>
public readonly record struct ScriptSection(string Name, string Source);
