using System.Text.Json;
using CryptoBotWeb.Core.Constants;
using CryptoBotWeb.Core.DTOs;
using CryptoBotWeb.Core.Entities;
using CryptoBotWeb.Core.Enums;
using CryptoBotWeb.Core.Interfaces;
using CryptoBotWeb.Infrastructure.Data;
using CryptoBotWeb.Infrastructure.Strategies;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CryptoBotWeb.Infrastructure.Services;

public class FundingTickerRotationService : IFundingTickerRotationService
{
    private readonly AppDbContext _db;
    private readonly IExchangeServiceFactory _factory;
    private readonly ISymbolBlacklistService _blacklist;
    private readonly ILogger<FundingTickerRotationService> _logger;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public FundingTickerRotationService(
        AppDbContext db,
        IExchangeServiceFactory factory,
        ISymbolBlacklistService blacklist,
        ILogger<FundingTickerRotationService> logger)
    {
        _db = db;
        _factory = factory;
        _blacklist = blacklist;
        _logger = logger;
    }

    public async Task RotateTickersAsync(CancellationToken ct)
    {
        // 1. Load all HuntingFunding strategies with workspace + account
        var allStrategies = await _db.Strategies
            .Include(s => s.Account).ThenInclude(a => a.AccountProxies).ThenInclude(ap => ap.Proxy)
            .Include(s => s.Workspace)
            .Where(s => s.Type == StrategyTypes.HuntingFunding && s.WorkspaceId != null)
            .ToListAsync(ct);

        if (allStrategies.Count == 0)
            return;

        // 2. Group by AccountId
        var accountGroups = allStrategies.GroupBy(s => s.AccountId).ToList();

        // 3. Fetch funding rates once per ExchangeType
        var fundingByExchangeType = new Dictionary<ExchangeType, List<FundingRateDto>>();

        foreach (var group in accountGroups)
        {
            var account = group.First().Account;
            if (fundingByExchangeType.ContainsKey(account.ExchangeType))
                continue;

            try
            {
                using var exchange = _factory.CreateFutures(account);
                var rates = await exchange.GetAllFundingRatesAsync();

                // Filter out non-tradeable symbols by cross-referencing with active symbols list
                var activeSymbols = await exchange.GetSymbolsAsync();
                var activeSet = new HashSet<string>(
                    activeSymbols.Select(s => s.Symbol.ToUpperInvariant()),
                    StringComparer.OrdinalIgnoreCase);
                rates.RemoveAll(r => !activeSet.Contains(r.Symbol.ToUpperInvariant()));

                // Filter out symbols blacklisted after recent exchange errors (e.g. delisted / not supported for orders).
                var blacklist = await _blacklist.GetActiveSetAsync(account.ExchangeType, ct);
                if (blacklist.Count > 0)
                {
                    var before = rates.Count;
                    rates.RemoveAll(r => blacklist.Contains(r.Symbol.ToUpperInvariant()));
                    _logger.LogInformation(
                        "Blacklist dropped {Dropped} symbols for {Exchange} ({BlacklistCount} entries)",
                        before - rates.Count, account.ExchangeType, blacklist.Count);
                }

                // Sort by absolute rate descending
                rates.Sort((a, b) => Math.Abs(b.Rate).CompareTo(Math.Abs(a.Rate)));
                fundingByExchangeType[account.ExchangeType] = rates;
                _logger.LogInformation(
                    "Fetched {Count} funding rates for {Exchange} ({ActiveCount} active symbols), top rate: {TopSymbol} = {TopRate:P4}",
                    rates.Count, account.ExchangeType, activeSet.Count,
                    rates.FirstOrDefault()?.Symbol ?? "N/A",
                    rates.FirstOrDefault()?.Rate ?? 0m);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to fetch funding rates for {Exchange}", account.ExchangeType);
                fundingByExchangeType[account.ExchangeType] = new List<FundingRateDto>();
            }
        }

        // 4. Build workspace-level symbol ownership map across ALL bots
        //    (workspaceId, UPPER symbol) -> set of strategy IDs currently holding it.
        //    Used to enforce workspace-wide ticker uniqueness regardless of account.
        var wsSymbolHolders = new Dictionary<(Guid wsId, string symbol), HashSet<Guid>>();
        foreach (var strategy in allStrategies)
        {
            if (strategy.WorkspaceId is not Guid wsId) continue;
            var sym = GetSymbol(strategy);
            if (string.IsNullOrEmpty(sym)) continue;
            var key = (wsId, sym.ToUpperInvariant());
            if (!wsSymbolHolders.TryGetValue(key, out var holders))
            {
                holders = new HashSet<Guid>();
                wsSymbolHolders[key] = holders;
            }
            holders.Add(strategy.Id);
        }

        bool IsTakenByOtherInWorkspace(Guid? workspaceId, string symbol, Guid currentStrategyId)
        {
            if (workspaceId is not Guid wsId) return false;
            if (string.IsNullOrEmpty(symbol)) return false;
            if (!wsSymbolHolders.TryGetValue((wsId, symbol.ToUpperInvariant()), out var holders))
                return false;
            return holders.Any(id => id != currentStrategyId);
        }

        void TransferOwnership(Guid? workspaceId, string? oldSymbol, string newSymbol, Guid strategyId)
        {
            if (workspaceId is not Guid wsId) return;
            if (!string.IsNullOrEmpty(oldSymbol)
                && wsSymbolHolders.TryGetValue((wsId, oldSymbol.ToUpperInvariant()), out var oldHolders))
            {
                oldHolders.Remove(strategyId);
            }
            var newKey = (wsId, newSymbol.ToUpperInvariant());
            if (!wsSymbolHolders.TryGetValue(newKey, out var newHolders))
            {
                newHolders = new HashSet<Guid>();
                wsSymbolHolders[newKey] = newHolders;
            }
            newHolders.Add(strategyId);
        }

        // 5. For each account group, assign tickers
        var updatedCount = 0;

        // Pump filter: signed 24h change per (exchange, symbol), measured lazily and only for
        // candidates that already passed the range/occupancy checks — usually a handful per run.
        var change24hCache = new Dictionary<(ExchangeType, string), decimal?>();

        foreach (var group in accountGroups)
        {
            var account = group.First().Account;
            if (!fundingByExchangeType.TryGetValue(account.ExchangeType, out var rates) || rates.Count == 0)
                continue;

            // Separate strategies into locked (phases 1-3) and eligible (phase 0 / idle / stopped)
            var locked = new List<Strategy>();
            var eligible = new List<Strategy>();

            foreach (var strategy in group)
            {
                // Skip bots with auto-rotate disabled
                if (!IsAutoRotateEnabled(strategy))
                {
                    locked.Add(strategy);
                    continue;
                }

                if (strategy.Status == StrategyStatus.Running)
                {
                    if (IsInIdlePhase(strategy))
                        eligible.Add(strategy);
                    else
                        locked.Add(strategy);
                }
                else if (strategy.Status == StrategyStatus.Idle || strategy.Status == StrategyStatus.Stopped)
                {
                    eligible.Add(strategy);
                }
                // Skip Error status
            }

            if (eligible.Count == 0)
                continue;

            // Account-group-local occupancy (locked bots in this account)
            var occupiedTickers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var s in locked)
            {
                var symbol = GetSymbol(s);
                if (!string.IsNullOrEmpty(symbol))
                    occupiedTickers.Add(symbol);
            }

            IFuturesExchangeService? klineExchange = null;
            async Task<decimal?> GetChange24hAsync(string symbol)
            {
                var key = (account.ExchangeType, symbol.ToUpperInvariant());
                if (change24hCache.TryGetValue(key, out var cached))
                    return cached;
                klineExchange ??= _factory.CreateFutures(account);
                var (change, error) = await HuntingFundingPumpFilter.GetChange24hAsync(klineExchange, symbol);
                if (change == null)
                    _logger.LogWarning("Pump filter: no 24h change for {Symbol} on {Exchange}: {Error}",
                        symbol, account.ExchangeType, error);
                change24hCache[key] = change;
                return change;
            }

            try
            {
                // Assign per-bot: each eligible bot picks the best ticker that is
                // (a) not locked in this account group, (b) not held by any other bot
                // in the same workspace, and (c) inside the bot's funding range.
                foreach (var strategy in eligible)
                {
                    var (minPct, maxPct) = GetFundingRange(strategy);
                    var pumpFilterPct = GetPumpFilterPercent(strategy);
                    var pumpSkipped = new List<string>();

                    FundingRateDto? picked = null;
                    foreach (var rate in rates)
                    {
                        if (occupiedTickers.Contains(rate.Symbol))
                            continue;

                        if (IsTakenByOtherInWorkspace(strategy.WorkspaceId, rate.Symbol, strategy.Id))
                            continue;

                        var absPct = Math.Abs(rate.Rate * 100m);
                        if (absPct < minPct || absPct > maxPct)
                            continue;

                        // Pump filter: price already ran ≥ X% in the trade's direction over 24h — the
                        // settlement is more likely to unwind than bounce. Unknown change → skip too.
                        if (pumpFilterPct > 0)
                        {
                            var change = await GetChange24hAsync(rate.Symbol);
                            var direction = rate.Rate < 0 ? "Long" : "Short";
                            if (change == null)
                            {
                                pumpSkipped.Add($"{rate.Symbol} (24h change unknown)");
                                continue;
                            }
                            if (HuntingFundingPumpFilter.Blocks(pumpFilterPct, direction, change.Value))
                            {
                                pumpSkipped.Add($"{rate.Symbol} {(change.Value >= 0 ? "+" : "")}{Math.Round(change.Value, 1)}%");
                                continue;
                            }
                        }

                        picked = rate;
                        break;
                    }

                    if (pumpSkipped.Count > 0)
                    {
                        _db.StrategyLogs.Add(new StrategyLog
                        {
                            Id = Guid.NewGuid(),
                            StrategyId = strategy.Id,
                            Level = "Info",
                            Message = $"Rotation pump filter ({pumpFilterPct}% over 24h) skipped: {string.Join(", ", pumpSkipped)}" +
                                      (picked != null ? $"; picked {picked.Symbol}" : "; no other ticker in range"),
                            CreatedAt = DateTime.UtcNow
                        });
                    }

                    if (picked == null)
                        continue;

                    var oldSymbol = GetSymbol(strategy);
                    if (!string.Equals(oldSymbol, picked.Symbol, StringComparison.OrdinalIgnoreCase))
                    {
                        SetSymbol(strategy, picked.Symbol);
                        _db.StrategyLogs.Add(new StrategyLog
                        {
                            Id = Guid.NewGuid(),
                            StrategyId = strategy.Id,
                            Level = "Info",
                            Message = $"Ticker rotated: {oldSymbol} â†’ {picked.Symbol} (funding {picked.Rate:P4}, range {minPct}â€“{maxPct}%)",
                            CreatedAt = DateTime.UtcNow
                        });
                        updatedCount++;
                        TransferOwnership(strategy.WorkspaceId, oldSymbol, picked.Symbol, strategy.Id);
                    }

                    // Pre-arm HuntingFunding: commit the rotation decision into state so the
                    // handler won't re-evaluate per-bot thresholds at funding time. The handler's
                    // `armedAndActive` guard then preserves Direction through rate decay until
                    // funding+60s. Runs every rotation tick (even when symbol didn't change) so
                    // bots stay armed across hourly cycles.
                    await PreArmHuntingFundingAsync(strategy, picked, ct);

                    occupiedTickers.Add(picked.Symbol);
                }
            }
            finally
            {
                klineExchange?.Dispose();
            }
        }

        // Always flush â€” pre-arm may touch StateJson / add StrategyLogs even when no
        // ticker changed hands.
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("Ticker rotation completed: {Count} strategies with ticker changes", updatedCount);
    }

    private async Task PreArmHuntingFundingAsync(Strategy strategy, FundingRateDto picked, CancellationToken ct)
    {
        var direction = picked.Rate < 0 ? "Long" : "Short";

        // BingX (and sometimes other exchanges) occasionally return a stale
        // `NextFundingTime` that is ~now or in the past. Only accept it when
        // genuinely future (> now + 2 min); otherwise leave the value the
        // handler has already validated via its own drift/rollover guard.
        var updateNextFunding = picked.NextFundingTime > DateTime.UtcNow.AddMinutes(2);

        // Atomic JSON patch with phase-guard in WHERE. The previous version mutated
        // `strategy.StateJson` from a snapshot loaded seconds earlier at the top of
        // RotateTickersAsync, and a parallel worker tick could save Phase=OrdersPlaced
        // (with PlacedOrders) in between â€” which the subsequent SaveChangesAsync here
        // would silently overwrite, dropping the placed orders. That left orphan
        // positions on the exchange when one of the lost limits later filled.
        // jsonb_set only touches the three fields PreArm owns; the WHERE clause
        // skips the update entirely once the bot has moved past WaitingForFunding.
        int rowsAffected;
        if (updateNextFunding)
        {
            rowsAffected = await _db.Database.ExecuteSqlInterpolatedAsync($@"
                UPDATE strategies
                SET ""StateJson"" = jsonb_set(
                    jsonb_set(
                        jsonb_set(
                            jsonb_set(""StateJson"", '{{direction}}', to_jsonb({direction}::text)),
                            '{{currentFundingRate}}', to_jsonb({picked.Rate}::numeric)),
                        '{{nextFundingTime}}', to_jsonb({picked.NextFundingTime}::timestamptz)),
                    '{{lastSkipLogAt}}', 'null'::jsonb)
                WHERE ""Id"" = {strategy.Id}
                  AND COALESCE((""StateJson""->>'phase')::int, 0) = 0
                  AND COALESCE(jsonb_array_length(""StateJson""->'placedOrders'), 0) = 0", ct);
        }
        else
        {
            rowsAffected = await _db.Database.ExecuteSqlInterpolatedAsync($@"
                UPDATE strategies
                SET ""StateJson"" = jsonb_set(
                    jsonb_set(
                        jsonb_set(""StateJson"", '{{direction}}', to_jsonb({direction}::text)),
                        '{{currentFundingRate}}', to_jsonb({picked.Rate}::numeric)),
                    '{{lastSkipLogAt}}', 'null'::jsonb)
                WHERE ""Id"" = {strategy.Id}
                  AND COALESCE((""StateJson""->>'phase')::int, 0) = 0
                  AND COALESCE(jsonb_array_length(""StateJson""->'placedOrders'), 0) = 0", ct);
        }

        if (rowsAffected == 0)
            return;

        // Log only after a successful arm. Read existing NextFundingTime from the
        // in-memory snapshot purely for display â€” slightly stale is fine for a log.
        DateTime? existingNextFunding = null;
        try
        {
            var st = JsonSerializer.Deserialize<HuntingFundingState>(strategy.StateJson, JsonOptions);
            existingNextFunding = st?.NextFundingTime;
        }
        catch { }

        var nextFundingStr = updateNextFunding
            ? picked.NextFundingTime.ToString("u")
            : (existingNextFunding?.ToString("u") ?? "(unset)");

        _db.StrategyLogs.Add(new StrategyLog
        {
            Id = Guid.NewGuid(),
            StrategyId = strategy.Id,
            Level = "Info",
            Message = $"Armed by rotation: direction={direction}, nextFunding={nextFundingStr}, rate={picked.Rate:P4}",
            CreatedAt = DateTime.UtcNow
        });
    }

    private static bool IsAutoRotateEnabled(Strategy strategy)
    {
        if (string.IsNullOrEmpty(strategy.ConfigJson))
            return true;

        try
        {
            var cfg = JsonSerializer.Deserialize<HuntingFundingConfig>(strategy.ConfigJson, JsonOptions);
            return cfg?.AutoRotateTicker ?? true;
        }
        catch
        {
            return true;
        }
    }

    private static decimal GetPumpFilterPercent(Strategy strategy)
    {
        if (string.IsNullOrEmpty(strategy.ConfigJson))
            return 0m;

        try
        {
            var cfg = JsonSerializer.Deserialize<HuntingFundingConfig>(strategy.ConfigJson, JsonOptions);
            return cfg?.PumpFilterPercent ?? 0m;
        }
        catch
        {
            return 0m;
        }
    }

    private static bool IsInIdlePhase(Strategy strategy)
    {
        if (string.IsNullOrEmpty(strategy.StateJson))
            return true;

        try
        {
            var state = JsonSerializer.Deserialize<HuntingFundingState>(strategy.StateJson, JsonOptions);
            return state?.Phase == HuntingFundingPhase.WaitingForFunding;
        }
        catch
        {
            return true;
        }
    }

    private static (decimal minPct, decimal maxPct) GetFundingRange(Strategy strategy)
    {
        // HuntingFunding uses workspace-level range
        var workspaceJson = strategy.Workspace?.ConfigJson;
        if (string.IsNullOrEmpty(workspaceJson))
            return (1.0m, 2.0m);

        try
        {
            var cfg = JsonSerializer.Deserialize<WorkspaceHuntingFundingConfig>(workspaceJson, JsonOptions);
            if (cfg == null)
                return (1.0m, 2.0m);

            var min = cfg.FundingRateMin;
            var max = cfg.FundingRateMax;
            if (max < min) (min, max) = (max, min);
            return (min, max);
        }
        catch
        {
            return (1.0m, 2.0m);
        }
    }

    private static string GetSymbol(Strategy strategy)
    {
        if (string.IsNullOrEmpty(strategy.ConfigJson))
            return string.Empty;

        try
        {
            // Both configs have Symbol as the first field â€” use a shared approach
            using var doc = JsonDocument.Parse(strategy.ConfigJson);
            if (doc.RootElement.TryGetProperty("symbol", out var symbolProp))
                return symbolProp.GetString() ?? string.Empty;
            return string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static void SetSymbol(Strategy strategy, string newSymbol)
    {
        if (string.IsNullOrEmpty(strategy.ConfigJson))
            return;

        try
        {
            var cfg = JsonSerializer.Deserialize<HuntingFundingConfig>(strategy.ConfigJson, JsonOptions);
            if (cfg == null) return;
            cfg.Symbol = newSymbol;
            strategy.ConfigJson = JsonSerializer.Serialize(cfg, JsonOptions);
        }
        catch
        {
            // If config can't be deserialized, leave it unchanged
        }
    }
}
