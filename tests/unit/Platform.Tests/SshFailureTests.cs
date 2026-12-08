using System.Net.Sockets;
using Matgate.Web;
using Renci.SshNet.Common;
using Xunit;

namespace Matgate.Platform.Tests;

// Why an SSH terminal could not open, in the terminal itself (SshFailure): the name, the port, the server that does not answer, the one that closes.
public class SshFailureTests
{
    [Fact]
    public void A_name_that_is_not_known_says_to_use_the_address_or_the_dns()
        => Assert.Contains("cannot find ve-docker-2", SshFailure.Words(new SocketException((int)SocketError.HostNotFound), "ve-docker-2", 22));

    [Fact]
    public void A_refused_port_asks_whether_ssh_runs()
        => Assert.Contains("refuses connections on port 22", SshFailure.Words(new SocketException((int)SocketError.ConnectionRefused), "ve-docker-2", 22));

    [Fact]
    public void A_server_that_does_not_answer_is_not_called_lost()
    {
        Assert.Contains("does not answer", SshFailure.Words(new SshOperationTimeoutException("Socket read operation has timed out"), "ve-docker-2", 22));
        Assert.Contains("does not answer", SshFailure.Words(new SocketException((int)SocketError.TimedOut), "ve-docker-2", 22));
        Assert.Contains("does not answer", SshFailure.Words(new SocketException((int)SocketError.HostUnreachable), "ve-docker-2", 22));
    }

    [Fact]
    public void A_server_that_ends_the_connection_says_its_reason()
        => Assert.Contains("ended the connection: Key exchange failed", SshFailure.Words(new SshConnectionException("Key exchange failed."), "ve-docker-2", 22));

    [Fact]
    public void Anything_else_is_a_lost_connection()
        => Assert.Equal("The SSH connection was lost.", SshFailure.Words(new IOException("broken pipe"), "ve-docker-2", 22));
}
