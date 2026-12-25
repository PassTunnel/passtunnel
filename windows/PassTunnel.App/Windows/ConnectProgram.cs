using System.ComponentModel;
using System.Diagnostics;
using PassTunnel.App.Live;

namespace PassTunnel.App.Windows;

/// `passtunnel-connect.exe signin`, which signs in to a Cisco AnyConnect server. It runs with the rights of the user, as the app does.
internal sealed class ConnectProgram : ISignInPrograms
{
    /// The setup installs it with its DLLs in a folder of its own, which only administrators can change.
    private static readonly string FileName = Path.Combine(AppContext.BaseDirectory, "connect", "passtunnel-connect.exe");

    public Task<ISignInProcess> Start() => Task.Run<ISignInProcess>(() => new Running(Process.Start(HowToStart()) ?? throw new FileNotFoundException()));

    internal static ProcessStartInfo HowToStart()
    {
        var info = new ProcessStartInfo(FileName, "signin")
        {
            // Its own folder: no DLL is looked for where the user happens to be.
            WorkingDirectory = Path.GetDirectoryName(FileName)!, UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
        };
        // A variable of the user can make its TLS library write the keys of the connection to a file (SSLKEYLOGFILE), so it gets none of them.
        info.Environment.Clear();
        var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        info.Environment["SystemRoot"] = windows;
        info.Environment["windir"] = windows;
        info.Environment["PATH"] = Environment.SystemDirectory;
        return info;
    }

    private sealed class Running(Process process) : ISignInProcess
    {
        public Stream Input { get; } = WithoutBuffer(process.StandardInput.BaseStream, FileAccess.Write);
        public Stream Output { get; } = WithoutBuffer(process.StandardOutput.BaseStream, FileAccess.Read);

        /// .NET would keep a copy of the password and of the cookie in the buffer of its stream, where nobody can wipe it.
        private static Stream WithoutBuffer(Stream stream, FileAccess access) => stream is FileStream file ? new FileStream(file.SafeFileHandle, access, bufferSize: 0) : stream;

        public void Kill()
        {
            try { process.Kill(); }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException) { /* It has ended. */ }
        }

        public void Dispose() => process.Dispose();
    }
}
