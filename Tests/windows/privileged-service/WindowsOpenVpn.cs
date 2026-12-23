using System.Text;
using PassTunnel.ServiceClient;

namespace PassTunnel.Service.Tests;

/// How OpenVPN 2.7.10 reads and writes on its management interface on Windows, from manage.c, for checks on any system. It
/// differs from macOS and Linux: whenever OpenVPN wants to write, it first reads what is there (`management_io`), and reading
/// drops what it has not written yet (`man_read`). While it handles one command, the next read goes on top of it.
internal sealed class WindowsOpenVpn : Stream
{
    private const int ReadSize = 256, MaxLine = 1024;

    private readonly Queue<byte> input = [];
    private readonly List<string> output = [], delivered = [];
    private string current = "", rest = "", username = "";
    private StringBuilder? password;
    private string? secret;
    private bool isReleased, isAsking;

    /// The secret that arrives together with the right user name, or what went wrong. `isFast`: the service has handled OpenVPN's
    /// greeting before OpenVPN says that it waits. Otherwise it gets both together.
    public static string SignIn(string secret, bool isFast)
    {
        var openvpn = new WindowsOpenVpn();
        var control = new OpenVpnControl(openvpn, Credentials.From(new Request(
            "connect", [], Encoding.UTF8.GetBytes("alice"), Encoding.UTF8.GetBytes(secret), true)));
        void Service()
        {
            while (openvpn.delivered.Count > 0)
            {
                var line = openvpn.delivered[0];
                openvpn.delivered.RemoveAt(0);
                control.Handle(line);
            }
        }
        // OpenVPN's waiting: it reads until it has what it needs. Nothing to read any more means that both wait for ever.
        bool WaitsFor(Func<bool> isThere)
        {
            while (!isThere())
            {
                Service();
                if (isThere()) return true;
                if (openvpn.input.Count == 0) return false;
                openvpn.Read();
                openvpn.Flush();
            }
            return true;
        }

        try
        {
            openvpn.Say(">INFO:OpenVPN Management Interface Version 6 -- type 'help' for more info");
            if (isFast) Service();
            openvpn.Say(">HOLD:Waiting for hold release:0");
            if (!WaitsFor(() => openvpn.isReleased)) return "waits for its release";
            openvpn.isAsking = true;
            openvpn.Say(">PASSWORD:Need 'Auth' username/password");
            if (!WaitsFor(() => openvpn.username.Length > 0 && openvpn.secret != null)) return "waits for the sign-in";
            return openvpn.username == "alice" ? openvpn.secret! : $"user name {openvpn.username}";
        }
        catch (RefusedException e) { return e.Reply.ToString(); }
    }

    /// `msg(M_CLIENT, ...)`, which writes at once.
    private void Say(string line)
    {
        output.Add(line);
        while (input.Count > 0) Read();
        Flush();
    }

    public override void Flush()
    {
        delivered.AddRange(output);
        output.Clear();
    }

    /// `man_read` with `command_line_add`, `command_line_get` and `command_line_next`.
    private void Read()
    {
        for (var i = 0; i < ReadSize && input.TryDequeue(out var value); i++)
            current = current.Length < MaxLine ? current + (char)value : "";
        output.Clear();
        while (current.IndexOf('\n') is >= 0 and var end)
        {
            (current, rest) = (current[..end], rest + current[(end + 1)..]);
            Command(current);
            (current, rest) = (rest, "");
        }
    }

    private void Command(string line)
    {
        if (password != null)
        {
            if (line != "END") password.Append(line);
            else
            {
                secret = Encoding.UTF8.GetString(Convert.FromBase64String(password.ToString()));
                password = null;
                Say("SUCCESS: 'Auth' password entered, but not yet verified");
            }
        }
        else if (line == "version 6") Say("SUCCESS: Management client version set to 6");
        else if (line == "state on") Say("SUCCESS: real-time state notification set to ON");
        else if (line == "hold release")
        {
            isReleased = true;
            Say("SUCCESS: hold release succeeded");
        }
        else if (isAsking && line.StartsWith("username \"Auth\" "))
        {
            username = line[16..].Trim('"');
            Say("SUCCESS: 'Auth' username entered, but not yet verified");
        }
        else if (isAsking && line == "password \"Auth\"") password = new StringBuilder();
        else Say("ERROR: unknown command");
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        foreach (var value in buffer.AsSpan(offset, count)) input.Enqueue(value);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}
