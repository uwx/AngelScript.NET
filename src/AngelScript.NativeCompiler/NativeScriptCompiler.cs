using System.Text;

namespace AngelScript.NativeCompiler;

/// <summary>A native compilation session whose published modules execute in managed code.</summary>
public sealed class NativeScriptCompiler : IDisposable
{
    private readonly ScriptEngine engine;
    private readonly NativeCompilerSession session;
    private bool disposed;
    public NativeScriptCompiler(ScriptEngine engine)
    {
        this.engine = engine ?? throw new ArgumentNullException(nameof(engine));
        session = new NativeCompilerSession();
        try
        {
            var registrations = engine.Freeze();
            if (registrations.Count != 0)
            {
                using var stream = new MemoryStream();
                using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
                {
                    writer.Write(1u); writer.Write(checked((uint)registrations.Count));
                    foreach (var record in registrations.OrderBy(r => r.Kind == 6 ? 0 : r.Kind == 1 ? 1 : 2))
                    {
                        writer.Write(record.Kind); writer.Write(record.Value); writer.Write(record.Id);
                        WriteString(writer, record.Object); WriteString(writer, record.Declaration);
                    }
                }
                session.Register(stream.ToArray());
            }
        }
        catch (NativeCompilerFailure ex) when (ex.Status is 1 or 2 or 3) { session.Dispose(); throw new InvalidOperationException(ex.Message, ex); }
        catch { session.Dispose(); throw; }
    }
    public ScriptModule Compile(string moduleName, params ScriptSection[] sections)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(moduleName);
        ArgumentNullException.ThrowIfNull(sections);
        if (sections.Length == 0) throw new ArgumentException("At least one source section is required.", nameof(sections));
        if (engine.HasModule(moduleName)) throw new InvalidOperationException($"Module {moduleName} is already loaded.");
        byte[] request;
        using (var stream = new MemoryStream())
        {
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                writer.Write(1u); WriteString(writer, moduleName); writer.Write(checked((uint)sections.Length));
                foreach (var section in sections)
                {
                    ArgumentNullException.ThrowIfNull(section.Name);
                    ArgumentNullException.ThrowIfNull(section.Source);
                    WriteString(writer, section.Name); WriteString(writer, section.Source);
                }
            }
            request = stream.ToArray();
        }
        try { session.Compile(request); }
        catch (NativeCompilerFailure ex) when (ex.Status == 3) { throw new InvalidOperationException(ex.Message, ex); }
        byte[] name = Encoding.UTF8.GetBytes(moduleName);
        try { return engine.Publish(session.ReadImage(name, engine.ResolveIdentity), () => { if (!disposed) session.DiscardModule(name); }); }
        catch (Exception publicationError)
        {
            try { session.DiscardModule(name); }
            catch (Exception discardError)
            {
                throw new AggregateException("Module publication and compiler rollback both failed.", publicationError, discardError);
            }
            throw;
        }
    }
    private static void WriteString(BinaryWriter writer, string text)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(text);
        writer.Write(checked((uint)bytes.Length)); writer.Write(bytes);
    }
    public void Dispose() { if (disposed) return; disposed = true; session.Dispose(); }
}
