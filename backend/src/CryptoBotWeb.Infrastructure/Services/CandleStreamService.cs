using System.Collections.Concurrent;
using Bybit.Net.Clients;
using Bybit.Net.Enums;
using Bybit.Net.Objects.Models.V5;
using CryptoExchange.Net.Objects;
using CryptoExchange.Net.Objects.Options;
using CryptoExchange.Net.Objects.Sockets;
using CryptoBotWeb.Core.DTOs;
using CryptoBotWeb.Core.Entities;
using CryptoBotWeb.Core.Helpers;
using CryptoBotWeb.Core.Interfaces;
using Microsoft.Extensions.Logging;
using ExchangeType = CryptoBotWeb.Core.Enums.ExchangeType;

namespace CryptoBotWeb.Infrastructure.Services;

/// <summary>
/// Singleton candle store: one history per (exchange, symbol, timeframe), seeded over REST once,
/// then kept current by the kline websocket. See <see cref="ICandleStreamService"/> for why.
///
/// Correctness rule: a candle is handed out as CLOSED only once it is confirmed — by the stream's
/// confirm flag, or by REST a few seconds after its close. In the seconds right after a close,
/// before the confirm arrives, the store answers as if the bar had not closed yet (and without a
/// forming bar), so a bot simply waits a tick instead of acting on a half-final candle. If the
/// confirm hasn't come within <see cref="ConfirmGrace"/>, one short REST call patches it in.
/// Anything the store can't vouch for falls back to the caller's REST GetKlinesAsync — one call per
/// key, shared by the bots asking in the same few seconds and kept as the store's seed.
///
/// Bybit only for now; other exchanges (and 1w, whose bars don't align to the epoch) go to REST.
/// </summary>
public sealed class CandleStreamService : ICandleStreamService, IDisposable
{
    private const int IdleDropMinutes = 5;
    private const int MaxRestLimit = 1000;       // Bybit linear kline cap per request
    private const int MinStoreCapacity = 1000;

    // A Bybit kline topic pushes about every second while trading; a silent stream is a dead one.
    private static readonly TimeSpan MaxSilence = TimeSpan.FromSeconds(30);
    // How long after a close we wait for the stream's confirm before patching it over REST.
    private static readonly TimeSpan ConfirmGrace = TimeSpan.FromSeconds(10);
    // REST data for a bar this long past its close is treated as final.
    private static readonly TimeSpan RestFinalAfter = TimeSpan.FromSeconds(3);
    // Don't hammer REST for one key: at most one seed/patch per this interval, else plain fallback.
    private static readonly TimeSpan RestRetryInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan SubscribeBackoff = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StatsInterval = TimeSpan.FromMinutes(10);

    // While the stream can't vouch for a key (handshake still running after a restart, silence,
    // reconnect), one REST answer per key serves every bot asking within this long, as long as no
    // bar has closed since — and it seeds the store, so the stream needs no full-depth seed of its
    // own when it comes up. After the 2026-12-20 restart every bot's first tick finished in the
    // same second (the whole worker crawled for ~15 s on the CPU-saturated VPS) and the seeds
    // landed on top of it: Bybit "Too many visits".
    private static readonly TimeSpan SharedFallbackMaxAge = TimeSpan.FromSeconds(3);
    // BybitFuturesExchangeService caches GetKlinesAsync answers for up to 4 s, so a REST answer can
    // be that much older than the call: bars count as final only from that earlier moment.
    private static readonly TimeSpan UpstreamCacheMaxAge = TimeSpan.FromSeconds(4);
    // REST calls this service makes at once across all keys: a mass release is spread out instead
    // of hitting the IP limit in one go. Never binds in steady state (a few calls per minute).
    private const int MaxConcurrentRest = 4;

    private readonly IExchangeServiceFactory _factory;
    private readonly IEncryptionService _encryption;
    private readonly ILogger<CandleStreamService> _logger;
    private readonly ConcurrentDictionary<string, Entry> _entries = new();
    // One socket client per egress proxy; subscriptions are multiplexed on its connections.
    private readonly ConcurrentDictionary<string, BybitSocketClient> _bybitClients = new();
    private readonly Timer _janitor;
    private readonly SemaphoreSlim _restSlots = new(MaxConcurrentRest, MaxConcurrentRest);
    private volatile bool _disposed;

    private long _servedFromStream, _servedPending, _restFallbacks, _restRefreshes, _sharedFallbacks;

    public CandleStreamService(IExchangeServiceFactory factory, IEncryptionService encryption,
        ILogger<CandleStreamService> logger)
    {
        _factory = factory;
        _encryption = encryption;
        _logger = logger;
        _janitor = new Timer(_ => Housekeeping(), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    public async Task<List<CandleDto>> GetKlinesAsync(ExchangeAccount? account, IFuturesExchangeService exchange,
        string symbol, string timeframe, int limit, CancellationToken ct = default)
    {
        if (_disposed || account == null || account.ExchangeType != ExchangeType.Bybit
            || string.IsNullOrWhiteSpace(symbol) || limit <= 0
            || TryMapInterval(timeframe) is not { } interval)
            return await exchange.GetKlinesAsync(symbol, timeframe, limit);

        var span = GetTimeframeSpan(timeframe)!.Value;
        var key = $"{account.ExchangeType}|{symbol.Trim().ToUpperInvariant()}|{timeframe.ToLowerInvariant()}";
        var entry = _entries.GetOrAdd(key, _ => new Entry(symbol, span));
        entry.LastRequestedUtc = DateTime.UtcNow;

        EnsureSubscribed(entry, account, interval, key);

        // Fast path: the stream can vouch for the data.
        var result = TryServe(entry, limit, out var need);
        if (result != null) return Count(result, need);

        // Stream is up but missing something (seed, gap, reconnect, overdue confirm):
        // one REST call shared by every bot asking for this key, then serve from the store.
        if (need is Need.Seed or Need.Patch && entry.Subscribed)
        {
            if (await RefreshOverRestAsync(entry, exchange, limit, need, key, ct))
            {
                result = TryServe(entry, limit, out need);
                if (result != null) return Count(result, need);
            }
        }

        return await FallbackOverRestAsync(entry, exchange, limit, ct);
    }

    private List<CandleDto> Count(List<CandleDto> result, Need need)
    {
        Interlocked.Increment(ref need == Need.Pending ? ref _servedPending : ref _servedFromStream);
        return result;
    }

    // ────────────────────────── Serving ──────────────────────────

    private enum Need { None, Pending, Seed, Patch, StreamDown }

    /// <summary>
    /// Returns the last <paramref name="limit"/> bars (confirmed closed + forming) when the store
    /// is trustworthy, else null with the reason in <paramref name="need"/>.
    /// </summary>
    private List<CandleDto>? TryServe(Entry entry, int limit, out Need need)
    {
        var now = DateTime.UtcNow;
        if (!entry.Subscribed || !entry.Connected || entry.NeedsResync
            || now - entry.LastMessageUtc > MaxSilence)
        {
            // A reconnect means updates may have been missed → patch over REST before trusting it.
            need = entry.Subscribed && entry.Connected && entry.NeedsResync ? Need.Patch : Need.StreamDown;
            return null;
        }

        var span = entry.Span;
        var currentStart = FloorToSpan(now, span);
        var lastEndedStart = currentStart - span;

        lock (entry.Lock)
        {
            var bars = entry.Bars;
            if (bars.Count == 0) { need = Need.Seed; return null; }

            bars.TryGetValue(lastEndedStart, out var lastEnded);
            DateTime closedUpTo; // OpenTime of the newest bar we may hand out as closed
            var pending = false;
            if (lastEnded is { Confirmed: true })
                closedUpTo = lastEndedStart;
            else if (now - currentStart < ConfirmGrace)
            {
                closedUpTo = lastEndedStart - span;
                pending = true;
            }
            else { need = Need.Patch; return null; }

            // Walk back from closedUpTo collecting contiguous confirmed bars.
            var wantClosed = pending ? limit : limit - 1; // forming bar fills the last slot
            var closed = new List<Bar>(Math.Min(wantClosed, bars.Count));
            for (var t = closedUpTo; closed.Count < wantClosed; t -= span)
            {
                if (!bars.TryGetValue(t, out var b) || !b.Confirmed) break;
                closed.Add(b);
            }

            if (closed.Count < wantClosed)
            {
                // Short because the history genuinely ends there (young symbol / exchange cap)?
                var oldest = closed.Count > 0 ? closed[^1].OpenTime : closedUpTo + span;
                var historyEnds = entry.SeedLimitTried >= limit && bars.Keys[0] >= oldest;
                if (!historyEnds)
                {
                    // Hole inside the store → patch; store simply too short → reseed deeper.
                    need = bars.Keys[0] < oldest - span ? Need.Patch : Need.Seed;
                    return null;
                }
            }

            closed.Reverse();
            var list = new List<CandleDto>(closed.Count + 1);
            foreach (var b in closed) list.Add(b.ToDto(span));

            if (!pending && bars.TryGetValue(currentStart, out var forming))
                list.Add(forming.ToDto(span));

            if (list.Count > limit) list.RemoveRange(0, list.Count - limit);
            need = pending ? Need.Pending : Need.None;
            return list;
        }
    }

    // ────────────────────────── REST seed / patch ──────────────────────────

    private async Task<bool> RefreshOverRestAsync(Entry entry, IFuturesExchangeService exchange, int limit,
        Need need, string key, CancellationToken ct)
    {
        // Callers for the same key queue here: the first does the REST call, the rest then find
        // the store ready. Bounded wait — the trading loop must not stall on one slow request.
        if (!await entry.Gate.WaitAsync(TimeSpan.FromSeconds(15), ct)) return false;
        try
        {
            if (TryServe(entry, limit, out var again) != null) return true;
            if (again is not (Need.Seed or Need.Patch)) return false;
            need = again;

            var now = DateTime.UtcNow;
            if (now - entry.LastRestRefreshUtc < RestRetryInterval) return false;
            entry.LastRestRefreshUtc = now;

            int fetch;
            var isSeed = false;
            var seedDepth = Math.Max(limit, entry.SeedLimitTried);
            lock (entry.Lock)
            {
                var currentStart = FloorToSpan(now, entry.Span);
                // Patch: everything since the newest confirmed bar, plus margin. Seed: the full depth.
                var newestConfirmed = entry.Bars.Values.LastOrDefault(b => b.Confirmed)?.OpenTime;
                var patchCount = newestConfirmed.HasValue
                    ? (int)((currentStart - newestConfirmed.Value).Ticks / entry.Span.Ticks) + 3
                    : int.MaxValue;
                if (need == Need.Patch && patchCount < limit && !HasHole(entry, limit))
                    fetch = patchCount;
                else
                {
                    fetch = seedDepth;
                    isSeed = true;
                }
            }
            fetch = Math.Min(fetch, MaxRestLimit);

            // Clear the reconnect flag BEFORE the call: updates arriving meanwhile are newer than
            // the REST snapshot and must win, which they do since they're applied after it.
            entry.NeedsResync = false;
            var candles = await RestAsync(exchange, entry.Symbol, TimeframeOf(entry.Span), fetch, ct);
            Interlocked.Increment(ref _restRefreshes);

            var finalBefore = now - UpstreamCacheMaxAge - RestFinalAfter;
            lock (entry.Lock)
            {
                foreach (var c in candles)
                    entry.Upsert(c.OpenTime, c.Open, c.High, c.Low, c.Close, c.Volume,
                        confirmed: c.CloseTime <= finalBefore, fromRest: true);
                // Remember the depth asked for (not the capped fetch): if the exchange can't give
                // more, that's the end of history and we must not reseed on every tick.
                if (isSeed) entry.SeedLimitTried = seedDepth;
                entry.Trim(Math.Max(MinStoreCapacity, entry.SeedLimitTried) + 10);
            }
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Same outcome as the old direct REST call failing: this tick errors out. Don't follow
            // it with a second REST call — it would hit the same limit.
            entry.NeedsResync = true;
            _logger.LogWarning("Candle stream {Key}: REST refresh failed — {Error}", key, ex.Message);
            throw;
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>
    /// The stream can't vouch for the data, so the answer comes from REST — but one call per key,
    /// deep enough for every bot on it, shared for <see cref="SharedFallbackMaxAge"/> and fed into
    /// the store as its seed.
    /// </summary>
    private async Task<List<CandleDto>> FallbackOverRestAsync(Entry entry, IFuturesExchangeService exchange,
        int limit, CancellationToken ct)
    {
        var timeframe = TimeframeOf(entry.Span);
        if (TryShareSnapshot(entry, limit) is { } shared) return shared;

        if (!await entry.Gate.WaitAsync(TimeSpan.FromSeconds(15), ct))
        {
            // The call for this key is stuck: don't queue behind it, ask on our own like before.
            Interlocked.Increment(ref _restFallbacks);
            return await RestAsync(exchange, entry.Symbol, timeframe, limit, ct);
        }
        try
        {
            if (TryShareSnapshot(entry, limit) is { } again) return again;

            // The store's seed depth covers every bot on the key; past the REST cap only if this
            // caller itself asked for more (the same request it made before).
            var depth = Math.Max(limit, Math.Min(entry.SeedLimitTried, MaxRestLimit));
            var started = DateTime.UtcNow;
            List<CandleDto> candles;
            try
            {
                Interlocked.Increment(ref _restFallbacks);
                candles = await RestAsync(exchange, entry.Symbol, timeframe, depth, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The bots right behind would hit the same wall: they get this error, not a call each.
                entry.Snapshot = new RestSnapshot(started, depth, null, ex.Message);
                throw;
            }

            var finalBefore = started - UpstreamCacheMaxAge - RestFinalAfter;
            lock (entry.Lock)
            {
                foreach (var c in candles)
                    entry.Upsert(c.OpenTime, c.Open, c.High, c.Low, c.Close, c.Volume,
                        confirmed: c.CloseTime <= finalBefore, fromRest: true);
                entry.SeedLimitTried = Math.Max(entry.SeedLimitTried, depth);
                entry.Trim(Math.Max(MinStoreCapacity, entry.SeedLimitTried) + 10);
            }
            entry.Snapshot = new RestSnapshot(started, depth, candles, null);
            return Tail(candles, limit);
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    /// <summary>The key's last REST answer if it is recent, from the current bar period and deep
    /// enough; rethrows its error the same way. Null → make a call.</summary>
    private List<CandleDto>? TryShareSnapshot(Entry entry, int limit)
    {
        var s = entry.Snapshot;
        var now = DateTime.UtcNow;
        if (s == null || s.Depth < limit || now - s.StartedUtc > SharedFallbackMaxAge
            || FloorToSpan(now, entry.Span) != FloorToSpan(s.StartedUtc, entry.Span))
            return null;
        if (s.Error != null) throw new Exception(s.Error);
        Interlocked.Increment(ref _sharedFallbacks);
        return Tail(s.Candles!, limit);
    }

    private static List<CandleDto> Tail(List<CandleDto> candles, int limit)
        => candles.Count <= limit ? new List<CandleDto>(candles) : candles.GetRange(candles.Count - limit, limit);

    private async Task<List<CandleDto>> RestAsync(IFuturesExchangeService exchange, string symbol,
        string timeframe, int limit, CancellationToken ct)
    {
        await _restSlots.WaitAsync(ct);
        try { return await exchange.GetKlinesAsync(symbol, timeframe, limit); }
        finally { _restSlots.Release(); }
    }

    /// <summary>True if the newest <paramref name="limit"/> periods contain a missing/unconfirmed bar
    /// below the newest confirmed one (a hole a short patch from the top wouldn't reach).</summary>
    private static bool HasHole(Entry entry, int limit)
    {
        var confirmed = entry.Bars.Values.Where(b => b.Confirmed).Select(b => b.OpenTime).ToList();
        if (confirmed.Count < 2) return false;
        var newest = confirmed[^1];
        var stop = newest - entry.Span * (limit + 1);
        for (var t = newest - entry.Span; t > stop && t >= entry.Bars.Keys[0]; t -= entry.Span)
            if (!entry.Bars.TryGetValue(t, out var b) || !b.Confirmed) return true;
        return false;
    }

    // ────────────────────────── Websocket ──────────────────────────

    private void EnsureSubscribed(Entry entry, ExchangeAccount account, KlineInterval interval, string key)
    {
        if (entry.Subscribed || DateTime.UtcNow < entry.NextAttemptUtc) return;
        if (Interlocked.CompareExchange(ref entry.Subscribing, 1, 0) != 0) return;

        // Fire and forget: the trading loop never waits on a handshake; it uses REST meanwhile.
        _ = Task.Run(async () =>
        {
            try
            {
                if (entry.Subscribed || _disposed) return;
                var proxy = ProxyApiFactory.Build(_factory.SelectProxyFor(account), _encryption);
                var clientKey = proxy == null ? "direct" : $"{proxy.Host}:{proxy.Port}";
                var client = _bybitClients.GetOrAdd(clientKey, _ => new BybitSocketClient(o => Configure(o, proxy)));

                var result = await client.V5LinearApi.SubscribeToKlineUpdatesAsync(
                    SymbolHelper.ToExchangeSymbol(entry.Symbol, ExchangeType.Bybit), interval,
                    update => OnKline(entry, update.Data));

                if (!result.Success)
                {
                    entry.NextAttemptUtc = DateTime.UtcNow + SubscribeBackoff;
                    _logger.LogWarning("Candle stream {Key}: subscribe failed — {Error}", key, result.Error?.Message);
                    return;
                }

                var sub = result.Data;
                sub.ConnectionLost += () =>
                {
                    entry.Connected = false;
                    _logger.LogWarning("Candle stream {Key}: connection lost", key);
                };
                sub.ConnectionRestored += downtime =>
                {
                    entry.NeedsResync = true; // updates were missed while down
                    entry.Connected = true;
                    _logger.LogInformation("Candle stream {Key}: reconnected after {Seconds:F0}s", key, downtime.TotalSeconds);
                };
                sub.ResubscribingFailed += error =>
                {
                    entry.Connected = false;
                    _logger.LogWarning("Candle stream {Key}: resubscribe failed — {Error}", key, error);
                };
                sub.ActivityPaused += () => entry.Connected = false;
                sub.ActivityUnpaused += () => { entry.NeedsResync = true; entry.Connected = true; };

                entry.Subscription = sub;
                entry.Connected = true;
                entry.Subscribed = true;
                _logger.LogInformation("Candle stream {Key}: subscribed{Proxy}", key, proxy == null ? "" : " (via proxy)");
            }
            catch (Exception ex)
            {
                entry.NextAttemptUtc = DateTime.UtcNow + SubscribeBackoff;
                _logger.LogWarning(ex, "Candle stream {Key}: subscribe threw", key);
            }
            finally
            {
                Interlocked.Exchange(ref entry.Subscribing, 0);
            }
        });
    }

    private static void OnKline(Entry entry, BybitKlineUpdate[]? updates)
    {
        entry.LastMessageUtc = DateTime.UtcNow;
        if (updates == null) return;
        lock (entry.Lock)
        {
            foreach (var k in updates)
            {
                var open = DateTime.SpecifyKind(k.StartTime, DateTimeKind.Utc);
                entry.Upsert(open, k.OpenPrice, k.HighPrice, k.LowPrice, k.ClosePrice, k.Volume,
                    confirmed: k.Confirm, fromRest: false);
            }
            entry.Trim(Math.Max(MinStoreCapacity, entry.SeedLimitTried) + 10);
        }
    }

    private static void Configure(SocketExchangeOptions options, ApiProxy? proxy)
    {
        if (proxy != null) options.Proxy = proxy;
        options.SocketNoDataTimeout = MaxSilence;
        options.ReconnectInterval = TimeSpan.FromSeconds(5);
    }

    // ────────────────────────── Lifecycle ──────────────────────────

    private void Housekeeping()
    {
        if (_disposed) return;
        var cutoff = DateTime.UtcNow.AddMinutes(-IdleDropMinutes);
        foreach (var (key, entry) in _entries.ToArray())
        {
            if (entry.LastRequestedUtc > cutoff) continue;
            if (!_entries.TryRemove(key, out _)) continue;
            _logger.LogInformation("Candle stream {Key}: idle, closing", key);
            Close(entry);
        }

        if (DateTime.UtcNow - _lastStatsUtc >= StatsInterval)
        {
            _lastStatsUtc = DateTime.UtcNow;
            _logger.LogInformation(
                "Candle streams: {Active} active ({Healthy} healthy); since start served {Stream} from stream, " +
                "{Pending} pending-confirm, {Refresh} REST refreshes, {Fallback} REST fallbacks " +
                "(+{Shared} answered from a shared fallback)",
                _entries.Count, _entries.Values.Count(e => e.Subscribed && e.Connected),
                Interlocked.Read(ref _servedFromStream), Interlocked.Read(ref _servedPending),
                Interlocked.Read(ref _restRefreshes), Interlocked.Read(ref _restFallbacks),
                Interlocked.Read(ref _sharedFallbacks));
        }
    }
    private DateTime _lastStatsUtc = DateTime.UtcNow;

    private void Close(Entry entry)
    {
        var sub = entry.Subscription;
        entry.Subscription = null;
        entry.Subscribed = false;
        entry.Connected = false;
        if (sub != null)
            _ = Task.Run(async () =>
            {
                try { await sub.CloseAsync(); }
                catch (Exception ex) { _logger.LogDebug(ex, "Candle stream: close failed"); }
            });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _janitor.Dispose();
        _entries.Clear();
        foreach (var (_, client) in _bybitClients.ToArray())
        {
            try { client.Dispose(); } catch { /* shutting down */ }
        }
        _bybitClients.Clear();
    }

    // ────────────────────────── Helpers ──────────────────────────

    private static DateTime FloorToSpan(DateTime utc, TimeSpan span)
        => new(utc.Ticks - utc.Ticks % span.Ticks, DateTimeKind.Utc);

    private static KlineInterval? TryMapInterval(string timeframe) => timeframe.ToLowerInvariant() switch
    {
        "1m" => KlineInterval.OneMinute,
        "3m" => KlineInterval.ThreeMinutes,
        "5m" => KlineInterval.FiveMinutes,
        "15m" => KlineInterval.FifteenMinutes,
        "30m" => KlineInterval.ThirtyMinutes,
        "1h" => KlineInterval.OneHour,
        "2h" => KlineInterval.TwoHours,
        "4h" => KlineInterval.FourHours,
        "6h" => KlineInterval.SixHours,
        "12h" => KlineInterval.TwelveHours,
        "1d" => KlineInterval.OneDay,
        _ => null // 1w bars start on Monday, not on an epoch multiple — leave to REST
    };

    private static TimeSpan? GetTimeframeSpan(string timeframe) => timeframe.ToLowerInvariant() switch
    {
        "1m" => TimeSpan.FromMinutes(1),
        "3m" => TimeSpan.FromMinutes(3),
        "5m" => TimeSpan.FromMinutes(5),
        "15m" => TimeSpan.FromMinutes(15),
        "30m" => TimeSpan.FromMinutes(30),
        "1h" => TimeSpan.FromHours(1),
        "2h" => TimeSpan.FromHours(2),
        "4h" => TimeSpan.FromHours(4),
        "6h" => TimeSpan.FromHours(6),
        "12h" => TimeSpan.FromHours(12),
        "1d" => TimeSpan.FromDays(1),
        _ => null
    };

    private static string TimeframeOf(TimeSpan span) => span.TotalMinutes switch
    {
        1 => "1m", 3 => "3m", 5 => "5m", 15 => "15m", 30 => "30m",
        60 => "1h", 120 => "2h", 240 => "4h", 360 => "6h", 720 => "12h",
        _ => "1d"
    };

    private sealed class Bar
    {
        public DateTime OpenTime;
        public decimal Open, High, Low, Close, Volume;
        public bool Confirmed;

        public CandleDto ToDto(TimeSpan span) => new()
        {
            OpenTime = OpenTime,
            CloseTime = OpenTime + span, // same convention as BybitFuturesExchangeService
            Open = Open, High = High, Low = Low, Close = Close, Volume = Volume
        };
    }

    private sealed record RestSnapshot(DateTime StartedUtc, int Depth, List<CandleDto>? Candles, string? Error);

    private sealed class Entry
    {
        public readonly string Symbol;
        public readonly TimeSpan Span;
        public readonly object Lock = new();
        public readonly SemaphoreSlim Gate = new(1, 1);
        public readonly SortedList<DateTime, Bar> Bars = new();

        public UpdateSubscription? Subscription;
        public volatile RestSnapshot? Snapshot; // last fallback answer, shared briefly
        public volatile bool Subscribed;
        public volatile bool Connected;
        public volatile bool NeedsResync;
        public int Subscribing;
        public int SeedLimitTried;

        private long _lastRequestedTicks = DateTime.UtcNow.Ticks;
        private long _lastMessageTicks;
        private long _nextAttemptTicks;
        private long _lastRestRefreshTicks;

        public Entry(string symbol, TimeSpan span) { Symbol = symbol; Span = span; }

        public DateTime LastRequestedUtc { get => Read(ref _lastRequestedTicks); set => Write(ref _lastRequestedTicks, value); }
        public DateTime LastMessageUtc { get => Read(ref _lastMessageTicks); set => Write(ref _lastMessageTicks, value); }
        public DateTime NextAttemptUtc { get => Read(ref _nextAttemptTicks); set => Write(ref _nextAttemptTicks, value); }
        public DateTime LastRestRefreshUtc { get => Read(ref _lastRestRefreshTicks); set => Write(ref _lastRestRefreshTicks, value); }

        private static DateTime Read(ref long ticks) => new(Volatile.Read(ref ticks), DateTimeKind.Utc);
        private static void Write(ref long ticks, DateTime v) => Volatile.Write(ref ticks, v.Ticks);

        /// <summary>Caller holds <see cref="Lock"/>.</summary>
        public void Upsert(DateTime openTime, decimal open, decimal high, decimal low, decimal close,
            decimal volume, bool confirmed, bool fromRest)
        {
            if (!Bars.TryGetValue(openTime, out var bar))
            {
                Bars[openTime] = new Bar
                {
                    OpenTime = openTime, Open = open, High = high, Low = low, Close = close,
                    Volume = volume, Confirmed = confirmed
                };
                return;
            }

            if (bar.Confirmed && !confirmed) return; // a final bar never goes back to "forming"

            if (fromRest && !confirmed)
            {
                // REST snapshot of a forming bar vs live stream data: keep the widest range so a
                // slightly older snapshot can't erase a high/low the stream already saw.
                bar.High = Math.Max(bar.High, high);
                bar.Low = Math.Min(bar.Low, low);
                bar.Close = close;
                bar.Volume = Math.Max(bar.Volume, volume);
                return;
            }

            bar.Open = open; bar.High = high; bar.Low = low; bar.Close = close; bar.Volume = volume;
            bar.Confirmed = confirmed || bar.Confirmed;
        }

        /// <summary>Caller holds <see cref="Lock"/>.</summary>
        public void Trim(int capacity)
        {
            while (Bars.Count > capacity) Bars.RemoveAt(0);
        }
    }
}
