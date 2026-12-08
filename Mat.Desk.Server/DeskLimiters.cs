using System.Collections.Concurrent;

namespace Mat.Desk.Server;

// POST /api/desk/quick is open to everybody, so it is slowed: ten a minute for a sender (the key is what the caller makes of the address: DeskService passes an IPv4 address or an IPv6 /64). A sliding window per address,
// forgotten when it has gone quiet.
public sealed class DeskQuickLimiter
{
    public const int PerMinute = 10;

    private readonly ConcurrentDictionary<string, Queue<DateTimeOffset>> _recent = new(StringComparer.Ordinal);
    private readonly Func<DateTimeOffset> _clock;
    private readonly int _perMinute;

    public DeskQuickLimiter()
        : this(null)
    {
    }

    public DeskQuickLimiter(Func<DateTimeOffset>? clock)
        : this(clock, PerMinute)
    {
    }

    public DeskQuickLimiter(Func<DateTimeOffset>? clock, int perMinute)
    {
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _perMinute = perMinute;
    }

    // True: this one may go on (and counts).
    public bool TryAcquire(string address)
    {
        var now = _clock();
        var queue = _recent.GetOrAdd(address, _ => new Queue<DateTimeOffset>());
        lock (queue)
        {
            while (queue.Count > 0 && now - queue.Peek() >= TimeSpan.FromMinutes(1))
            {
                queue.Dequeue();
            }

            if (queue.Count >= _perMinute)
            {
                return false;
            }

            queue.Enqueue(now);
        }

        // Now and then forget the addresses that went quiet.
        if (_recent.Count > 1000)
        {
            foreach (var pair in _recent.ToList())
            {
                lock (pair.Value)
                {
                    if (pair.Value.Count == 0 || now - pair.Value.Peek() >= TimeSpan.FromMinutes(1))
                    {
                        _recent.TryRemove(pair.Key, out _);
                    }
                }
            }
        }

        return true;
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
