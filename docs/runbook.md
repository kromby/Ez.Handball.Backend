# Runbook

One-time backfills and post-deploy actions for Ez.Handball.Backend. See
`CLAUDE.md` for architecture and commands, and `AGENTS.md` for the engineering
principles that govern how to make changes here.

## Re-labelling an existing season (local)

The parse step looks up tournaments by `RowKey eq '{tournamentId}'` with no
partition filter, so a stale `"2025"` partition alongside a new `"2025-26"`
partition makes season resolution ambiguous. To re-label cleanly:

1. Clear the `Tournaments` table (drop the old partition).
2. Re-seed: `POST /api/seed/tournaments?season=2025`.
3. Re-run `POST /api/sync` — the parse step replaces `PlayerStats.Season`
   in place (rows are keyed by matchId/playerId, so no duplicates).

## Reparse after a schema change

Use `POST /api/reparse` to replay the parse step over the existing `raw/` blobs
without re-fetching from hsi.is. Scope to one match with `?matchId={id}`. This is
the preferred backfill after any change to `MatchEntity`, `PlayerEntity`, or
`PlayerStatEntity`. (Re-running `POST /api/sync` still works but re-fetches every
match from hsi.is.)

## Prior-season pricing blend (`PriceRuleSet.BlendGames`)

After deploying the prior-season pricing blend (adds `PriceRuleSet.BlendGames`),
re-run `POST /api/seed/price-rule-sets` before or immediately alongside the
deploy. The `fantasy-price-v1` Config group now requires a `blendGames` row;
without it, every pricing-touching endpoint (`/api/players`, squad views,
buy/sell) returns `invalid_rule_set` until it's reseeded. Safe and idempotent
to re-run at any time.

## `Retired` flag bootstrap

After deploying the `Retired` flag, run `POST /api/players/bootstrap-retired`
once. It marks every player with no `PlayerStats` in the latest season
(lexical-max `Tournaments` partition key) as `Retired = true`, writing back the
full row via `Merge`. It only ever sets `true`, so it is safe to re-run and never
clobbers manual edits. Curate further by editing the `Retired` column directly in
the `Players` table — use `Edm.Boolean`, not String (a String value causes a 500
on read). `POST /api/reparse` preserves all `Retired` values because the Players
upsert uses `Merge`.

## HBStatz position backfill (Backend#106)

After deploying the HBStatz position backfill, run
`POST /api/players/backfill-positions` once (add `?dryRun=false` to actually
write — it defaults to a dry run) to derive `Position`/`PositionSecondary` for
every player observed in an already-archived `hbstatz/matches/*.json` blob.
It's idempotent and safe to re-run. Going forward, `POST /api/hbstatz/sync`
keeps both fields current automatically as new matches sync. Players HBStatz
never reaches can be corrected manually via `POST /api/players/set-position`.

## Duplicate Players dedupe

For `Players` rows that duplicated across a club transfer before
`PlayerParser` started self-healing (see `CLAUDE.md`), run
`POST /api/players/dedupe` once (add `?dryRun=false` to actually delete — it
defaults to a dry run). For every `RowKey` with more than one row, it keeps
the one with the latest `Timestamp` (the one still receiving ingestion writes)
and deletes the rest. Idempotent and safe to re-run.

## Players moved back to former clubs by reparse (Backend#132)

Before `PlayerEntity.LastMatchDate` existed, a full `POST /api/reparse` could
leave transferred players under their old club (the match page showed them as
"Óþekktur leikmaður"). After deploying the fix, run a full `POST /api/reparse`
once. It now replays in numeric matchId order, so each player's newest match is
parsed last, and it stamps `LastMatchDate` on every row, which guards all later
reparses. Check a known case afterwards: `GET /api/players/177119` should show
`teamId` `96-karlar` (FH), and every line in `GET /api/matches/111452` should
have a `jerseyNumber`.

Reparse rewrites `Matches` rows, which clears `HbStatzSyncedAt`, and rewrites
`PlayerStats` rows, which clears their HBStatz columns. Any full reparse does
this. Run `POST /api/hbstatz/sync` afterwards: the default sweep re-syncs every
match whose `HbStatzSyncedAt` is empty.

## Settle gameweeks that were never scored (Backend#136)

Before Backend#136 nothing settled gameweeks in production, so no `GameweekScores` rows
existed and every leaderboard/mini-league showed no points. After deploying it, backfill
once as an admin:

```bash
curl -X POST -H "Authorization: Bearer <admin token>" \
  "https://ez-handball-api.azurewebsites.net/api/admin/gameweeks/settle"
```

With no `round` it settles every complete gameweek and returns one report per round
(`teamsConsidered`, `settled`, `notReady`, `skipped`). Idempotent — safe to re-run. From then
on `AutoSettlementService` keeps recent rounds settled automatically.

## Switch scoring to `fantasy-v3` (Backend#160)

The API prices players with `fantasy-v3` as soon as it deploys, and `/api/players` returns
`invalid_rule_set` until the `fantasy-v3` rows exist in `Config`. Order:

1. **Before merging**, seed the new rule set so it exists when the API switches. Either add the
   nine `fantasy-v3` rows to the `Config` table by hand (copy `fantasy-v2`, set `saves` = `1`), or
   merge and **immediately** run the seed once the ingestion app has deployed:
   ```bash
   curl -X POST "https://ez-handball-ingestion.azurewebsites.net/api/seed/scoring-rule-sets?code=<function key>"
   ```
   The seed is idempotent and only rewrites the `fantasy-v1/v2/v3` groups.
2. Point gameweek scoring at v3: set `Config` row `fantasy-gameweek-v1` / `scoringRuleSetVersion`
   to `3`. Edit that single row. Re-running `seed/gameweek-config` also works, but it resets
   `tournamentId`, `lockOffsetHours` and `matchFinalBufferHours` to the seeded values.
3. Re-score every round as an admin:
   ```bash
   curl -X POST -H "Authorization: Bearer <admin token>" \
     "https://ez-handball-api.azurewebsites.net/api/admin/gameweeks/settle"
   ```
   Rounds a late team isn't settled for (Backend#158) keep their old scores.

## Secondary positions (Backend#108)

No backfill is needed: eligibility is read live from `Players` (`Position` + `PositionSecondary`).
On deploy, rounds inside `Settlement:RecentWindow` (default 7 days) may be re-scored by the
auto-settler, because bench auto-subs are recomputed on every settle (a sub previously blocked by a
full position can now come in through a secondary position). Older settled rounds are untouched
unless an admin settles them again.

## Seed the transfer rules (Backend#168)

Buy/sell now count transfers per round in `GameTransferCounts` (PK teamId, RK roundLabel). Counting
starts as soon as this deploys, but nothing reads the allowance until the transfer config exists,
so seed it once the ingestion app has deployed:

```bash
curl -X POST "https://ez-handball-ingestion.azurewebsites.net/api/seed/transfer-config?code=<function key>"
```

It writes the `fantasy-transfers-v1` Config group: `freeTransfersPerRound=1`,
`maxBankedFreeTransfers=1`, `pointsPerExtraTransfer=4`, `startsFromRound=7`. Check
`startsFromRound` against `GET /api/gameweeks/current` first: it should be the first round that is
still `Open` when the rules go live. Rounds before it are unlimited and bank nothing. If the seeded
value is wrong, edit that single `Config` row rather than re-running the seed. Idempotent.

## Re-price players in 2M steps (5–35M)

The `fantasy-price-v1` bands now run 5M, 7M … 35M (+2M every 1.2 points per game from 3.2, 35M from
20). Prices are computed live, so they change for everyone the moment the bands are reseeded. Once
the ingestion app has deployed, run these back to back (a sale in between pays the new, lower price
without a refund):

1. Reseed the bands. This also deletes any `band:*` row in that group the seed doesn't define, so hand
   edits to the old bands are removed. The deletes and writes go in one transaction, so a buy during
   the reseed sees either the old prices or the new ones, never a mix:
   ```bash
   curl -X POST "https://ez-handball-ingestion.azurewebsites.net/api/seed/price-rule-sets?code=<function key>"
   ```
2. Refund managers whose players got cheaper. It's a dry run by default, so check the totals first:
   ```bash
   curl -X POST -H "Authorization: Bearer <admin token>" \
     "https://ez-handball-api.azurewebsites.net/api/admin/prices/refund-drops"
   curl -X POST -H "Authorization: Bearer <admin token>" \
     "https://ez-handball-api.azurewebsites.net/api/admin/prices/refund-drops?dryRun=false"
   ```
   For each owned player now priced below what was paid, it lowers `PricePaidAmount` to the current
   price and credits the difference to the team's balance (not the transfer ledger, so it never
   counts as a transfer). Price rises are left alone. Re-running is safe: refunded rows already
   match the current price.

   The two writes are in different tables, so they can't be atomic. Each `failures` entry names a
   `teamId/playerId` and says what to do:
   - "price paid not updated ... safe to re-run": the row changed mid-run. Re-run to pick it up.
   - "price paid updated but X ISK not credited" (or "may not have applied"): a re-run will skip
     this row. Check the team's `GameBudgets` balance and add X by hand if it's missing.
   - "updating the price paid failed": check the row's `PricePaidAmount`. If it already shows
     the new price, credit the amount by hand; otherwise re-run.

## Event Grid blob triggers

`FetchMatchDetails`, `ParseMatch` and `ParsePlayers` run in Azure only when Event Grid tells them a
blob was written, so each needs a subscription on the `ezsthandball` storage account. Without them
`POST /api/sync` still reports success, but nothing after the match list is fetched or parsed.

Deploy the ingestion app first: creating a subscription calls the function to validate it. One-time
setup, and again if the function app or its `blobs_extension` key is recreated:

```bash
RG=ez-rg-handball; APP=ez-handball-ingestion; TOPIC=ezsthandball-events
az provider register --namespace Microsoft.EventGrid --wait
az eventgrid system-topic create -g $RG -n $TOPIC --location westeurope \
  --topic-type Microsoft.Storage.StorageAccounts \
  --source "$(az storage account show -g $RG -n ezsthandball --query id -o tsv)"

KEY=$(az functionapp keys list -g $RG -n $APP --query systemKeys.blobs_extension -o tsv)
subscribe() {  # <function> <path prefix in raw/> <path suffix> [extra filter args]
  local fn=$1 prefix=$2 suffix=$3; shift 3
  az eventgrid system-topic event-subscription create -g $RG --system-topic-name $TOPIC -n "$fn" \
    --endpoint-type webhook \
    --endpoint "https://$APP.azurewebsites.net/runtime/webhooks/blobs?functionName=Host.Functions.$fn&code=$KEY" \
    --included-event-types Microsoft.Storage.BlobCreated \
    --subject-begins-with "/blobServices/default/containers/raw/blobs/$prefix" \
    --subject-ends-with "$suffix" "$@" --query provisioningState -o tsv
}
subscribe FetchMatchDetails tournaments/ /matches.json
subscribe ParseMatch matches/ /details.json
subscribe ParsePlayers matches/ .json --advanced-filter subject StringContains /players-
```

To verify, stop any local ingestion host that points at production storage, run `POST /api/sync`,
and check that all three functions appear in the `requests` table in Application Insights.

A player file can be parsed before its match row exists. `ParsePlayers` then throws and is retried up
to 5 times. If it still fails, the message lands in the `webjobs-blobtrigger-poison` queue; run
`POST /api/reparse?matchId={id}` to recover.
