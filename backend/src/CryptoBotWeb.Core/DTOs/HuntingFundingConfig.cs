namespace CryptoBotWeb.Core.DTOs;

public class HuntingFundingConfig
{
    public string Symbol { get; set; } = string.Empty;
    public List<OrderLevel> Levels { get; set; } = new();
    public decimal TakeProfitPercent { get; set; } = 1.0m;
    public decimal StopLossPercent { get; set; } = 0.5m;
    public int SecondsBeforeFunding { get; set; } = 10;
    public int CloseAfterMinutes { get; set; } = 10;
    public int MaxCycles { get; set; } = 0; // 0 = infinite
    public bool EnableLong { get; set; } = true;
    public decimal MinFundingLong { get; set; } = 1.0m; // abs %, trade Long only if rate ≤ -this
    public bool EnableShort { get; set; } = true;
    public decimal MinFundingShort { get; set; } = 1.0m; // abs %, trade Short only if rate ≥ +this
    public bool AutoRotateTicker { get; set; } = true;

    // Pump filter, %: skip a settlement when price already moved this much over the last 24h in
    // the trade's direction (Long: rose by ≥ X%, Short: fell by ≥ X%). The rotation also skips such
    // tickers. 0 = off. See HuntingFundingPumpFilter for the rationale (research suggests ~45).
    public decimal PumpFilterPercent { get; set; } = 0m;
}

// Stored inside Workspace.ConfigJson (shared across all HuntingFunding bots in the workspace).
// Inclusive bounds of |funding*100| used by the ticker rotator and by the
// WaitingForFunding phase to skip cycles where funding drifts outside the range.
public class WorkspaceHuntingFundingConfig
{
    public decimal FundingRateMin { get; set; } = 1.0m;
    public decimal FundingRateMax { get; set; } = 2.0m;
}

public class OrderLevel
{
    public decimal OffsetPercent { get; set; }
    public decimal SizeUsdt { get; set; }
}
