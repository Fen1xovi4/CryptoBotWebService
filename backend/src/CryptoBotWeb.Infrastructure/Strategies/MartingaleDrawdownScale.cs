using CryptoBotWeb.Core.DTOs;

namespace CryptoBotWeb.Infrastructure.Strategies;

/// <summary>
/// MaratG "scale by drawdown" martingale, shared by the live handler, the manual close in the API
/// and the simulator.
///
/// The series PnL (<c>RunningPnlDollar</c>, net of fees) is measured from the series start. Each
/// time it closes at or below −k·step (step = DrawdownBalance × DrawdownPercent %), the stake level
/// rises to k — stake = OrderSize × coeff^k. The level never steps down while the series is under
/// water: losses at the raised stake keep it until the next threshold is crossed, recoveries keep it
/// too. Only when the series PnL reaches +target (DrawdownBalance × DrawdownTarget %) do PnL and level
/// reset to 0, which makes that point the start of the next series (thresholds again at −step, −2·step,
/// target again at +target from there).
///
/// Example: balance 1000, 10 % / 3 %, stake 100, coeff 2: the series closes below 900 → stake 200,
/// stays 200 through further losses and partial recoveries, below 800 → 400, back to 100 only at 1030.
/// </summary>
public static class MartingaleDrawdownScale
{
    public static bool IsActive(EmaBounceConfig config) =>
        config.UseMartingale && config.UseDrawdownScale && config.DrawdownBalance > 0 && config.DrawdownPercent > 0;

    public static decimal Step(EmaBounceConfig config) => config.DrawdownBalance * config.DrawdownPercent / 100m;

    public static decimal Target(EmaBounceConfig config) => config.DrawdownBalance * config.DrawdownTarget / 100m;

    /// <summary>Level implied by the series PnL alone (how many whole steps under water).</summary>
    public static int LevelFor(EmaBounceConfig config, decimal runningPnl)
    {
        var step = Step(config);
        return step > 0 && runningPnl <= -step ? (int)Math.Floor(-runningPnl / step) : 0;
    }

    /// <summary>
    /// Adds a closed trade's net PnL to the series and updates the level: reset on reaching the target,
    /// otherwise raise to the deepest threshold crossed (never lowered).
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

        level = Math.Max(level, LevelFor(config, runningPnl));
    }

    /// <summary>
    /// Effective level for sizing. Also covers states saved before the level was persisted
    /// (level 0 but the series already under water).
    /// </summary>
    public static int EffectiveLevel(EmaBounceConfig config, decimal runningPnl, int level) =>
        Math.Max(level, LevelFor(config, runningPnl));
}
