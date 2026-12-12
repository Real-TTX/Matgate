using System.Collections.Concurrent;

namespace Mat.Desk.Server;

// POST /api/desk/quick is open to everybody, so it is slowed: ten a minute for a sender (the key is what the caller makes of the address: DeskService passes an IPv4 address or an IPv6 /64). A sliding window per address,
// forgotten when it has gone quiet.
// The keys are the callers' (step 13: any Desk-ID a stranger sends), so their number is bounded: the quiet ones are dropped now and then - at most every PruneEvery, or when there are
// twice as many as after the last time (never a scan of all keys for every request) - and at MaxKeys a new key is refused until room is made (rather that than an unbounded table or
// a key that is not counted). A key the caller vouches for (alwaysRoom: the Desk-ID of a host that is online) is never refused for want of room: strangers who fill the table with
// made-up keys must not lock out the real ones (their number is bounded by the hosts there are).
public sealed class DeskQuickLimiter
{
    public const int PerMinute = 10;

    // The most keys kept at once.
    public const int MaxKeys = 50_000;

    // Below this many keys nothing is dropped.
    private const int PruneAbove = 1000;

    private static readonly TimeSpan PruneEvery = TimeSpan.FromSeconds(10);

    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _recent = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _clock;
    private readonly int _perMinute;
    private readonly TimeSpan _window;
    private readonly int _maxKeys;
    private readonly object _pruning = new();
    private DateTimeOffset _lastPrune = DateTimeOffset.MinValue;
    private int _afterPrune;

    public DeskQuickLimiter()
        : this(null)
    {
    }

    public DeskQuickLimiter(Func<DateTimeOffset>? clock)
        : this(clock, PerMinute)
    {
    }

    public DeskQuickLimiter(Func<DateTimeOffset>? clock, int perMinute)
        : this(clock, perMinute, TimeSpan.FromMinutes(1))
    {
    }

    // "count" in any "window" (step 13: thirty an hour for one Desk-ID).
    public DeskQuickLimiter(Func<DateTimeOffset>? clock, int count, TimeSpan window)
        : this(clock, count, window, MaxKeys)
    {
    }

    internal DeskQuickLimiter(Func<DateTimeOffset>? clock, int count, TimeSpan window, int maxKeys)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _perMinute = count;
        _window = window;
        _maxKeys = maxKeys;
    }

    // How many keys are kept, and how often the quiet ones were looked for (for the tests).
    internal int Keys => _recent.Count;

    internal int Prunes { get; private set; }

    // True: this one may go on (and counts).
    public bool TryAcquire(string address) => TryAcquire(address, alwaysRoom: false);

    // alwaysRoom: a new key is taken even when the table is full (see the class).
    public bool TryAcquire(string address, bool alwaysRoom)
    {
        var now = _clock();
        Prune(now);
        while (true)
        {
            if (!_recent.TryGetValue(address, out var queue))
            {
                if (_recent.Count >= _maxKeys && !alwaysRoom)
                {
                    // Full of keys that are all still counting: a new one waits until some have gone quiet.
                    Prune(now, force: true);
                    if (_recent.Count >= _maxKeys)
                    {
                        return false;
                    }
                }

                queue = _recent.GetOrAdd(address, _ => new Queue<DateTimeOffset>());
            }

            lock (queue)
            {
                if (!_recent.TryGetValue(address, out var current) || !ReferenceEquals(current, queue))
                {
                    // Dropped as quiet just now: counted in the table's queue, not in a lost one.
                    continue;
                }

                while (queue.Count > 0 && now - queue.Peek() >= _window)
                {
                    queue.Dequeue();
                }

                if (queue.Count >= _perMinute)
                {
                    return false;
                }

                queue.Enqueue(now);
                return true;
            }
        }
    }

    // Now and then forget the keys that went quiet (see the class). force: at once (the table is full), still not more often than once a second.
    private void Prune(DateTimeOffset now, bool force = false)
    {
        var count = _recent.Count;
        if (count <= PruneAbove)
        {
            return;
        }

        if (!Monitor.TryEnter(_pruning))
        {
            // Somebody else is at it.
            return;
        }

        try
        {
            var due = now - _lastPrune >= (force ? TimeSpan.FromSeconds(1) : PruneEvery) || count >= 2 * Math.Max(_afterPrune, PruneAbove);
            if (!due)
            {
                return;
            }

            _lastPrune = now;
            Prunes++;
            foreach (var pair in _recent)
            {
                lock (pair.Value)
                {
                    if (pair.Value.Count == 0 || now - pair.Value.Last() >= _window)
                    {
                        // Removed under its lock only if it is still this queue: a request that took it just now counts in it (or gets a new one).
                        pair.Value.Clear();
                        _recent.TryRemove(pair);
                    }
                }
            }

            _afterPrune = _recent.Count;
        }
        finally
        {
            Monitor.Exit(_pruning);
        }
    }
}

// GET /desk/quick/{invite}/{system} is open to everybody too, and it tells a known invitation from an unknown one - so every request counts, whatever the code,
// before anything is looked at: ten a minute for an address (the same number as for POST /api/desk/quick). Without it a stranger could try the four-character
// codes until one is alive, and with it sign in as that invitation's host (who then shows up for the supporter as the customer).
public sealed class DeskDownloadLimiter
{
    public const int PerMinute = 10;

    private readonly DeskQuickLimiter _limiter;

    public DeskDownloadLimiter()
        : this(null)
    {
    }

    public DeskDownloadLimiter(Func<DateTimeOffset>? clock)
    {
        _limiter = new DeskQuickLimiter(clock, PerMinute);
    }

    // True: this one may go on (and counts).
    public bool TryAcquire(string address) => _limiter.TryAcquire(address);
}

// POST /api/desk/anonymous (step 13) is open to everybody and says whether an id is online: ten a minute for a sender (an IPv4 address, an IPv6 /64) and thirty an hour for one Desk-ID
// (however many senders try it - a stranger with many addresses must not be able to try the passwords of one host at leisure, nor keep its person answering questions). Every try
// counts, before anything is looked at; what is refused here is not written into the journal (it keeps the last lines only).
public sealed class DeskAnonymousLimiter
{
    public const int PerMinute = 10;
    public const int PerIdHour = 30;

    private readonly DeskQuickLimiter _byAddress;
    private readonly DeskQuickLimiter _byId;

    public DeskAnonymousLimiter()
        : this(null)
    {
    }

    public DeskAnonymousLimiter(Func<DateTimeOffset>? clock)
    {
        _byAddress = new DeskQuickLimiter(clock, PerMinute);
        _byId = new DeskQuickLimiter(clock, PerIdHour, TimeSpan.FromHours(1));
    }

    // True: this one may go on (and counts for the sender; for the id too when there is one). online: whether the id is that of a host that is online (asked only once the sender
    // may go on) - such an id always finds room among the ids: a stranger can send made-up ids at the rate of all his addresses, an hour long; they fill the table, but must not
    // lock out the hosts there are. It counts as any id.
    public bool TryAcquire(string addressGroup, string? deskId, Func<string, bool>? online = null)
    {
        if (!_byAddress.TryAcquire(addressGroup))
        {
            return false;
        }

        return deskId is null || _byId.TryAcquire(deskId, alwaysRoom: online?.Invoke(deskId) == true);
    }
}
