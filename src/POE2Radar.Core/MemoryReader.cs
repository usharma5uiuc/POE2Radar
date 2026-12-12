using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using POE2Radar.Core.Native;

namespace POE2Radar.Core;

/// <summary>
/// Low-level typed reads against an attached process. Stateless apart from the handle reference;
/// safe to call from anywhere, but the underlying syscalls are not free â€” wrap hot paths
/// (full struct reads, entity walks) in a single Read call rather than dozens of small ones.
///
/// Memory layout assumption for ReadStruct&lt;T&gt;: T is a blittable, sequential-or-explicit struct.
/// Managed types and reference fields will produce garbage and possibly crash.
/// </summary>
public sealed class MemoryReader
{
    private readonly ProcessHandle _process;
    private long _readCount;
    private long _readBytes;
    private long _failedReads;
    private long _realFailedReads;   // failures other than null-address (empty pointer slots are routine)

    public MemoryReader(ProcessHandle process)
    {
        _process = process;
    }

    public ProcessHandle Process => _process;
    public long ReadCount => Interlocked.Read(ref _readCount);
    public long BytesRead => Interlocked.Read(ref _readBytes);
    public long FailedReads => Interlocked.Read(ref _failedReads);
    public long RealFailedReads => Interlocked.Read(ref _realFailedReads);

    /// <summary>NTSTATUS of the most recent failed read on this reader (0 = none yet). Each reader stack is
    /// owned by one thread, so this is per-thread in practice. See <see cref="DescribeStatus"/>.</summary>
    public int LastStatus { get; private set; }

    /// <summary>Diagnostics: set true to record the address + call site of the next non-null failed read
    /// into <see cref="LastFailSite"/> (one stack walk per arm, so arm it at most about once a minute).</summary>
    public volatile bool SampleNextFailure = true;
    public string LastFailSite { get; private set; } = "";

    // Pseudo-statuses for failures that never reach the syscall.
    public const int StatusNullAddress = unchecked((int)0xE0000001);
    public const int StatusNoHandle    = unchecked((int)0xE0000002);

    /// <summary>Decode a read NTSTATUS into what failed, the likely cause and the next step.</summary>
    public static string DescribeStatus(int status) => unchecked((uint)status) switch
    {
        0x00000000 => "STATUS_SUCCESS but short read: the range ends in unmapped memory (stale pointer or offset drift)",
        0x8000000D => "STATUS_PARTIAL_COPY (0x8000000D): the range runs into unmapped memory. Likely a stale pointer during a zone load, or an offset drifted after a patch: run POE2Radar.Research --verify-fields",
        0xC0000005 => "STATUS_ACCESS_VIOLATION (0xC0000005): the address isn't mapped. Likely offset drift after a patch: run POE2Radar.Research --recover, then --verify-fields",
        0xC0000008 => "STATUS_INVALID_HANDLE (0xC0000008): the game process handle is gone (PoE2 closed or restarted). POE2Radar reattaches when the game is back",
        0xC0000022 => "STATUS_ACCESS_DENIED (0xC0000022): no read access to PoE2. Run POE2Radar as Administrator",
        0xC000010A => "STATUS_PROCESS_IS_TERMINATING (0xC000010A): PoE2 is exiting. POE2Radar reattaches when the game is back",
        0xE0000001 => "null address: a pointer chain hit 0 (normal during zone loads; persistent = offset drift, run POE2Radar.Research --verify-fields)",
        0xE0000002 => "no process handle: not attached to PoE2",
        var u      => $"NTSTATUS 0x{u:X8}",
    };

    /// <summary>Read a single blittable struct value from the target process.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe T ReadStruct<T>(nint address) where T : unmanaged
    {
        T value;
        if (!TryRead(address, &value, (nuint)sizeof(T)))
            throw NewReadException(address, sizeof(T), typeof(T).Name);
        return value;
    }

    /// <summary>Read a pointer-sized value (treated as nint, x64 = 8 bytes).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe nint ReadPointer(nint address)
    {
        nint value;
        if (!TryRead(address, &value, (nuint)sizeof(nint)))
            throw NewReadException(address, sizeof(nint), "pointer");
        return value;
    }

    /// <summary>
    /// Walk a chain of pointers: read a pointer at <paramref name="baseAddress"/>, add offsets[0],
    /// read again, add offsets[1], etc. Returns the final pointer (not dereferenced again).
    /// Mirrors how ExileCore composes long pointer chains into nested structs.
    /// </summary>
    public nint ReadPointerChain(nint baseAddress, params int[] offsets)
    {
        var addr = baseAddress;
        for (var i = 0; i < offsets.Length; i++)
        {
            addr = ReadPointer(addr);
            if (addr == 0) return 0; // null in the middle of a chain â€” common during area transitions
            addr += offsets[i];
        }
        return addr;
    }

    /// <summary>Read raw bytes into a caller-provided buffer. Throws if the entire request couldn't be satisfied.</summary>
    public unsafe int ReadBytes(nint address, Span<byte> destination)
    {
        if (destination.IsEmpty) return 0;
        fixed (byte* p = destination)
        {
            return TryRead(address, p, (nuint)destination.Length, out var bytesRead)
                ? (int)bytesRead
                : throw NewReadException(address, destination.Length, "byte[]");
        }
    }

    /// <summary>
    /// Try-read variant. Returns the number of bytes actually read (0 if the call failed entirely,
    /// or up to destination.Length on partial / full success). Use this for memory scanning where
    /// regions may be torn down mid-walk.
    /// </summary>
    public unsafe int TryReadBytes(nint address, Span<byte> destination)
    {
        if (destination.IsEmpty) return 0;
        fixed (byte* p = destination)
        {
            // Note: NtReadVirtualMemory only sets bytesRead reliably on success â€” on failure the value is
            // implementation-defined. We return 0 for both "nothing read" and "partial read failed" cases.
            // For our scan use case (small fixed chunks within a single region), all-or-nothing is fine.
            TryRead(address, p, (nuint)destination.Length, out var bytesRead);
            return (int)bytesRead;
        }
    }

    /// <summary>Read a fixed-count array of blittable values into a freshly allocated array.</summary>
    public unsafe T[] ReadArray<T>(nint address, int count) where T : unmanaged
    {
        if (count < 0) throw new ArgumentOutOfRangeException(nameof(count));
        if (count == 0) return [];

        var result = new T[count];
        var byteCount = (nuint)((long)count * sizeof(T));
        fixed (T* p = result)
        {
            if (!TryRead(address, p, byteCount))
                throw NewReadException(address, (long)byteCount, $"{typeof(T).Name}[{count}]");
        }
        return result;
    }

    /// <summary>
    /// Read a UTF-16 string up to <paramref name="maxChars"/> chars (game uses UTF-16 widely).
    /// Stops at the first null. Returns empty string if address is 0.
    /// </summary>
    public unsafe string ReadStringUtf16(nint address, int maxChars = 256)
    {
        if (address == 0) return string.Empty;
        if (maxChars <= 0) return string.Empty;

        Span<char> buf = maxChars <= 256 ? stackalloc char[maxChars] : new char[maxChars];
        fixed (char* p = buf)
        {
            if (!TryRead(address, p, (nuint)(maxChars * sizeof(char)), out var bytesRead)
                && !TryReadToPageEnd(address, p, (nuint)(maxChars * sizeof(char)), out bytesRead))
                return string.Empty;
            var charsRead = (int)(bytesRead / sizeof(char));
            var nullIdx = buf[..charsRead].IndexOf('\0');
            return new string(buf[..(nullIdx >= 0 ? nullIdx : charsRead)]);
        }
    }

    /// <summary>Read a UTF-8 string up to <paramref name="maxBytes"/> bytes. Stops at the first null.</summary>
    public unsafe string ReadStringUtf8(nint address, int maxBytes = 256)
    {
        if (address == 0) return string.Empty;
        if (maxBytes <= 0) return string.Empty;

        Span<byte> buf = maxBytes <= 256 ? stackalloc byte[maxBytes] : new byte[maxBytes];
        fixed (byte* p = buf)
        {
            if (!TryRead(address, p, (nuint)maxBytes, out var bytesRead)
                && !TryReadToPageEnd(address, p, (nuint)maxBytes, out bytesRead))
                return string.Empty;
            var nullIdx = buf[..(int)bytesRead].IndexOf((byte)0);
            return Encoding.UTF8.GetString(buf[..(nullIdx >= 0 ? nullIdx : (int)bytesRead)]);
        }
    }

    /// <summary>Try-version that returns false on failure instead of throwing. For speculative reads.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public unsafe bool TryReadStruct<T>(nint address, out T value) where T : unmanaged
    {
        value = default;
        fixed (T* p = &value)
        {
            return TryRead(address, p, (nuint)sizeof(T));
        }
    }

    /// <summary>Strings are read with a fixed max length; a short string near the end of a mapped region
    /// makes that whole read fail. Retry once, clipped to the end of the address's 4 KB page.</summary>
    private unsafe bool TryReadToPageEnd(nint address, void* buffer, nuint size, out nuint bytesRead)
    {
        var toPageEnd = (nuint)(0x1000 - ((long)address & 0xFFF));
        bytesRead = 0;
        return toPageEnd < size && TryRead(address, buffer, toPageEnd, out bytesRead);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private unsafe bool TryRead(nint address, void* buffer, nuint size)
        => TryRead(address, buffer, size, out _);

    private unsafe bool TryRead(nint address, void* buffer, nuint size, out nuint bytesRead)
    {
        bytesRead = 0;
        if (_process.Handle == 0)
        {
            LastStatus = StatusNoHandle;
            Interlocked.Increment(ref _failedReads);
            Interlocked.Increment(ref _realFailedReads);
            return false;
        }
        if (address == 0 || size == 0)
        {
            LastStatus = StatusNullAddress;
            Interlocked.Increment(ref _failedReads);
            return false;
        }

        var status = NativeMethods.NtReadVirtualMemory(_process.Handle, address, buffer, size, out bytesRead);
        Interlocked.Increment(ref _readCount);
        if (status == 0 && bytesRead == size)
        {
            Interlocked.Add(ref _readBytes, (long)bytesRead);
            return true;
        }

        LastStatus = status;
        Interlocked.Increment(ref _failedReads);
        Interlocked.Increment(ref _realFailedReads);
        if (SampleNextFailure)
        {
            SampleNextFailure = false;
            var site = new StackTrace(1, false).GetFrames()
                .Select(f => f.GetMethod())
                .Where(m => m?.DeclaringType != typeof(MemoryReader))
                .Take(4).Select(m => $"{m!.DeclaringType?.Name}.{m.Name}");
            LastFailSite = $"0x{address:X} size {size} in {string.Join(" < ", site)}";
        }
        return false;
    }

    // NtReadVirtualMemory returns an NTSTATUS and doesn't set the Win32 last error, so report the status.
    private InvalidOperationException NewReadException(nint address, long size, string description)
        => new($"Memory read failed: address=0x{address:X}, size={size}, type={description}: {DescribeStatus(LastStatus)}");
}
