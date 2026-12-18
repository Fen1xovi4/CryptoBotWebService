using System.Security.Claims;
using System.Text.Json;
using CryptoBotWeb.Core.Constants;
using CryptoBotWeb.Core.DTOs;
using CryptoBotWeb.Core.Entities;
using CryptoBotWeb.Core.Enums;
using CryptoBotWeb.Core.Helpers;
using CryptoBotWeb.Core.Interfaces;
using CryptoBotWeb.Infrastructure.Data;
using CryptoBotWeb.Infrastructure.Services;
using CryptoBotWeb.Infrastructure.Strategies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CryptoBotWeb.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize]
public class StrategiesController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly IExchangeServiceFactory _exchangeFactory;
    private readonly GridHedgeHandler _gridHedgeHandler;
    private readonly SmartGridHedgeHandler _smartGridHedgeHandler;
    private readonly SpotPingPongHandler _spotPingPongHandler;

    public StrategiesController(
        AppDbContext db,
        IExchangeServiceFactory exchangeFactory,
        GridHedgeHandler gridHedgeHandler,
        SmartGridHedgeHandler smartGridHedgeHandler,
        SpotPingPongHandler spotPingPongHandler)
    {
        _db = db;
        _exchangeFactory = exchangeFactory;
        _gridHedgeHandler = gridHedgeHandler;
        _smartGridHedgeHandler = smartGridHedgeHandler;
        _spotPingPongHandler = spotPingPongHandler;
    }

    // SpotPingPong configs are checked on create/update so a bad level never reaches the worker
    // (which would stop the bot with a log line instead of a form error).
    private static string? ValidateSpotPingPong(string type, string? configJson, ExchangeType exchangeType)
    {
        if (type != StrategyTypes.SpotPingPong) return null;
        if (exchangeType == ExchangeType.Dzengi)
            return "SpotPingPong не работает на Dzengi — нужен аккаунт Bybit, Bitget или BingX.";
        SpotPingPongConfig? config;
        try
        {
            config = JsonSerializer.Deserialize<SpotPingPongConfig>(configJson ?? "{}",
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException ex) { return $"Конфигурация не распарсилась: {ex.Message}"; }
        return SpotPingPongHandler.ValidateConfig(config);
    }

    private Guid GetUserId() => Guid.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private bool IsAdmin() => User.IsInRole("Admin");

    [HttpGet]
    public async Task<IActionResult> GetAll([FromQuery] Guid? userId)
    {
        var targetUserId = IsAdmin() && userId.HasValue ? userId.Value : GetUserId();

        var strategies = await _db.Strategies
            .Where(s => s.Account.UserId == targetUserId)
            .Select(s => new
            {
                s.Id,
                s.AccountId,
                s.WorkspaceId,
                s.TelegramBotId,
                AccountName = s.Account.Name,
                Exchange = s.Account.ExchangeType.ToString(),
                s.Name,
                s.Type,
                s.ConfigJson,
                s.StateJson,
                Status = s.Status.ToString(),
                s.CreatedAt,
                s.StartedAt,
                s.HideFromTop
            })
            .OrderByDescending(s => s.CreatedAt)
            .ToListAsync();

        return Ok(strategies);
    }

    [HttpGet("stats")]
    public async Task<IActionResult> GetStats([FromQuery] Guid? workspaceId, [FromQuery] Guid? userId)
    {
        var targetUserId = IsAdmin() && userId.HasValue ? userId.Value : GetUserId();

        var query = _db.Strategies
            .Include(s => s.Trades)
            .Where(s => s.Account.UserId == targetUserId);
        if (workspaceId.HasValue)
            query = query.Where(s => s.WorkspaceId == workspaceId.Value);

        var strategies = await query.ToListAsync();

        var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        var stats = strategies
            .GroupBy(s => s.WorkspaceId)
            .Select(g =>
            {
                // Realized PNL from closed trades
                var realizedPnl = g.Sum(s => s.Trades
                    .Where(t => t.PnlDollar != null)
                    .Sum(t => t.PnlDollar ?? 0m));

                // Unrealized PNL from open positions
                var unrealizedPnl = 0m;
                foreach (var s in g)
                {
                    if (string.IsNullOrEmpty(s.StateJson) || s.StateJson == "{}") continue;
                    try
                    {
                        if (s.Type == StrategyTypes.HuntingFunding)
                        {
                            var hfState = JsonSerializer.Deserialize<HuntingFundingState>(s.StateJson, jsonOpts);
                            if (hfState == null) continue;

                            if (hfState.Phase == HuntingFundingPhase.InPosition
                                && hfState.AvgEntryPrice.HasValue && hfState.AvgEntryPrice.Value > 0
                                && hfState.TotalFilledUsdt.HasValue
                                && hfState.LastPrice.HasValue)
                            {
                                var pnlPct = hfState.Direction == "Long"
                                    ? (hfState.LastPrice.Value - hfState.AvgEntryPrice.Value) / hfState.AvgEntryPrice.Value * 100m
                                    : (hfState.AvgEntryPrice.Value - hfState.LastPrice.Value) / hfState.AvgEntryPrice.Value * 100m;
                                unrealizedPnl += hfState.TotalFilledUsdt.Value * pnlPct / 100m;
                            }
                        }
                        else if (s.Type == StrategyTypes.GridFloat)
                        {
                            // Every open batch marked to the last price the handler saw.
                            var gfState = JsonSerializer.Deserialize<GridFloatState>(s.StateJson, jsonOpts);
                            if (gfState?.LastPrice is not > 0m || gfState.Batches == null) continue;
                            var mark = gfState.LastPrice.Value;
                            foreach (var b in gfState.Batches)
                                unrealizedPnl += gfState.IsLong ? b.Qty * (mark - b.FillPrice) : b.Qty * (b.FillPrice - mark);
                        }
                        else
                        {
                            var state = JsonSerializer.Deserialize<EmaBounceState>(s.StateJson, jsonOpts);
                            if (state == null) continue;

                            if (state.OpenLong != null && state.LastPrice.HasValue && state.OpenLong.EntryPrice > 0)
                            {
                                var pnlPct = (state.LastPrice.Value - state.OpenLong.EntryPrice) / state.OpenLong.EntryPrice * 100m;
                                unrealizedPnl += state.OpenLong.OrderSize * pnlPct / 100m;
                            }
                            if (state.OpenShort != null && state.LastPrice.HasValue && state.OpenShort.EntryPrice > 0)
                            {
                                var pnlPct = (state.OpenShort.EntryPrice - state.LastPrice.Value) / state.OpenShort.EntryPrice * 100m;
                                unrealizedPnl += state.OpenShort.OrderSize * pnlPct / 100m;
                            }
                            unrealizedPnl += state.GridUnrealizedPnl();
                        }
                    }
                    catch { /* skip invalid state */ }
                }

                return new
                {
                    WorkspaceId = g.Key,
                    TotalBots = g.Count(),
                    ActiveBots = g.Count(s => s.Status == StrategyStatus.Running),
                    TotalTrades = g.Sum(s => s.Trades.Count),
                    Pnl = realizedPnl,
                    UnrealizedPnl = unrealizedPnl,
                    // Traded volume: notional of every recorded fill, opens and closes alike.
                    Volume = g.Sum(s => s.Trades.Sum(t => t.Quantity * t.Price))
                };
            })
            .ToList();

        return Ok(stats);
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id)
    {
        var strategy = await _db.Strategies
            .Where(s => s.Id == id && s.Account.UserId == GetUserId())
            .Select(s => new
            {
                s.Id,
                s.AccountId,
                AccountName = s.Account.Name,
                Exchange = s.Account.ExchangeType.ToString(),
                s.Name,
                s.Type,
                s.ConfigJson,
                s.StateJson,
                Status = s.Status.ToString(),
                s.CreatedAt,
                s.StartedAt,
                s.HideFromTop
            })
            .FirstOrDefaultAsync();

        if (strategy == null) return NotFound();
        return Ok(strategy);
    }

    // Analytic min-max optimizer for SmartGridHedge â€” used by the create-bot form to compute
    // a Q_hedge suggestion before submitting Create. The endpoint is anonymous to any specific
    // strategy (we don't need an id); it just runs the closed-form formula and returns coins.
    [HttpPost("smart-grid-hedge/optimize-hedge")]
    public IActionResult OptimizeSmartGridHedge([FromBody] SmartGridHedgeOptimizeRequest request)
    {
        try
        {
            var result = SymmetricHedgeOptimizer.Optimize(
                request.P0, request.Step, request.NUp, request.NDown, request.LotUsd,
                request.SkimMode, request.MakerFeeBps, request.TakerFeeBps);

            return Ok(new
            {
                qHedgeCoins = result.QHedgeCoins,
                worstCaseLoss = result.WorstCaseLoss
            });
        }
        catch (ArgumentOutOfRangeException ex)
        {
            return BadRequest(new { message = ex.Message, param = ex.ParamName });
        }
    }

    public record SmartGridHedgeOptimizeRequest(
        decimal P0,
        decimal Step,
        int NUp,
        int NDown,
        decimal LotUsd,
        SmartGridSkimMode SkimMode,
        decimal MakerFeeBps,
        decimal TakerFeeBps);

    [HttpPost]
    public async Task<IActionResult> Create([FromBody] CreateStrategyRequest request)
    {
        var account = await _db.ExchangeAccounts
            .FirstOrDefaultAsync(a => a.Id == request.AccountId && a.UserId == GetUserId());

        if (account == null)
            return NotFound(new { message = "Account not found" });

        if (ValidateSpotPingPong(request.Type, request.ConfigJson, account.ExchangeType) is { } sppError)
            return BadRequest(new { message = sppError });

        if (request.WorkspaceId.HasValue)
        {
            var ws = await _db.Workspaces
                .FirstOrDefaultAsync(w => w.Id == request.WorkspaceId.Value && w.UserId == GetUserId());
            if (ws == null)
                return BadRequest(new { message = "Workspace not found" });
        }

        var strategy = new Strategy
        {
            Id = Guid.NewGuid(),
            AccountId = request.AccountId,
            WorkspaceId = request.WorkspaceId,
            Name = request.Name,
            Type = request.Type,
            ConfigJson = request.ConfigJson ?? "{}",
            Status = StrategyStatus.Idle,
            CreatedAt = DateTime.UtcNow
        };

        _db.Strategies.Add(strategy);
        await _db.SaveChangesAsync();

        return CreatedAtAction(nameof(GetAll), new { strategy.Id, strategy.Name, Status = strategy.Status.ToString() });
    }

    [HttpPost("{id:guid}/start")]
    public async Task<IActionResult> Start(Guid id)
    {
        var userId = GetUserId();

        var strategy = await _db.Strategies
            .Include(s => s.Account).ThenInclude(a => a.AccountProxies).ThenInclude(ap => ap.Proxy)
            .Include(s => s.Workspace)
            .FirstOrDefaultAsync(s => s.Id == id && s.Account.UserId == userId);

        if (strategy == null)
            return NotFound();

        // Subscription limit check for active bots
        if (!IsAdmin())
        {
            var sub = await _db.Subscriptions.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == userId);
            var limits = PlanLimits.GetLimits(sub?.Plan ?? SubscriptionPlan.Basic);
            var runningCount = await _db.Strategies
                .CountAsync(s => s.Account.UserId == userId && s.Status == StrategyStatus.Running);
            if (runningCount >= limits.MaxActiveBots)
                return StatusCode(403, new { message = $"Active bots limit reached ({runningCount}/{limits.MaxActiveBots}). Upgrade your plan to run more bots." });
        }

        // Merge workspace config into strategy config at start time
        // HuntingFunding has no workspace-level config â€” all config is per-bot, skip merge
        if (strategy.Workspace != null && strategy.Type != StrategyTypes.HuntingFunding)
        {
            var merged = MergeWorkspaceConfig(strategy.ConfigJson, strategy.Workspace.ConfigJson);
            strategy.ConfigJson = merged;
        }

        var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        if (strategy.Type == StrategyTypes.HuntingFunding)
        {
            // HuntingFunding: preserve cycle stats across restarts, reset phase to waiting
            var prevHfState = string.IsNullOrEmpty(strategy.StateJson) || strategy.StateJson == "{}"
                ? new HuntingFundingState()
                : JsonSerializer.Deserialize<HuntingFundingState>(strategy.StateJson, jsonOpts) ?? new HuntingFundingState();

            var freshHfState = new HuntingFundingState
            {
                Phase = HuntingFundingPhase.WaitingForFunding,
                CycleCount = prevHfState.CycleCount,
                CycleTotalPnl = prevHfState.CycleTotalPnl
            };
            strategy.StateJson = JsonSerializer.Serialize(freshHfState, jsonOpts);
        }
        else if (strategy.Type == StrategyTypes.GridFloat)
        {
            // GridFloat Start: preserve positional state (Batches, DcaOrders, anchor,
            // static bound) when something is still live â€” Stop is a freeze, not a wipe.
            // Then force SyncFromExchangeOnStartup on the next worker tick by clearing
            // StateInitialized. Sync will either drop state (if the position has been
            // closed manually in the meantime) or re-place missing TPs/DCAs against the
            // existing position. Heal flows on the same tick fill any remaining gaps.
            //
            // Only a truly empty state collapses to fresh, preserving realized PnL.
            var prevGfState = string.IsNullOrEmpty(strategy.StateJson) || strategy.StateJson == "{}"
                ? new GridFloatState()
                : JsonSerializer.Deserialize<GridFloatState>(strategy.StateJson, jsonOpts) ?? new GridFloatState();

            var hasLiveState = prevGfState.Batches.Count > 0 || prevGfState.DcaOrders.Count > 0;
            GridFloatState freshGfState;
            if (hasLiveState)
            {
                freshGfState = prevGfState;
                freshGfState.StateInitialized = false;      // force restart-sync next tick
                freshGfState.PlacementCooldownUntil = null; // transient cooldowns are stale
                freshGfState.OpenAfterTime = null;          // ditto for one-bar gate
            }
            else
            {
                freshGfState = new GridFloatState
                {
                    RealizedPnlDollar = prevGfState.RealizedPnlDollar
                };
            }
            strategy.StateJson = JsonSerializer.Serialize(freshGfState, jsonOpts);
        }
        else if (strategy.Type == StrategyTypes.SmartGridHedge)
        {
            // SmartGridHedge Start semantics:
            //   - Empty state OR Phase == Closed â†’ fresh cycle (preserve cumulative PnL +
            //     CompletedCycles so the user sees a continuous history).
            //   - Mid-cycle (Opening/Active/HardClosing with anything still open) â†’ resume.
            var prevSghState = string.IsNullOrEmpty(strategy.StateJson) || strategy.StateJson == "{}"
                ? new SmartGridHedgeState()
                : JsonSerializer.Deserialize<SmartGridHedgeState>(strategy.StateJson, jsonOpts) ?? new SmartGridHedgeState();

            var sghMidCycle = prevSghState.Phase is not (SmartGridHedgePhase.NotStarted or SmartGridHedgePhase.Closed)
                && (prevSghState.QInitCoins > 0 || prevSghState.QHedgeCoins > 0
                    || prevSghState.DcaCells.Count > 0 || prevSghState.SkimCells.Count > 0);

            SmartGridHedgeState freshSghState;
            if (sghMidCycle)
            {
                freshSghState = prevSghState;
            }
            else
            {
                freshSghState = new SmartGridHedgeState
                {
                    Phase = SmartGridHedgePhase.NotStarted,
                    GridRealizedPnl = prevSghState.GridRealizedPnl,
                    HedgeRealizedPnl = prevSghState.HedgeRealizedPnl,
                    TotalFees = prevSghState.TotalFees,
                    CompletedCycles = prevSghState.CompletedCycles
                };
            }
            strategy.StateJson = JsonSerializer.Serialize(freshSghState, jsonOpts);
        }
        else if (strategy.Type == StrategyTypes.GridHedge)
        {
            // GridHedge Start semantics:
            //   - Empty state OR Phase == Done â†’ fresh cycle (preserve cumulative cycle stats).
            //   - Phase is mid-cycle (NotStarted/HedgeOpening/GridArming/Active/Exiting*) â†’
            //     keep state as-is so the handler resumes where it left off; just clear the
            //     transient placement-cooldown so retries fire on the next tick.
            var prevGhState = string.IsNullOrEmpty(strategy.StateJson) || strategy.StateJson == "{}"
                ? new GridHedgeState()
                : JsonSerializer.Deserialize<GridHedgeState>(strategy.StateJson, jsonOpts) ?? new GridHedgeState();

            GridHedgeState freshGhState;
            var midCycle = prevGhState.Phase is not (GridHedgePhase.NotStarted or GridHedgePhase.Done)
                && (prevGhState.HedgeQty > 0 || prevGhState.Batches.Count > 0 || prevGhState.PendingBuys.Count > 0);

            if (midCycle)
            {
                freshGhState = prevGhState;
                freshGhState.PlacementCooldownUntil = null;
            }
            else
            {
                freshGhState = new GridHedgeState
                {
                    Phase = GridHedgePhase.NotStarted,
                    GridRealizedPnl = prevGhState.GridRealizedPnl,
                    HedgeRealizedPnl = prevGhState.HedgeRealizedPnl,
                    CompletedCycles = prevGhState.CompletedCycles
                };
            }
            strategy.StateJson = JsonSerializer.Serialize(freshGhState, jsonOpts);
        }
        else if (strategy.Type == StrategyTypes.SpotPingPong)
        {
            // SpotPingPong Start: the state IS the holdings (levels sitting in coins after Stop
            // cancelled their sells) — keep it whole, drop only the transient backoffs so the
            // first tick re-places every missing order at once.
            if (ValidateSpotPingPong(strategy.Type, strategy.ConfigJson, strategy.Account.ExchangeType) is { } sppError)
                return BadRequest(new { message = sppError });

            var sppState = string.IsNullOrEmpty(strategy.StateJson) || strategy.StateJson == "{}"
                ? new SpotPingPongState()
                : JsonSerializer.Deserialize<SpotPingPongState>(strategy.StateJson, jsonOpts) ?? new SpotPingPongState();
            foreach (var l in sppState.LevelStates)
            {
                l.RetryAfter = null;
                l.LastError = null;
                l.PollMisses = 0;
            }
            SpotPingPongHandler.SaveState(strategy, sppState);
        }
        else
        {
            // Preserve martingale state across restarts; clear counters so handler recalculates from history
            var prevState = string.IsNullOrEmpty(strategy.StateJson) || strategy.StateJson == "{}"
                ? new EmaBounceState()
                : JsonSerializer.Deserialize<EmaBounceState>(strategy.StateJson, jsonOpts) ?? new EmaBounceState();

            var freshState = new EmaBounceState
            {
                ConsecutiveLosses = prevState.ConsecutiveLosses,
                RunningPnlDollar = prevState.RunningPnlDollar,
                DrawdownLevel = prevState.DrawdownLevel
            };
            // A series that lost the whole drawdown balance stopped the bot; a manual start begins a new series.
            var emaCfg = JsonSerializer.Deserialize<EmaBounceConfig>(strategy.ConfigJson, jsonOpts);
            if (emaCfg != null && MartingaleDrawdownScale.IsBlown(emaCfg, freshState.RunningPnlDollar))
            {
                freshState.RunningPnlDollar = 0;
                freshState.DrawdownLevel = 0;
            }
            strategy.StateJson = JsonSerializer.Serialize(freshState, jsonOpts);
        }

        strategy.Status = StrategyStatus.Running;
        strategy.StartedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();

        return Ok(new { message = "Strategy started", status = strategy.Status.ToString() });
    }

    private static string MergeWorkspaceConfig(string strategyJson, string workspaceJson)
    {
        var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var wsConfig = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(workspaceJson, jsonOpts);
        if (wsConfig == null || wsConfig.Count == 0) return strategyJson;

        var stratConfig = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(strategyJson, jsonOpts)
            ?? new Dictionary<string, JsonElement>();

        // Map workspace fields to strategy config fields
        if (wsConfig.TryGetValue("betAmount", out var bet))
            stratConfig["orderSize"] = bet;
        if (wsConfig.TryGetValue("useMartingale", out var v))
            stratConfig["useMartingale"] = v;
        if (wsConfig.TryGetValue("martingaleCoeff", out v))
            stratConfig["martingaleCoeff"] = v;
        if (wsConfig.TryGetValue("useSteppedMartingale", out v))
            stratConfig["useSteppedMartingale"] = v;
        if (wsConfig.TryGetValue("martingaleStep", out v))
            stratConfig["martingaleStep"] = v;
        if (wsConfig.TryGetValue("onlyLong", out v))
            stratConfig["onlyLong"] = v;
        if (wsConfig.TryGetValue("onlyShort", out v))
            stratConfig["onlyShort"] = v;
        if (wsConfig.TryGetValue("useDrawdownScale", out v))
            stratConfig["useDrawdownScale"] = v;
        if (wsConfig.TryGetValue("drawdownBalance", out v))
            stratConfig["drawdownBalance"] = v;
        if (wsConfig.TryGetValue("drawdownPercent", out v))
            stratConfig["drawdownPercent"] = v;
        if (wsConfig.TryGetValue("gridLotSize", out v))
            stratConfig["gridLotSize"] = v;
        if (wsConfig.TryGetValue("drawdownTarget", out v))
            stratConfig["drawdownTarget"] = v;
        if (wsConfig.TryGetValue("drawdownMaxSteps", out v))
            stratConfig["drawdownMaxSteps"] = v;

        return JsonSerializer.Serialize(stratConfig);
    }

    [HttpPost("{id:guid}/stop")]
    public async Task<IActionResult> Stop(Guid id)
    {
        var strategy = await _db.Strategies
            .Include(s => s.Account).ThenInclude(a => a.AccountProxies).ThenInclude(ap => ap.Proxy)
            .FirstOrDefaultAsync(s => s.Id == id && s.Account.UserId == GetUserId());

        if (strategy == null)
            return NotFound();

        // MaratGGrid: a stopped bot must not leave grid limits working on the exchange.
        if (strategy.Type == StrategyTypes.MaratGGrid)
        {
            var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
            var saveOpts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            var gridState = JsonSerializer.Deserialize<EmaBounceState>(strategy.StateJson, jsonOpts);
            var gridConfig = JsonSerializer.Deserialize<EmaBounceConfig>(strategy.ConfigJson, jsonOpts);
            if (gridState != null && gridConfig != null && !string.IsNullOrEmpty(gridConfig.Symbol))
            {
                using var gridExchange = _exchangeFactory.CreateFutures(strategy.Account);
                await CancelMaratGGridOrdersAsync(strategy, gridExchange, gridConfig.Symbol, gridState, gridConfig);
                strategy.StateJson = JsonSerializer.Serialize(gridState, saveOpts);
            }
        }

        // SpotPingPong: cancel every resting buy/sell, keep the coins (the state remembers them).
        if (strategy.Type == StrategyTypes.SpotPingPong)
        {
            try { await _spotPingPongHandler.CancelAllOrdersAsync(strategy, HttpContext.RequestAborted); }
            catch (Exception ex)
            {
                return StatusCode(502, new { message = $"Не удалось отменить ордера на бирже: {ex.Message}. Бот не остановлен." });
            }
        }

        strategy.Status = StrategyStatus.Stopped;
        await _db.SaveChangesAsync();

        return Ok(new { message = "Strategy stopped", status = strategy.Status.ToString() });
    }

    // Pause: Running â†’ Paused. Worker dispatch filters Status == Running so the handler tick
    // stops naturally; nothing is cancelled on the exchange (TP and DCA limits keep living).
    // State (Batches, DcaOrders, AnchorPriceâ€¦) is left intact â€” critical difference vs Stop+Start
    // which would have Start clear Batches/DcaOrders and then trip SyncFromExchangeOnStartup.
    [HttpPost("{id:guid}/pause")]
    public async Task<IActionResult> Pause(Guid id)
    {
        var strategy = await _db.Strategies
            .FirstOrDefaultAsync(s => s.Id == id && s.Account.UserId == GetUserId());

        if (strategy == null) return NotFound();

        if (strategy.Status == StrategyStatus.Paused)
            return Ok(new { message = "Strategy already paused", status = strategy.Status.ToString() });

        if (strategy.Status != StrategyStatus.Running)
            return BadRequest(new { message = "ĐśĐľĐ¶Đ˝Đľ ŃŃ‚Đ°Đ˛Đ¸Ń‚ŃŚ Đ˝Đ° ĐżĐ°ŃĐ·Ń Ń‚ĐľĐ»ŃŚĐşĐľ Đ·Đ°ĐżŃŃ‰ĐµĐ˝Đ˝ĐľĐłĐľ Đ±ĐľŃ‚Đ°." });

        strategy.Status = StrategyStatus.Paused;
        await _db.SaveChangesAsync();

        return Ok(new { message = "Strategy paused", status = strategy.Status.ToString() });
    }

    // Resume: Paused â†’ Running. Unlike Start, does NOT reset StateJson â€” the same grid
    // (batches + anchor + per-batch TPs) continues from where Pause stopped. On the next
    // handler tick, HealMissingDcas re-reads ConfigJson and places DCAs for any free slot
    // inside the (possibly widened) range; HealMissingTps does the same for TPs.
    [HttpPost("{id:guid}/resume")]
    public async Task<IActionResult> Resume(Guid id)
    {
        var strategy = await _db.Strategies
            .FirstOrDefaultAsync(s => s.Id == id && s.Account.UserId == GetUserId());

        if (strategy == null) return NotFound();

        if (strategy.Status == StrategyStatus.Running)
            return Ok(new { message = "Strategy already running", status = strategy.Status.ToString() });

        if (strategy.Status != StrategyStatus.Paused)
            return BadRequest(new { message = "Đ’ĐľĐ·ĐľĐ±Đ˝ĐľĐ˛Đ¸Ń‚ŃŚ ĐĽĐľĐ¶Đ˝Đľ Ń‚ĐľĐ»ŃŚĐşĐľ Đ±ĐľŃ‚Đ° Đ˝Đ° ĐżĐ°ŃĐ·Đµ." });

        strategy.Status = StrategyStatus.Running;
        await _db.SaveChangesAsync();

        return Ok(new { message = "Strategy resumed", status = strategy.Status.ToString() });
    }

    // Live-tune GridFloat Tiers while paused. Only the tier list is mutable here â€”
    // changing Symbol/Direction/DcaStepPercent/Timeframe mid-grid would break the
    // LevelIdxâ†”fillPrice correspondence of existing batches and is therefore disallowed
    // (use Stop â†’ Edit â†’ Start for a fresh start with new params).
    //
    // Widening the outermost tier (or appending new tiers) adds slots beyond the existing
    // ones â€” HealMissingDcas places them on the next tick after Resume. Narrowing is allowed
    // too: existing batches outside the new range stay alive with their TPs, but no fresh
    // DCAs get placed past the new bound. Changing a tier's SizeUsdt only affects new fills
    // â€” already-placed limits keep their original qty until they get cancelled/refilled.
    //
    // Static-range bound is re-anchored on widening: when the new outermost tier's
    // UpToPercent exceeds the old one and the bot is in static mode with an initialized
    // bound, recompute StaticLowerBound/StaticUpperBound against the *current* anchor and
    // the new maxTierPct so HealMissingDcas can actually reach the new outer levels.
    // Without this, the frozen bound from the first anchor of the session caps the ladder
    // at the old depth no matter how many new tiers are added.
    [HttpPatch("{id:guid}/grid-float/tiers")]
    public async Task<IActionResult> UpdateGridFloatTiers(Guid id, [FromBody] UpdateGridFloatTiersRequest request)
    {
        var strategy = await _db.Strategies
            .FirstOrDefaultAsync(s => s.Id == id && s.Account.UserId == GetUserId());

        if (strategy == null) return NotFound();

        if (strategy.Type != StrategyTypes.GridFloat)
            return BadRequest(new { message = "Đ­Ń‚Đ° ĐľĐżĐµŃ€Đ°Ń†Đ¸ŃŹ Đ´ĐľŃŃ‚ŃĐżĐ˝Đ° Ń‚ĐľĐ»ŃŚĐşĐľ Đ´Đ»ŃŹ ŃŃ‚Ń€Đ°Ń‚ĐµĐłĐ¸Đą GridFloat." });

        if (strategy.Status != StrategyStatus.Paused)
            return BadRequest(new { message = "Đ‘ĐľŃ‚ Đ´ĐľĐ»Đ¶ĐµĐ˝ Đ±Ń‹Ń‚ŃŚ Đ˝Đ° ĐżĐ°ŃĐ·Đµ Đ´Đ»ŃŹ Đ¸Đ·ĐĽĐµĐ˝ĐµĐ˝Đ¸ŃŹ ĐżĐ°Ń€Đ°ĐĽĐµŃ‚Ń€ĐľĐ˛." });

        if (request.Tiers == null || request.Tiers.Count == 0)
            return BadRequest(new { message = "Đ”ĐľĐ»Đ¶ĐµĐ˝ Đ±Ń‹Ń‚ŃŚ Ń…ĐľŃ‚ŃŹ Đ±Ń‹ ĐľĐ´Đ¸Đ˝ ŃŹŃ€ŃŃ." });

        if (request.Tiers.Any(t => t.UpToPercent <= 0 || t.SizeUsdt <= 0))
            return BadRequest(new { message = "ĐšĐ°Đ¶Đ´Ń‹Đą ŃŹŃ€ŃŃ: upToPercent > 0 Đ¸ sizeUsdt > 0." });

        if (request.Tiers.Any(t => t.DcaStepPercent is <= 0 || t.TpStepPercent is <= 0))
            return BadRequest(new { message = "Đ•ŃĐ»Đ¸ ŃĐşĐ°Đ·Đ°Đ˝ per-tier ŃĐ°Đł DCA / TP, ĐľĐ˝ Đ´ĐľĐ»Đ¶ĐµĐ˝ Đ±Ń‹Ń‚ŃŚ > 0." });

        var sorted = request.Tiers.OrderBy(t => t.UpToPercent).ToList();
        for (int i = 1; i < sorted.Count; i++)
        {
            if (sorted[i].UpToPercent <= sorted[i - 1].UpToPercent)
                return BadRequest(new { message = "ĐŻŃ€ŃŃŃ‹ Đ´ĐľĐ»Đ¶Đ˝Ń‹ Đ¸ĐĽĐµŃ‚ŃŚ ŃŃ‚Ń€ĐľĐłĐľ Đ˛ĐľĐ·Ń€Đ°ŃŃ‚Đ°ŃŽŃ‰Đ¸Đµ upToPercent." });
        }

        var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var config = JsonSerializer.Deserialize<GridFloatConfig>(strategy.ConfigJson, jsonOpts);
        if (config == null)
            return BadRequest(new { message = "ĐťĐµ ŃĐ´Đ°Đ»ĐľŃŃŚ ĐżŃ€ĐľŃ‡Đ¸Ń‚Đ°Ń‚ŃŚ ConfigJson ŃŃ‚Ń€Đ°Ń‚ĐµĐłĐ¸Đ¸." });

        // Outermost tier must accommodate at least one DCA level at its own effective step
        // (per-tier override or global default).
        var outerStep = sorted[^1].DcaStepPercent is > 0 ? sorted[^1].DcaStepPercent!.Value : config.DcaStepPercent;
        var outerSpan = sorted[^1].UpToPercent - (sorted.Count > 1 ? sorted[^2].UpToPercent : 0m);
        if (outerSpan < outerStep)
            return BadRequest(new { message = $"Đ’Đ˝ĐµŃĐ˝Đ¸Đą ŃŹŃ€ŃŃ ({outerSpan}% ĐľŃ‚ ĐżŃ€ĐµĐ´Ń‹Đ´ŃŃ‰ĐµĐą ĐłŃ€Đ°Đ˝Đ¸Ń†Ń‹) Đ´ĐľĐ»Đ¶ĐµĐ˝ Đ±Ń‹Ń‚ŃŚ â‰Ą ĐµĐłĐľ ŃĐ°ĐłĐ° DCA ({outerStep}%)." });

        // Compute old outer-tier extent before mutation so we can detect widening below.
        // Mirrors NormalizeTiers fallback: if Tiers is empty/null, use legacy RangePercent.
        var oldMaxTierPct = (config.Tiers != null && config.Tiers.Count > 0)
            ? config.Tiers.Max(t => t.UpToPercent)
            : (config.RangePercent ?? 0m);
        var newMaxTierPct = sorted[^1].UpToPercent;

        // Mutate only Tiers â€” everything else stays exactly as user configured it. Clear any
        // legacy single-tier fields so they can't shadow the new list on the next read.
        var configDict = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(strategy.ConfigJson, jsonOpts)
                         ?? new Dictionary<string, JsonElement>();
        configDict["tiers"] = JsonSerializer.SerializeToElement(sorted, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });
        configDict.Remove("baseSizeUsdt");
        configDict.Remove("rangePercent");
        strategy.ConfigJson = JsonSerializer.Serialize(configDict);

        // Re-anchor the static bound on widening. Skip narrowing â€” existing batches outside
        // the new outer tier stay alive (per the comment above) and a tighter bound would
        // never benefit them.
        bool boundRecomputed = false;
        decimal? newBound = null;
        if (config.UseStaticRange && newMaxTierPct > oldMaxTierPct
            && !string.IsNullOrEmpty(strategy.StateJson) && strategy.StateJson != "{}")
        {
            var state = JsonSerializer.Deserialize<GridFloatState>(strategy.StateJson, jsonOpts);
            if (state != null && state.StaticBoundsInitialized && state.AnchorPrice > 0)
            {
                if (state.IsLong)
                {
                    state.StaticLowerBound = state.AnchorPrice * (1m - newMaxTierPct / 100m);
                    newBound = state.StaticLowerBound;
                }
                else
                {
                    state.StaticUpperBound = state.AnchorPrice * (1m + newMaxTierPct / 100m);
                    newBound = state.StaticUpperBound;
                }
                strategy.StateJson = JsonSerializer.Serialize(state, new JsonSerializerOptions
                {
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase
                });
                boundRecomputed = true;
            }
        }

        await _db.SaveChangesAsync();

        // Per-tier walk: each tier produces floor((tier.UpTo - prevTop) / effectiveStep) levels.
        // Mirrors GridFloatHandler.ComputeDcaLevels so the UI preview matches reality.
        int newLevels = 0;
        decimal prevTop = 0m;
        foreach (var t in sorted)
        {
            var step = t.DcaStepPercent is > 0 ? t.DcaStepPercent!.Value : config.DcaStepPercent;
            if (step > 0)
                newLevels += (int)Math.Floor((t.UpToPercent - prevTop) / step);
            prevTop = t.UpToPercent;
        }
        return Ok(new
        {
            message = "Tiers updated",
            tiers = sorted,
            dcaSlots = newLevels,
            boundRecomputed,
            newBound
        });
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] UpdateStrategyRequest request)
    {
        var strategy = await _db.Strategies
            .Include(s => s.Account).ThenInclude(a => a.AccountProxies).ThenInclude(ap => ap.Proxy)
            .FirstOrDefaultAsync(s => s.Id == id && s.Account.UserId == GetUserId());

        if (strategy == null)
            return NotFound();

        if (strategy.Status == StrategyStatus.Running || strategy.Status == StrategyStatus.Paused)
            return BadRequest(new { message = "ĐťĐµĐ»ŃŚĐ·ŃŹ Ń€ĐµĐ´Đ°ĐşŃ‚Đ¸Ń€ĐľĐ˛Đ°Ń‚ŃŚ Đ·Đ°ĐżŃŃ‰ĐµĐ˝Đ˝ĐľĐłĐľ Đ±ĐľŃ‚Đ° Đ¸Đ»Đ¸ Đ±ĐľŃ‚Đ° Đ˝Đ° ĐżĐ°ŃĐ·Đµ. ĐˇĐ˝Đ°Ń‡Đ°Đ»Đ° ĐľŃŃ‚Đ°Đ˝ĐľĐ˛Đ¸Ń‚Đµ ĐµĐłĐľ." });

        if (ValidateSpotPingPong(strategy.Type, request.ConfigJson ?? strategy.ConfigJson, strategy.Account.ExchangeType) is { } sppError)
            return BadRequest(new { message = sppError });

        strategy.Name = request.Name;
        strategy.ConfigJson = request.ConfigJson ?? strategy.ConfigJson;
        await _db.SaveChangesAsync();

        return Ok(new { message = "Strategy updated", strategy.Id, strategy.Name });
    }

    // Opt-out from the public "top bots" leaderboard. Safe while running — display-only flag.
    [HttpPatch("{id:guid}/top-visibility")]
    public async Task<IActionResult> SetTopVisibility(
        Guid id, [FromBody] SetTopVisibilityRequest request, [FromServices] TopBotsService topBots)
    {
        var strategy = await _db.Strategies
            .FirstOrDefaultAsync(s => s.Id == id && s.Account.UserId == GetUserId());

        if (strategy == null) return NotFound();

        strategy.HideFromTop = request.HideFromTop;
        await _db.SaveChangesAsync();
        topBots.Invalidate();

        return Ok(new { hideFromTop = strategy.HideFromTop });
    }

    [HttpPatch("{id:guid}/telegram-bot")]
    public async Task<IActionResult> SetTelegramBot(Guid id, [FromBody] SetTelegramBotRequest request)
    {
        var strategy = await _db.Strategies
            .FirstOrDefaultAsync(s => s.Id == id && s.Account.UserId == GetUserId());

        if (strategy == null) return NotFound();

        if (request.TelegramBotId.HasValue)
        {
            var bot = await _db.TelegramBots.FirstOrDefaultAsync(b => b.Id == request.TelegramBotId.Value && b.UserId == GetUserId());
            if (bot == null) return BadRequest(new { message = "Telegram bot not found" });
        }

        strategy.TelegramBotId = request.TelegramBotId;
        await _db.SaveChangesAsync();

        return Ok(new { message = "Telegram bot updated", telegramBotId = strategy.TelegramBotId });
    }

    // Inline take-profit patch â€” safe to run while the bot is Active because TP fields only
    // change the threshold checked by the worker each tick, never any open orders/positions.
    // JsonNode-based patching so any strategy whose Config DTO has takeProfitEnabled /
    // takeProfitTargetUsd fields can use this endpoint (SmartGridHedge, GridFloat, â€¦).
    [HttpPatch("{id:guid}/take-profit")]
    public async Task<IActionResult> SetTakeProfit(Guid id, [FromBody] SetTakeProfitRequest request)
    {
        var strategy = await _db.Strategies
            .FirstOrDefaultAsync(s => s.Id == id && s.Account.UserId == GetUserId());

        if (strategy == null) return NotFound();
        if (strategy.Type != StrategyTypes.SmartGridHedge && strategy.Type != StrategyTypes.GridFloat)
            return BadRequest(new { message = "Take-profit is only supported on SmartGridHedge and GridFloat strategies" });
        if (request.Enabled && !(request.TargetUsd > 0m))
            return BadRequest(new { message = "Take-profit target must be > 0 USDT" });

        var node = string.IsNullOrWhiteSpace(strategy.ConfigJson)
            ? new System.Text.Json.Nodes.JsonObject()
            : System.Text.Json.Nodes.JsonNode.Parse(strategy.ConfigJson) as System.Text.Json.Nodes.JsonObject
              ?? new System.Text.Json.Nodes.JsonObject();
        node["takeProfitEnabled"] = request.Enabled;
        node["takeProfitTargetUsd"] = request.TargetUsd;
        strategy.ConfigJson = node.ToJsonString();
        await _db.SaveChangesAsync();

        return Ok(new
        {
            message = "Take-profit updated",
            takeProfitEnabled = request.Enabled,
            takeProfitTargetUsd = request.TargetUsd
        });
    }

    [HttpPost("{id:guid}/close-position")]
    public async Task<IActionResult> ClosePosition(Guid id)
    {
        var strategy = await _db.Strategies
            .Include(s => s.Account).ThenInclude(a => a.AccountProxies).ThenInclude(ap => ap.Proxy)
            .FirstOrDefaultAsync(s => s.Id == id && s.Account.UserId == GetUserId());

        if (strategy == null)
            return NotFound();

        if (string.IsNullOrEmpty(strategy.StateJson) || strategy.StateJson == "{}")
            return BadRequest(new { message = "ĐťĐµŃ‚ ĐľŃ‚ĐşŃ€Ń‹Ń‚ĐľĐą ĐżĐľĐ·Đ¸Ń†Đ¸Đ¸" });

        var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var saveOpts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        // --- SpotPingPong path: cancel everything, market-sell all held coins, stop the bot ---
        if (strategy.Type == StrategyTypes.SpotPingPong)
        {
            var sppResult = await _spotPingPongHandler.ForceCloseAsync(strategy, HttpContext.RequestAborted);
            if (!sppResult.Ok)
                return BadRequest(new { message = sppResult.Message });

            return Ok(new
            {
                message = sppResult.Message,
                details = new[]
                {
                    $"SpotPingPong closed: orders cancelled={sppResult.CancelledOrders}, " +
                    $"sold={Math.Round(sppResult.SoldQty, 8)}, PnL=${Math.Round(sppResult.PnlUsd, 2)}"
                }
            });
        }

        if (strategy.Type == StrategyTypes.HuntingFunding)
        {
            var hfState = JsonSerializer.Deserialize<HuntingFundingState>(strategy.StateJson, jsonOpts);

            if (hfState == null ||
                (hfState.Phase != HuntingFundingPhase.InPosition && hfState.Phase != HuntingFundingPhase.OrdersPlaced))
                return BadRequest(new { message = "ĐťĐµŃ‚ ĐľŃ‚ĐşŃ€Ń‹Ń‚ĐľĐą ĐżĐľĐ·Đ¸Ń†Đ¸Đ¸" });

            var hfConfig = JsonSerializer.Deserialize<HuntingFundingConfig>(strategy.ConfigJson, jsonOpts);
            var symbol = hfConfig?.Symbol ?? JsonSerializer.Deserialize<JsonElement>(strategy.ConfigJson).GetProperty("symbol").GetString()!;

            using var exchange = _exchangeFactory.CreateFutures(strategy.Account);

            // Cancel all open orders first
            await exchange.CancelAllOrdersAsync(symbol);

            // Get real position from exchange
            var side = hfState.Direction ?? "Long";
            var exchangePos = await exchange.GetPositionAsync(symbol, side);

            decimal quantity;
            decimal avgEntry;
            decimal totalUsdt;

            if (exchangePos != null && exchangePos.Quantity > 0)
            {
                quantity = exchangePos.Quantity;
                avgEntry = exchangePos.EntryPrice;
                totalUsdt = quantity * avgEntry;
            }
            else if (hfState.TotalFilledQuantity > 0)
            {
                // Fallback to tracked data
                quantity = hfState.TotalFilledQuantity!.Value;
                avgEntry = hfState.AvgEntryPrice ?? 0m;
                totalUsdt = hfState.TotalFilledUsdt ?? 0m;
            }
            else
            {
                // No position found anywhere â€” just reset state
                hfState.Phase = HuntingFundingPhase.Cooldown;
                hfState.PlacedOrders = new List<PlacedOrderInfo>();
                hfState.RemainingOrdersCancelled = true;
                strategy.StateJson = JsonSerializer.Serialize(hfState, saveOpts);
                await _db.SaveChangesAsync();
                return Ok(new { message = "ĐźĐľĐ·Đ¸Ń†Đ¸ŃŹ Đ˝Đµ Đ˝Đ°ĐąĐ´ĐµĐ˝Đ° Đ˝Đ° Đ±Đ¸Ń€Đ¶Đµ, ĐľŃ€Đ´ĐµŃ€Đ° ĐľŃ‚ĐĽĐµĐ˝ĐµĐ˝Ń‹, ŃĐľŃŃ‚ĐľŃŹĐ˝Đ¸Đµ ŃĐ±Ń€ĐľŃĐµĐ˝Đľ" });
            }

            var currentPrice = await exchange.GetTickerPriceAsync(symbol);

            OrderResultDto closeResult;
            string closeSide;
            if (hfState.Direction == "Long")
            {
                closeResult = await exchange.CloseLongAsync(symbol, quantity);
                closeSide = "Sell";
            }
            else
            {
                closeResult = await exchange.CloseShortAsync(symbol, quantity);
                closeSide = "Buy";
            }

            var closePrice = currentPrice ?? avgEntry;
            decimal pnlPercent = 0m;
            if (avgEntry > 0)
            {
                pnlPercent = hfState.Direction == "Long"
                    ? (closePrice - avgEntry) / avgEntry * 100m
                    : (avgEntry - closePrice) / avgEntry * 100m;
            }
            var pnlDollar = totalUsdt * pnlPercent / 100m;
            var commission = totalUsdt * 2m * 0.0005m;
            var netPnl = pnlDollar - commission;

            _db.Trades.Add(new Trade
            {
                Id = Guid.NewGuid(),
                StrategyId = strategy.Id,
                AccountId = strategy.AccountId,
                ExchangeOrderId = closeResult.OrderId ?? "",
                Symbol = symbol,
                Side = closeSide,
                Quantity = quantity,
                Price = closePrice,
                Status = "ManualClose",
                ExecutedAt = DateTime.UtcNow,
                PnlDollar = netPnl,
                Commission = commission
            });

            _db.StrategyLogs.Add(new StrategyLog
            {
                Id = Guid.NewGuid(),
                StrategyId = strategy.Id,
                Level = "Info",
                Message = $"{hfState.Direction?.ToUpper()} Đ·Đ°ĐşŃ€Ń‹Ń‚ Đ˛Ń€ŃŃ‡Đ˝ŃŃŽ (HuntingFunding): Ń†ĐµĐ˝Đ°={Math.Round(closePrice, 6)}, Đ˛Ń…ĐľĐ´={Math.Round(avgEntry, 6)}, qty={Math.Round(quantity, 6)}, PnL={Math.Round(pnlPercent, 4)}% (${Math.Round(netPnl, 2)})",
                CreatedAt = DateTime.UtcNow
            });

            // Reset position data, enter cooldown
            var closedDirection = hfState.Direction;
            hfState.Phase = HuntingFundingPhase.Cooldown;
            hfState.AvgEntryPrice = null;
            hfState.TotalFilledQuantity = null;
            hfState.TotalFilledUsdt = null;
            hfState.TakeProfit = null;
            hfState.StopLoss = null;
            hfState.PositionOpenedAt = null;
            hfState.PlacedOrders = new List<PlacedOrderInfo>();
            hfState.RemainingOrdersCancelled = true;
            hfState.LastPrice = null;
            hfState.CycleTotalPnl += netPnl;

            strategy.StateJson = JsonSerializer.Serialize(hfState, saveOpts);
            await _db.SaveChangesAsync();

            return Ok(new { message = "ĐźĐľĐ·Đ¸Ń†Đ¸ŃŹ Đ·Đ°ĐşŃ€Ń‹Ń‚Đ° ĐżĐľ Ń€Ń‹Đ˝ĐşŃ", details = new[] { $"{closedDirection} closed: qty={Math.Round(quantity, 6)}, price={Math.Round(closePrice, 6)}, PnL=${Math.Round(netPnl, 2)}" } });
        }

        // --- SmaDca path ---
        if (strategy.Type == StrategyTypes.SmaDca)
        {
            var smaState = JsonSerializer.Deserialize<SmaDcaState>(strategy.StateJson, jsonOpts);
            if (smaState == null || !smaState.InPosition || smaState.TotalQuantity <= 0)
                return BadRequest(new { message = "ĐťĐµŃ‚ ĐľŃ‚ĐşŃ€Ń‹Ń‚ĐľĐą ĐżĐľĐ·Đ¸Ń†Đ¸Đ¸" });

            var smaConfig = JsonSerializer.Deserialize<SmaDcaConfig>(strategy.ConfigJson, jsonOpts);
            if (smaConfig == null || string.IsNullOrEmpty(smaConfig.Symbol))
                return BadRequest(new { message = "ĐťĐµĐşĐľŃ€Ń€ĐµĐşŃ‚Đ˝Đ°ŃŹ ĐşĐľĐ˝Ń„Đ¸ĐłŃŃ€Đ°Ń†Đ¸ŃŹ (symbol ĐżŃŃŃ‚)" });

            using var smaExchange = _exchangeFactory.CreateFutures(strategy.Account);

            // Cancel any TP/Entry/DCA limits before market-closing.
            try { await smaExchange.CancelAllOrdersAsync(smaConfig.Symbol); } catch { }

            var smaCurrentPrice = await smaExchange.GetTickerPriceAsync(smaConfig.Symbol);

            OrderResultDto smaResult;
            string smaCloseSide;
            if (smaState.IsLong)
            {
                smaResult = await smaExchange.CloseLongAsync(smaConfig.Symbol, smaState.TotalQuantity);
                smaCloseSide = "Sell";
            }
            else
            {
                smaResult = await smaExchange.CloseShortAsync(smaConfig.Symbol, smaState.TotalQuantity);
                smaCloseSide = "Buy";
            }

            var smaClosePrice = smaCurrentPrice ?? smaState.AverageEntryPrice;
            var smaPnlPct = smaState.AverageEntryPrice > 0
                ? (smaState.IsLong
                    ? (smaClosePrice - smaState.AverageEntryPrice) / smaState.AverageEntryPrice * 100m
                    : (smaState.AverageEntryPrice - smaClosePrice) / smaState.AverageEntryPrice * 100m)
                : 0m;
            var smaGrossPnl = smaState.TotalCost * smaPnlPct / 100m;
            var smaCommission = smaState.TotalCost * 2m * 0.0005m;
            var smaNetPnl = smaGrossPnl - smaCommission;
            var smaDirection = smaState.IsLong ? "Long" : "Short";

            _db.Trades.Add(new Trade
            {
                Id = Guid.NewGuid(),
                StrategyId = strategy.Id,
                AccountId = strategy.AccountId,
                ExchangeOrderId = smaResult.OrderId ?? "",
                Symbol = smaConfig.Symbol,
                Side = smaCloseSide,
                Quantity = smaState.TotalQuantity,
                Price = smaClosePrice,
                Status = "ManualClose",
                ExecutedAt = DateTime.UtcNow,
                PnlDollar = smaNetPnl,
                Commission = smaCommission
            });

            _db.StrategyLogs.Add(new StrategyLog
            {
                Id = Guid.NewGuid(),
                StrategyId = strategy.Id,
                Level = "Info",
                Message = $"{smaDirection.ToUpper()} Đ·Đ°ĐşŃ€Ń‹Ń‚ Đ˛Ń€ŃŃ‡Đ˝ŃŃŽ (SmaDca): Ń†ĐµĐ˝Đ°={Math.Round(smaClosePrice, 6)}, " +
                          $"Đ˛Ń…ĐľĐ´={Math.Round(smaState.AverageEntryPrice, 6)}, qty={Math.Round(smaState.TotalQuantity, 6)}, " +
                          $"PnL={Math.Round(smaPnlPct, 4)}% (${Math.Round(smaNetPnl, 2)}, ĐşĐľĐĽĐ¸ŃŃĐ¸ŃŹâ‰${Math.Round(smaCommission, 4)})",
                CreatedAt = DateTime.UtcNow
            });

            // Reset position state â€” mirrors SmaDcaHandler.ResetPositionState. SkipNextCandle prevents
            // an instant re-entry on the same bar; StateInitialized is preserved so restart-sync
            // doesn't re-fire.
            var smaClosedQty = smaState.TotalQuantity;
            smaState.RealizedPnlDollar += smaNetPnl;
            smaState.InPosition = false;
            smaState.TotalQuantity = 0;
            smaState.TotalCost = 0;
            smaState.AverageEntryPrice = 0;
            smaState.CurrentTakeProfit = 0;
            smaState.DcaLevel = 0;
            smaState.LastDcaPrice = 0;
            smaState.PositionOpenedAt = null;
            smaState.DcaCooldownUntil = null;
            smaState.TakeProfitOrderId = null;
            smaState.EntryOrderId = null;
            smaState.EntryOrderLimitPrice = 0;
            smaState.EntryOrderQuantity = 0;
            smaState.EntryOrderPlacedAtCandleTime = null;
            smaState.DcaOrderId = null;
            smaState.DcaOrderLimitPrice = 0;
            smaState.DcaOrderQuantity = 0;
            smaState.TpCrossedAt = null;
            smaState.SkipNextCandle = true;

            strategy.StateJson = JsonSerializer.Serialize(smaState, saveOpts);
            await _db.SaveChangesAsync();

            return Ok(new
            {
                message = "ĐźĐľĐ·Đ¸Ń†Đ¸ŃŹ Đ·Đ°ĐşŃ€Ń‹Ń‚Đ° ĐżĐľ Ń€Ń‹Đ˝ĐşŃ",
                details = new[]
                {
                    $"{smaDirection} closed: qty={Math.Round(smaClosedQty, 6)}, price={Math.Round(smaClosePrice, 6)}, PnL=${Math.Round(smaNetPnl, 2)}"
                }
            });
        }

        // --- GridFloat path ---
        if (strategy.Type == StrategyTypes.GridFloat)
        {
            var gfState = JsonSerializer.Deserialize<GridFloatState>(strategy.StateJson, jsonOpts)
                          ?? new GridFloatState();

            var gfConfig = JsonSerializer.Deserialize<GridFloatConfig>(strategy.ConfigJson, jsonOpts);
            if (gfConfig == null || string.IsNullOrEmpty(gfConfig.Symbol))
                return BadRequest(new { message = "ĐťĐµĐşĐľŃ€Ń€ĐµĐşŃ‚Đ˝Đ°ŃŹ ĐşĐľĐ˝Ń„Đ¸ĐłŃŃ€Đ°Ń†Đ¸ŃŹ (symbol ĐżŃŃŃ‚)" });

            // Direction comes from config (user intent) â€” state.IsLong defaults to false on a
            // wiped/never-opened state, which would otherwise misroute the close as Short.
            var gfDirection = gfConfig.Direction;
            var gfIsLong = gfDirection.Equals("Long", StringComparison.OrdinalIgnoreCase);

            using var gfExchange = _exchangeFactory.CreateFutures(strategy.Account);

            // Cancel every limit (TPs + DCAs) before market-closing the aggregate position.
            try { await gfExchange.CancelAllOrdersAsync(gfConfig.Symbol); } catch { }

            // Use LIVE exchange position quantity, not state-tracked sum. State can drift from
            // reality (orphan DCA fills after a partial reconcile, Fix #6 dust on partial TPs,
            // wiped state after the timestamp phantom-close bug) â€” closing state-qty would then
            // leave the difference as untracked dust on the exchange. Falling back to state-qty
            // only if the live lookup fails entirely.
            PositionDto? gfLivePos = null;
            try { gfLivePos = await gfExchange.GetPositionAsync(gfConfig.Symbol, gfDirection); }
            catch (Exception ex)
            {
                _db.StrategyLogs.Add(new StrategyLog
                {
                    Id = Guid.NewGuid(),
                    StrategyId = strategy.Id,
                    Level = "Warning",
                    Message = $"Manual close: GetPositionAsync failed ({ex.Message}) â€” fallback Đ˝Đ° state-qty",
                    CreatedAt = DateTime.UtcNow
                });
            }

            var gfStateBatches = gfState.Batches ?? new List<GridFloatBatch>();
            var gfStateQty = gfStateBatches.Sum(b => b.Qty);
            var gfStateCost = gfStateBatches.Sum(b => b.FillPrice * b.Qty);
            var totalQty = gfLivePos != null && gfLivePos.Quantity > 0 ? gfLivePos.Quantity : gfStateQty;

            if (totalQty <= 0)
                return BadRequest(new { message = "ĐťĐµŃ‚ ĐľŃ‚ĐşŃ€Ń‹Ń‚ĐľĐą ĐżĐľĐ·Đ¸Ń†Đ¸Đ¸ Đ˝Đ¸ Đ˛ state, Đ˝Đ¸ Đ˝Đ° Đ±Đ¸Ń€Đ¶Đµ" });

            // avgEntry â€” prefer state batches (multiple fill prices give a proper VWAP); fall
            // back to exchange's reported entry price when state is wiped.
            var avgEntry = gfStateQty > 0 ? gfStateCost / gfStateQty
                         : gfLivePos != null ? gfLivePos.EntryPrice
                         : 0m;
            var totalCost = avgEntry * totalQty;
            var gfCurrentPrice = await gfExchange.GetTickerPriceAsync(gfConfig.Symbol);

            OrderResultDto gfResult;
            string gfCloseSide;
            if (gfIsLong)
            {
                gfResult = await gfExchange.CloseLongAsync(gfConfig.Symbol, totalQty);
                gfCloseSide = "Sell";
            }
            else
            {
                gfResult = await gfExchange.CloseShortAsync(gfConfig.Symbol, totalQty);
                gfCloseSide = "Buy";
            }

            // Second cancel-all AFTER the market close â€” catches the race where a DCA limit
            // we just-cancelled actually filled in the few hundred ms between cancel and
            // close (Bybit doesn't strictly serialise cancel-then-market on the same symbol).
            // Without this, that fill would sit as a fresh tiny position with no state.
            try { await gfExchange.CancelAllOrdersAsync(gfConfig.Symbol); } catch { }

            var gfClosePrice = gfCurrentPrice ?? avgEntry;
            var gfPnlPct = avgEntry > 0
                ? (gfIsLong
                    ? (gfClosePrice - avgEntry) / avgEntry * 100m
                    : (avgEntry - gfClosePrice) / avgEntry * 100m)
                : 0m;
            var gfGrossPnl = totalCost * gfPnlPct / 100m;
            var gfCommission = totalCost * 2m * 0.0005m;
            var gfNetPnl = gfGrossPnl - gfCommission;

            _db.Trades.Add(new Trade
            {
                Id = Guid.NewGuid(),
                StrategyId = strategy.Id,
                AccountId = strategy.AccountId,
                ExchangeOrderId = gfResult.OrderId ?? "",
                Symbol = gfConfig.Symbol,
                Side = gfCloseSide,
                Quantity = totalQty,
                Price = gfClosePrice,
                Status = "ManualClose",
                ExecutedAt = DateTime.UtcNow,
                PnlDollar = gfNetPnl,
                Commission = gfCommission
            });

            var qtySource = gfLivePos != null && gfLivePos.Quantity > 0 ? "exchange" : "state";
            _db.StrategyLogs.Add(new StrategyLog
            {
                Id = Guid.NewGuid(),
                StrategyId = strategy.Id,
                Level = "Info",
                Message = $"{gfDirection.ToUpper()} Đ·Đ°ĐşŃ€Ń‹Ń‚ Đ˛Ń€ŃŃ‡Đ˝ŃŃŽ (GridFloat): " +
                          $"qty={Math.Round(totalQty, 6)} (Đ¸ŃŃ‚ĐľŃ‡Đ˝Đ¸Đş={qtySource}) @ {Math.Round(gfClosePrice, 6)}, " +
                          $"avg={Math.Round(avgEntry, 6)}, Đ±Đ°Ń‚Ń‡ĐµĐą={gfStateBatches.Count}, " +
                          $"PnL={Math.Round(gfPnlPct, 4)}% (${Math.Round(gfNetPnl, 2)}, ĐşĐľĐĽĐ¸ŃŃĐ¸ŃŹâ‰${Math.Round(gfCommission, 4)})",
                CreatedAt = DateTime.UtcNow
            });

            // Reset position state â€” mirrors GridFloatHandler.OnFullClose.
            gfState.RealizedPnlDollar += gfNetPnl;
            // Stake-ladder series counts manual closes too, so the reset decision stays honest.
            gfState.SeriesRealizedPnl += gfNetPnl;
            gfState.Batches ??= new List<GridFloatBatch>();
            gfState.DcaOrders ??= new List<GridFloatDcaOrder>();
            gfState.Batches.Clear();
            gfState.DcaOrders.Clear();
            gfState.AnchorPrice = 0;
            gfState.OpenAfterTime = DateTime.UtcNow;
            gfState.PlacementCooldownUntil = null;
            // Arm orphan-cancel retry â€” ProcessAsync will keep verifying the order book is
            // clean across the next ticks (defends against the race where a DCA fills between
            // our two CancelAllOrdersAsync calls).
            gfState.OrphanCancelPendingUntil = DateTime.UtcNow.AddMinutes(30);

            strategy.StateJson = JsonSerializer.Serialize(gfState, saveOpts);
            await _db.SaveChangesAsync();

            return Ok(new
            {
                message = "ĐźĐľĐ·Đ¸Ń†Đ¸ŃŹ Đ·Đ°ĐşŃ€Ń‹Ń‚Đ° ĐżĐľ Ń€Ń‹Đ˝ĐşŃ",
                details = new[]
                {
                    $"{gfDirection} closed: qty={Math.Round(totalQty, 6)} ({qtySource}), price={Math.Round(gfClosePrice, 6)}, PnL=${Math.Round(gfNetPnl, 2)}"
                }
            });
        }

        // --- GridHedge path ---
        if (strategy.Type == StrategyTypes.GridHedge)
        {
            using var ghFutures = _exchangeFactory.CreateFutures(strategy.Account);
            var ghResult = await _gridHedgeHandler.ForceCloseAsync(strategy, ghFutures, HttpContext.RequestAborted);

            if (!ghResult.Ok)
                return BadRequest(new { message = ghResult.Message });

            return Ok(new
            {
                message = ghResult.Message,
                details = new[]
                {
                    $"GridHedge closed: Đ±Đ°Ń‚Ń‡ĐµĐą={ghResult.ClosedBatches}, " +
                    $"pendingBuys={ghResult.CancelledPendings}, hedgeQty={ghResult.HedgeClosedQty}"
                }
            });
        }

        // --- SmartGridHedge path ---
        if (strategy.Type == StrategyTypes.SmartGridHedge)
        {
            using var sghFutures = _exchangeFactory.CreateFutures(strategy.Account);
            var sghResult = await _smartGridHedgeHandler.ForceCloseAsync(strategy, sghFutures, HttpContext.RequestAborted);

            if (!sghResult.Ok)
                return BadRequest(new { message = sghResult.Message });

            return Ok(new
            {
                message = sghResult.Message,
                details = new[]
                {
                    $"SmartGridHedge closed: long={Math.Round(sghResult.LongCoinsClosed, 8)} coins, " +
                    $"short={Math.Round(sghResult.ShortCoinsClosed, 8)} coins"
                }
            });
        }

        // --- EmaBounce / MaratG path ---
        var state = JsonSerializer.Deserialize<EmaBounceState>(strategy.StateJson, jsonOpts);

        if (state == null || (state.OpenLong == null && state.OpenShort == null))
            return BadRequest(new { message = "ĐťĐµŃ‚ ĐľŃ‚ĐşŃ€Ń‹Ń‚ĐľĐą ĐżĐľĐ·Đ¸Ń†Đ¸Đ¸" });

        var emaConfig = JsonSerializer.Deserialize<EmaBounceConfig>(strategy.ConfigJson, jsonOpts);
        var configEl = JsonSerializer.Deserialize<JsonElement>(strategy.ConfigJson);
        var symbol2 = configEl.GetProperty("symbol").GetString()!;

        using var exchange2 = _exchangeFactory.CreateFutures(strategy.Account);

        // Get current price for PnL calculation
        var currentPrice2 = await exchange2.GetTickerPriceAsync(symbol2);

        var results = new List<string>();
        // MaratGGrid: its resting limits go first — a buy limit left behind would reopen a
        // position, and lots whose TP filled meanwhile must not be closed a second time.
        if (strategy.Type == StrategyTypes.MaratGGrid && emaConfig != null)
            results.AddRange(await CancelMaratGGridOrdersAsync(strategy, exchange2, symbol2, state, emaConfig));

        // MaratGGrid lots live in the same one-way position as the base: close them with it and
        // book each lot separately (same fee estimate as the base below).
        var gridIsLong = state.OpenLong != null;
        var gridLots = state.GridLots.ToList();
        var gridQty = gridLots.Sum(l => l.Quantity);

        if (state.OpenLong != null)
        {
            var position = state.OpenLong;
            var result = await exchange2.CloseLongAsync(symbol2, position.Quantity + gridQty); // MaratGGrid: lots share the one-way position
            var closePrice = currentPrice2 ?? position.EntryPrice;
            var pnlPercent = (closePrice - position.EntryPrice) / position.EntryPrice * 100m;
            var pnlDollar = position.OrderSize * pnlPercent / 100m;
            var commission = position.OrderSize * 2m * 0.0005m;
            var netPnl = pnlDollar - commission;

            // Update martingale state (drawdown scale works on net PnL)
            if (emaConfig != null)
                EmaBounceHandler.UpdateMartingaleState(emaConfig, state, pnlPercent, netPnl);

            // Record trade
            _db.Trades.Add(new Trade
            {
                Id = Guid.NewGuid(),
                StrategyId = strategy.Id,
                AccountId = strategy.AccountId,
                ExchangeOrderId = result.OrderId ?? "",
                Symbol = symbol2,
                Side = "Sell",
                Quantity = position.Quantity,
                Price = closePrice,
                Status = "ManualClose",
                ExecutedAt = DateTime.UtcNow,
                PnlDollar = netPnl,
                Commission = commission
            });

            // Write log
            _db.StrategyLogs.Add(new StrategyLog
            {
                Id = Guid.NewGuid(),
                StrategyId = strategy.Id,
                Level = "Info",
                Message = $"LONG Đ·Đ°ĐşŃ€Ń‹Ń‚ Đ˛Ń€ŃŃ‡Đ˝ŃŃŽ: Ń†ĐµĐ˝Đ°={closePrice}, Đ˛Ń…ĐľĐ´={position.EntryPrice}, PnL={Math.Round(pnlPercent, 4)}% (${Math.Round(netPnl, 2)})",
                CreatedAt = DateTime.UtcNow
            });

            results.Add($"Long closed: qty={position.Quantity}, price={closePrice}, PnL=${Math.Round(netPnl, 2)}");
            state.OpenLong = null;
            state.LastPrice = null;
            state.LongCounter = 0;
            state.WaitNextCandleAfterLongClose = true;
        }

        if (state.OpenShort != null)
        {
            var position = state.OpenShort;
            var result = await exchange2.CloseShortAsync(symbol2, position.Quantity + gridQty); // MaratGGrid: lots share the one-way position
            var closePrice = currentPrice2 ?? position.EntryPrice;
            var pnlPercent = (position.EntryPrice - closePrice) / position.EntryPrice * 100m;
            var pnlDollar = position.OrderSize * pnlPercent / 100m;
            var commission = position.OrderSize * 2m * 0.0005m;
            var netPnl = pnlDollar - commission;

            // Update martingale state (drawdown scale works on net PnL)
            if (emaConfig != null)
                EmaBounceHandler.UpdateMartingaleState(emaConfig, state, pnlPercent, netPnl);

            // Record trade
            _db.Trades.Add(new Trade
            {
                Id = Guid.NewGuid(),
                StrategyId = strategy.Id,
                AccountId = strategy.AccountId,
                ExchangeOrderId = result.OrderId ?? "",
                Symbol = symbol2,
                Side = "Buy",
                Quantity = position.Quantity,
                Price = closePrice,
                Status = "ManualClose",
                ExecutedAt = DateTime.UtcNow,
                PnlDollar = netPnl,
                Commission = commission
            });

            // Write log
            _db.StrategyLogs.Add(new StrategyLog
            {
                Id = Guid.NewGuid(),
                StrategyId = strategy.Id,
                Level = "Info",
                Message = $"SHORT Đ·Đ°ĐşŃ€Ń‹Ń‚ Đ˛Ń€ŃŃ‡Đ˝ŃŃŽ: Ń†ĐµĐ˝Đ°={closePrice}, Đ˛Ń…ĐľĐ´={position.EntryPrice}, PnL={Math.Round(pnlPercent, 4)}% (${Math.Round(netPnl, 2)})",
                CreatedAt = DateTime.UtcNow
            });

            results.Add($"Short closed: qty={position.Quantity}, price={closePrice}, PnL=${Math.Round(netPnl, 2)}");
            state.OpenShort = null;
            state.LastPrice = null;
            state.ShortCounter = 0;
            state.WaitNextCandleAfterShortClose = true;
        }

        if (gridLots.Count > 0)
        {
            var gridClosePrice = currentPrice2 ?? gridLots[0].EntryPrice;
            foreach (var lot in gridLots)
            {
                var gross = gridIsLong
                    ? lot.Quantity * (gridClosePrice - lot.EntryPrice)
                    : lot.Quantity * (lot.EntryPrice - gridClosePrice);
                var commission = lot.OrderSize * 2m * 0.0005m;
                var net = gross - commission;

                state.GridRealizedPnl += net;
                state.CycleGridPnl += net;
                if (emaConfig != null)
                    EmaBounceHandler.AddSeriesPnl(emaConfig, state, net);

                _db.Trades.Add(new Trade
                {
                    Id = Guid.NewGuid(),
                    StrategyId = strategy.Id,
                    AccountId = strategy.AccountId,
                    ExchangeOrderId = "",
                    Symbol = symbol2,
                    Side = gridIsLong ? "Sell" : "Buy",
                    Quantity = lot.Quantity,
                    Price = gridClosePrice,
                    Status = "GridManualClose",
                    ExecutedAt = DateTime.UtcNow,
                    PnlDollar = net,
                    Commission = commission
                });
                results.Add($"Grid lot L{lot.Level} closed: qty={lot.Quantity}, price={gridClosePrice}, PnL=${Math.Round(net, 2)}");
            }

            _db.StrategyLogs.Add(new StrategyLog
            {
                Id = Guid.NewGuid(),
                StrategyId = strategy.Id,
                Level = "Info",
                Message = $"Сетка: закрыто вручную лотов: {gridLots.Count}, цена={gridClosePrice}, сетка за цикл=${Math.Round(state.CycleGridPnl, 2)}",
                CreatedAt = DateTime.UtcNow
            });

            state.GridLots.Clear();
            state.GridPendingOrders.Clear();
            state.GridStarterReopenAt = null;
            state.GridRetryAfter = null;
        }

        // Recompute next order size with proper martingale calculation
        if (emaConfig != null)
        {
            state.NextOrderSize = EmaBounceHandler.GetCurrentOrderSize(emaConfig, state).orderSize;
            state.NextGridLotSize = EmaBounceHandler.GetCurrentGridLotSize(emaConfig, state);
        }

        strategy.StateJson = JsonSerializer.Serialize(state, saveOpts);
        await _db.SaveChangesAsync();

        return Ok(new { message = "ĐźĐľĐ·Đ¸Ń†Đ¸ŃŹ Đ·Đ°ĐşŃ€Ń‹Ń‚Đ° ĐżĐľ Ń€Ń‹Đ˝ĐşŃ", details = results });
    }

    /// <summary>
    /// MaratGGrid: cancels the bot's resting grid limits and books lot take-profits that filled
    /// before the cancel (state is mutated; the caller saves it). Returns lines for the response.
    /// </summary>
    private async Task<List<string>> CancelMaratGGridOrdersAsync(Strategy strategy, IFuturesExchangeService exchange,
        string symbol, EmaBounceState state, EmaBounceConfig config)
    {
        var lines = new List<string>();
        if (state.GridPendingOrders.Count == 0 && state.GridLots.All(l => l.TpOrderId == null))
            return lines;

        var isLong = state.OpenShort == null;
        var cancel = await EmaBounceHandler.CancelGridOrdersOverRestAsync(exchange, symbol, state, config.GridStepPercent);

        foreach (var (part, price, fee, orderId) in cancel.TpFills)
        {
            var gross = isLong ? part.Quantity * (price - part.EntryPrice) : part.Quantity * (part.EntryPrice - price);
            var commission = (part.EntryFee ?? part.EntryPrice * part.Quantity * exchange.TakerFeeRate) + fee;
            var net = gross - commission;

            state.GridRealizedPnl += net;
            state.CycleGridPnl += net;
            state.GridLotsClosed++;
            EmaBounceHandler.AddSeriesPnl(config, state, net);

            _db.Trades.Add(new Trade
            {
                Id = Guid.NewGuid(),
                StrategyId = strategy.Id,
                AccountId = strategy.AccountId,
                ExchangeOrderId = orderId,
                Symbol = symbol,
                Side = isLong ? "Sell" : "Buy",
                Quantity = part.Quantity,
                Price = price,
                Status = "GridTP",
                ExecutedAt = DateTime.UtcNow,
                PnlDollar = net,
                Commission = commission
            });
            lines.Add($"Grid lot L{part.Level} TP filled before cancel: qty={part.Quantity}, price={price}, PnL=${Math.Round(net, 2)}");
        }

        var message = $"Сетка: сняты лимитные ордера; TP исполнено до снятия: {cancel.TpFills.Count}" +
                      (cancel.Unsettled > 0 ? $"; не подтверждено {cancel.Unsettled} — отправлена отмена всех ордеров по {symbol}, проверьте биржу" : "");
        _db.StrategyLogs.Add(new StrategyLog
        {
            Id = Guid.NewGuid(),
            StrategyId = strategy.Id,
            Level = cancel.Unsettled > 0 ? "Warning" : "Info",
            Message = message,
            CreatedAt = DateTime.UtcNow
        });
        lines.Add(message);
        return lines;
    }

    [HttpPost("{id:guid}/reset-losses")]
    public async Task<IActionResult> ResetLosses(Guid id)
    {
        var strategy = await _db.Strategies
            .Include(s => s.Account).ThenInclude(a => a.AccountProxies).ThenInclude(ap => ap.Proxy)
            .FirstOrDefaultAsync(s => s.Id == id && s.Account.UserId == GetUserId());

        if (strategy == null)
            return NotFound();

        if (string.IsNullOrEmpty(strategy.StateJson) || strategy.StateJson == "{}")
            return Ok(new { message = "ĐťĐµŃ‡ĐµĐłĐľ ŃĐ±Ń€Đ°ŃŃ‹Đ˛Đ°Ń‚ŃŚ", consecutiveLosses = 0 });

        var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var state = JsonSerializer.Deserialize<EmaBounceState>(strategy.StateJson, jsonOpts);

        if (state == null)
            return Ok(new { message = "ĐťĐµŃ‡ĐµĐłĐľ ŃĐ±Ń€Đ°ŃŃ‹Đ˛Đ°Ń‚ŃŚ", consecutiveLosses = 0 });

        state.ConsecutiveLosses = 0;
        strategy.StateJson = JsonSerializer.Serialize(state, jsonOpts);
        await _db.SaveChangesAsync();

        return Ok(new { message = "ĐŁĐ±Ń‹Ń‚ĐşĐ¸ ŃĐ±Ń€ĐľŃĐµĐ˝Ń‹", consecutiveLosses = 0 });
    }

    [HttpGet("{id:guid}/chart")]
    public async Task<IActionResult> GetChart(Guid id, [FromQuery] int limit = 300, [FromQuery] string? timeframe = null)
    {
        var strategy = await _db.Strategies
            .Include(s => s.Account).ThenInclude(a => a.AccountProxies).ThenInclude(ap => ap.Proxy)
            .FirstOrDefaultAsync(s => s.Id == id && s.Account.UserId == GetUserId());

        if (strategy == null) return NotFound();

        var jsonOpts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
        var config = JsonSerializer.Deserialize<EmaBounceConfig>(strategy.ConfigJson, jsonOpts);

        // Resolve the traded symbol per strategy type. Most configs expose "symbol",
        // but GridHedge uses "gridSymbol" instead — fall back to it so its chart works too.
        var symbol = config?.Symbol;
        if (string.IsNullOrEmpty(symbol))
        {
            try
            {
                var configEl = JsonSerializer.Deserialize<JsonElement>(strategy.ConfigJson);
                if (configEl.TryGetProperty("gridSymbol", out var gs) && gs.ValueKind == JsonValueKind.String)
                    symbol = gs.GetString();
            }
            catch { }
        }

        if (string.IsNullOrEmpty(symbol))
            return BadRequest(new { message = "Invalid config" });

        // Strategies without a timeframe (HuntingFunding/grids) fall back to 1h just for viewing.
        var resolvedTf = string.IsNullOrEmpty(config?.Timeframe) ? "1h" : config.Timeframe;

        // Optional view-only timeframe override from the chart modal — validated against a
        // whitelist so we never forward arbitrary strings to the exchange. Does NOT change config.
        var allowedTfs = new[] { "1m", "5m", "15m", "30m", "1h", "4h", "1d" };
        if (!string.IsNullOrEmpty(timeframe) && allowedTfs.Contains(timeframe))
            resolvedTf = timeframe;

        if (limit < 1) limit = 1;
        if (limit > 1000) limit = 1000;

        try
        {
            List<CandleDto> candles;
            if (strategy.Type == StrategyTypes.SpotPingPong)
            {
                // Spot strategy: the futures feed has no bars for spot-only pairs.
                using var spot = _exchangeFactory.CreateSpot(strategy.Account);
                candles = await spot.GetKlinesAsync(SymbolHelper.NormalizeSymbol(symbol), resolvedTf, limit);
            }
            else
            {
                using var exchange = _exchangeFactory.CreateFutures(strategy.Account);
                candles = await exchange.GetKlinesAsync(symbol, resolvedTf, limit);
            }

            // The MA overlay is only meaningful for the EMA/SMA bounce strategy (MaratG).
            // For every other strategy type we return bare candles — no misleading indicator line.
            var indicatorPoints = new List<object>();
            if ((strategy.Type == StrategyTypes.MaratG || strategy.Type == StrategyTypes.MaratGGrid) && config != null)
            {
                var closePrices = candles.Select(c => c.Close).ToArray();
                var maValues = config.IndicatorType.Equals("SMA", StringComparison.OrdinalIgnoreCase)
                    ? IndicatorCalculator.CalculateSma(closePrices, config.IndicatorLength)
                    : IndicatorCalculator.CalculateEma(closePrices, config.IndicatorLength);

                for (int i = config.IndicatorLength - 1; i < candles.Count; i++)
                {
                    if (maValues[i] != 0)
                    {
                        indicatorPoints.Add(new
                        {
                            time = new DateTimeOffset(candles[i].OpenTime).ToUnixTimeSeconds(),
                            value = maValues[i]
                        });
                    }
                }
            }

            return Ok(new { candles, indicatorValues = indicatorPoints });
        }
        catch (Exception ex)
        {
            return BadRequest(new { message = ex.Message });
        }
    }

    [HttpGet("{id:guid}/logs")]
    public async Task<IActionResult> GetLogs(Guid id, [FromQuery] int limit = 200)
    {
        var strategy = await _db.Strategies
            .Where(s => s.Id == id && s.Account.UserId == GetUserId())
            .Select(s => s.Id)
            .FirstOrDefaultAsync();

        if (strategy == Guid.Empty) return NotFound();

        if (limit < 1) limit = 1;
        if (limit > 1000) limit = 1000;

        var logs = await _db.StrategyLogs
            .Where(l => l.StrategyId == id)
            .OrderByDescending(l => l.CreatedAt)
            .Take(limit)
            .Select(l => new
            {
                l.Id,
                l.Level,
                l.Message,
                l.CreatedAt
            })
            .ToListAsync();

        return Ok(logs);
    }

    [HttpDelete("{id:guid}/logs")]
    public async Task<IActionResult> ClearLogs(Guid id)
    {
        var strategy = await _db.Strategies
            .Where(s => s.Id == id && s.Account.UserId == GetUserId())
            .Select(s => s.Id)
            .FirstOrDefaultAsync();

        if (strategy == Guid.Empty) return NotFound();

        var count = await _db.StrategyLogs
            .Where(l => l.StrategyId == id)
            .ExecuteDeleteAsync();

        return Ok(new { message = $"ĐŁĐ´Đ°Đ»ĐµĐ˝Đľ {count} Đ·Đ°ĐżĐ¸ŃĐµĐą" });
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        var strategy = await _db.Strategies
            .Include(s => s.Account).ThenInclude(a => a.AccountProxies).ThenInclude(ap => ap.Proxy)
            .FirstOrDefaultAsync(s => s.Id == id && s.Account.UserId == GetUserId());

        if (strategy == null)
            return NotFound();

        _db.Strategies.Remove(strategy);
        await _db.SaveChangesAsync();
        return NoContent();
    }
}

public class CreateStrategyRequest
{
    public Guid AccountId { get; set; }
    public Guid? WorkspaceId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string? ConfigJson { get; set; }
}

public class UpdateStrategyRequest
{
    public string Name { get; set; } = string.Empty;
    public string? ConfigJson { get; set; }
}

public class SetTopVisibilityRequest
{
    public bool HideFromTop { get; set; }
}

public class SetTelegramBotRequest
{
    public Guid? TelegramBotId { get; set; }
}

public class SetTakeProfitRequest
{
    public bool Enabled { get; set; }
    public decimal TargetUsd { get; set; }
}

public class UpdateGridFloatTiersRequest
{
    public List<GridFloatTier> Tiers { get; set; } = new();
}
