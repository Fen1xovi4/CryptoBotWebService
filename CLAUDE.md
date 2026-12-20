# CryptoBotWeb

## Soul

Мы работаем исходя из нашей «души» — см. [`SOUL.md`](./SOUL.md). Это базовые принципы сотрудничества: искать лучшее решение, проверять идеи фактами, ставить точность выше согласия и сохранение капитала выше прибыли. Эти принципы действуют в каждой задаче и имеют приоритет над стремлением просто согласиться.

## Position mode

**Default: all exchange integrations use one-way (unilateral) position mode, never hedge mode.**

Concretely:
- **Bybit** — omit `positionIdx` (defaults to one-way); close with `reduceOnly: true`.
- **BingX** — always pass `PositionSide.Both` (one-way); never `Long`/`Short`.
- **Bitget** — **omit `tradeSide` entirely** (pass nothing / `null`). The `JK.Bitget.Net` SDK throws `ArgumentException("Trade side should be either Open or Close if provided")` on any other value (including `BuySingle`/`SellSingle`/`OpenLong`/`CloseLong`/...) — verified by decompiling `PlaceOrderAsync` in v3.6.0. Per Bitget V2 API docs, one-way mode requires `tradeSide` to be empty. Close with `reduceOnly: true` only. Do **not** use `ClosePositionsAsync` with `PositionSide.Long/Short` — that's hedge-mode semantics.

Accounts on all three exchanges must be configured in one-way mode. Sending hedge-mode parameters (`tradeSide=Open/Close`, `holdSide`, `positionIdx != 0`) against a one-way account returns errors from the exchange.

### Exception: SmartGridHedge

The `SmartGridHedge` strategy requires **Bybit hedge position mode** on its `ExchangeAccount` — it holds simultaneous long (initial qInit + DCA buys, `positionIdx=1`) and short (Q_hedge + paired skim shorts, `positionIdx=2`) legs on the same futures symbol. No other strategy is allowed on that account; one-way-mode strategies (MaratG, HuntingFunding, SmaDca, GridFloat, GridHedge) must use a different account. The handler calls `/v5/position/switch-mode` at bot start and refuses to run if the switch fails.

## Local development ports

To avoid conflicts with parallel projects (which use 3000/8000), this project uses:

| Service    | Host port   | Container port |
|------------|-------------|----------------|
| Frontend   | 3100        | 80             |
| API        | 8100        | 5000           |
| PostgreSQL | 5433        | 5432           |
| Worker     | *(none)*    | *(none)*       |

Worker is a background-only service — it has no HTTP port and must stay that way. Do not add `ports:` to its `docker-compose.yml` entry.

Local URLs:
- Frontend: http://localhost:3100
- API: http://localhost:8100

**Never change these ports without checking for conflicts with other local projects.**

## Tech stack

| Layer      | Thing                         | Version        |
|------------|-------------------------------|----------------|
| Backend    | .NET TargetFramework          | `net8.0`       |
| Backend    | EF Core / Npgsql              | 8.0.25 / 8.0.11 |
| Backend    | Bybit.Net                     | 6.6.1          |
| Backend    | JK.Bitget.Net                 | 3.6.0          |
| Backend    | JK.BingX.Net                  | 3.6.0          |
| Backend    | BCrypt.Net-Next / Otp.NET     | 4.1.0 / 1.4.1  |
| Frontend   | React / React DOM             | 19.2.0         |
| Frontend   | TypeScript                    | 5.9.3          |
| Frontend   | Vite                          | 7.3.1          |
| Frontend   | Tailwind CSS                  | 4.2.0 (via `@tailwindcss/vite`) |
| Frontend   | Zustand                       | 5.0.11         |
| Frontend   | TanStack React Query          | 5.90.21        |
| Frontend   | react-router-dom              | 7.13.0         |
| Frontend   | axios                         | 1.13.5         |
| Charting   | lightweight-charts / recharts | 5.1.0 / 3.7.0  |

All NuGet versions are pinned exactly (see NuGet pinning note below).

## Trading strategies

Eight state-machine-driven strategies live in `backend/src/CryptoBotWeb.Infrastructure/Strategies/`. Each has its own `*Config` (user-editable) and `*State` (runtime) DTO, both serialized to `ConfigJson` / `StateJson` JSONB columns on the `strategies` table.

- **MaratG / EMA Bounce** — `EmaBounceHandler.cs` — EMA/SMA indicator entries with martingale on reversal.
- **MaratG+Grid** (`MaratGGrid`) — `MaratGGridHandler.cs` + `EmaBounceHandler.Grid.cs` — MaratG plus grid lots on the same one-way position: a starter lot opens at market with the base and takes profit one `GridStepPercent` in our favour (then reopened by a limit at the current bid/ask from the next candle, re-placed each candle open while unfilled); levels at baseEntry ∓ k·step strictly inside the SL (capped by `GridMaxLots`, 0 = up to SL) buy one lot each via **limit orders, only one resting at a time** on the nearest free level (`GridPendingOrders`; the next one goes out on the poll after a fill, so a crash can't sweep all levels at once; a limit placed when price is already past the level fills at once at the better price); every lot TPs one step from its own fill with a resting reduce-only limit for exactly its qty (`TpOrderId`); base TP/SL first cancels all grid orders (booking fills that raced the cancel), then closes base + all lots in one market order. Manual close and Stop in `StrategiesController` cancel the grid's orders too (`CancelGridOrdersOverRestAsync`). Exchanges with `UsesSoftTakeProfit` (Dzengi) keep the old market grid. `GridLotSize` is a workspace field (`gridLotSize`), scaled by the same martingale multiplier as the base and fixed per cycle; grid PnL feeds `RunningPnlDollar`, the base outcome alone sets win/loss. Prices from the websocket quote stream, order states via the private order stream (REST fallback). Simulator: `MaratGGridSimulator` (MaratG sim with `WithGrid`, 4-tick path while a base is open; resting limits fill at their price as maker, same one-level-at-a-time rule).
- **HuntingFunding** — `HuntingFundingHandler.cs` — funding-rate extreme hunter; hourly auto-rotation of the tradable ticker via `FundingTickerRotationService`. Optional per-bot pump filter `PumpFilterPercent` (0 = off): a settlement is skipped (and the rotation passes over the ticker) when price already moved ≥ X% over 24h in the trade's direction (Long: rose, Short: fell); unknown move → skip. Rule shared by handler, rotation and simulator in `HuntingFundingPumpFilter.cs` (the simulator gets the day before the window as `LookbackCandles`).
- **SmaDca** — `SmaDcaHandler.cs` — SMA-based tiered DCA grid with configurable market/limit DCA fills and TP exits; one direction per bot.
- **GridFloat** — `GridFloatHandler.cs` — single-direction floating grid; independent batches with per-batch reduce-only TPs, re-anchor after full close. On Bybit, fills come from the account's private order websocket (`OrderStreamService`, one connection per account shared by all bots); REST `GetOrderAsync` only when the cache can't be trusted (stream down/reconnected, entry >10 min old), position reconcile every 60s while the stream is healthy (every tick otherwise). Optional `RestartOnRangeExit` ("stake ladder") mode: only T1 is used (geometry + base stake), stake at stage k = T1 × `StakeMultiplier`^k for `MaxStakeStages` stakes; a losing-side range exit market-closes everything and re-anchors one bar later at the next stake; stake resets to T1 when the series PnL reaches ≥ 0 (or the take-profit target, which in this mode restarts instead of stopping); exit on the last stake stops the bot with a Telegram alert. `AnchorPriceLimit` blocks new anchors beyond a price. Rules shared by handler and simulator in `GridFloatStakeLadder.cs`.
- **GridHedge** — `GridHedgeHandler.cs` — uniform-step long grid plus one static futures short hedge; SameTicker or CrossTicker; one cycle per start.
- **SmartGridHedge** — `SmartGridHedgeHandler.cs` — geometric symmetric grid around P0 with a static short hedge (Bybit hedge mode only); skim cells per SkimMode; HBreak/LBreak hard-close with AutoRestart.
- **SpotPingPong** — `SpotPingPongHandler.cs` — **spot only** (Bybit, BingX, Bitget via `ISpotExchangeService`; Dzengi refused), long-only ping-pong on hand-entered levels for instruments in a long flat. Config `{ symbol, levels[{ buyPrice, sellPrice, amountUsdt }] }`; each level loops independently: limit buy at `buyPrice` → on fill, limit sell at `sellPrice` of what actually landed in the wallet (fill qty minus the buy fee when the exchange took it in the base coin — `OrderStatusDto.FeeAsset`; unknown asset → taker-rate discount; always clamped by the free balance) → on fill, book the round trip to `trades` and re-place the buy. No stop-loss, no chasing by design. REST poll every tick; an order the exchange no longer knows is re-placed after 12 consecutive misses (transport errors throw and are not misses). Stop cancels resting orders and keeps the coins (`CancelAllOrdersAsync`, state keeps the holdings so Start re-places the sells); Close (`ForceCloseAsync`) cancels and market-sells everything, then stops. Config validated on create/update/start (`SpotPingPongHandler.ValidateConfig`: sell must clear two fees). On BingX/Bitget USDT must sit in the spot wallet. Simulator `SpotPingPongSimulator` walks the futures price path (no spot klines in the engine).

Execution: `TradingHostedService` in the Worker runs a 5-second loop with up to 20 strategies in parallel, dispatching each active strategy to its matching handler. Candles for MaratG/MaratGGrid/SmaDca/GridFloat come from `CandleStreamService` (singleton in the Worker): one history per (exchange, symbol, timeframe), REST-seeded once and kept current by the kline websocket; a bar is served as closed only once confirmed (stream confirm flag, or REST ≥3s after close; overdue confirm → one short REST patch after 10s); anything it can't vouch for (stream down/silent/reconnected, gap, non-Bybit exchange, 1w) falls back to the exchange's REST `GetKlinesAsync` — for a streamed key one call shared by every bot asking within 3s in the same bar period (errors shared too), which also seeds the store so the stream needs no separate seed when it comes up; at most 4 REST calls from the service in flight at once (spreads the burst when every bot's first tick finishes together after a restart). Introduced because 600-candle REST pulls every 5s per bot hit Bybit's IP rate limit at candle closes. `FundingTickerRotationService` fires at :50 past each hour to (re)assign tickers to `HuntingFunding` bots based on upcoming funding rates, workspace-level uniqueness, and the symbol blacklist.

### Simulation module (Tester, admin-only)

Backtesting lives behind the `/tester` page and `TesterController` — **all three layers are Admin-gated (sidebar, `AdminRoute`, `[Authorize(Roles = "Admin")]`) and must stay that way**. Simulations are run locally (dev machine), not on the VPS.

- One `IStrategySimulator` per strategy type in `Infrastructure/Strategies/Simulation/` (registry pattern mirrors live handlers; all eight types covered). Simulators are pure — no I/O.
- `SimulationEngine` (`Infrastructure/Simulation/`) downloads the 1m price path via `IFuturesExchangeService.GetKlinesRangeAsync` (paginated; Bybit/Bitget/BingX, Dzengi unsupported) plus `GetFundingHistoryAsync` for funding strategies, then dispatches by `StrategyType`.
- Price path convention: 4 ticks per 1m candle (`CandlePathHelper`), indicator candles aggregated via `CandleAggregator`. Fees: maker on resting limit fills, taker on market fills (SmartGridHedge uses its own config bps, as live).
- `POST /api/tester/simulate` takes `SimulationRunRequest` with `configJson` in the same shape as `strategies.ConfigJson` (workspace-level fields flattened in for HuntingFunding), so a live bot's config replays as-is. Known sim limits: ticker auto-rotation not modeled (fixed symbol), funding snapshot approximated to the settlement minute, no order-book/slippage.
- **Parameter optimizer** (grid search): `POST /api/tester/optimize` → in-memory job (`OptimizationJobService`, one at a time, history built once, combos run in parallel); cap `ConfigJsonMutator.MaxCombinations = 100_000`. `GET /api/tester/optimize/{id}?sortBy=&desc=&limit=` returns progress and, when Done, one **server-sorted page** of summaries (`sortBy` = summary metric, `pnlToDd`, or `p:<path>`; max 2000 rows) — the full result set is never serialized. Frontend: `tester/optimizationPresets.ts` is the per-strategy catalogue of sweepable fields (label + default range; array fields via `levels[].x` templates expanded against the config, unknown numeric keys appended); the panel is a checkbox list, tick/range state persisted in `localStorage` per strategy. Keep the catalogue in sync with `buildConfig.ts` when config keys change. **Overfitting guard:** `OutOfSamplePercent` (0–50) holds out the tail of the window; each combo runs on the in-sample part (`Summary`) and the out-of-sample part (`OosSummary`, cold start at the boundary — indicator warm-up eats its first bars). Sort keys `oos:<metric>` and `minNetPnlUsd` (worse of the two PnLs, the default ranking with a split); `minTrades` query filter hides thin samples; `filters=metric:ge|le:value;...` (same keys as `sortBy`, AND-ed, drawdowns by magnitude, `oos:` filters pass when the job has no OOS) — the UI's "Фильтры" row under the results, persisted in `localStorage`. **Re-check on another window:** `POST /api/tester/optimize/{jobId}/recheck` (`OptimizationRecheckRequest`: new window + the same minTrades/filters) replays the source job's surviving combos with its own base config/symbol/fees on the new window as a new job (no sweep, no OOS); each result carries `ReferenceSummary` (source in-sample run), sortable/filterable as `ref:<metric>` — e.g. fit on 1 year, keep the sets whose drawdown still fits on 3.
- **Saved parameter sets**: table `tester_param_sets` (`TesterParamSet`, keyed by exchange + symbol + strategy; full `ConfigJson` + swept values + window + headline metrics at save time). `GET/POST/PATCH/DELETE /api/tester/param-sets`. UI panel `SavedParamSetsPanel` lists sets for the current account's exchange/symbol/strategy with "симулировать" (replay on the currently selected period) and "в форму" (`loadConfig.ts` — inverse of `buildConfig.ts`, keep both in sync). Saving is available per optimizer row and for a finished single run.

## Environment variables

All required for production; `docker-compose.yml` provides dev-safe defaults for everything except `POSTGRES_PASSWORD`.

- `POSTGRES_PASSWORD` — Postgres user password.
- `JWT_SECRET` — ≥ 32 chars; signs JWTs.
- `ENCRYPTION_KEY` — AES key used to encrypt exchange API keys at rest.
- `ADMIN_USERNAME` / `ADMIN_PASSWORD` — seeded on first boot.
- `TRONGRID_API_KEY` — used by payment verification for TRC-20 USDT.
- `BSCSCAN_API_KEY` — used by payment verification for BEP-20.

`.env.example` currently lists only the first four; `TRONGRID_API_KEY` and `BSCSCAN_API_KEY` are referenced in `docker-compose.yml` but missing from the example and should be added when `.env.example` is next touched.

## Docker commands

```bash
docker compose up --build       # build and start
docker compose up --build -d    # build and start in background
docker compose down             # stop
docker compose logs -f          # view logs
```

## Production deployment (VPS)

- **Domain:** `bot.cryptopizza.pl`
- **Reverse proxy:** Traefik v3 (separate compose at `/srv/proxy/`) on external Docker network `web`
- **SSL:** Let's Encrypt via Traefik certresolver `le`
- **Server path:** `/srv/apps/CryptoBotWeb`
- **SSH access:** `ssh deploy@157.173.97.19` (key-based auth, no password). The `deploy` user owns `/srv/apps/CryptoBotWeb` and can run `git`/`docker compose` there.

### SSH deploy (remote, from dev machine)

Deploys are driven over SSH from the dev machine — no need to log into the VPS manually:

```bash
ssh deploy@157.173.97.19 'cd /srv/apps/CryptoBotWeb && git pull && docker compose build --no-cache && docker compose up -d'
```

The VPS tracks `main`, so push to `main` first, then run the above. A `--no-cache` full build takes several minutes — run it in the background and poll, rather than blocking on a single SSH call.

### Traefik integration

Frontend container has labels for Traefik auto-discovery and is connected to the external `web` network. Do NOT remove these labels or the `networks.web` section from `docker-compose.yml`.

### Deploy commands (on VPS)

```bash
git pull && docker compose build --no-cache && docker compose up -d
```

### Nginx (frontend → API)

`frontend/nginx.conf` uses Docker's embedded DNS resolver (`127.0.0.11`) plus a variable in `proxy_pass` (`set $api_upstream api; proxy_pass http://$api_upstream:5000;`) so nginx re-resolves the `api` hostname at runtime. This lets the API container be rebuilt (getting a new IP) without restarting the frontend. **Do not remove the `resolver` line or switch `proxy_pass` to a static hostname** — after an API rebuild, frontend would 502 until it was manually restarted.

### NuGet version pinning

**Always pin exact NuGet package versions** (e.g. `Version="8.0.25"`), never use floating versions like `Version="8.0.*"`. Floating versions resolve differently on the VPS Docker build vs local machine, causing assembly version conflicts at compile time.

### Dockerfiles

The project has two sets of Dockerfiles:
- `backend/Dockerfile.api` / `backend/Dockerfile.worker` — **multi-stage build** (restore + publish inside Docker). Used by `docker-compose.yml` for production.
- `backend/src/*/Dockerfile` — **runtime-only** (expects pre-built artifacts). NOT used in docker-compose.

Do NOT switch docker-compose to use `src/*/Dockerfile` — they will fail without pre-built publish output.

Similarly for frontend:
- `frontend/Dockerfile.prod` — multi-stage build with `npm ci && npm run build`. Used by docker-compose.
- `frontend/Dockerfile` — runtime-only, expects pre-built `dist/`.

### Worker CPU priority and log levels

The prod VPS is shared with other projects and its CPU runs saturated, so the `worker` service has `cpu_shares: 4096` (cgroup v2 → `cpu.weight` 303 vs the default 100). Keep it; never set it below 1024, which would rank the worker behind every other container. Both `appsettings.json` files set `Microsoft.EntityFrameworkCore.Database.Command` and `System.Net.Http.HttpClient` to `Warning`: at Information, EF logged every SQL command (~90% of the worker's ~5000 lines/min), and the Telegram HttpClient wrote bot tokens into the logs with every request URL.

### PostgreSQL

`PGDATA` is set to `/var/lib/postgresql/data/pgdata` (a subdirectory) to avoid `initdb` failures caused by filesystem artifacts like `lost+found` in the volume root.

## Git branching

- `main` — production branch, deploys to VPS. **Never commit directly to main.**
- `dev` — development branch, all daily work happens here.
- Flow: work in `dev` → test → merge into `main` → deploy.

**When the user asks to push, ALWAYS ask which branch (`dev` or `main`) before executing, to prevent accidental pushes to the wrong branch.**

## Project structure

```
backend/
  src/
    CryptoBotWeb.Api/            # ASP.NET Core API (controllers, JWT auth, middleware, DI setup)
    CryptoBotWeb.Core/           # Entities, DTOs, interfaces, enums — no external deps
    CryptoBotWeb.Infrastructure/ # EF Core DbContext, exchange clients, strategy handlers, background services
    CryptoBotWeb.Worker/         # TradingHostedService (5s loop), FundingTickerRotationService
  Dockerfile.api
  Dockerfile.worker
frontend/
  src/
    api/          # axios client + endpoint wrappers; base URL = /api, auto-attaches JWT, 401 refresh flow
    pages/        # route-level components (23 pages: Landing/Login/Dashboard/ActiveBots/TradeHistory/...)
    stores/       # zustand stores (auth, theme, payment, subscription, guestPayment)
    components/   # shared UI — Chart, Layout, ui/
  nginx.conf
  Dockerfile.prod
docker-compose.yml
.claude/agents/   # specialized Claude Code agents (see table below)
```

Core domain tables (all in `CryptoBotDbContext`): `users`, `workspaces`, `exchange_accounts`, `proxy_servers`, `strategies`, `trades`, `strategy_logs`, `subscriptions`, `payment_wallets`, `payment_sessions`, `support_tickets` + `support_messages`, `telegram_bots` + `telegram_subscribers`, `symbol_blacklist_entries`, `invite_codes` + `invite_code_usages`.

## Agents

Agents live in `.claude/agents/` and are launched via the Agent tool. Each has persistent memory in `.claude/agent-memory/<name>/`.

| Agent | Model | Description |
|-------|-------|-------------|
| **backend-api** | Sonnet | .NET API controllers, JWT auth, middleware, EF Core entities, DTOs, interfaces |
| **backend-worker** | Opus | `TradingHostedService` (5s loop, parallelism 20), strategies (EmaBounce, HuntingFunding, SmaDca), `FundingTickerRotationService`, martingale/DCA logic, position management |
| **exchange-integration** | Opus | Bybit/Bitget/BingX futures API clients, SOCKS5 proxy, AES key encryption |
| **frontend-dev** | Sonnet | React 19, TypeScript, Vite, Tailwind 4, Zustand, TanStack React Query v5 |
| **ef-core-database** | Sonnet | EF Core migrations, PostgreSQL 16 schema, query optimization, indexes |
| **devops-engineer** | Sonnet | Docker Compose, Nginx, env vars, deployment, health checks |
| **senior-decision-manager** | Sonnet | Architectural decisions, trade-off analysis, task prioritization |
