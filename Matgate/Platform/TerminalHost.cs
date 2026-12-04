using System.Security.Cryptography;
using System.Text;
using Matgate.Models;

namespace Matgate.Platform;

// The Terminal of a shell such as MatOS: a shell on the machine Matgate runs on, reached over SSH at the address the installation names
// (MATGATE_TERMINAL_HOST; MatOS sets host.docker.internal, which its compose file maps to the host). The address comes only from here,
// never from a request. Without the variable there is no Terminal: no launcher, no view, no connection.
//
//   MATGATE_TERMINAL_HOST   the address of the machine, e.g. host.docker.internal
//   MATGATE_TERMINAL_PORT   its SSH port, 22 when empty
//
// Each user has one connection to it, with an id of its own that stays the same (IdFor): a tab of the Terminal comes back after a
// reload and a restart of Matgate. It is not stored anywhere and carries no login: the terminal asks "login as:" and the password, as
// an SSH client would. Opening it needs the right to connect quickly (or the administration), as typing that address in would.
public sealed record TerminalHost(string Host, int Port)
{
    public const string HostVariable = "MATGATE_TERMINAL_HOST";
    public const string PortVariable = "MATGATE_TERMINAL_PORT";

    // The installation's Terminal, or null when there is none.
    public static TerminalHost? Current =>
        From(Environment.GetEnvironmentVariable(HostVariable), Environment.GetEnvironmentVariable(PortVariable));

    public static TerminalHost? From(string? host, string? port)
    {
        var name = (host ?? "").Trim();
        // An address, not a command line or a URL: a host name, an IPv4 or an IPv6 address.
        if (name.Length == 0 || name.Length > 253 || !name.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or ':' or '_'))
        {
            return null;
        }

        return new TerminalHost(name, int.TryParse(port, out var number) && number is > 0 and <= 65535 ? number : 22);
    }

    // The same id for the same user, every time.
    public static Guid IdFor(Guid userId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes("matgate-terminal:" + userId.ToString("N")));
        return new Guid(hash.AsSpan(0, 16));
    }

    public static bool MayOpen(MatgateUser user) => user.IsAdmin || user.CanQuickConnect;

    // The connection of this user to the machine: theirs, enabled, Matgate's own engine, no login stored.
    public ServerEndpoint ServerFor(MatgateUser user, bool german) => new()
    {
        Id = IdFor(user.Id),
        Name = Viewer.Terminal.Name(german),
        Protocol = ServerProtocol.Ssh,
        Host = Host,
        Port = Port,
        OwnerUserId = user.Id,
        IsEnabled = true,
        Engine = "",
        Notes = german ? "Dieser Rechner" : "This machine",
    };
}
