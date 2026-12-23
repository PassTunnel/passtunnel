using System.Runtime.InteropServices;
using System.Text;

namespace PassTunnel.CoreInterface;

/// <summary>Why the library refused a call. The numbers are part of the interface.</summary>
public enum CoreStatus
{
    Ok = 0,
    /// <summary>A null pointer or a negative length. Cannot happen through <see cref="PassTunnelCore"/>.</summary>
    InvalidArgument = 1,
    /// <summary>The input is over the limit, or the result would be.</summary>
    TooLarge = 2,
    InvalidUtf8 = 3,
    /// <summary>Not JSON, nested too deeply, or a field is missing or has the wrong type.</summary>
    InvalidRequest = 4,
    UnknownOperation = 5,
    /// <summary>A defect in the library.</summary>
    Failed = 6
}

public sealed class CoreException(CoreStatus status) : Exception($"The PassTunnel core refused the call: {status}.")
{
    public CoreStatus Status { get; } = status;
}

/// <summary>
/// The shared Swift code, through one of its two C libraries. docs/WINDOWS_C_INTERFACE.md lists the operations.
/// <list type="bullet">
/// <item><c>PassTunnelServiceCore</c>, for the privileged service, has <see cref="Sanitize"/> only.</item>
/// <item><c>PassTunnelAppCore</c>, for the app, has <see cref="Call"/> only.</item>
/// </list>
/// Any thread with at least 512 KB of stack may call at any time.
/// <para>
/// A refusal that is part of the job (a config that is not allowed, a wrong secret) is in the JSON result. An
/// input the library cannot read at all is a <see cref="CoreException"/>.
/// </para>
/// <para>
/// Results can hold passwords and private keys. The library's own copy is wiped before it is freed; wipe the
/// returned array with <c>CryptographicOperations.ZeroMemory</c>, and do not log it.
/// </para>
/// </summary>
public sealed unsafe class PassTunnelCore
{
    /// <summary>The interface this file is written for.</summary>
    public const int InterfaceVersion = 1;

    readonly delegate* unmanaged[Cdecl]<byte*, nint, void> free;
    readonly delegate* unmanaged[Cdecl]<byte*, nint, byte**, nint*, int> sanitize;
    readonly delegate* unmanaged[Cdecl]<byte*, nint, byte*, nint, byte**, nint*, int> call;

    /// <summary>
    /// Loads a library, which then stays loaded: the Swift runtime cannot be unloaded.
    /// </summary>
    /// <param name="path">
    /// The full path, so that Windows does not search for the library. The Swift runtime is linked into it, so there are no
    /// Swift DLLs to ship. It does need the Visual C++ runtime (<c>VCRUNTIME140.dll</c>, <c>MSVCP140.dll</c>), which Windows
    /// looks for in the library's folder and in System32, and nowhere else.
    /// </param>
    /// <exception cref="InvalidOperationException">The library has another interface version.</exception>
    public PassTunnelCore(string path)
    {
        if (!Path.IsPathFullyQualified(path)) throw new ArgumentException("A full path is required.", nameof(path));
        var library = Load(path);
        var version = (delegate* unmanaged[Cdecl]<int>)NativeLibrary.GetExport(library, "passtunnel_interface_version");
        if (version() != InterfaceVersion)
            throw new InvalidOperationException($"{Path.GetFileName(path)} has interface {version()}, expected {InterfaceVersion}.");
        free = (delegate* unmanaged[Cdecl]<byte*, nint, void>)NativeLibrary.GetExport(library, "passtunnel_free");
        if (NativeLibrary.TryGetExport(library, "passtunnel_sanitize", out var export))
            sanitize = (delegate* unmanaged[Cdecl]<byte*, nint, byte**, nint*, int>)export;
        if (NativeLibrary.TryGetExport(library, "passtunnel_call", out export))
            call = (delegate* unmanaged[Cdecl]<byte*, nint, byte*, nint, byte**, nint*, int>)export;
    }

    static nint Load(string path)
    {
        // Without these, Windows goes on to the folders in PATH, where somebody else could put a DLL.
        const uint searchLibraryFolder = 0x100, searchSystem32 = 0x800;
        if (!OperatingSystem.IsWindows()) return NativeLibrary.Load(path);
        var library = LoadLibraryExW(path, 0, searchLibraryFolder | searchSystem32);
        return library != 0 ? library : throw new DllNotFoundException($"{path}: {Marshal.GetLastPInvokeErrorMessage()}");
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint LoadLibraryExW(string path, nint reserved, uint flags);

    /// <summary>Whether this is the service's library, not the app's.</summary>
    public bool IsForService => sanitize != null;

    /// <summary>Checks an OpenVPN config of at most 1 MiB before it runs with the service's rights.</summary>
    /// <returns>
    /// JSON with either <c>output</c>, the config to run, or <c>violations</c> (<c>line</c>, <c>directive</c>,
    /// <c>reason</c>); <c>verb</c>, when the config sets it; and <c>tls_version_min</c>, the arguments of the
    /// <c>--tls-version-min</c> to pass to OpenVPN after the config. With <c>output</c> also <c>windows</c>: what OpenVPN
    /// for Windows must not get of it.
    /// </returns>
    public byte[] Sanitize(ReadOnlySpan<byte> config)
    {
        fixed (byte* start = config)
        {
            var status = Sanitize(start, config.Length, out var result);
            return status == CoreStatus.Ok ? result : throw new CoreException(status);
        }
    }

    /// <summary>Runs an operation of the app's library, for example <c>totp/code</c>.</summary>
    /// <param name="request">
    /// UTF-8 JSON, at most 8 MiB and 64 levels deep. Write it with <c>JavaScriptEncoder.UnsafeRelaxedJsonEscaping</c>: the default
    /// encoder makes six bytes of many characters.
    /// </param>
    /// <returns>JSON, with <c>error</c> as its only key when the operation refuses the input.</returns>
    public byte[] Call(string operation, ReadOnlySpan<byte> request)
    {
        var name = Encoding.UTF8.GetBytes(operation);
        fixed (byte* nameStart = name, start = request)
        {
            var status = Call(nameStart, name.Length, start, request.Length, out var result);
            return status == CoreStatus.Ok ? result : throw new CoreException(status);
        }
    }

    // The same with raw pointers, for the checks of bad ones.

    /// <summary>A call whose result pointers are null where asked, and whether the library left the other one alone.</summary>
    internal (CoreStatus Status, bool Untouched) WithoutResult(bool nullResult, bool nullLength)
    {
        byte* buffer = (byte*)1;
        nint size = 1;
        var result = nullResult ? null : &buffer;
        var length = nullLength ? null : &size;
        int status;
        fixed (byte* operation = "slugs/is_valid"u8, request = "{\"id\":\"acme\"}"u8)
            status = IsForService ? sanitize(request, 13, result, length) : call(operation, 14, request, 13, result, length);
        return ((CoreStatus)status, buffer == (byte*)1 && size == 1);
    }

    internal void FreeNull(nint length) => free(null, length);

    internal CoreStatus Sanitize(byte* config, nint length, out byte[] result)
    {
        if (sanitize == null) throw new NotSupportedException("This library has no passtunnel_sanitize.");
        byte* buffer = null;
        nint size = 0;
        return Take(sanitize(config, length, &buffer, &size), buffer, size, out result);
    }

    internal CoreStatus Call(byte* operation, nint operationLength, byte* request, nint length, out byte[] result)
    {
        if (call == null) throw new NotSupportedException("This library has no passtunnel_call.");
        byte* buffer = null;
        nint size = 0;
        return Take(call(operation, operationLength, request, length, &buffer, &size), buffer, size, out result);
    }

    CoreStatus Take(int status, byte* buffer, nint size, out byte[] result)
    {
        try
        {
            // Pinned: the garbage collector must not leave copies of it behind.
            result = GC.AllocateUninitializedArray<byte>(checked((int)size), pinned: true);
            new ReadOnlySpan<byte>(buffer, result.Length).CopyTo(result);
        }
        finally
        {
            free(buffer, size);
        }
        return (CoreStatus)status;
    }
}
