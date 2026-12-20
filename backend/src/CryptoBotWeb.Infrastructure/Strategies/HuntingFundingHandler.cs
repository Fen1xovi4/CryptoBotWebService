using System.Text.Json;
using CryptoBotWeb.Core.Constants;
using CryptoBotWeb.Core.DTOs;
using CryptoBotWeb.Core.Entities;
using CryptoBotWeb.Core.Enums;
using CryptoBotWeb.Core.Interfaces;
using CryptoBotWeb.Infrastructure.Data;
using Microsoft.Extensions.Logging;

namespace CryptoBotWeb.Infrastructure.Strategies;

public class HuntingFundingHandler : IStrategyHandler
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public string StrategyType => StrategyTypes.HuntingFunding;

    private readonly AppDbContext _db;
    private readonly ILogger<HuntingFundingHandler> _logger;
    private readonly ITelegramSignalService _telegramSignalService;
    private readonly ISymbolBlacklistService _blacklist;
    private readonly IFundingTickerRotationService _rotation;

    public HuntingFundingHandler(AppDbContext db, ILogger<HuntingFundingHandler> logger,
        ITelegramSignalService telegramSignalService,
        ISymbolBlacklistService blacklist,
        IFundingTickerRotationService rotation)
    {
        _db = db;
        _logger = logger;
        _telegramSignalService = telegramSignalService;
        _blacklist = blacklist;
        _rotation = rotation;
    }

    public async Task ProcessAsync(Strategy strategy, IFuturesExchangeService exchange, CancellationToken ct)
    {
        await _db.Entry(strategy).ReloadAsync(ct);

        var config = JsonSerializer.Deserialize<HuntingFundingConfig>(strategy.ConfigJson, JsonOptions);
        if (config == null || string.IsNullOrEmpty(config.Symbol))
        {
            _logger.LogError("Invalid config for strategy {Id}", strategy.Id);
            Log(strategy, "Error", "Invalid config — symbol is empty");
            return;
        }

        var state = JsonSerializer.Deserialize<HuntingFundingState>(strategy.StateJson, JsonOptions)
                    ?? new HuntingFundingState();

        switch (state.Phase)
        {
            case HuntingFundingPhase.WaitingForFunding:
                await ProcessWaitingForFunding(strategy, config, state, exchange, ct);
                break;
            case HuntingFundingPhase.OrdersPlaced:
                await ProcessOrdersPlaced(strategy, config, state, exchange, ct);
                break;
            case HuntingFundingPhase.InPosition:
                await ProcessInPosition(strategy, config, state, exchange, ct);
                break;
            case HuntingFundingPhase.Cooldown:
                await ProcessCooldown(strategy, config, state, exchange, ct);
                break;
        }

        SaveState(strategy, state);
        await _db.SaveChangesAsync(ct);
    }

    // ───────────────────── Phase: WaitingForFunding ─────────────────────

    private async Task ProcessWaitingForFunding(Strategy strategy, HuntingFundingConfig config,
        HuntingFundingState state, IFuturesExchangeService exchange, CancellationToken ct)
    {
        var funding = await exchange.GetFundingRateAsync(config.Symbol);
        if (funding == null)
        {
            _logger.LogWarning("Strategy {Id}: Failed to get funding rate for {Symbol}", strategy.Id, config.Symbol);
            MaybeLogPreFundingSkip(strategy, state, $"GetFundingRateAsync returned null for {config.Symbol}");
            return;
        }

        state.CurrentFundingRate = funding.Rate;

        // Guard against NextFundingTime rolling forward before the actual settlement.
        // BingX/Bybit/Bitget all advance `nextFundingTime` to the next interval at (or
        // shortly before) the settlement moment. If we overwrote blindly, threshold
        // = NextFundingTime - SecondsBeforeFunding would jump an hour+ into the future
        // and we'd silently miss the placement window — MaybeLogPreFundingSkip also
        // goes quiet because `secondsUntilFunding > 300` trips its early-return.
        // Accept the exchange value only when: (a) we have no locked time yet, (b)
        // we're already past the locked time + 90s buffer (cycle done, safe to re-arm),
        // or (c) the drift is small (≤ 60s) — not a rollover.
        if (!state.NextFundingTime.HasValue
            || DateTime.UtcNow > state.NextFundingTime.Value.AddSeconds(90)
            || Math.Abs((funding.NextFundingTime - state.NextFundingTime.Value).TotalSeconds) <= 60)
        {
            state.NextFundingTime = funding.NextFundingTime;
        }

        // Determine direction based on funding rate and enabled directions
        var ratePercent = Math.Abs(funding.Rate * 100m); // e.g. -0.012 → 1.2%
        var (rangeMin, rangeMax) = await GetWorkspaceFundingRangeAsync(strategy, ct);
        var inRange = ratePercent >= rangeMin && ratePercent <= rangeMax;

        string? computedDirection = null;
        if (inRange)
        {
            if (funding.Rate < 0 && config.EnableLong && ratePercent >= config.MinFundingLong)
                computedDirection = "Long";
            else if (funding.Rate > 0 && config.EnableShort && ratePercent >= config.MinFundingShort)
                computedDirection = "Short";
        }

        // Once armed, preserve direction through settlement. BingX/Bybit/Bitget reset
        // their predicted/last funding rate to ~0 at (or slightly before) the settlement
        // moment; without this guard, `computedDirection` would flip to null and we'd
        // disarm on the very tick that's supposed to fire the placement.
        bool armedAndActive = state.Direction != null
            && state.NextFundingTime.HasValue
            && DateTime.UtcNow < state.NextFundingTime.Value.AddSeconds(60);

        if (!armedAndActive || computedDirection != null)
            state.Direction = computedDirection;

        var currentPrice = await exchange.GetTickerPriceAsync(config.Symbol);
        if (currentPrice != null)
            state.LastPrice = currentPrice;

        if (state.Direction == null)
        {
            if (!inRange)
            {
                _logger.LogDebug("Strategy {Id}: Funding {Rate:P4} outside range [{Min}%, {Max}%], skipping",
                    strategy.Id, funding.Rate, rangeMin, rangeMax);
                MaybeLogPreFundingSkip(strategy, state,
                    $"rate {funding.Rate:P4} outside workspace range [{rangeMin}%, {rangeMax}%]");
            }
            else
            {
                _logger.LogDebug("Strategy {Id}: Funding rate {Rate:P4} below threshold or direction disabled, skipping",
                    strategy.Id, funding.Rate);
                MaybeLogPreFundingSkip(strategy, state,
                    $"rate {funding.Rate:P4} below per-bot threshold (Long={config.MinFundingLong}%, Short={config.MinFundingShort}%) " +
                    $"or direction disabled (EnableLong={config.EnableLong}, EnableShort={config.EnableShort})");
            }
            return;
        }

        var threshold = state.NextFundingTime.Value.AddSeconds(-config.SecondsBeforeFunding);

        // Pump filter: measure the 24h move once per settlement, shortly before placement, so the
        // placement tick itself doesn't pay for an extra REST round trip. Retried every tick while
        // it fails; the decision is taken at placement below.
        if (config.PumpFilterPercent > 0
            && (threshold - DateTime.UtcNow).TotalSeconds <= PumpCheckLeadSeconds
            && state.PumpCheckFundingTime != state.NextFundingTime)
        {
            await MeasurePumpAsync(strategy, config, state, exchange);
        }

        if (DateTime.UtcNow < threshold)
        {
            _logger.LogDebug("Strategy {Id}: Waiting for funding. Rate={Rate}, Next={Next}, Direction={Dir}",
                strategy.Id, funding.Rate, funding.NextFundingTime, state.Direction);
            var secondsToThreshold = (threshold - DateTime.UtcNow).TotalSeconds;
            if (secondsToThreshold <= 60)
            {
                MaybeLogPreFundingSkip(strategy, state,
                    $"armed, waiting for threshold: rate={funding.Rate:P4}, direction={state.Direction}, " +
                    $"placement in {(int)secondsToThreshold}s");
            }
            return;
        }

        // Pump filter decision. Unknown move (klines unavailable the whole lead window) → skip this
        // settlement: missing one cycle is cheap, a full ladder into an unwinding pump is not.
        if (config.PumpFilterPercent > 0)
        {
            if (state.PumpCheckFundingTime != state.NextFundingTime || state.PumpChange24hPercent == null)
            {
                MaybeLogPreFundingSkip(strategy, state,
                    $"pump filter on ({config.PumpFilterPercent}%), but the 24h price change of {config.Symbol} " +
                    "could not be measured — skipping this settlement");
                return;
            }

            if (HuntingFundingPumpFilter.Blocks(config.PumpFilterPercent, state.Direction, state.PumpChange24hPercent.Value))
            {
                MaybeLogPreFundingSkip(strategy, state,
                    $"pump filter: {config.Symbol} {FormatChange(state.PumpChange24hPercent.Value)} over 24h, " +
                    $"{state.Direction} move ≥ {config.PumpFilterPercent}% — skipping this settlement");
                return;
            }
        }

        // Time to place orders
        var price = currentPrice ?? state.LastPrice;
        if (price == null || price == 0)
        {
            Log(strategy, "Error", "Cannot place orders — no price available");
            return;
        }

        var change24hNote = config.PumpFilterPercent > 0 && state.PumpChange24hPercent.HasValue
            ? $" (24h change {FormatChange(state.PumpChange24hPercent.Value)}, pump filter {config.PumpFilterPercent}%)"
            : "";
        Log(strategy, "Info",
            $"Funding rate={funding.Rate}, direction={state.Direction}, placing {config.Levels.Count} limit orders at price={price}{change24hNote}");

        // Pin leverage to the symbol's max before placing. We never set leverage elsewhere in
        // this strategy, so the account carries whatever was last set — often a high value (e.g.
        // 1000x) left over from a previously-rotated ticker. When rotation lands on a symbol with
        // a lower risk-limit cap (e.g. 500x), the exchange rejects every limit order with
        // "cannot set leverage [1000] gt maxLeverage [500] by risk limit". We size by fixed
        // notional (SizeUsdt) on cross margin, so leverage affects neither position size nor
        // liquidation risk here — clamping to the symbol max just makes orders go through.
        var maxLev = await exchange.GetMaxLeverageAsync(config.Symbol);
        if (maxLev.HasValue && maxLev.Value > 0)
        {
            var levSet = await exchange.SetLeverageAsync(config.Symbol, maxLev.Value);
            if (!levSet)
                Log(strategy, "Warning",
                    $"Could not set leverage to {maxLev.Value}x for {config.Symbol} — placing with current account leverage (orders may be rejected by risk limit)");
            else
                _logger.LogDebug("Strategy {Id}: leverage pinned to {Lev}x for {Symbol}",
                    strategy.Id, maxLev.Value, config.Symbol);
        }

        int placedCount = 0;
        bool settlementInProgress = false;
        for (int i = 0; i < config.Levels.Count; i++)
        {
            var level = config.Levels[i];
            decimal limitPrice;
            string side;

            if (state.Direction == "Long")
            {
                limitPrice = price.Value * (1 - level.OffsetPercent / 100m);
                side = "Buy";
            }
            else
            {
                limitPrice = price.Value * (1 + level.OffsetPercent / 100m);
                side = "Sell";
            }

            if (limitPrice <= 0)
            {
                Log(strategy, "Warning", $"Level {i}: calculated price={limitPrice} is invalid, skipping");
                continue;
            }

            var quantity = level.SizeUsdt / limitPrice;
            if (quantity <= 0)
            {
                Log(strategy, "Warning", $"Level {i}: calculated quantity={quantity} is invalid, skipping");
                continue;
            }

            var result = await exchange.PlaceLimitOrderAsync(config.Symbol, side, limitPrice, quantity);
            if (result.Success)
            {
                state.PlacedOrders.Add(new PlacedOrderInfo
                {
                    OrderId = result.OrderId ?? "",
                    LevelIndex = i,
                    Side = side,
                    Price = limitPrice,
                    Quantity = quantity,
                    IsFilled = false
                });
                placedCount++;
                Log(strategy, "Info", $"Level {i}: {side} limit order placed at {Math.Round(limitPrice, 6)}, qty={Math.Round(quantity, 6)}, orderId={result.OrderId}");
            }
            else
            {
                Log(strategy, "Error", $"Level {i}: Failed to place {side} order at {Math.Round(limitPrice, 6)}: {result.ErrorMessage}");

                // BingX blocks trading ~60s before funding (settlement window).
                // No point retrying remaining levels — they will all fail too.
                if (result.ErrorMessage != null &&
                    result.ErrorMessage.Contains("settlement", StringComparison.OrdinalIgnoreCase))
                {
                    settlementInProgress = true;
                    Log(strategy, "Warning",
                        $"Funding settlement in progress — skipping remaining {config.Levels.Count - i - 1} levels. " +
                        $"Consider increasing SecondsBeforeFunding (current={config.SecondsBeforeFunding}) to ≥65 for BingX");
                    break;
                }

                // Symbol delisted / not supported for orders on this exchange — blacklist + rotate,
                // and stop trying remaining levels (they will all fail with the same error).
                if (IsUnsupportedSymbolError(result.ErrorMessage))
                {
                    await BlacklistAndRotateAsync(strategy, config.Symbol, result.ErrorMessage!, ct);
                    return;
                }
            }
        }

        if (placedCount > 0)
        {
            state.Phase = HuntingFundingPhase.OrdersPlaced;
            state.OrdersPlacedAt = DateTime.UtcNow;
            Log(strategy, "Info", $"Phase → OrdersPlaced: {placedCount}/{config.Levels.Count} orders placed");
            _logger.LogInformation("Strategy {Id}: Placed {Count} limit orders for {Symbol}, direction={Dir}",
                strategy.Id, placedCount, config.Symbol, state.Direction);
        }
        else if (settlementInProgress)
        {
            // Missed this funding window — skip to cooldown to wait for the next one
            Log(strategy, "Warning", "Missed funding window (settlement) — skipping to Cooldown");
            state.Phase = HuntingFundingPhase.Cooldown;
        }
        else
        {
            Log(strategy, "Error", "Zero orders placed — staying in WaitingForFunding");
        }
    }

    // ───────────────────── Phase: OrdersPlaced ─────────────────────

    private async Task ProcessOrdersPlaced(Strategy strategy, HuntingFundingConfig config,
        HuntingFundingState state, IFuturesExchangeService exchange, CancellationToken ct)
    {
        var openOrders = await exchange.GetOpenOrdersAsync(config.Symbol);
        var openOrderIds = new HashSet<string>(openOrders.Select(o => o.OrderId));

        // Track newly filled orders
        var previouslyFilledIds = state.PlacedOrders.Where(o => o.IsFilled).Select(o => o.OrderId).ToHashSet();
        foreach (var placed in state.PlacedOrders)
        {
            if (!placed.IsFilled && !openOrderIds.Contains(placed.OrderId))
                placed.IsFilled = true;
        }
        var newFills = state.PlacedOrders.Where(o => o.IsFilled && !previouslyFilledIds.Contains(o.OrderId)).ToList();

        var currentPrice = await exchange.GetTickerPriceAsync(config.Symbol);
        if (currentPrice != null)
            state.LastPrice = currentPrice;

        // Record entry trades for newly detected fills
        foreach (var fill in newFills)
        {
            RecordTrade(strategy, config.Symbol, fill.Side, fill.Quantity, fill.Price, fill.OrderId);
            Log(strategy, "Info", $"Level {fill.LevelIndex} filled: {fill.Side} qty={Math.Round(fill.Quantity, 6)} at {Math.Round(fill.Price, 6)}");
        }

        // Update tracked totals from all fills so far
        var filledOrders = state.PlacedOrders.Where(o => o.IsFilled).ToList();
        if (filledOrders.Count > 0)
        {
            state.TotalFilledQuantity = filledOrders.Sum(o => o.Quantity);
            state.TotalFilledUsdt = filledOrders.Sum(o => o.Quantity * o.Price);
            state.AvgEntryPrice = state.TotalFilledUsdt / state.TotalFilledQuantity;
        }

        // Early TP/SL: a funding spike can blow through our take-profit during the
        // postFundingWait window itself (e.g. spike → revert in <60s). Without this
        // check, the bot would sit in OrdersPlaced ignoring price, wake up at
        // funding+60s, transition to InPosition with an avgEntry the price has
        // already moved away from, and miss the exit. Check on every tick once we
        // have at least one fill.
        if (currentPrice.HasValue && state.AvgEntryPrice.HasValue && filledOrders.Count > 0)
        {
            decimal earlyAvgEntry = state.AvgEntryPrice.Value;
            decimal earlyTp = state.Direction == "Long"
                ? earlyAvgEntry * (1 + config.TakeProfitPercent / 100m)
                : earlyAvgEntry * (1 - config.TakeProfitPercent / 100m);
            decimal earlySl = state.Direction == "Long"
                ? earlyAvgEntry * (1 - config.StopLossPercent / 100m)
                : earlyAvgEntry * (1 + config.StopLossPercent / 100m);

            bool tpHit = state.Direction == "Long"
                ? currentPrice.Value >= earlyTp
                : currentPrice.Value <= earlyTp;
            bool slHit = state.Direction == "Long"
                ? currentPrice.Value <= earlySl
                : currentPrice.Value >= earlySl;

            if (tpHit || slHit)
            {
                string earlyReason = tpHit ? "TakeProfit" : "StopLoss";
                state.TakeProfit = earlyTp;
                state.StopLoss = earlySl;
                state.PositionOpenedAt ??= DateTime.UtcNow;

                // Cancel remaining limit orders BEFORE closing so they can't keep
                // filling into a position we're about to flatten.
                if (openOrders.Count > 0)
                {
                    await exchange.CancelAllOrdersAsync(config.Symbol);
                    Log(strategy, "Info",
                        $"Early {earlyReason}: cancelled {openOrders.Count} remaining limit orders");
                }

                Log(strategy, "Info",
                    $"Early {earlyReason} during OrdersPlaced: price={Math.Round(currentPrice.Value, 6)} " +
                    $"vs {(tpHit ? "TP" : "SL")}={Math.Round(tpHit ? earlyTp : earlySl, 6)}, " +
                    $"avgEntry={Math.Round(earlyAvgEntry, 6)} (skipped postFundingWait)");

                await ClosePosition(strategy, config, state, exchange, currentPrice.Value, earlyReason, ct);
                return;
            }
        }

        // Transition to InPosition early when all levels are filled — there are no
        // more fills to wait for, and keeping the bot in OrdersPlaced just hides the
        // real position from the UI (no PnL, no close button).
        bool allFilled = state.PlacedOrders.Count > 0 && state.PlacedOrders.All(o => o.IsFilled);

        // Post-funding wait: give the funding spike time to push price through the
        // outer levels. Spikes typically persist for several seconds AFTER settlement,
        // and limit orders sitting at deeper offsets only fill if the wick reaches
        // them. Cancelling at funding+0s (previous Bybit behaviour) systematically
        // missed late fills.
        var postFundingWait = TimeSpan.FromSeconds(60);
        bool postFundingReady = state.NextFundingTime.HasValue &&
                                DateTime.UtcNow > state.NextFundingTime.Value.Add(postFundingWait);

        if (!allFilled && !postFundingReady)
            return;

        // Cancel all remaining open orders
        if (openOrders.Count > 0)
        {
            await exchange.CancelAllOrdersAsync(config.Symbol);
            Log(strategy, "Info", $"Cancelled {openOrders.Count} remaining orders (post-funding cleanup)");
        }

        // Race-window guard: an order can fill in the gap between our GetOpenOrders
        // read and CancelAllOrders, leaving a real position on the exchange that our
        // tracking missed. ALWAYS verify position before declaring "no fills" —
        // otherwise the bot drops to Cooldown with an orphan position the UI can't see.
        var side = state.Direction ?? "Long";
        var exchangePos = await exchange.GetPositionAsync(config.Symbol, side);
        bool hasExchangePosition = exchangePos != null && exchangePos.Quantity > 0;

        if (!hasExchangePosition)
        {
            if (filledOrders.Count > 0)
            {
                // Tracked fills but no exchange position — likely manually closed or
                // detection was wrong (e.g. order cancelled externally counted as filled).
                Log(strategy, "Warning",
                    $"Tracked {filledOrders.Count} fills but no position on exchange — going to Cooldown");
            }
            else
            {
                Log(strategy, "Warning", "No fills after funding+postWait timeout (verified — no position on exchange)");
            }
            state.Phase = HuntingFundingPhase.Cooldown;
            Log(strategy, "Info", "Phase → Cooldown (no fills timeout)");
            return;
        }

        // Position exists on exchange — use it as source of truth (covers the race
        // case where tracking shows 0 fills but exchange actually filled an order
        // before our cancel landed).
        state.TotalFilledQuantity = exchangePos!.Quantity;
        state.AvgEntryPrice = exchangePos.EntryPrice;
        state.TotalFilledUsdt = exchangePos.Quantity * exchangePos.EntryPrice;

        Log(strategy, "Info",
            $"Exchange position verified: qty={Math.Round(exchangePos.Quantity, 6)}, avgEntry={Math.Round(exchangePos.EntryPrice, 6)} " +
            $"(tracked: {filledOrders.Count} fills, qty={Math.Round(filledOrders.Sum(o => o.Quantity), 6)})");

        // Record an entry trade for the orphan-fill case so the UI has at least
        // one entry to display PnL against.
        if (filledOrders.Count == 0)
        {
            var orphanSide = state.Direction == "Long" ? "Buy" : "Sell";
            RecordTrade(strategy, config.Symbol, orphanSide,
                exchangePos.Quantity, exchangePos.EntryPrice, null);
            Log(strategy, "Warning",
                $"Recorded orphan entry: {orphanSide} qty={Math.Round(exchangePos.Quantity, 6)} " +
                $"at {Math.Round(exchangePos.EntryPrice, 6)} (filled during cancel race window)");
        }

        var avgEntry = state.AvgEntryPrice!.Value;

        if (state.Direction == "Long")
        {
            state.TakeProfit = avgEntry * (1 + config.TakeProfitPercent / 100m);
            state.StopLoss = avgEntry * (1 - config.StopLossPercent / 100m);
        }
        else
        {
            state.TakeProfit = avgEntry * (1 - config.TakeProfitPercent / 100m);
            state.StopLoss = avgEntry * (1 + config.StopLossPercent / 100m);
        }

        state.PositionOpenedAt = DateTime.UtcNow;
        state.RemainingOrdersCancelled = true;
        state.Phase = HuntingFundingPhase.InPosition;

        Log(strategy, "Info",
            $"Phase → InPosition: {filledOrders.Count} fills, avgEntry={Math.Round(avgEntry, 6)}, qty={Math.Round(state.TotalFilledQuantity!.Value, 6)}, " +
            $"TP={Math.Round(state.TakeProfit.Value, 6)}, SL={Math.Round(state.StopLoss.Value, 6)}");
        _logger.LogInformation("Strategy {Id}: Position opened — {Dir} avgEntry={Entry}, qty={Qty}, TP={TP}, SL={SL}",
            strategy.Id, state.Direction, avgEntry, state.TotalFilledQuantity, state.TakeProfit, state.StopLoss);

        await _telegramSignalService.SendOpenPositionSignalAsync(strategy, config.Symbol,
            state.Direction!, state.TotalFilledUsdt!.Value, state.AvgEntryPrice!.Value,
            state.TakeProfit.Value, state.StopLoss.Value, ct);
    }

    // ───────────────────── Phase: InPosition ─────────────────────

    private async Task ProcessInPosition(Strategy strategy, HuntingFundingConfig config,
        HuntingFundingState state, IFuturesExchangeService exchange, CancellationToken ct)
    {
        var currentPrice = await exchange.GetTickerPriceAsync(config.Symbol);
        if (currentPrice == null)
        {
            _logger.LogWarning("Strategy {Id}: Cannot get price in InPosition phase", strategy.Id);
            return;
        }
        state.LastPrice = currentPrice;

        string? closeReason = null;

        // Check TP
        if (state.Direction == "Long" && currentPrice >= state.TakeProfit)
            closeReason = "TakeProfit";
        else if (state.Direction == "Short" && currentPrice <= state.TakeProfit)
            closeReason = "TakeProfit";

        // Check SL
        if (closeReason == null)
        {
            if (state.Direction == "Long" && currentPrice <= state.StopLoss)
                closeReason = "StopLoss";
            else if (state.Direction == "Short" && currentPrice >= state.StopLoss)
                closeReason = "StopLoss";
        }

        // Check time limit
        if (closeReason == null && state.PositionOpenedAt.HasValue)
        {
            if (DateTime.UtcNow - state.PositionOpenedAt.Value > TimeSpan.FromMinutes(config.CloseAfterMinutes))
                closeReason = "TimeLimit";
        }

        if (closeReason == null)
            return;

        // Close position
        await ClosePosition(strategy, config, state, exchange, currentPrice.Value, closeReason, ct);
    }

    private async Task ClosePosition(Strategy strategy, HuntingFundingConfig config,
        HuntingFundingState state, IFuturesExchangeService exchange,
        decimal closePrice, string reason, CancellationToken ct)
    {
        // Get real position from exchange instead of relying on tracked quantity
        var side = state.Direction ?? "Long";
        var exchangePos = await exchange.GetPositionAsync(config.Symbol, side);

        decimal quantity;
        decimal avgEntry;
        decimal totalUsdt;

        if (exchangePos != null && exchangePos.Quantity > 0)
        {
            quantity = exchangePos.Quantity;
            avgEntry = exchangePos.EntryPrice;
            totalUsdt = quantity * avgEntry;

            if (state.TotalFilledQuantity.HasValue &&
                Math.Abs(quantity - state.TotalFilledQuantity.Value) / quantity > 0.01m)
            {
                Log(strategy, "Warning",
                    $"Position size mismatch: exchange={Math.Round(quantity, 6)}, tracked={Math.Round(state.TotalFilledQuantity.Value, 6)}");
            }
        }
        else if (exchangePos != null)
        {
            // Query SUCCEEDED and reported no position. Our tracked fills are phantom —
            // orders that vanished from open-orders via rejection/cancel (not real fills),
            // producing a bogus avgEntry the live price is nowhere near. Closing a
            // non-existent position with a reduce-only order makes Bybit reject with
            // "current position is zero, cannot fix reduce-only order qty" every tick,
            // and the bot would loop forever. Discard the phantom and move on — same
            // contract as the post-funding "no position on exchange" guard above.
            Log(strategy, "Warning",
                "No position on exchange — discarding phantom tracked fills, moving to Cooldown");
            state.Phase = HuntingFundingPhase.Cooldown;
            return;
        }
        else
        {
            // exchangePos == null: the position query itself failed (transport/proxy).
            // Fall back to tracked data rather than assume the position is gone.
            quantity = state.TotalFilledQuantity ?? 0;
            avgEntry = state.AvgEntryPrice ?? 0;
            totalUsdt = state.TotalFilledUsdt ?? 0;
        }

        if (quantity <= 0)
        {
            Log(strategy, "Error", "Cannot close — position quantity is zero");
            state.Phase = HuntingFundingPhase.Cooldown;
            return;
        }

        OrderResultDto result;
        string closeSide;
        if (state.Direction == "Long")
        {
            result = await exchange.CloseLongAsync(config.Symbol, quantity);
            closeSide = "Sell";
        }
        else
        {
            result = await exchange.CloseShortAsync(config.Symbol, quantity);
            closeSide = "Buy";
        }

        if (!result.Success)
        {
            Log(strategy, "Error", $"Failed to close {state.Direction} position: {result.ErrorMessage}");
            _logger.LogError("Strategy {Id}: Failed to close {Dir}: {Error}",
                strategy.Id, state.Direction, result.ErrorMessage);

            // If the exchange says there's nothing to close, force transition to Cooldown.
            // Match the various phrasings exchanges use for a missing/zero position so the
            // bot can't get stuck re-issuing a doomed reduce-only close every tick:
            //   Bybit:  "current position is zero, cannot fix reduce-only order qty"
            //   others: "No position", "position not found", "position is zero"
            var err = result.ErrorMessage;
            if (err != null &&
                (err.Contains("No position", StringComparison.OrdinalIgnoreCase) ||
                 err.Contains("position is zero", StringComparison.OrdinalIgnoreCase) ||
                 err.Contains("position not found", StringComparison.OrdinalIgnoreCase) ||
                 err.Contains("reduce-only", StringComparison.OrdinalIgnoreCase)))
            {
                Log(strategy, "Warning", "Position already closed externally — moving to Cooldown");
                state.Phase = HuntingFundingPhase.Cooldown;
            }
            return;
        }

        decimal pnlPercent;
        if (state.Direction == "Long")
            pnlPercent = avgEntry > 0 ? (closePrice - avgEntry) / avgEntry * 100m : 0;
        else
            pnlPercent = avgEntry > 0 ? (avgEntry - closePrice) / avgEntry * 100m : 0;

        var pnlDollar = totalUsdt * pnlPercent / 100m;
        var commission = totalUsdt * exchange.TakerFeeRate * 2m;
        var netPnl = pnlDollar - commission;

        RecordTrade(strategy, config.Symbol, closeSide, quantity, closePrice,
            result.OrderId, reason, pnlDollar: netPnl, commission: commission);

        state.CycleTotalPnl += netPnl;
        state.CycleCount++;
        state.Phase = HuntingFundingPhase.Cooldown;

        Log(strategy, reason == "TakeProfit" ? "Info" : "Warning",
            $"{state.Direction} closed ({reason}): price={closePrice}, entry={Math.Round(avgEntry, 6)}, qty={Math.Round(quantity, 6)}, " +
            $"PnL={Math.Round(pnlPercent, 4)}% (${Math.Round(netPnl, 2)}, commission=${Math.Round(commission, 2)}), " +
            $"cycle #{state.CycleCount}, totalPnl=${Math.Round(state.CycleTotalPnl, 2)}");
        _logger.LogInformation(
            "Strategy {Id}: {Dir} closed ({Reason}) at {Price}, entry={Entry}, qty={Qty}, PnL%={PnlPct}, NetPnl={NetPnl}, Cycle={Cycle}",
            strategy.Id, state.Direction, reason, closePrice, Math.Round(avgEntry, 6),
            Math.Round(quantity, 6), Math.Round(pnlPercent, 4), Math.Round(netPnl, 2), state.CycleCount);
    }

    // ───────────────────── Phase: Cooldown ─────────────────────

    private async Task ProcessCooldown(Strategy strategy, HuntingFundingConfig config,
        HuntingFundingState state, IFuturesExchangeService exchange, CancellationToken ct)
    {
        // Check max cycles
        if (config.MaxCycles > 0 && state.CycleCount >= config.MaxCycles)
        {
            strategy.Status = StrategyStatus.Stopped;
            Log(strategy, "Info", $"Max cycles reached ({state.CycleCount}/{config.MaxCycles}) — strategy stopped");
            _logger.LogInformation("Strategy {Id}: Max cycles {Count} reached — stopped",
                strategy.Id, state.CycleCount);
            return;
        }

        // Get next funding time
        var funding = await exchange.GetFundingRateAsync(config.Symbol);
        if (funding == null)
        {
            _logger.LogWarning("Strategy {Id}: Cannot get funding rate in Cooldown — will retry", strategy.Id);
            return;
        }

        // Reset state for next cycle
        state.PlacedOrders.Clear();
        state.AvgEntryPrice = null;
        state.TotalFilledQuantity = null;
        state.TotalFilledUsdt = null;
        state.TakeProfit = null;
        state.StopLoss = null;
        state.PositionOpenedAt = null;
        state.OrdersPlacedAt = null;
        state.RemainingOrdersCancelled = false;

        state.CurrentFundingRate = funding.Rate;
        state.NextFundingTime = funding.NextFundingTime;
        state.LastSkipLogAt = null;

        // Direction will be re-evaluated in WaitingForFunding based on thresholds
        state.Direction = null;
        state.Phase = HuntingFundingPhase.WaitingForFunding;

        Log(strategy, "Info",
            $"Phase → WaitingForFunding: nextFunding={funding.NextFundingTime:u}, rate={funding.Rate}");
    }

    // ───────────────────── Helpers ─────────────────────

    // How long before the placement threshold the pump filter measures the 24h move.
    private const int PumpCheckLeadSeconds = 120;

    private async Task MeasurePumpAsync(Strategy strategy, HuntingFundingConfig config,
        HuntingFundingState state, IFuturesExchangeService exchange)
    {
        var (change, error) = await HuntingFundingPumpFilter.GetChange24hAsync(exchange, config.Symbol);
        if (change == null)
        {
            _logger.LogWarning("Strategy {Id}: pump filter could not measure 24h change for {Symbol}: {Error}",
                strategy.Id, config.Symbol, error);
            return; // retried next tick
        }

        state.PumpCheckFundingTime = state.NextFundingTime;
        state.PumpChange24hPercent = change;

        if (state.Direction != null
            && HuntingFundingPumpFilter.Blocks(config.PumpFilterPercent, state.Direction, change.Value))
        {
            Log(strategy, "Warning",
                $"Pump filter: {config.Symbol} {FormatChange(change.Value)} over 24h — {state.Direction} " +
                $"settlement at {state.NextFundingTime:u} will be skipped (threshold {config.PumpFilterPercent}%)");
        }
    }

    private static string FormatChange(decimal changePercent) =>
        (changePercent >= 0 ? "+" : "") + Math.Round(changePercent, 1) + "%";

    // Logs one diagnostic line to strategy_logs when the handler silently skips order
    // placement in the pre-funding window. Gated to the last 5 min before funding
    // (down to -60s after). Throttle is adaptive: 2 min in 300-120s range, 60s in
    // 120-60s range, 15s in final minute. This guarantees we see what the handler
    // sees at the critical placement moment (~funding-15s).
    private void MaybeLogPreFundingSkip(Strategy strategy, HuntingFundingState state, string reason)
    {
        if (!state.NextFundingTime.HasValue) return;

        var now = DateTime.UtcNow;
        var secondsUntilFunding = (state.NextFundingTime.Value - now).TotalSeconds;
        if (secondsUntilFunding > 300 || secondsUntilFunding < -60) return;

        double throttleSec = secondsUntilFunding switch
        {
            <= 60 => 15,
            <= 120 => 60,
            _ => 120
        };

        if (state.LastSkipLogAt.HasValue && (now - state.LastSkipLogAt.Value).TotalSeconds < throttleSec) return;
        state.LastSkipLogAt = now;

        Log(strategy, "Warning",
            $"Pre-funding skip ({(int)secondsUntilFunding}s to funding): {reason}");
    }

    private async Task<(decimal min, decimal max)> GetWorkspaceFundingRangeAsync(Strategy strategy, CancellationToken ct)
    {
        if (!strategy.WorkspaceId.HasValue)
            return (1.0m, 2.0m);

        var workspace = await _db.Workspaces.FindAsync(new object[] { strategy.WorkspaceId.Value }, ct);
        if (workspace == null || string.IsNullOrEmpty(workspace.ConfigJson))
            return (1.0m, 2.0m);

        try
        {
            var cfg = JsonSerializer.Deserialize<WorkspaceHuntingFundingConfig>(workspace.ConfigJson, JsonOptions);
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

    private static void SaveState(Strategy strategy, HuntingFundingState state)
    {
        strategy.StateJson = JsonSerializer.Serialize(state, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
    }

    private void RecordTrade(Strategy strategy, string symbol, string side, decimal quantity, decimal price,
        string? orderId, string? status = null, decimal? pnlDollar = null, decimal? commission = null)
    {
        _db.Trades.Add(new Trade
        {
            Id = Guid.NewGuid(),
            StrategyId = strategy.Id,
            AccountId = strategy.AccountId,
            ExchangeOrderId = orderId ?? "",
            Symbol = symbol,
            Side = side,
            Quantity = quantity,
            Price = price,
            Status = status ?? "Filled",
            ExecutedAt = DateTime.UtcNow,
            PnlDollar = pnlDollar,
            Commission = commission
        });
    }

    private void Log(Strategy strategy, string level, string message)
    {
        _db.StrategyLogs.Add(new StrategyLog
        {
            Id = Guid.NewGuid(),
            StrategyId = strategy.Id,
            Level = level,
            Message = message,
            CreatedAt = DateTime.UtcNow
        });
    }

    private static bool IsUnsupportedSymbolError(string? errorMessage)
    {
        if (string.IsNullOrEmpty(errorMessage)) return false;
        var msg = errorMessage.ToLowerInvariant();
        return msg.Contains("not supported")
            || msg.Contains("unsupported symbol")
            || msg.Contains("invalid symbol")
            || msg.Contains("symbol does not exist");
    }

    private async Task BlacklistAndRotateAsync(Strategy strategy, string symbol, string reason, CancellationToken ct)
    {
        try
        {
            await _blacklist.AddOrRefreshAsync(strategy.Account.ExchangeType, symbol, reason, ct);
            Log(strategy, "Warning",
                $"Symbol {symbol} blacklisted for 3 days (reason: {reason}). Triggering ticker rotation.");

            await _rotation.RotateTickersAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Strategy {Id}: Failed to blacklist/rotate after unsupported symbol {Symbol}",
                strategy.Id, symbol);
        }
    }
}
