# Using KoLibri

> **Early Alpha (0.5.0).** KoLibri is usable but not stable; commands, options, file formats and the library API may change before 1.0. (0.4.0 was never released.)
> - **Included:** the library `KoLibri` (+ optional `KoLibri.Safety`), `kolibri` / `kolicli` (CLI), `kolibri-mcp` (MCP server), and the desktop UI (an early client, not broadly tested live).
> - **Unstable:** the desktop UI, MCP tool names and schemas, and the Windows and macOS builds (validated manually; CI test failures there are tolerated).
> - **Live use:** needs your own Kingdom of Loathing account. Requests are rate limited in two lanes (actions one per 2 s, `KOLIBRI_MIN_REQUEST_INTERVAL_MS`; display reads a little faster and side by side; see [usage](usage.md)). Use one session per account; logging in elsewhere can end the stored session. Anything that spends Meat or turns needs `--execute` in the CLI; AI agents must get your confirmation first.
> - Details: [CHANGELOG.md](../CHANGELOG.md).

KoLibri has four ways in. All of them use the same stored game sessions and the same library.

| You are | Use | Command |
|---|---|---|
| a player at the keyboard | CLI | `kolibri` (alias `kolicli`) |
| a player who prefers windows | Desktop app (early alpha) | `kolibri-desktop` |
| an AI assistant (Claude, Codex, ...) | MCP server | `kolibri-mcp`, then add `http://127.0.0.1:8765/mcp` as a connector |
| a .NET developer | Library `KoLibri` | `PackageReference` from the release `.nupkg` (local feed) or a source checkout (`dotnet add reference`) |

## Everyday

```bash
kolibri login main                  # once per account; password is asked, session stored encrypted
kolibri status --role main
kolibri diet preview --role main    # read-only consumable ranking, greedy diet plan and Ode/Milk warnings
kolibri adventure run --location 113 --max-turns 5      # preview of a bounded auto-combat run
kolibri daily run --role main       # preview of the day
kolibri daily run --role main --execute --approval-token TOKEN
```

The CLI never changes the account without `--execute` (`--commit` for `apply-prices`). No token is needed for `consume`, `rest` and `cast` (`--execute` is enough) or for the experimental `apply-prices --commit` (changes prices in your own store, never buys). These act only on your own account and run exactly what the command line names; use the preview first. Adventures, fights, purchases, `keys`, `choice submit` and the daily run need `--approval-token`.
`kolibri --help` lists every command; commands removed in 0.5 exit with code 2 and say what replaces them.

### Adventures

```bash
kolibri adventure locations --name pantry     # location catalog, offline
kolibri adventure run --location 113 --max-turns 5 --execute --approval-token TOKEN
kolibri adventure inspect                     # open fight or choice, read-only (exit 4 if one is open)
kolibri adventure step --location 113 --execute --approval-token TOKEN     # exactly one adventure
kolibri adventure fight --action attack --until-end --execute --approval-token TOKEN
```

`adventure run` fights with `--fight-action` (default `attack`; `run`, `skill:ID`, `item:ID`), bounded by
`--max-fight-rounds` (30) and `--min-hp-percent` (20), and answers choices from `--choice-action CHOICE:OPTION` and
the choice policy (below). Farm runs support `--combat-rules` or `--combat-rules-file`, `--recover-hp`,
`--recover-mp`, `--upkeep`, `--mood [PROFILE]` / `--mood-profile PROFILE`, and stop flags such as `--stop-item` and `--stop-on-turtle`. Turtle Tamer encounters are
clicked through by default. `--max-recovery-adventures N` sets the paid-rest budget, which defaults to zero.
See `kolibri adventure run --help` for flag syntax.

A location can be used up (for example a finished Island War battlefield): KoL then answers `adventure.php` with a page that
uses no turn and shows no fight or choice. `adventure run` stops with `stopReason: NoProgress` (exit 4, `detail` names the
page) instead of `Complete`, and `turnsDone` is the number of adventures really spent (the adventure counter, without paid
rests), which is also what `--max-turns` limits, so a script can tell "done" from "nothing to do". Idle means the adventure
the run itself started was no fight and no choice and the counter did not move; an old choice the run resolved first does not
count as that. Free encounters (free fights, Turtle Tamer choices such as 329 *Don't Be Alarmed, Now* and 942 *Even Tamer Than
Usual*) use no turn: they are clicked through and not counted (`--stop-on-turtle` still stops at the turtle choices), but at
most 10 in a row are played; then the run stops with `stopReason: FreeEncounterLimit`. `--max-duration-seconds` is checked
before every further start, free ones included; reaching it ends the run with `stopReason: DeadlineReached`. A pass with no turn and no fight or choice (the counter rose or
could not be read) stops at once with `stopReason: CounterNotMoving`, and no call starts more than `--max-turns` + 10
adventures (`stopReason: RunLimit`). All of these exit 3.
`adventure fight --until-end` with no open fight (KoL already ended it) says `No fight is open (already finished?)`,
sends nothing and exits 0, like `adventure inspect`.

### Quest steps (`quest`)

```bash
kolibri quest council --role mallbot --execute --approval-token TOKEN        # council.php: take/hand in quests, shows text and items
kolibri quest boss --role mallbot --kind island-war --execute --approval-token TOKEN
kolibri quest boss --role main --kind goblin-king --execute --approval-token TOKEN
kolibri quest tiles --role mallbot --execute --approval-token TOKEN          # Hidden Temple tile puzzle (BANANAS)
```

Every `quest` command previews without `--execute` (sends nothing; the `goblin-king` preview only reads the status and the
worn items and warns when the way in is not open: the Harem Girl Disguise needs the Knob Goblin Perfume effect, the Elite Guard
Uniform needs a Knob cake in the inventory; `ready` is true only then).
Live they need `--execute --approval-token`; the requests are a fixed list (`council.php`, `bigisland.php?action=bossfight`,
`cobbsknob.php?action=throneroom`, `tiles.php` and `tiles.php?action=jump&whichtile=N`) and nothing else can be sent. KoL's
redirects are checked too: a boss start may only be followed to `fight.php`, a tile jump to `tiles.php` or `choice.php`, the
Council nowhere. Anything else ends with `outcome: RedirectRefused` (exit 4: the first request was sent, inspect the account) before a request to that target is sent.

- `quest boss` first reads whether a fight or choice is already open (or the state is unreadable): then it starts nothing and
  sends no fight action (`outcome: AlreadyOpen` / `Unclear`, exit 4). The answer of the boss start is read with the same fight
  parser as `adventure` (KoL's auto-attack often wins on the first request) and reports `Won`, `Lost`, `Open`, `OpenChoice`,
  `UnexpectedMonster` (an open fight against someone other than the boss is not played; `--expect-monster TEXT` overrides the
  built-in name, `Wisniewski` / `The Man` / `Goblin King`), `Unclear` or `NoFight`. An open fight on that answer is fought to the
  end with `--fight-action` (default `attack`), `--max-fight-rounds` (30) and `--min-hp-percent` (20); if it stays open the JSON
  names the command to finish it. After the fight the state is read again: a win that leaves a choice or fight open exits 4 and
  names it, an unreadable state gives `openFight: null`. Exit 0 won (nothing open), 3 lost / nothing started / goblin-king
  refused (no outfit, nothing sent), 4 fight or choice open or unclear.
- `quest tiles` reads `tiles.php`: seven rows of nine tiles, exactly one row fully active (`<td class='cell'>`, the others
  `cell greyed`); any other board is not clicked (`Unparsed`, exit 4). It clicks the tile whose letter is `BANANAS[6 - row]`
  (bottom row first) and repeats up to 8 times. `Squish!` is checked first and stops at once (exit 3). Only a page with the
  title *No Visible Means of Support* and the open choice 125 counts as solved; it names `choice submit --choice 125 --option 3`
  as the next step.
- `quest council` lists items as `acquired` with their stack size (`You acquire <b>2 inflammable leaves</b>` is 2 x `inflammable leaves`).

### Moods (multi-effect buff upkeep)

```bash
kolibri mood list [--role main|mallbot] [--profile default]
kolibri mood add --role main --effect "Empathy" --min-turns 5 --step "skill:Empathy of the Newt" [--profile default]
kolibri mood remove --role main --effect "Empathy" [--profile default]
kolibri mood clear --role main [--profile default]
kolibri mood apply --role main [--profile default] [--max-steps 20]             # read-only preview (0 POSTs)
kolibri mood apply --role main [--profile default] [--max-steps 20] --execute   # apply buffs now
```

Mood profiles are stored per account in `<state>/accounts/<role>/moods.json`. Only `skill:...` / `cast ...` and `item:...` / `use ...` steps are allowed (`rest` is rejected because resting may spend adventures). Pass `--mood` (uses `default`) or `--mood-profile NAME` to `kolibri adventure run` to maintain the saved mood automatically between turns.

### Diet preview

```bash
kolibri diet preview --role main [--kind all|food|drink|spleen] [--top N] [--refresh]
```

Strictly read-only (`readOnly: true`, `previewOnly: true`, exit `0`, zero write requests). Reads live status and inventory, ranks held consumables by `adventuresPerOrgan` (tie-break: `averageAdventures`, then `name`), builds a deterministic greedy `suggestedPlan` within remaining organ capacities and level requirements, and warns if *Ode to Booze* (for drinks) or *Got Milk* / *Milk of Magnesium* (`#1650`, for food) is not currently active.

### Gear, Outfits, Familiars & Loadout Maximizer

```bash
kolibri equip --role main --item "bat hat" [--slot hat] [--execute]
kolibri equip --role main --unequip offhand [--execute]
kolibri outfit --role main --list                                    # strictly read-only
kolibri outfit --role main --wear -1 [--execute]                     # positive standard or negative custom ID, or outfit name
kolibri outfit --role main --save "Item Farm" [--execute]
kolibri familiar --role main --list                                  # strictly read-only terrarium list
kolibri familiar --role main --use "Baby Gravy Fairy" [--execute]
kolibri familiar --role main --equip "amulet coin" [--execute]
kolibri familiar --role main --unequip [--execute]
kolibri use --role main --item "seal tooth" [--qty 1] [--execute]
kolibri maximize --role main --goal +item [--execute]                # +item, +meat, +adventures, +ml, +init, hot/cold/spooky/stench/sleaze/all res
```

All mutating gear commands default to dry-run preview (`previewOnly: true`, `executed: false`, exit `0`, zero write requests) and require `--execute` to apply changes. `outfit --list`, `familiar --list` and `maximize` preview are strictly read-only with auto-reconnect disabled so no silent login POST is sent. `maximize` respects Torso Awaregness, 1H/2H weapon + OffHand rules, owned stock, `Single Equip` flags, base stat requirements, and executes ordered unequip-before-equip steps (stopping immediately on refusal or unclear outcome).

### Daily routine

`daily run` covers the Day Shortener (campfire), Hermit clovers and the Internet Meme Shop, each at most once per KoL
day. Choose steps with `--only STEP` or `--skip STEP` (`campfire`, `hermit`, `internet-shop`); `--role all` runs main,
then mallbot. `daily campfire|hermit|internet-shop` are aliases for `daily run --only STEP`, and `daily go|breakfast|routine`
for `daily run`. `daily audit [--tail N] [--verify]` reads the audit log.

### Experimental (`--experimental`)

Arbitrage, price reports and shop CRM are hidden by default and not part of the library. With `--experimental`
(or `KOLIBRI_EXPERIMENTAL=1`):

```bash
kolibri --experimental arbitrage plan --role mallbot --item 10881        # read-only plan against the resale reference
kolibri --experimental arbitrage buy  --role mallbot --item 10881        # plan plus preview of every purchase, sends nothing
kolibri --experimental arbitrage buy  --role mallbot --item 10881 --execute --approval-token TOKEN
kolibri --experimental arbitrage scan --role mallbot                     # read-only scan of own shop + optional watchlist
kolibri --experimental arbitrage scan --role mallbot --auto-buy          # preview every qualifying buy, sends nothing
kolibri --experimental arbitrage scan --role mallbot --auto-buy --execute --approval-token TOKEN
kolibri --experimental pricegun --item 10881
kolibri --experimental crm --role mallbot
kolibri --experimental reprice --role mallbot --item 10881
```

`arbitrage buy` buys only up to `reference x (1 - margin)` (default margin 10 %), stays inside `--budget` and
`--reserve`, sends at most one purchase POST per step and never retries an unclear step.

`arbitrage scan` scans your own shop listings plus an optional watchlist (`--watchlist PATH`, or
`scan-watchlist.txt` in the KoLibri state directory; one positive item ID per line, `#` comments and blank lines
ignored). It compares live foreign Mall offers against the trailing 30-day Pricegun median (excluding sales at or below
the cheapest offer so 100-Meat lure listings do not skew the reference), excludes your own stores (`mallbot` and `main`,
by ID and player name), and respects per-day `purchaseLimit` caps.

Flags and defaults for `arbitrage scan`:

| Flag | Default | Meaning |
|---|---|---|
| `--role main\|mallbot` | `mallbot` | Account used for shop universe, live Meat and purchases |
| `--watchlist PATH` | `<stateDir>/scan-watchlist.txt` | Optional extra item IDs (if explicitly given, file must exist) |
| `--max-ratio R` | `0.5` | Buy only up to `floor(reference30d * R)` (`0 < R <= 1`) |
| `--min-sales N` | `8` | Minimum qualifying Pricegun sales in the last 30 days (`>= 1`) |
| `--max-units-per-item N` | Item's `sales30d` | Optional upper cap on units per item (`>= 1`) |
| `--item-budget-percent P` | `5` | Max spend per item as `%` of live start Meat (`0 < P <= 100`) |
| `--day-budget-percent P` | `15` | Max spend per KoL day (03:30 UTC rollover) as `%` of day-start Meat (`0 < P <= 100`) |
| `--reserve-percent P` | `50` | Never drop below `P %` of start Meat (`0 <= P < 100`) |
| `--min-profit M` | `50000` | Minimum expected Meat profit per item and run (`>= 0`) |
| `--tax P` | `0` | Mall tax percentage subtracted from the resale reference (`0 <= P <= 50`) |
| `--auto-buy` | off | Preview qualifying buys (read-only unless combined with `--execute`) |
| `--execute --approval-token TOKEN` | off | Execute purchases (requires `--auto-buy` and valid approval token) |
| `--refresh` | off | Bypass read caches when fetching shop and Mall offers |

Safety rules for `arbitrage scan`:
- Without `--auto-buy`, or with `--auto-buy` alone, the command is strictly read-only (writes neither purchases nor
  `arbitrage-day-meat.json` nor `audit.jsonl`).
- `--execute` requires `--auto-buy` and a valid `--approval-token` (checked before any HTTP request; exit code `2` on
  invalid flags/options/token).
- Every live purchase runs through the same `ItemArbitrageExecutor` path as `arbitrage buy`: fresh Mall/Meat re-quote
  before every POST (price rise or missing offer skips with 0 Meat spent), cross-process daily budget in
  `arbitrage-ledger.json` + day-start Meat anchor in `arbitrage-day-meat.json` (both rolling over at 03:30 UTC), and
  hash-chained logging to `<stateDir>/audit.jsonl`.
- If any purchase returns `Unclear`, remaining items are stopped immediately without retry and the command exits with
  code `4` (`3` if an overlapping live run holds the per-account lock or a guard/refusal/rejection blocked execution
  with zero purchases, `0` otherwise).
- `stdout` is always pure JSON; each confirmed purchase prints one compact `PURCHASE ...` line to `stderr`.

Example cron entry (set up by you with `crontab -e`; for the live `--auto-buy --execute` variant, run
`kolibri agent-mode allow` once in a real terminal and store your approval token in a `0600` file):

```cron
# Every 30 minutes: read-only scan first to observe (compact one JSON object per line into .jsonl via jq -c .)
*/30 * * * * /usr/local/bin/kolibri --experimental arbitrage scan --role mallbot 2>> ~/.local/share/KoLibri/scan-purchases.log | jq -c . >> ~/.local/share/KoLibri/scan-reports.jsonl

# Once satisfied with the read-only scan, uncomment this line (and comment out the read-only line above) for live execution:
# */30 * * * * TOKEN="$(cat ~/.config/kolibri-approval-token)" && /usr/local/bin/kolibri --experimental arbitrage scan --role mallbot --auto-buy --execute --approval-token "$TOKEN" 2>> ~/.local/share/KoLibri/scan-purchases.log | jq -c . >> ~/.local/share/KoLibri/scan-reports.jsonl
```

`reprice` reports suggested prices against the mall floor. `compare` runs the report for specified items.

### Store management (`shop` & `apply-prices`)

```bash
kolibri shop --role mallbot [--search TERM] [--hoarding-only] [--refresh]
kolibri shop add --role mallbot --item ID --qty N --price P [--limit L] [--execute --approval-token TOKEN]
kolibri shop take-back --role mallbot --item ID --qty N [--execute --approval-token TOKEN]
kolibri --experimental apply-prices --role mallbot --set ITEM_ID:EXPECTED:NEW[:LIMIT] [--allow-hoarding-reprice] [--commit]
```

- `shop` supports `--search TERM` (case-insensitive item name substring or exact item ID) and `--hoarding-only` (listings priced at `>= 100,000,000` Meat), and reports `isHoarding` on every listing.
- `shop add` and `shop take-back` preview by default without sending requests; live execution requires `--execute --approval-token TOKEN`.
- `apply-prices` supports an optional fourth `:NEW_LIMIT` field (`0` = unlimited; omitted = keep existing limit).
- **Hoarding protection (`>= 100,000,000` Meat):** `reprice` never suggests lowering hoarding items, and `apply-prices` blocks any price reduction on items priced at `>= 100,000,000` Meat with status `HoardingProtected` (exit `3`, nothing sent) unless `--allow-hoarding-reprice` is explicitly passed.

### KMail and account transfers (`mail` / `kmail` & `transfer`)

```bash
kolibri mail inbox|saved|outbox [--role main|mallbot] [--page N]
kolibri mail list [--folder inbox|saved|outbox] [--role main|mallbot] [--page N]
kolibri mail send --to PLAYER_OR_ID [--role main|mallbot] [--text MSG] [--meat N] [--reserve N] [--item ID_OR_NAME[:QTY|all]]... [--execute --approval-token TOKEN]
kolibri mail save --id MSG_ID [--role main|mallbot] [--execute --approval-token TOKEN]
kolibri mail delete --id MSG_ID [--folder inbox|saved|outbox] [--role main|mallbot] [--execute --approval-token TOKEN]

kolibri transfer --from main|mallbot --to main|mallbot [--item ID_OR_NAME[:QTY|all]]... [--all-tiny-plastics] [--meat N] [--reserve N] [--text MSG] [--execute --approval-token TOKEN]
```

- `mail` (alias `kmail`) reads received items and Meat attachments from Inbox/Saved (`inbox|saved|list`; Outbox lists sent message headers/body without received-attachment parsing). `send`, `save`, and `delete` preview by default (`send` previews perform read-only status/inventory GETs without auto-reconnect; `save`/`delete` previews perform no HTTP requests).
- `transfer` sends items and/or Meat between your own `main` and `mallbot` accounts. It opens both sessions, verifies that each live session's `PlayerId`/`PlayerName` matches its stored role identity and that both roles are distinct accounts, and refuses mismatches or same-account transfers (`exit 3`, nothing sent).
- Every item is checked against live inventory and KoLmafia tradeability before anything is sent (untradeable items, insufficient quantity, insufficient Meat, or reserve breaches exit `3` with nothing sent).
- Live sends acquire a per-sender lock (`mail-send-<role>.lock`) and refresh balances inside the lock so concurrent `mail`/`transfer` CLI invocations cannot breach `--reserve`.
- Payloads with more than 11 distinct items are automatically split into sequential 11-item KMail batches (Meat attached to batch 1 only). If batch 1 is refused with nothing sent, the command exits `3`; if any batch returns `Unclear`, throws an exception, or is refused after an earlier batch already succeeded (`partial: true`), remaining batches stop immediately without retry and the command exits `4` with the full batch report (including the confirmed prefix).
- Live writes require `--execute --approval-token TOKEN` (validated before AgentGuard and before any HTTP request; invalid token exits `2`), verify `save`/`delete` via mailbox read-back, and record every write to `<stateDir>/audit.jsonl`.

### Relay browser (debugging)

```bash
kolibri relay --role main           # prints a URL with a secret; open exactly that URL
```

A local proxy that lets your own browser use the stored KoLibri session, so you can click through the game and compare it with what the CLI does.

- **Only your browser.** It listens on 127.0.0.1 only (default port 8766, so it does not collide with the MCP server's 8765; change it with `--port`). It accepts only the exact host `127.0.0.1:PORT`. The URL printed at start contains a random per-run secret; opening it sets a `SameSite=Strict` cookie that every later request must carry. Other pages, other programs and requests with a foreign `Origin`, `Referer` or `Sec-Fetch-Site` get `403`, so a web page cannot trigger game actions through the relay. Restarting the relay creates a new secret.
- **Minimal forwarding.** Only `Accept`, `Accept-Language`, `Referer`, `Origin`, `X-Requested-With`, conditional-GET headers and the body's `Content-Type` are sent to KoL, plus the stored session cookie and User-Agent. `Set-Cookie` from KoL is not passed to the browser.
- **Streaming and limits.** Images and other binary responses are streamed. HTML, JavaScript and CSS are rewritten (KoL links point back to the relay) in the page's own charset, up to 2 MB; larger text passes through unchanged. At most 8 requests run at once; the rest wait, then get `503`. Upstream requests that take over 60 s get `504`.
- **Rate limit.** Every request to KoL goes through the same process-wide limiter as the rest of KoLibri (default one per 2 s, see `KOLIBRI_MIN_REQUEST_INTERVAL_MS`), so pages with many images load slowly. This is intended.
- **Log.** Every request is logged to `~/.local/share/KoLibri/relay-log.jsonl` and the console: method, path, status, redirect target, byte count and outcome. Query and form values are shown as `…` except a few harmless keys (`snarfblat`, `action`, `whichchoice`, `option`, `which`, `whichitem`, `ajax`); cookies, `pwd` hashes, other header values and error details are never logged or returned in error pages.

Logging in to KoL separately in a browser can end the stored session, so browse through the relay instead and run `kolibri login refresh --role main` if KoL redirects to the login page.

## With an AI assistant

```bash
kolibri-mcp                  # prints a consent code in this terminal
```

The assistant is sent to a consent page, you choose which rights it gets (read, mall buy, adventure, message, item use, ...)
and the limits (Meat per day, price ceiling, reserve). Everything outside that is refused. See
[mcp-access.md](mcp-access.md). The default surface is the 19 core tools (see the README); market, shop and analytics tools need `KOLIBRI_EXPERIMENTAL=1`.

## Request rate

Requests go through one limiter per process, shared by all accounts, every manually followed
redirect and every tool, with two lanes like a browser's main frame and sidebar:

- **Action lane**: anything that changes state or spends turns (adventure, fight, choice, eat/drink/spleen, mall buys,
  kmail, every POST, and any page not known to be a plain read). Strictly one at a time, started at least 2 s apart
  (`KOLIBRI_MIN_REQUEST_INTERVAL_MS`, never below 1000). The lane stays occupied until the response has arrived.
- **Read lane**: idempotent display reads (`api.php` status, `charpane.php`, inventory, mall search, item descriptions).
  Default: starts 1 s apart, at most 2 in flight, so a sidebar or status refresh runs next to an adventure step instead of
  queueing behind it.
- **Global cap**: at most 2 request starts per second over both lanes (a safety net, never above 5).

Presets and overrides: `KOLIBRI_LIMITER_PRESET=browser-like` (or `"limiterPreset": "browser-like"` in the settings file)
reads every 0.4 s, 3 in flight, cap 4 per second; actions keep their 2 s. Single values: `KOLIBRI_READ_INTERVAL_MS`
(min 200), `KOLIBRI_READ_CONCURRENCY` (1 to 4), `KOLIBRI_MAX_REQUESTS_PER_SECOND` (1 to 5); environment beats settings
(`kolReadIntervalSeconds`, `kolReadConcurrency`, `kolMaxPerSecond`), settings beat the preset. After an adventure step the
status and inventory refresh is one parallel read pair, not a second sequential round trip.

Separate processes (for example the CLI and the desktop app running at once) do not coordinate, so together they can
exceed these limits. Pricegun is a different host with its own per-process limiter (2 s,
`KOLIBRI_PRICEGUN_MIN_REQUEST_INTERVAL_MS`); cached results send nothing.

Both intervals, the cache duration, budgets and combat limits are also editable in the desktop **Settings** view
(saved as `desktop-settings.json` in the KoLibri data folder, no secrets; every value has a default, minimum and
maximum). An environment variable, when set, overrides the saved interval and the view says so. Intervals are
applied at startup, so restart after changing them. The game itself ends a fight at 50 rounds; that ceiling is fixed.

## As a library

```csharp
using KoLibri;

await using var kol = KolibriClient.Create();
await using var session = await kol.OpenAsync("main");
var status = await session.Character.GetStatusAsync(refresh: true);
```

`KolibriClient` in package `KoLibri` is the front door: login, one `KolibriSession` per account with facets for
character, inventory, adventures (one runner, `RunAsync`), mall (quote and guarded buy), shop, KMail and daily steps.
See [src/KoLibri/README.md](../src/KoLibri/README.md), [lib-api-0.5.md](lib-api-0.5.md) and the
[cookbook](../samples/cookbook/README.md).

## Choice adventures

If a choice adventure appears during `adventure run`, the run answers it only when the
choice policy has an answer; otherwise it stops with `stopReason: NeedsDecision` and exit code 4 (not an error). The
JSON `needsDecision` lists the choice id, title, options and the exact commands to resume. A choice left open
blocks every page of the game, so always resolve it. `choice pending`, `choice submit` (field `next`) and `needsDecision`
carry `text`, the plain text of the choice page (scripts, markup and the session hash removed, at most 1,500 characters), for
riddles such as the Hidden Temple door (choice 580):

```bash
kolibri choice pending --role mallbot                  # read only: id, title, page text, options (exit 4 if one is open)
kolibri choice submit --role mallbot --choice ID --option N                       # preview
kolibri choice submit --role mallbot --choice ID --option N --execute --approval-token TOKEN
kolibri choice policy list
kolibri choice policy set --choice ID --option N       # always use option N for this choice
kolibri choice policy set --mode auto-safe             # also allow built-in/"leave it" options that cost nothing
kolibri choice policy clear --choice ID                # or --all
```

Policy file: `choice-policy.json` in the KoLibri app data directory (override with `KOLIBRI_CHOICE_POLICY`).
Limits `--max-meat` (0-1,000,000), `--max-hp-percent` (0-100), `--max-adventures` (0-10) default to 0 and only apply
to built-in options; a per-choice default is your explicit decision. The built-in table is empty until choice
data is verified (KoLmafia's bundled data has no choice table); `auto-safe` therefore only takes an option whose text
clearly means leave/ignore/skip and mentions no cost, and only if exactly one option does.
