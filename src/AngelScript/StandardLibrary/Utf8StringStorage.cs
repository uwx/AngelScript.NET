using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using AngelScript.Memory;

namespace AngelScript.StandardLibrary;

// A slot is the compiler-reported native string value size, of which only the
// first pointer-sized bytes are used. Slots must never be copied as raw bytes:
// Copy/Assign create independent buffers and Destroy releases their ownership.
// A byte reference remains valid until that string is modified or destroyed.
internal sealed unsafe class Utf8StringStorage : IDisposable
{
    private struct Buffer
    {
        internal Buffer* Previous;
        internal Buffer* Next;
        internal int Length;
        internal int Capacity;
    }

    private Buffer* first;
    private bool disposed;
    private readonly NativeAllocationTracker? allocations;

    internal Utf8StringStorage(NativeAllocationTracker? allocations = null) => this.allocations = allocations;
    internal int ActiveBuffers { get; private set; }

    internal static void Initialize(void* slot, int slotSize)
    {
        if (slot == null) throw new ArgumentNullException(nameof(slot));
        if (slotSize < sizeof(nint)) throw new ArgumentOutOfRangeException(nameof(slotSize));
        NativeMemory.Clear(slot, (nuint)slotSize);
    }

    private static Buffer* Get(void* slot) => (Buffer*)Unsafe.ReadUnaligned<nint>(slot);
    private static void Set(void* slot, Buffer* buffer) => Unsafe.WriteUnaligned(slot, (nint)buffer);
    private static byte* Data(Buffer* buffer) => (byte*)(buffer + 1);
    private static int LengthOf(Buffer* buffer) => buffer == null ? 0 : buffer->Length;
    private static ReadOnlySpan<byte> Bytes(Buffer* buffer) => buffer == null ? ReadOnlySpan<byte>.Empty : new(Data(buffer), buffer->Length);

    private Buffer* Allocate(int length) => Allocate(length, length);

    private Buffer* Allocate(int length, int capacity)
    {
        if (length == 0) return null;
        var buffer = (Buffer*)NativeMemory.Alloc(checked((nuint)sizeof(Buffer) + (nuint)capacity));
        if (buffer == null) throw new OutOfMemoryException();
        buffer->Previous = null;
        buffer->Next = first;
        buffer->Length = length;
        buffer->Capacity = capacity;
        if (first != null) first->Previous = buffer;
        first = buffer;
        allocations?.Allocated((nuint)sizeof(Buffer) + (nuint)capacity);
        ActiveBuffers++;
        return buffer;
    }

    private void Free(Buffer* buffer)
    {
        if (buffer == null) return;
        if (buffer->Previous != null) buffer->Previous->Next = buffer->Next;
        else first = buffer->Next;
        if (buffer->Next != null) buffer->Next->Previous = buffer->Previous;
        allocations?.Freed((nuint)sizeof(Buffer) + (nuint)buffer->Capacity);
        NativeMemory.Free(buffer);
        ActiveBuffers--;
    }

    private void Replace(void* slot, Buffer* value)
    {
        Buffer* old = Get(slot);
        Set(slot, value);
        Free(old);
    }

    internal int Length(void* slot) { CheckDisposed(); return LengthOf(Get(slot)); }
    internal ReadOnlySpan<byte> AsBytes(void* slot) { CheckDisposed(); return Bytes(Get(slot)); }

    // Host interop is the only UTF-16 boundary; script operations retain raw bytes.
    internal string GetString(void* slot)
    {
        CheckDisposed();
        if (slot == null) throw new InvalidOperationException("Null pointer access");
        return Encoding.UTF8.GetString(Bytes(Get(slot)));
    }

    internal void AssignString(void* slot, string value)
    {
        CheckDisposed();
        if (slot == null) throw new InvalidOperationException("Null pointer access");
        ArgumentNullException.ThrowIfNull(value);
        int length = Encoding.UTF8.GetByteCount(value);
        Buffer* buffer = Allocate(length);
        try
        {
            if (buffer != null) Encoding.UTF8.GetBytes(value.AsSpan(), new Span<byte>(Data(buffer), length));
        }
        catch
        {
            Free(buffer);
            throw;
        }
        Replace(slot, buffer);
    }

    // Throws the native indexing exception description; dispatch translates it
    // to the script exception at its boundary.
    internal ref byte At(void* slot, uint index)
    {
        CheckDisposed();
        Buffer* buffer = Get(slot);
        if (index >= (uint)LengthOf(buffer)) throw new IndexOutOfRangeException("Out of range");
        return ref Data(buffer)[index];
    }

    // The slot's buffer is reused when it can hold the value; bytes may alias it.
    internal void Assign(void* slot, ReadOnlySpan<byte> bytes)
    {
        CheckDisposed();
        Buffer* current = Get(slot);
        if (current != null && bytes.Length != 0 && bytes.Length <= current->Capacity)
        {
            bytes.CopyTo(new Span<byte>(Data(current), bytes.Length));
            current->Length = bytes.Length;
            return;
        }
        Buffer* value = Allocate(bytes.Length);
        if (value != null) bytes.CopyTo(new Span<byte>(Data(value), bytes.Length));
        Replace(slot, value);
    }

    internal void Copy(void* destination, void* source)
    {
        CheckDisposed();
        if (destination != source) Assign(destination, Bytes(Get(source)));
    }

    // Appending to the destination itself grows its buffer geometrically and
    // writes in place when capacity allows, so repeated += is amortized.
    internal void Concatenate(void* destination, void* left, void* right)
    {
        CheckDisposed();
        ReadOnlySpan<byte> a = Bytes(Get(left)), b = Bytes(Get(right));
        int length = checked(a.Length + b.Length);
        Buffer* target = Get(destination);
        bool append = destination == left;
        if (append && target != null && length <= target->Capacity)
        {
            b.CopyTo(new Span<byte>(Data(target) + a.Length, b.Length));
            target->Length = length;
            return;
        }
        Buffer* value = Allocate(length, append ? Math.Max(length, (int)Math.Min(int.MaxValue, 2L * a.Length)) : length);
        if (value != null)
        {
            var result = new Span<byte>(Data(value), length);
            a.CopyTo(result);
            b.CopyTo(result[a.Length..]);
        }
        Replace(destination, value);
    }

    internal void Resize(void* slot, uint length)
    {
        CheckDisposed();
        if (length > int.MaxValue) throw new OutOfMemoryException();
        int size = (int)length;
        Buffer* old = Get(slot);
        int previous = LengthOf(old);
        if (old != null && size <= old->Capacity)
        {
            if (size > previous) new Span<byte>(Data(old) + previous, size - previous).Clear();
            old->Length = size;
            return;
        }
        Buffer* value = Allocate(size);
        if (value != null)
        {
            var bytes = new Span<byte>(Data(value), size);
            Bytes(old).CopyTo(bytes);
            bytes[previous..].Clear();
        }
        Replace(slot, value);
    }

    internal void Substring(void* destination, void* source, uint start = 0, int count = -1)
    {
        ReadOnlySpan<byte> bytes = AsBytes(source);
        if (start >= (uint)bytes.Length || count == 0) { Assign(destination, ReadOnlySpan<byte>.Empty); return; }
        int offset = (int)start;
        int size = count < 0 ? bytes.Length - offset : Math.Min(count, bytes.Length - offset);
        Assign(destination, bytes.Slice(offset, size));
    }

    internal void Insert(void* slot, uint position, void* source)
    {
        CheckDisposed();
        ReadOnlySpan<byte> original = Bytes(Get(slot)), inserted = Bytes(Get(source));
        if (position > (uint)original.Length) throw new ArgumentOutOfRangeException(nameof(position));
        if (inserted.IsEmpty) return;
        int pos = (int)position, length = checked(original.Length + inserted.Length);
        Buffer* value = Allocate(length);
        if (value != null)
        {
            var result = new Span<byte>(Data(value), length);
            original[..pos].CopyTo(result);
            inserted.CopyTo(result[pos..]);
            original[pos..].CopyTo(result[(pos + inserted.Length)..]);
        }
        Replace(slot, value);
    }

    internal void Erase(void* slot, uint position, int count = -1)
    {
        CheckDisposed();
        Buffer* buffer = Get(slot);
        int length = LengthOf(buffer);
        if (position > (uint)length) throw new ArgumentOutOfRangeException(nameof(position));
        int pos = (int)position, size = count < 0 ? length - pos : Math.Min(count, length - pos);
        if (buffer == null || size == 0) return;
        new Span<byte>(Data(buffer) + pos + size, length - pos - size).CopyTo(new Span<byte>(Data(buffer) + pos, length - pos - size));
        buffer->Length = length - size;
    }

    internal int Compare(void* left, void* right) => Math.Sign(AsBytes(left).SequenceCompareTo(AsBytes(right)));

    internal int FindFirst(void* slot, void* pattern, uint start = 0)
    {
        ReadOnlySpan<byte> bytes = AsBytes(slot), needle = AsBytes(pattern);
        if (start > (uint)bytes.Length) return -1;
        int found = bytes[(int)start..].IndexOf(needle);
        return found < 0 ? -1 : (int)start + found;
    }

    internal int FindLast(void* slot, void* pattern, int start = -1)
    {
        ReadOnlySpan<byte> bytes = AsBytes(slot), needle = AsBytes(pattern);
        if (needle.Length > bytes.Length) return -1;
        int last = bytes.Length - needle.Length;
        if (start >= 0) last = Math.Min(last, start);
        if (needle.IsEmpty) return last;
        return bytes[..(last + needle.Length)].LastIndexOf(needle);
    }

    // std::regex searches the byte range beginning at start, so both anchors
    // and the returned position are relative to that range.
    internal int RegexFind(void* slot, void* pattern, uint start, out uint lengthOfMatch)
    {
        ReadOnlySpan<byte> bytes = AsBytes(slot), expression = AsBytes(pattern);
        lengthOfMatch = 0;
        if (start >= (uint)bytes.Length) return -1;

        string input = Encoding.Latin1.GetString(bytes[(int)start..]);
        string regex = NormalizePosixClasses(Encoding.Latin1.GetString(expression));
        Match match = Regex.Match(input, regex, RegexOptions.ECMAScript | RegexOptions.CultureInvariant);
        if (!match.Success) return -1;
        lengthOfMatch = (uint)match.Length;
        return match.Index;
    }

    // .NET does not recognize the POSIX names accepted by std::regex's
    // ECMAScript grammar. Expand them only inside bracket expressions, using
    // the byte ranges of the C locale rather than Unicode character categories.
    private static string NormalizePosixClasses(string pattern)
    {
        var result = new StringBuilder(pattern.Length);
        bool inClass = false;
        for (int i = 0; i < pattern.Length; i++)
        {
            char c = pattern[i];
            if (c == '\\' && i + 1 < pattern.Length)
            {
                // These are identity escapes in std::regex ECMAScript, not
                // .NET's control escape or beginning/end assertions.
                if (pattern[i + 1] is 'a' or 'e' or 'A' or 'Z' or 'z')
                {
                    result.Append(pattern[++i]);
                    continue;
                }
                result.Append(c).Append(pattern[++i]);
                continue;
            }
            // ECMAScript closes a class even when ']' is its first member.
            // .NET instead treats that ']' as a literal, so spell out the
            // empty and complemented-empty sets without changing quantifiers.
            if (!inClass && c == '[' && i + 1 < pattern.Length)
            {
                if (pattern[i + 1] == ']')
                {
                    result.Append("(?:(?!))");
                    i++;
                    continue;
                }
                if (pattern[i + 1] == '^' && i + 2 < pattern.Length && pattern[i + 2] == ']')
                {
                    result.Append("[\\s\\S]");
                    i += 2;
                    continue;
                }
            }
            if (inClass && c == '[' && i + 1 < pattern.Length && pattern[i + 1] == ':')
            {
                int end = pattern.IndexOf(":]", i + 2, StringComparison.Ordinal);
                if (end >= 0)
                {
                    string? ranges = pattern.Substring(i + 2, end - i - 2) switch
                    {
                        "alnum" => "A-Za-z0-9",
                        "alpha" => "A-Za-z",
                        "blank" => "\\x09\\x20",
                        "cntrl" => "\\x00-\\x1F\\x7F",
                        "digit" or "d" => "0-9",
                        "graph" => "\\x21-\\x7E",
                        "lower" => "a-z",
                        "print" => "\\x20-\\x7E",
                        "punct" => "\\x21-\\x2F\\x3A-\\x40\\x5B-\\x60\\x7B-\\x7E",
                        "space" or "s" => "\\x09-\\x0D\\x20",
                        "upper" => "A-Z",
                        "xdigit" => "A-Fa-f0-9",
                        "w" => "A-Za-z0-9_",
                        _ => null
                    };
                    if (ranges == null) throw new ArgumentException("Invalid POSIX character class in regular expression.", nameof(pattern));
                    result.Append(ranges);
                    i = end + 1;
                    continue;
                }
            }
            // C++ ECMAScript accepts non-capturing groups and lookaheads,
            // but not .NET extensions such as named groups or inline flags.
            if (!inClass && c == '(' && i + 1 < pattern.Length && pattern[i + 1] == '?' &&
                (i + 2 >= pattern.Length || pattern[i + 2] is not (':' or '=' or '!')))
                throw new ArgumentException("Invalid ECMAScript group in regular expression.", nameof(pattern));
            // ECMAScript dot excludes CR as well as LF; .NET excludes only LF.
            if (c == '.' && !inClass)
            {
                result.Append("[^\\r\\n]");
                continue;
            }
            // ECMAScript's end assertion matches only the end of the input;
            // .NET's $ also matches immediately before a final newline.
            if (c == '$' && !inClass)
            {
                result.Append("\\z");
                continue;
            }
            if (c == '[' && !inClass) inClass = true;
            else if (c == ']' && inClass) inClass = false;
            result.Append(c);
        }
        return result.ToString();
    }

    internal int FindFirstOf(void* slot, void* set, uint start = 0, bool invert = false)
    {
        ReadOnlySpan<byte> bytes = AsBytes(slot), choices = AsBytes(set);
        if (start >= (uint)bytes.Length) return -1;
        for (int i = (int)start; i < bytes.Length; i++)
            if (choices.Contains(bytes[i]) != invert) return i;
        return -1;
    }

    internal int FindLastOf(void* slot, void* set, uint start = uint.MaxValue, bool invert = false)
    {
        ReadOnlySpan<byte> bytes = AsBytes(slot), choices = AsBytes(set);
        if (bytes.IsEmpty) return -1;
        int i = start >= (uint)bytes.Length ? bytes.Length - 1 : (int)start;
        for (; i >= 0; i--)
            if (choices.Contains(bytes[i]) != invert) return i;
        return -1;
    }

    internal bool Contains(nuint address, nuint size)
    {
        CheckDisposed();
        for (Buffer* buffer = first; buffer != null; buffer = buffer->Next)
        {
            nuint start = (nuint)Data(buffer), length = (nuint)buffer->Length;
            if (address >= start && size <= length && address - start <= length - size) return true;
        }
        return false;
    }

    internal void Destroy(void* slot)
    {
        CheckDisposed();
        Replace(slot, null);
    }

    private void CheckDisposed() => ObjectDisposedException.ThrowIf(disposed, this);

    public void Dispose()
    {
        if (disposed) return;
        while (first != null) Free(first);
        disposed = true;
    }
}
