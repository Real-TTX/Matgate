using System.Security.Cryptography;
using System.Text;
using Mat.Remote.Contracts.Desk;

namespace Mat.Desk.Server;

// The questions and the one-time permits of "Dauerhafter Zugriff aus QuickDesk" (docs/thixdesk-plan.md, step 11 B). In memory only: an offer lives as long as the session it was made in, and a
// permit ten minutes - a restart of the server ends the session, and with it every offer and every permit.
//
// An offer is a supporter's question to the person at a QuickDesk host. It has one state at a time: Asked (the question is on the PC's screen), then Allowed (the person said yes: a permit
// was issued), or Declined, TimedOut, Cancelled; Redeemed once the installer traded the permit for the device. The permit is the secret between the server and the person's PC: it goes only
// over the host's own socket (desk.permit), and the server keeps only its hash.
public sealed class DeskPermits
{
    public enum OfferState
    {
        Asked,
        Allowed,
        Declined,
        TimedOut,
        Cancelled,
        Redeemed,
        Failed,
    }

    public enum BeginProblem
    {
        None,

        // A question is open for this host already.
        Pending,

        // The person said no a moment ago.
        Pause,

        // Three offers for this host in ten minutes.
        TooMany,
    }

    public enum RedeemProblem
    {
        None,

        // Unknown, used, run out, not allowed (no yes), or another PC's key: all the same answer.
        Invalid,

        // The session the permit belongs to is over.
        SessionEnded,
    }

    // How long a device made with a permit can still be taken back with the permit and its token (POST /api/desk/permit/undo).
    public static readonly TimeSpan UndoTime = TimeSpan.FromMinutes(15);

    // Offers for one host within this time count against DeskApi.PermanentOffersPerSession.
    public static readonly TimeSpan CountWindow = TimeSpan.FromMinutes(10);

    private readonly object _gate = new();
    private readonly Func<DateTimeOffset> _clock;
    private readonly Dictionary<string, PermanentOffer> _offers = [];
    private readonly Dictionary<string, PermanentOffer> _byPermit = [];
    private readonly Dictionary<string, HostLimits> _hosts = [];

    public DeskPermits(Func<DateTimeOffset>? clock = null)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    // The offer, as far as the rest of the library needs to see it.
    public sealed class PermanentOffer
    {
        public required string Id { get; init; }

        public required string Session { get; init; }

        // The QuickDesk host it was made to, and the PC's key (hash) the host registered with: the permit is bound to it.
        public required string DeskId { get; init; }

        public required string HostName { get; init; }

        public required string PcKeyHash { get; init; }

        // The supporter: the account that offers and the device is made for.
        public required Guid UserId { get; init; }

        public required string UserName { get; init; }

        public required string Supporter { get; init; }

        public required string ServerName { get; init; }

        // Where the supporter came from (for the journal).
        public string Address { get; init; } = "";

        public DateTimeOffset Created { get; init; }

        // Whether the session is still on: the viewer's socket and the host's. Asked when a permit is traded.
        public required Func<bool> IsLive { get; init; }

        // What the viewer is told, whatever comes of the offer.
        public required Action<DeskPermanentState> Notify { get; init; }

        public OfferState State { get; internal set; } = OfferState.Asked;

        // The hash of the permit (SHA-256, hex) and until when it counts; set when the person said yes.
        internal string? PermitHash { get; set; }

        public DateTimeOffset PermitExpires { get; internal set; }

        public bool PermitUsed { get; internal set; }

        // After the permit was traded: the device made, the hash of its agent's token and when - for the undo.
        public Guid? DeviceKey { get; internal set; }

        internal string? DeviceTokenHash { get; set; }

        public DateTimeOffset? RedeemedAt { get; internal set; }

        public string? DeviceDeskId { get; internal set; }

        internal CancellationTokenSource? Timer { get; set; }
    }

    private sealed class HostLimits
    {
        public List<DateTimeOffset> Offers { get; } = [];

        public DateTimeOffset PauseUntil { get; set; }

        public string? PendingId { get; set; }
    }

    // A new question for a host. Refused while one is open for it, for 30 seconds after a no, and after three in ten minutes.
    public (BeginProblem Problem, PermanentOffer? Offer) Begin(
        string session, string deskId, string hostName, string pcKeyHash, Guid userId, string userName, string supporter, string serverName, string address, Func<bool> isLive, Action<DeskPermanentState> notify)
    {
        lock (_gate)
        {
            var now = _clock();
            Purge(now);
            if (!_hosts.TryGetValue(deskId, out var limits))
            {
                limits = new HostLimits();
                _hosts[deskId] = limits;
            }

            limits.Offers.RemoveAll(at => now - at > CountWindow);
            if (limits.PendingId is { } pending && _offers.TryGetValue(pending, out var open) && open.State == OfferState.Asked)
            {
                return (BeginProblem.Pending, null);
            }

            if (now < limits.PauseUntil)
            {
                return (BeginProblem.Pause, null);
            }

            if (limits.Offers.Count >= DeskApi.PermanentOffersPerSession)
            {
                return (BeginProblem.TooMany, null);
            }

            var offer = new PermanentOffer
            {
                Id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8)),
                Session = session,
                DeskId = deskId,
                HostName = hostName,
                PcKeyHash = pcKeyHash,
                UserId = userId,
                UserName = userName,
                Supporter = supporter,
                ServerName = serverName,
                Address = address,
                Created = now,
                IsLive = isLive,
                Notify = notify,
            };
            limits.Offers.Add(now);
            limits.PendingId = offer.Id;
            _offers[offer.Id] = offer;
            return (BeginProblem.None, offer);
        }
    }

    // The question the host's answer belongs to: open, in this session.
    public PermanentOffer? FindAsked(string session, string? offerId)
    {
        lock (_gate)
        {
            return offerId is not null && _offers.TryGetValue(offerId, out var offer) && offer.State == OfferState.Asked && offer.Session == session ? offer : null;
        }
    }

    // An offer of this session whose permit is out (the installation is on its way) or traded: the host reports how it ended.
    public PermanentOffer? FindInstalling(string session, string? offerId)
    {
        lock (_gate)
        {
            return offerId is not null && _offers.TryGetValue(offerId, out var offer) && offer.Session == session && offer.State is OfferState.Allowed or OfferState.Redeemed ? offer : null;
        }
    }

    // The open question of this session, if there is one (the viewer left, or the host did).
    public PermanentOffer? PendingOf(string session)
    {
        lock (_gate)
        {
            return _offers.Values.FirstOrDefault(offer => offer.Session == session && offer.State == OfferState.Asked);
        }
    }

    // The person said yes: the permit. Null when the question is not open any more (somebody else - the clock - decided first). The permit is shown to the caller once; the server keeps its hash.
    public string? Allow(PermanentOffer offer)
    {
        lock (_gate)
        {
            if (offer.State != OfferState.Asked)
            {
                return null;
            }

            var permit = DeskApi.PermitPrefix + AppDeviceStore.Base64Url(RandomNumberGenerator.GetBytes(32));
            offer.State = OfferState.Allowed;
            offer.PermitHash = AppDeviceStore.Hash(permit);
            offer.PermitExpires = _clock() + DeskApi.PermitLifetime;
            _byPermit[offer.PermitHash] = offer;
            ClearPending(offer);
            offer.Timer?.Cancel();
            return permit;
        }
    }

    // The person said no (a pause of 30 seconds follows), nobody answered, or the supporter left. False when the question was not open.
    public bool Close(PermanentOffer offer, OfferState state)
    {
        lock (_gate)
        {
            if (offer.State != OfferState.Asked)
            {
                return false;
            }

            offer.State = state;
            ClearPending(offer);
            if (state == OfferState.Declined && _hosts.TryGetValue(offer.DeskId, out var limits))
            {
                limits.PauseUntil = _clock() + DeskApi.PermanentPause;
            }

            offer.Timer?.Cancel();
            return true;
        }
    }

    // The installation failed or was cancelled (the host says so), or the session ended before the permit was traded: the permit is void.
    public void Fail(PermanentOffer offer)
    {
        lock (_gate)
        {
            if (offer.State is OfferState.Allowed or OfferState.Asked)
            {
                offer.State = OfferState.Failed;
                offer.PermitUsed = true;
                ClearPending(offer);
            }
        }
    }

    // The server refused the trade after it had accepted the permit (setting off, limit, not allowed): the offer is over and the supporter was told the exact reason. The host's own report of the
    // failed installation that follows (desk.permitResult) is ignored then - one answer, one journal line. No device exists yet, so there is nothing to undo.
    public void Refuse(PermanentOffer offer)
    {
        lock (_gate)
        {
            if (offer.State == OfferState.Redeemed && offer.DeviceKey is null)
            {
                offer.State = OfferState.Failed;
            }
        }
    }

    // The installer brings the permit and the key of the PC it runs on. Once: the permit is used up the moment it is accepted, whatever happens after (a failed registration needs a new yes).
    public (RedeemProblem Problem, PermanentOffer? Offer) Redeem(string? permit, string pcKeyHash)
    {
        if (permit is null || !permit.StartsWith(DeskApi.PermitPrefix, StringComparison.Ordinal) || permit.Length > 100)
        {
            return (RedeemProblem.Invalid, null);
        }

        var hash = AppDeviceStore.Hash(permit);
        lock (_gate)
        {
            var now = _clock();
            Purge(now);
            if (!_byPermit.TryGetValue(hash, out var offer) || offer.State != OfferState.Allowed || offer.PermitUsed || now > offer.PermitExpires
                || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(offer.PcKeyHash), Encoding.UTF8.GetBytes(pcKeyHash)))
            {
                return (RedeemProblem.Invalid, null);
            }

            // Used up first: a second installer with the same permit gets nothing, however the first one ends.
            offer.PermitUsed = true;
            if (!offer.IsLive())
            {
                offer.State = OfferState.Failed;
                return (RedeemProblem.SessionEnded, offer);
            }

            offer.State = OfferState.Redeemed;
            return (RedeemProblem.None, offer);
        }
    }

    // The device that came of the permit (for the undo and the notice).
    public void Registered(PermanentOffer offer, Guid deviceKey, string agentToken, string deskId)
    {
        lock (_gate)
        {
            offer.DeviceKey = deviceKey;
            offer.DeviceTokenHash = AppDeviceStore.Hash(agentToken);
            offer.DeviceDeskId = deskId;
            offer.RedeemedAt = _clock();
        }
    }

    // The permit and the agent's token it produced, within 15 minutes, once: the offer to undo (its device is to be taken away).
    public PermanentOffer? TakeUndo(string? permit, string? agentToken)
    {
        if (permit is null || agentToken is null || !permit.StartsWith(DeskApi.PermitPrefix, StringComparison.Ordinal) || permit.Length > 100 || agentToken.Length > 200)
        {
            return null;
        }

        var hash = AppDeviceStore.Hash(permit);
        var tokenHash = AppDeviceStore.Hash(agentToken);
        lock (_gate)
        {
            var now = _clock();
            if (!_byPermit.TryGetValue(hash, out var offer) || offer.DeviceKey is null || offer.RedeemedAt is not { } at || now - at > UndoTime
                || offer.DeviceTokenHash is not { } expected || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(tokenHash)))
            {
                return null;
            }

            offer.RedeemedAt = null;
            offer.State = OfferState.Failed;
            return offer;
        }
    }

    // How many offers are being kept (tests).
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _offers.Count;
            }
        }
    }

    private void ClearPending(PermanentOffer offer)
    {
        if (_hosts.TryGetValue(offer.DeskId, out var limits) && limits.PendingId == offer.Id)
        {
            limits.PendingId = null;
        }
    }

    // Offers and permits that cannot matter any more go: nothing is kept longer than the undo window after the permit ran out.
    private void Purge(DateTimeOffset now)
    {
        foreach (var offer in _offers.Values.Where(offer => now - offer.Created > DeskApi.PermitLifetime + UndoTime + DeskApi.PermanentAnswerTime).ToList())
        {
            _offers.Remove(offer.Id);
            if (offer.PermitHash is not null)
            {
                _byPermit.Remove(offer.PermitHash);
            }

            offer.Timer?.Dispose();
        }

        foreach (var host in _hosts.Where(pair => pair.Value.PendingId is null && now >= pair.Value.PauseUntil && pair.Value.Offers.All(at => now - at > CountWindow)).Select(pair => pair.Key).ToList())
        {
            _hosts.Remove(host);
        }
    }
}
