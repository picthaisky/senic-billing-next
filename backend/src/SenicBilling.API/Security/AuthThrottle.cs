using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace SenicBilling.API.Security;

/// <summary>Settings of <see cref="AuthThrottle"/> (section "Auth:Throttling"). The defaults suit one backend.</summary>
public sealed class AuthThrottleOptions
{
    public const string SectionName = "Auth:Throttling";

    /// <summary>Wrong passwords for one name before a pause.</summary>
    public int FailuresBeforePause { get; set; } = 5;

    /// <summary>The same for one browser that has signed in with this name before.</summary>
    public int KnownBrowserFailuresBeforePause { get; set; } = 10;

    /// <summary>The same for all such browsers of one name together, however many there are.</summary>
    public int KnownBrowserFailuresInTotal { get; set; } = 30;

    /// <summary>The first pause. Each later one is twice as long, up to <see cref="MaxPauseSeconds"/>.</summary>
    public int FirstPauseSeconds { get; set; } = 15;

    public int MaxPauseSeconds { get; set; } = 60;

    /// <summary>A name with no further attempts for this long starts again from nothing.</summary>
    public int ForgetAfterMinutes { get; set; } = 15;

    /// <summary>How many names are remembered. When there are more, the oldest are forgotten.</summary>
    public int MaxTrackedNames { get; set; } = 20_000;

    /// <summary>Password checks at the same time, for new and for known browsers each. 0 = one for each processor.</summary>
    public int ConcurrentPasswordChecks { get; set; }

    public int QueuedPasswordChecks { get; set; } = 100;

    /// <summary>Password reset emails for one account. A short wait between two of them also applies.</summary>
    public int ResetEmailsPerHour { get; set; } = 5;

    public int ResetEmailWaitSeconds { get; set; } = 60;

    /// <summary>Password reset emails for all accounts together.</summary>
    public int ResetEmailsPerHourInTotal { get; set; } = 300;

    /// <summary>New organizations from anonymous sign-up, for everyone together.</summary>
    public int SignupsPerHour { get; set; } = 60;
}

/// <summary>
/// Limits guessing and flooding at sign-in, password reset and sign-up. It never uses network
/// addresses: behind the proxies every visitor has the same one. It treats unknown names exactly
/// like known ones, and it keeps a limited amount in memory, which a restart clears. With several
/// backends, each one counts for itself.
///
/// A pause is short, and attempts during it are not counted and never make it longer. A browser
/// that has signed in with the name before has its own counter (<see cref="KnownBrowser"/>), so wrong
/// passwords from elsewhere do not stop it, and a password reset link makes a new browser known as
/// well. A browser that is not known has to wait while wrong passwords keep arriving for its name:
/// the reset link is its way in. A name that several accounts share has no known browsers at all.
/// Limits for each network address belong at the proxy.
/// </summary>
public sealed class AuthThrottle : IDisposable
{
    private sealed class Counter
    {
        public int Count;
        public int Pauses;
        public DateTimeOffset PausedUntil;
        public DateTimeOffset LastUsed;
    }

    private readonly AuthThrottleOptions _options;
    private readonly TimeProvider _clock;
    private readonly Dictionary<string, Counter> _names = [];
    private readonly Dictionary<Guid, Counter> _resetEmails = [];
    private readonly Counter _allResetEmails = new();
    private readonly Counter _signups = new();
    private readonly ConcurrencyLimiter _newBrowsers;
    private readonly ConcurrencyLimiter _knownBrowsers;

    public AuthThrottle(IOptions<AuthThrottleOptions> options, TimeProvider? clock = null)
    {
        _options = options.Value;
        _clock = clock ?? TimeProvider.System;
        _newBrowsers = NewLimiter();
        _knownBrowsers = NewLimiter();
    }

    private ConcurrencyLimiter NewLimiter() => new(new ConcurrencyLimiterOptions
    {
        PermitLimit = _options.ConcurrentPasswordChecks > 0
            ? _options.ConcurrentPasswordChecks
            : Math.Max(2, Environment.ProcessorCount),
        QueueLimit = Math.Max(0, _options.QueuedPasswordChecks),
        QueueProcessingOrder = QueueProcessingOrder.OldestFirst
    });

    /// <summary>How many names are remembered now.</summary>
    public int TrackedNames
    {
        get { lock (_names) return _names.Count; }
    }

    /// <summary>
    /// Waits for a turn to check a password. This protects the processor, and it passes as soon as a
    /// flood stops. Known browsers have turns of their own, so a flood does not hold them up. Check
    /// <see cref="RateLimitLease.IsAcquired"/>, and dispose the result after the check.
    /// </summary>
    public ValueTask<RateLimitLease> WaitForTurnAsync(bool knownBrowser, CancellationToken ct) =>
        (knownBrowser ? _knownBrowsers : _newBrowsers).AcquireAsync(1, ct);

    /// <summary>How long this name (or this browser, for this name) must wait, or null. It counts nothing.</summary>
    public TimeSpan? PauseFor(string name, string? browser)
    {
        lock (_names)
        {
            var own = PauseOf(Key(name, browser));
            var all = browser is null ? null : PauseOf(AllKnownKey(name));
            return own > all || all is null ? own : all;
        }
    }

    private TimeSpan? PauseOf(string key) =>
        _names.TryGetValue(key, out var counter) ? Remaining(counter.PausedUntil) : null;

    /// <summary>
    /// Counts an attempt before its password is checked, so many attempts at the same time are
    /// limited as well. Returns how long to wait when the password must not be checked now.
    /// <see cref="Succeeded"/> or <see cref="TakeBack"/> takes the count back. A known browser is
    /// counted twice: for itself, and with every other known browser of the name, so collecting
    /// many of them allows no more attempts.
    /// </summary>
    public TimeSpan? Begin(string name, string? browser)
    {
        var now = _clock.GetUtcNow();
        var forgetAfter = TimeSpan.FromMinutes(Math.Max(1, _options.ForgetAfterMinutes));

        lock (_names)
        {
            var counter = Find(_names, Key(name, browser), now, forgetAfter);
            if (Remaining(counter.PausedUntil) is { } wait) return wait;

            if (browser is not null)
            {
                var all = Find(_names, AllKnownKey(name), now, forgetAfter);
                if (Remaining(all.PausedUntil) is { } waitForAll) return waitForAll;
                Count(all, AllowedForAllKnown, now);
            }

            Count(counter, Allowed(browser), now);
            return null;
        }
    }

    private int Allowed(string? browser) =>
        Math.Max(1, browser is null ? _options.FailuresBeforePause : _options.KnownBrowserFailuresBeforePause);

    private int AllowedForAllKnown =>
        Math.Max(Allowed("known"), _options.KnownBrowserFailuresInTotal);

    private void Count(Counter counter, int allowed, DateTimeOffset now)
    {
        counter.LastUsed = now;
        if (++counter.Count < allowed) return;

        // This attempt is still checked. The next ones wait, and then start again from zero.
        counter.Count = 0;
        var seconds = Math.Min(
            Math.Max(1, _options.MaxPauseSeconds),
            Math.Max(1, _options.FirstPauseSeconds) * (1L << Math.Min(counter.Pauses, 10)));
        counter.Pauses++;
        counter.PausedUntil = now.AddSeconds(seconds);
    }

    /// <summary>The right password from a browser that is now known for the name: its own count starts again.</summary>
    public void Succeeded(string name, string? browser)
    {
        lock (_names)
        {
            _names.Remove(Key(name, browser));
            if (browser is not null) Uncount(AllKnownKey(name), AllowedForAllKnown);
        }
    }

    /// <summary>
    /// The right password for a name that several accounts share. Only this attempt is taken back:
    /// the wrong passwords that were entered for the name stay counted, so one of the accounts
    /// cannot be used to go on guessing the password of another.
    /// </summary>
    public void TakeBack(string name, string? browser)
    {
        lock (_names)
        {
            Uncount(Key(name, browser), Allowed(browser));
            if (browser is not null) Uncount(AllKnownKey(name), AllowedForAllKnown);
        }
    }

    /// <summary>
    /// Takes one counted attempt back. Nothing is counted during a pause, so when a pause is running
    /// and the count is empty, the attempt was one of those that began the pause: without it the
    /// pause would not have begun, and the others stay counted.
    /// </summary>
    private void Uncount(string key, int allowed)
    {
        if (!_names.TryGetValue(key, out var counter)) return;

        if (counter.Count > 0)
        {
            counter.Count--;
        }
        else if (Remaining(counter.PausedUntil) is not null)
        {
            counter.Count = allowed - 1;
            counter.Pauses = Math.Max(0, counter.Pauses - 1);
            counter.PausedUntil = default;
        }
    }

    /// <summary>
    /// Whether a reset email may be sent to this account now. A refused request changes nothing, so
    /// the last link still works, and the account's owner has received the emails before it.
    /// </summary>
    public bool TryCountResetEmail(Guid userId)
    {
        var now = _clock.GetUtcNow();
        lock (_resetEmails)
        {
            var account = Find(_resetEmails, userId, now, TimeSpan.FromHours(1));
            if (account.PausedUntil > now || IsFull(account, _options.ResetEmailsPerHour, now) ||
                IsFull(_allResetEmails, _options.ResetEmailsPerHourInTotal, now))
                return false;

            Use(account, now);
            Use(_allResetEmails, now);
            account.PausedUntil = now.AddSeconds(Math.Max(0, _options.ResetEmailWaitSeconds));
            return true;
        }
    }

    /// <summary>Counted before the organization is created, so requests at the same time cannot pass together.</summary>
    public bool TryCountSignup()
    {
        var now = _clock.GetUtcNow();
        lock (_signups)
        {
            if (IsFull(_signups, _options.SignupsPerHour, now)) return false;
            Use(_signups, now);
            return true;
        }
    }

    /// <summary>A sign-up that created nothing does not count, so refused requests cannot use the limit up.</summary>
    public void GiveBackSignup()
    {
        lock (_signups)
        {
            if (_signups.Count > 0) _signups.Count--;
        }
    }

    public void Dispose()
    {
        _newBrowsers.Dispose();
        _knownBrowsers.Dispose();
    }

    // ── counters ────────────────────────────────────────────────────────────

    /// <summary>
    /// Whether the hourly limit is used up. It refills evenly, so it always allows something again
    /// after a short time.
    /// </summary>
    private static bool IsFull(Counter counter, int perHour, DateTimeOffset now)
    {
        if (perHour <= 0) return true;

        var interval = TimeSpan.FromHours(1) / perHour;
        var refilled = (int)Math.Min(counter.Count, (now - counter.LastUsed) / interval);
        if (refilled > 0)
        {
            counter.Count -= refilled;
            counter.LastUsed += interval * refilled;
        }

        return counter.Count >= perHour;
    }

    private static void Use(Counter counter, DateTimeOffset now)
    {
        if (counter.Count == 0) counter.LastUsed = now;
        counter.Count++;
    }

    private Counter Find<TKey>(Dictionary<TKey, Counter> counters, TKey key, DateTimeOffset now, TimeSpan forgetAfter)
        where TKey : notnull
    {
        if (counters.TryGetValue(key, out var found))
        {
            if (now - found.LastUsed < forgetAfter || found.PausedUntil > now) return found;
            counters.Remove(key);
        }

        var limit = Math.Max(100, _options.MaxTrackedNames);
        if (counters.Count >= limit)
        {
            foreach (var old in counters.Where(c => now - c.Value.LastUsed >= forgetAfter).Select(c => c.Key).ToList())
                counters.Remove(old);

            // Still full: forget the tenth that was used longest ago, so this is not needed again soon.
            if (counters.Count >= limit)
                foreach (var old in counters.OrderBy(c => c.Value.LastUsed).Take(limit / 10).Select(c => c.Key).ToList())
                    counters.Remove(old);
        }

        return counters[key] = new Counter { LastUsed = now };
    }

    private TimeSpan? Remaining(DateTimeOffset until)
    {
        var left = until - _clock.GetUtcNow();
        return left > TimeSpan.Zero ? left : null;
    }

    /// <summary>The browser's id comes from a checked cookie, and a name is never longer than a user name can be.</summary>
    private static string Key(string name, string? browser) => browser is null ? "name:" + name : $"browser:{browser}:{name}";

    private static string AllKnownKey(string name) => "known:" + name;
}
