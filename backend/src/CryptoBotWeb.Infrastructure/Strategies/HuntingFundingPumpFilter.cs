using CryptoBotWeb.Core.DTOs;
using CryptoBotWeb.Core.Interfaces;

namespace CryptoBotWeb.Infrastructure.Strategies;

/// <summary>
/// Optional HuntingFunding "pump filter" (config <see cref="HuntingFundingConfig.PumpFilterPercent"/>).
///
/// Why: in a year of Bybit tick data (2026-12 research) the losses that wipe out dozens of take-profits
/// come from settlements where the whole ladder fills and price keeps going — and the strongest
/// predictor of those was a big run-up BEFORE a negative funding (shorts pile into a pump and pay for
/// it; after the settlement the pump unwinds instead of bouncing). Skipping settlements where price
/// already moved ≥ X% in the trade's direction over 24h roughly halved the number of large losses,
/// stable across thresholds 20–60% and both halves of the year. Inside the default 1–2% funding range
/// it is a tail-risk cut, not a profit booster.
///
/// Rule (same formula the research used): change = price / price24hAgo − 1 (in %); the move counted
/// against the threshold is +change for a Long (negative funding: price rose) and −change for a Short
/// (positive funding: price fell). Shared by the live handler, the ticker rotation and the simulator.
/// </summary>
public static class HuntingFundingPumpFilter
{
    public static readonly TimeSpan Lookback = TimeSpan.FromHours(24);

    // 1h candles: the current (open) bar + 25 closed ones always cover now − 24h.
    private const int HourlyCandles = 26;

    /// <summary>Move in the trade's direction, %: Long → +change, Short → −change.</summary>
    public static decimal DirectionalMovePercent(string direction, decimal changePercent) =>
        direction == "Short" ? -changePercent : changePercent;

    /// <summary>True when the filter is on (threshold &gt; 0) and the 24h move reached it.</summary>
    public static bool Blocks(decimal thresholdPercent, string direction, decimal changePercent) =>
        thresholdPercent > 0 && DirectionalMovePercent(direction, changePercent) >= thresholdPercent;

    public static decimal ChangePercent(decimal price, decimal pastPrice) =>
        pastPrice > 0 ? (price / pastPrice - 1m) * 100m : 0m;

    /// <summary>
    /// Price at <paramref name="atUtc"/> from ascending candles: close of the bar that contains it.
    /// A symbol younger than that (first bar opens later) → open of its first bar, i.e. the move
    /// since listing. Null if there are no candles.
    /// </summary>
    public static decimal? PriceAt(IReadOnlyList<CandleDto> candles, DateTime atUtc)
    {
        if (candles.Count == 0) return null;
        if (atUtc < candles[0].OpenTime) return candles[0].Open;

        // Last bar with OpenTime ≤ atUtc. If it ends before atUtc (gap in data), its close is still
        // the latest known price at that moment.
        int lo = 0, hi = candles.Count - 1;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (candles[mid].OpenTime <= atUtc) lo = mid; else hi = mid - 1;
        }
        return candles[lo].Close;
    }

    /// <summary>
    /// Signed 24h price change in % for a live symbol (1h klines; current price = close of the open bar).
    /// Returns null with a reason when it can't be measured (klines failed / empty).
    /// </summary>
    public static async Task<(decimal? ChangePercent, string? Error)> GetChange24hAsync(
        IFuturesExchangeService exchange, string symbol)
    {
        List<CandleDto> candles;
        try
        {
            candles = await exchange.GetKlinesAsync(symbol, "1h", HourlyCandles);
        }
        catch (Exception ex)
        {
            return (null, $"klines failed: {ex.Message}");
        }

        if (candles.Count == 0)
            return (null, "no klines returned");

        candles = candles.OrderBy(c => c.OpenTime).ToList();
        var price = candles[^1].Close;
        var past = PriceAt(candles, DateTime.UtcNow - Lookback);
        if (price <= 0 || past is not > 0)
            return (null, "invalid prices in klines");

        return (ChangePercent(price, past.Value), null);
    }
}
