using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Matgate.Models;

namespace Matgate.Agent;

// Matgate's connections to its agents - one WebSocket per agent, opened when first needed and kept
// while it lives. Matgate connects to the agent (host, port, token), like it connects to an RDP server.
public sealed class AgentClientPool(ILogger<AgentClientPool> logger)
{
    private readonly ConcurrentDictionary<Guid, AgentLink> _links = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _connecting = new();

    // Connections the agents opened themselves (an agent with Matgate's address set, see /api/agent/attach): used
    // first, for a machine Matgate could not reach.
    private readonly ConcurrentDictionary<Guid, AgentLink> _attached = new();

    public void Attach(Guid serverId, AgentLink link)
    {
        if (_attached.TryGetValue(serverId, out var before) && !ReferenceEquals(before, link))
        {
            before.Dispose();
        }

        _attached[serverId] = link;
    }

    public void Detach(Guid serverId, AgentLink link) => _attached.TryRemove(new KeyValuePair<Guid, AgentLink>(serverId, link));

    // A connection that is gone (deleted, or given a new token): whatever is open for it - the agent's own connection or one Matgate made - is let go.
    public void DetachAll(Guid serverId)
    {
        if (_attached.TryRemove(serverId, out var attached))
        {
            attached.Dispose();
        }

        if (_links.TryRemove(serverId, out var link))
        {
            link.Dispose();
        }
    }

    public bool IsAttached(Guid serverId) => _attached.TryGetValue(serverId, out var link) && link.IsOpen;

    // The connection an agent opened itself, while it is open (the desk list shows these devices).
    public AgentLink? AttachedLink(Guid serverId) => _attached.TryGetValue(serverId, out var link) && link.IsOpen ? link : null;

    public async Task<AgentLink> GetAsync(ServerEndpoint server, CancellationToken cancellationToken)
    {
        if (server.Protocol != ServerProtocol.Agent)
        {
            throw new InvalidOperationException("This connection is not an agent.");
        }

        if (_attached.TryGetValue(server.Id, out var attached) && attached.IsOpen)
        {
            return attached;
        }

        var fingerprint = Fingerprint(server);
        if (_links.TryGetValue(server.Id, out var existing) && existing.IsOpen && existing.Fingerprint == fingerprint)
        {
            return existing;
        }

        var gate = _connecting.GetOrAdd(server.Id, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if (_links.TryGetValue(server.Id, out existing) && existing.IsOpen && existing.Fingerprint == fingerprint)
            {
                return existing;
            }

            existing?.Dispose();
            var link = await AgentLink.ConnectAsync(server.Host, server.Port, server.Password ?? "", server.IgnoreCertificate, fingerprint, logger, cancellationToken);
            _links[server.Id] = link;
            return link;
        }
        finally
        {
            gate.Release();
        }
    }

    // Changing host, port, token or the certificate setting makes the next use connect afresh.
    private static string Fingerprint(ServerEndpoint server)
    {
        var text = $"{server.Host}|{server.Port}|{server.Password}|{server.IgnoreCertificate}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    }
}

