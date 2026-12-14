# Changelog

## Unreleased

- `StopCondition.ItemStalled(item, turnsWithoutGain)` (`StopConditionKind.ItemStalled`): stops an adventure run when the
  item count does not increase for N played turns (`stopReason: ItemStalled`, exit 0, detail with item, count and turns).
  Available in the CLI via `--stop-when-item-stalls ITEM:N` or `--stop-item ITEM:TARGET --stall-turns N` (also in
  `--conditions-file` and MCP `kol_adventure_run_execute` `conditions` with `kind: "ItemStalled"`).
- `adventure run` (`ChoiceDefaults.Resolver`) now automatically clicks single-option leave choices (such as Hidden City
  shrines 781/783/785/787 showing only option 6 "Step away from the altar" after inserting a stone sphere, or other
  single-option "Leave"/"Walk away" choices without costs), records them in `autoChoices`, and accepts `place.php` as a
  clean choice exit. Multi-option choices are unchanged.
- `equip` (`Character.EquipAsync` / `UnequipAsync`) now verifies against the fresh equipment status that the item is actually
  in the target slot instead of reporting success on an unchanged loadout. When a choice adventure or fight is open (redirect,
  choice/fight response body, or open encounter after an unchanged slot), it fails with exit 3 and a clear `problem` naming
  the open choice ID (e.g. `A choice adventure is open (781); finish it first.`) or fight. Equipping an accessory without
  `--slot` picks the first free accessory slot (`Accessory1`–`Accessory3`) instead of overwriting `Accessory1`.

Quest-CLI hardening after the first live story run (2026-12-12). CLI only; the public library API is unchanged (the library
gained internal hooks the CLI uses: a redirect check for single requests, reading a page as an encounter, and the start index of a run's own adventure).

- `kolibri quest council|boss|tiles`: visit the Council, start the Island War or Goblin King boss and fight it to the end,
  and solve the Hidden Temple tile puzzle (BANANAS). Previews send nothing; live needs `--execute --approval-token`; the
  requests are a fixed allowlist, every redirect is checked against the step's allowed targets before it is followed
  (`RedirectRefused`, exit 4), and `tiles` stops at once on `Squish!`. `quest boss` starts nothing while a fight or choice is
  already open or unreadable, binds its fight actions to the boss start's answer and the expected boss (`--expect-monster`),
  and exits 4 when the win leaves a choice or fight open. `tiles` accepts only a full 7x9 board with one fully active row and
  a solved page with choice 125; the Goblin King preview checks the Knob cake for the Elite Guard Uniform; stacked loot
  (`2 inflammable leaves`) is reported with its quantity.
- `adventure run`: a page that uses no turn and shows no fight or choice is `stopReason: NoProgress` (exit 4), not
  `Complete`. `turnsDone` and `--max-turns` count adventures really spent, not loop passes (a free fight no longer uses up a
  requested turn; `turnsDone` can be lower than before). Free encounters are capped at 10 in a row (`FreeEncounterLimit`,
  exit 3) and `--max-duration-seconds` is checked before every start (`DeadlineReached`, exit 3; a reached time limit used to
  report `Complete`). A pass with no turn and no fight or choice stops at once (`CounterNotMoving`, exit 3), and a call starts at
  most `--max-turns` + 10 adventures (`RunLimit`, exit 3). An old open choice resolved at the start no longer hides an idle location.
- Page text in CLI output also hides short and upper-case `pwd`/`pwdhash` values and cookie values, in titles and details too.
- Turtle choices 329 *Don't Be Alarmed, Now* and 942 *Even Tamer Than Usual* are clicked through by default (they use no
  turn, so they no longer trip the "adventure counter did not change" rule); `--stop-on-turtle` still stops at them.
- `outfit --list` works on the real page (`<select name=whichoutfit>` and `<option value=33>Name` without quotes or
  closing tags). The "Automatic Outfits" group (Your Previous Outfit) is no longer listed as a custom outfit.
- `outfit --list` and `familiar --list` (`Character.GetOutfitsAsync`/`GetFamiliarsAsync`) read the page once more when KoL
  answers a plain GET with a page that is neither the gear page, a login page nor empty (seen once live); if the second answer
  is still foreign, the error names its title.
- `choice pending`, `choice submit` (`next`) and `adventure run` (`needsDecision`) show `text`, the plain text of the choice page.
- `adventure fight --until-end` with no open fight reports `No fight is open (already finished?)` (outcome `NoFight`, exit 0
  like `adventure inspect`) instead of `Unknown`.
- `arbitrage scan`: uses already-loaded own-shop display names as a fallback when an item id is missing from KoLmafia item data,
  and skips items whose name still remains unknown instead of aborting the whole scan. Skipped items are listed under
  `skipped` (`[{itemId, reason: "name unknown"}]`), never bought by `--auto-buy --execute`, and single calls
  (`mall --item`, `arbitrage plan|buy`) as well as non-unknown-name errors remain strict.

## 0.5.0 - Early Alpha

First public release. (0.4.0 was an internal milestone and was never published.)
KoLibri is a KoLmafia-like client for Kingdom of Loathing on a small .NET library: play by hand, farm with a simple
auto-combat loop, and write your own tools with `using KoLibri;`. Usable, not stable; APIs may change before 1.0.

### The library: `KoLibri`
- One package, one namespace, about 110 public types, locked by PublicAPI files.
- `KolibriClient` -> `KolibriSession` per account (free account ids, not fixed roles).
- Status, inventory, consume/use/cast/rest/equip, adventures with one runner (`RunAsync`), pure `ICombatStrategy` and
  `IChoiceResolver`, stop conditions, mall search and price-guarded buying, own shop, KMail, events, raw
  `GetPageAsync`/`PostAsync` through allowlist and rate limiter, one `IActionGuard` hook.
- Optional `KoLibri.Safety`: grants, budgets, approval tokens, audit journal.
- Not in the library on purpose: diet planning, arbitrage, shop CRM. Build them with it.
- Combat macros (`CombatStrategies.Macro`) are experimental (`KOLIBRI0001`): sent as `fight.php` `action=macro` only
  with `KolibriOptions.EnableExperimentalMacros = true`, otherwise refused. First live check on 2026-11-27: single attack,
  runaway and invalid macro behave as documented; repeat, abort and skill are still open
  ([docs/macro-live-check.md](docs/macro-live-check.md), test app `samples/macro-live-check`).
- A fight that KoL ends on the page that started it (auto-attack) is a `FinishedFightEncounter` with monster, outcome,
  loot and meat; the run counts it for `MonsterSeen` and `FightEnded` and sends no fight action.
- `FightRound.Hp`/`Mp` are always the player's values (page markup or `api.php?what=status`), never a number taken from
  the combat text. Choice titles are read from KoL's current header layout.

### Packages and cookbook
- `scripts/pack-lib.sh` packs `KoLibri` and `KoLibri.Safety` and checks the contents. `KoLibri.Core` is bundled inside
  `KoLibri` (private); `KoLibri.Core`, `LibKolibri`, `KoLibri.Daily` and `KoLibri.Extras` are not packable.
- The KoLmafia data files ship in the nupkg and are copied next to your app; `KolibriOptions.DataDirectory`
  overrides the location.
- The tag workflow attaches the two nupkgs to the GitHub release. They are not pushed to nuget.org.
- [samples/cookbook](samples/cookbook/README.md): five small apps (status, farm loop, mall buy, KMail bot, events)
  that use only the public API.
- `scripts/consumer-smoke.sh` builds consumers against the packed nupkgs.

### Apps
- CLI `kolibri`: login/refresh, status, inventory, consume, cast, rest, `adventure run` (auto-combat with HP floor,
  round limit, stop conditions, choice policy), `adventure inspect|step|fight|locations`, `choice pending|submit|policy`,
  `daily run` (with `--only` / `--skip`, aliases `daily campfire|hermit|internet-shop`; owned daily items: cheap toaster,
  VIP Klaw 3x, Cargo Cultist Shorts pocket by value by default (`--cargo-pocket auto|none|N,M`), fancy chess set with
  `--chess`; the run reports what each step gained) and `daily audit`, mall search,
  shop read and `shop add`, pirate keys, relay. Farm flags such as `--combat-rules`, `--recover-hp` and `--stop-item`
  are available on `adventure run`. `reprice` is available with `--experimental`.
- MCP `kolibri-mcp`: 19 core tools by default (`kol_status`, `kol_inventory`, `kol_login_status`,
  `kol_adventure_locations`, `kol_adventure_run_execute`, `kol_combat_inspect`, `kol_combat_decision`,
  `kol_choice_pending`, `kol_choice_options`, `kol_choice_chain_execute`, `kol_use_item`, `kol_consume`, `kol_rest`,
  `kol_price_summary`, `kol_mall_buy`, `kol_send_message`, `kol_daily_audit`, `kol_run_daily_bridge`,
  `kol_meme_shop`); every write is two-step with a `planId` and granted daily limits.
- Desktop: live character pane, inventory, skills, gear, adventures with the auto-combat batch, mall, daily, browser,
  settings. Turtle Tamer encounters are clicked through by default.
- Experimental extras (arbitrage, bribes, CRM, price reports) stay hidden behind `--experimental` /
  `KOLIBRI_EXPERIMENTAL=1`.

### Breaking changes from 0.4 (source checkouts)
- `LibKolibri` / `KoLibri.Core` -> `KoLibri`; roles `Main`/`Mallbot` -> account ids `"main"`/`"mallbot"` (stored
  sessions keep working).
- No `IsStale` snapshots: reads throw `KolibriException`/`SessionExpiredException` instead of returning old data.
- Removed CLI commands exit with code 2 and send nothing: `daily-audit` (now `daily audit`), `combat`, `autocombat`
  (now `adventure inspect` / `adventure run --fight-action`), `adventure-plan` (now `adventure run --max-turns`),
  `mafia-script`, `repl`, `adventure stop|choice-chain`, `daily bribes-sample|send-items|item-arbitrage`. The
  `daily go|breakfast|routine` names are aliases of `daily run`. There are no transfer commands.
- MCP: planner and analytics tools removed from the default surface (experimental only).

### Fixes on 28 November 2026

- Daily reports distinguish steps omitted by `--only` from steps skipped explicitly. The docs cover desktop browser backends, farm flags and CLI approval requirements (#113, #114).
- Mall spend ledgers serialize reservations and reconciliation, enforce current limits before sending and carry in-flight purchases across KoL rollover. Safety budgets and daily markers use the 03:30 UTC rollover. Holds cover ambiguous sends and are pruned when older than yesterday's KoL day (#115–#117, #121, #122).
- Recovery enforces the paid-rest budget and combat limits. Uncertain Hermit trades stop further trades until resolved with `daily hermit-reconcile` (#118, #122).
- Login saves the User-Agent alongside the cookie. Reconnect renews the pair and preserves concurrent account label and tag edits (#119, #121).
- Desktop fixes cover settings, Mall purchase tickets, and the shutdown guard for UI dispatcher and D-Bus waits (#120).
- Meme Shop reports include refused steps and their messages (#123).
- The desktop location picker focuses on playable areas and hides archived locations. The desktop fits at 820px, shows the character's own skills, forces charpane refreshes after actions, and improves dark-theme button contrast. Loot parsing handles plurals and digits, and the Daily briefing follows CLI plans and daily markers (#125–#128).

### Fixes on 30 November 2026

- KoLmail reads live Inbox, Saved and Outbox pages (`sel<id>` checkboxes, `[quoted]` links, Meat attachment tables, `01:59AM` dates). Save and delete post `sel<id>=on`, and `Mail.GetAsync` throws `KolibriException` instead of showing an unrecognized page as an empty folder.

### Known issues in 0.5.0

- MCP BACON top-ups can exceed their reservation if shop income arrives before the fresh quote (audit #1).
- An MCP Mall purchase can use the previous day's hold if its POST crosses KoL rollover (audit #2).
- An ambiguous MCP item-use response can retain only one unit of a multi-item hold. A transport exception can release the hold after dispatch (audit #4).
- Safety can release a turn hold on a blocked encounter that later proves to have spent a turn. Paid rests reserve zero turns (audit #5).
- The relay forwards manual browser actions outside the action guard and its budgets. `--browser-ua` can end the session (audit #6).
- Desktop adventure runs use the initiating click as their entire approval, without a user-issued token (audit #7).
- Windows and macOS builds are validated manually. CI build or test failures on those platforms are tolerated (audit #15).
- CLI gaps: equip and item use are desktop and MCP only; combat macros are not implemented.
- The own shop is read-only in the Desktop UI. With `--experimental`, CLI `apply-prices --commit` changes prices and `reprice` generates a price report. Desktop Arbitrage is behind **Show experimental tools**.
- The desktop client has not been live-tested broadly.
- Live use needs your own account, one session per account; agents must get user confirmation.

## 0.4.0 - internal milestone (never released)

This version was never tagged or published; everything below ships as part of 0.5.0. Included: **LibKolibri** (now `KoLibri`), the CLI (`kolibri` / `kolicli`), the MCP server (`kolibri-mcp`)
and the **desktop UI** (an early example client). It is usable but not stable; interfaces may change before 1.0.

### Highlights
- **Rate limiter:** one process-wide limiter with an action lane (serialized, one per 2 s, `KOLIBRI_MIN_REQUEST_INTERVAL_MS`) and a read lane (display reads, 2 in flight) under a global per-second cap, shared by both account roles and redirect hops; `browser-like` preset and env/settings overrides (see usage). Pricegun has its own limiter.
- **Relay:** `kolibri relay` browses KoL in your own browser through the stored session; loopback only, per-run secret cookie, request log without secrets.
- **Interstitial handling:** pages that interrupt a request are recognised and reported instead of being treated as results.
- **Choice policy and `needsDecision`:** choice adventures follow a configurable policy; when no rule applies the run stops and asks (CLI and MCP) instead of guessing.
- **MCP rights binding:** write tools need granted rights with daily limits, are two-step (preview returns a `planId`, the second call executes once), and `kol_consume` / `kol_rest` are covered by `item.use`. The handshake reports the real package version and an accurate server description.
- **Item classification:** item data and classification used by inventory, mall and planners.
- **Mall purchase reconciliation:** a purchase settles when a fresh inventory read shows exactly the ordered quantity; Meat is only a one-way plausibility check, so shop income no longer turns a successful buy into "unclear". Unclear entries can be resolved by explicit user action (`kolibri mall-reconcile`, Mall page button).
- **Background buy queue:** Buy returns at once; buys are queued per account, each with its own budget slice and status row, sent one POST each, and verified later in batches with one inventory read. Purchase answers are read like KoLmafia does (item table, "You spent", "This store doesn't", "You can't afford", ...); an unrecognised answer shows a redacted snippet, HTTP status and the inventory counts compared.
- **Simpler Desktop Buy:** one click opens one compact confirm (item, shop, unit price, quantity, total, budget left); price, stock and budget are checked once at send time against the offer just read, and the purchase is refused only if the price rose.
- **Pirate encryption keys (Crimbo 2023):** `kolibri keys status|options|assemble|redeem` combines the four parts into complete keys and turns keys into a chosen rare item (only the 28 items the key offers). One request per key, each confirmed by the inventory delta; an unclear step stops the series. `kolibri shop add` lists items in the own store and confirms by reading the store back. Previews send nothing; `--execute` needs `--approval-token`.
- **Arbitrage (experimental, hidden):** plan and buy from live Mall offers with per-shop limits, budget and meat reserve; needs `--experimental`.
- **Desktop browser and auto-login:** a Browser page runs the relay in-process in an embedded web view (own cookie jar, relay origin only); "Log in again automatically" is on by default and renews stale sessions once at start.
- **Desktop tabs:** live character pane, inventory, skills (gated Cast), adventures, mall and daily tabs.

### Docs and tooling
- README, quickstart and usage carry an Early Alpha status block; CLI help states the same.
- Docs fixes: `daily go`, `rest` can cost adventures, MCP rights list, `cast` / `relay` are CLI-only; removed the REPL `bacon` entry that had no handler.
- Tag workflow builds four archives (`linux-x64`, `win-x64`, `osx-arm64`, `osx-x64`) from one commit, checks tag against version, runs a CLI smoke start; the draft is created as a pre-release.

### Known limits
- The desktop UI has not been live-tested broadly.
- (Superseded by 0.5.0: the library nupkgs come with the release.)
- Windows and macOS CI test failures are tolerated for this release; those platforms are validated manually.
- Live use needs your own account, one session per account; agents must get user confirmation.
