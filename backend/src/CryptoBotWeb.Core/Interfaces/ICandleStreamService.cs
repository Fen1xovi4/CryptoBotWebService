using CryptoBotWeb.Core.DTOs;
using CryptoBotWeb.Core.Entities;

namespace CryptoBotWeb.Core.Interfaces;

/// <summary>
/// Candle history shared by (exchange, symbol, timeframe) across every bot in the worker.
///
/// Exists because every candle-driven bot used to pull 600 candles over REST on every 5s tick,
/// all of them at once on each candle close — which is exactly when Bybit answered
/// "Too many visits" (IP-level limit, all accounts behind the same proxies).
/// Here the history is fetched over REST once and then kept current by the exchange's kline
/// websocket: the forming candle updates live, a confirmed candle is appended on close.
///
/// Drop-in for <see cref="IFuturesExchangeService.GetKlinesAsync"/>: same shape (ascending,
/// last element may be the forming candle), and whenever the stream can't vouch for its data
/// (not connected, silent, reconnected, gap, unsupported exchange/timeframe) the call goes to
/// <paramref name="exchange"/>'s REST GetKlinesAsync like before — for a streamed key, one call
/// shared by the bots asking in the same few seconds.
/// </summary>
public interface ICandleStreamService
{
    Task<List<CandleDto>> GetKlinesAsync(ExchangeAccount? account, IFuturesExchangeService exchange,
        string symbol, string timeframe, int limit, CancellationToken ct = default);
}
