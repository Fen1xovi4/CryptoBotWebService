using CryptoBotWeb.Core.DTOs;

namespace CryptoBotWeb.Infrastructure.Strategies;

/// <summary>
/// MaratG "scale by drawdown" martingale, shared by the live handler, the manual close in the API
/// and the simulator.
///
/// The series PnL (<c>RunningPnlDollar</c>, net of fees) is measured from the series start. Each
/// time it closes at or below −k·step (step = DrawdownBalance × DrawdownPercent %), the stake level
/// rises to k — stake = OrderSize × coeff^k, k capped by DrawdownMaxSteps. The level never steps down
/// while the series is under water: losses at the raised stake keep it until the next threshold is
/// crossed, recoveries keep it too. Only when the series PnL reaches +target (DrawdownBalance ×
/// DrawdownTarget %) do PnL and level reset to 0, which makes that point the start of the next series.
///
/// Example: balance 1000, 10 % / 3 %, stake 100, coeff 2, max 3 steps: below 900 → 200, below 800 →
/// 400, below 700 → 800 and no higher; back to 100 only at 1030.
///
/// Ruin: once the series has lost the whole DrawdownBalance there is nothing left to trade with —
/// the simulator ends the run, the live bot stops with an alert.
/// </summary>
public static class MartingaleDrawdownScale
{
    public static bool IsActive(EmaBounceConfig config) =>
        config.UseMartingale && config.UseDrawdownScale && config.DrawdownBalance > 0 && config.DrawdownPercent > 0;

    public static decimal Step(EmaBounceConfig config) => config.DrawdownBalance * config.DrawdownPercent / 100m;

    public static decimal Target(EmaBounceConfig config) => config.DrawdownBalance * config.DrawdownTarget / 100m;

    /// <summary>Hard cap on the level: DrawdownMaxSteps, or (no cap set) as deep as the balance goes.</summary>
    public static int MaxLevel(EmaBounceConfig config)
    {
        if (config.DrawdownMaxSteps > 0) return config.DrawdownMaxSteps;
        return config.DrawdownPercent > 0 ? (int)Math.Ceiling(100m / config.DrawdownPercent) : 0;
    }

    /// <summary>Level implied by the series PnL alone (whole steps under water), capped.</summary>
    public static int LevelFor(EmaBounceConfig config, decimal runningPnl)
    {
        var step = Step(config);
        if (step <= 0 || runningPnl > -step) return 0;
        var max = MaxLevel(config);
        // Compare in decimal before casting — a runaway PnL would overflow Int32.
        var steps = Math.Floor(-runningPnl / step);
        return steps >= max ? max : (int)steps;
    }

    /// <summary>
    /// Adds a closed trade's net PnL to the series and updates the level: reset on reaching the target,
    /// otherwise raise to the deepest threshold crossed (never lowered, never above the cap).
    /// </summary>
    public static void ApplyClose(EmaBounceConfig config, ref decimal runningPnl, ref int level, decimal netPnl)
    {
        runningPnl += netPnl;
        if (!IsActive(config)) return;

        if (runningPnl >= Target(config))
        {
            runningPnl = 0;
            level = 0;
            return;
        }

        level = Math.Min(Math.Max(level, LevelFor(config, runningPnl)), MaxLevel(config));
    }

    /// <summary>
    /// Effective level for sizing. Also covers states saved before the level was persisted
    /// (level 0 but the series already under water).
    /// </summary>
    public static int EffectiveLevel(EmaBounceConfig config, decimal runningPnl, int level) =>
        Math.Min(Math.Max(level, LevelFor(config, runningPnl)), MaxLevel(config));

    /// <summary>The series has lost the whole DrawdownBalance — nothing left to trade with.</summary>
    public static bool IsBlown(EmaBounceConfig config, decimal runningPnl) =>
        IsActive(config) && runningPnl <= -config.DrawdownBalance;
}
