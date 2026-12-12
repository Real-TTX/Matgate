using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using Mat.Remote.Contracts.Desk;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace Mat.Desk.Server;

// The signing half of the tickets of a session (step 13, DeskTicket): only the coordinator has the private key (Ed25519), a node and the coordinator's own "/r/{session}" check
// with the public one (DeskTicketGate). The text is DeskTicketText: base64url(payload) "." base64url(signature).
public sealed class DeskTicketSigner
{
    private readonly Ed25519PrivateKeyParameters _key;

    public DeskTicketSigner(byte[] privateKey)
    {
        if (privateKey.Length != Ed25519PrivateKeyParameters.KeySize)
        {
            throw new ArgumentException("An Ed25519 key has 32 bytes.", nameof(privateKey));
        }

        _key = new Ed25519PrivateKeyParameters(privateKey, 0);
        PublicKeyBytes = _key.GeneratePublicKey().GetEncoded();
        PublicKey = Base64Url.EncodeToString(PublicKeyBytes);
    }

    // The public key (raw 32 bytes, and as base64url: what a node is told in its heartbeat answer).
    public byte[] PublicKeyBytes { get; }

    public string PublicKey { get; }

    // A fresh private key (raw 32 bytes).
    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(Ed25519PrivateKeyParameters.KeySize);

    public string Sign(DeskTicket ticket)
    {
        var payload = DeskTicketText.Payload(ticket);
        var signer = new Ed25519Signer();
        signer.Init(true, _key);
        signer.BlockUpdate(payload, 0, payload.Length);
        return DeskTicketText.Join(payload, signer.GenerateSignature());
    }

    public static bool Verify(byte[] publicKey, byte[] payload, byte[] signature)
    {
        if (publicKey.Length != Ed25519PublicKeyParameters.KeySize || signature.Length != Ed25519PrivateKeyParameters.SignatureSize)
        {
            return false;
        }

        var verifier = new Ed25519Signer();
        verifier.Init(false, new Ed25519PublicKeyParameters(publicKey, 0));
        verifier.BlockUpdate(payload, 0, payload.Length);
        return verifier.VerifySignature(signature);
    }
}

// The coordinator's tickets: its key (DeskServerOptions.TicketPrivateKey, else the file TicketKeyFile, made with a new key the first time it is needed - so a server that never
// hands out a ticket never writes one), and the tickets of one session.
public sealed class DeskTickets
{
    // The node name in the tickets of a session the coordinator serves itself (over the host's attach socket).
    public const string CoordinatorNode = "-";

    private readonly Lazy<DeskTicketSigner> _signer;

    public DeskTickets(DeskServerOptions options)
        : this(options, options.TicketKeyFile)
    {
    }

    // keyFile: where the key is kept when the options give none (a host program that knows its data folder only once its services exist: Matgate).
    public DeskTickets(DeskServerOptions options, string? keyFile)
    {
        _signer = new(() => new DeskTicketSigner(LoadKey(options.TicketPrivateKey, keyFile)), LazyThreadSafetyMode.ExecutionAndPublication);
    }

    public DeskTicketSigner Signer => _signer.Value;

    public string PublicKey => Signer.PublicKey;

    // One ticket of a session (a new id: each is taken once).
    public string Issue(DeskTicket ticket) => Signer.Sign(ticket with { Id = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(16)) });

    private static byte[] LoadKey(string? configuredKey, string? keyFile)
    {
        if (configuredKey is { Length: > 0 } configured)
        {
            return Base64Url.DecodeFromChars(configured.Trim());
        }

        if (keyFile is not { Length: > 0 } file)
        {
            return DeskTicketSigner.NewKey();
        }

        if (File.Exists(file))
        {
            var text = File.ReadAllText(file).Trim();
            try
            {
                var stored = Base64Url.DecodeFromChars(text);
                if (stored.Length == 32)
                {
                    return stored;
                }
            }
            catch (FormatException)
            {
            }
        }

        // No key yet (or not one): a new one, kept for the next start.
        var key = DeskTicketSigner.NewKey();
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
        File.WriteAllText(file, Base64Url.EncodeToString(key));
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        return key;
    }
}

// The checking half (the node, and the coordinator's own "/r/{session}"): a ticket counts when the coordinator signed it, it is for this node and this session, it has not run out by
// this side's clock, its role is one this side takes, and it was never taken before (the ids are kept until they run out). Any other ticket gets nothing but a refusal.
public sealed class DeskTicketGate(string node, Func<byte[]?> publicKey, Func<DateTimeOffset> clock)
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _taken = new(StringComparer.Ordinal);

    public DeskTicket? Take(string? text, string session, params string[] roles)
    {
        if (publicKey() is not { } key || !DeskTicketText.TrySplit(text, out var payload, out var signature) || !DeskTicketSigner.Verify(key, payload, signature))
        {
            return null;
        }

        var now = clock();
        if (DeskTicketText.Read(payload) is not { V: 1 } ticket
            || ticket.Node != node
            || ticket.Session != session
            || ticket.Expires <= now
            || !roles.Contains(ticket.Role)
            || ticket.Id.Length is 0 or > 64)
        {
            return null;
        }

        // Ids that ran out can go: a ticket with one of them is refused for its time anyway.
        if (_taken.Count > 256)
        {
            foreach (var pair in _taken.Where(pair => pair.Value <= now).ToList())
            {
                _taken.TryRemove(pair.Key, out _);
            }
        }

        return _taken.TryAdd(ticket.Id, ticket.Expires) ? ticket : null;
    }
}
