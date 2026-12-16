namespace Veraxfer.Engine.Delivery;

/// <summary>
/// The arguments for Windows' own ssh to open a shell on an SSH server: one argument per item, never one
/// command line, so nothing in a host or user name is read by a shell. Anything that could pass for an
/// option (a leading '-') or holds spaces or control characters is refused.
/// </summary>
public static class TerminalCommand
{
    public static bool Supports(DestinationProfile p) => p.ViaPc == null && p.Protocol is DeliveryProtocol.Sftp or DeliveryProtocol.Scp;

    public static List<string> SshArguments(DestinationProfile p)
    {
        if (!Supports(p)) throw new ArgumentException("A terminal is only for SFTP and SCP servers.");
        var args = new List<string> { "-p", Port(p.Port) };
        if (p.Auth == AuthMethod.PrivateKey && !string.IsNullOrWhiteSpace(p.KeyPath))
        {
            if (p.KeyPath.Any(char.IsControl) || p.KeyPath.StartsWith('-') || p.KeyPath.Contains(';') || IsNetworkPath(p.KeyPath))
                throw new ArgumentException("The key file path can't be used.");
            args.Add("-i");
            args.Add(p.KeyPath);
        }
        if (!string.IsNullOrWhiteSpace(p.JumpHost))
        {
            var jumpUser = string.IsNullOrWhiteSpace(p.JumpUser) ? p.Username : p.JumpUser;
            args.Add("-J");
            args.Add($"{Name(jumpUser, "jump user")}@{Name(p.JumpHost, "jump server")}:{Port(p.JumpPort)}");
        }
        args.Add($"{Name(p.Username, "user name")}@{Name(p.Host, "server")}");
        return args;
    }

    private static string Port(int port) =>
        port is > 0 and <= 65535 ? port.ToString(System.Globalization.CultureInfo.InvariantCulture) : throw new ArgumentException("The port is out of range.");

    private static string Name(string value, string what)
    {
        /* ';' too: Windows Terminal reads it as "run another command", even inside one argument. */
        if (string.IsNullOrWhiteSpace(value) || value.StartsWith('-') || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) || value.Contains('@') || value.Contains(';'))
            throw new ArgumentException($"The {what} can't be used for a terminal.");
        return value;
    }

    /// <summary>A tab title Windows Terminal shows as text and never reads as a command: no ';', no control characters, no leading '-'.</summary>
    public static string Title(string name)
    {
        var t = new string(name.Where(c => !char.IsControl(c) && c != ';').ToArray()).Trim().TrimStart('-');
        return t.Length == 0 ? "SSH" : t.Length > 60 ? t[..60] : t;
    }

    /// <summary>A path on another computer (\\server\share or //server): opening it would sign in there with this Windows account.</summary>
    public static bool IsNetworkPath(string path) =>
        path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)
        || (Uri.TryCreate(path, UriKind.Absolute, out var u) && u.IsUnc);
}
