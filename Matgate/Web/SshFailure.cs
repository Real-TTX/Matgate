using System.Net.Sockets;
using Renci.SshNet.Common;

namespace Matgate.Web;

// Why an SSH terminal could not open, in plain words for the terminal itself (2026-12-08: a friend's terminal stayed black: the page
// hid its status line inside the shell, and a server that never answered was called "lost" after half a minute). The name that is not
// known, the port that refuses, the server that does not answer and the one that closes each say what to look at.
public static class SshFailure
{
    public static string Words(Exception exception, string host, int port) => exception switch
    {
        SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain } =>
            $"Matgate cannot find {host}: the name is not known where Matgate runs. Use its IP address, or give Matgate your home DNS (MATGATE_DNS_SERVER).",
        SocketException { SocketErrorCode: SocketError.ConnectionRefused } =>
            $"{host} refuses connections on port {port}: is SSH running there, on this port?",
        SocketException { SocketErrorCode: SocketError.TimedOut or SocketError.HostUnreachable or SocketError.NetworkUnreachable or SocketError.HostDown } =>
            $"{host}:{port} does not answer: is it switched on, and may the machine Matgate runs on reach port {port} (a firewall)?",
        SshOperationTimeoutException =>
            $"{host}:{port} does not answer: is it switched on, and may the machine Matgate runs on reach port {port} (a firewall)?",
        SocketException socket =>
            $"{host}:{port} cannot be reached ({socket.SocketErrorCode}).",
        SshConnectionException connection =>
            $"The SSH server {host}:{port} ended the connection: {connection.Message.TrimEnd('.')}.",
        _ => "The SSH connection was lost.",
    };
}
