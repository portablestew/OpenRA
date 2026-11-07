---
inclusion: auto
name: agent-text-adventure
description: OpenRA text_adventure patterns.
---

# text_adventure

- Banner: `{"cmd":"help"}`. Then `>` marks your turn.
- A command is real JSON: an object, or an array of objects. A string holding JSON (`"{\"cmd\":\"ping\"}"`) is refused.
- Size `timeout_ms` past `timeout_ticks` × `ms_per_tick`: `timeout_ticks` is game time, `timeout_ms` caps only the call's wall clock and never the game.
- Start: `{"cmd":"load_skirmish"}` with tool `timeout_ms=90000, settle_ms=1000`.
- Build: `{"cmd":"build","item":"e1","count":2}`. `eta_ticks` is cumulative; array builds resolve a tick later, so their etas are lower bounds. `add_per_s` is what one copy adds to `spend_per_s` once it builds.
- Production: `{"cmd":"production"}` lists options only when changed; full catalog `{"cmd":"production_tree"}`. Compare `spend_per_s` with `income_per_s` (credits per second) before queuing more; each item's `eta_ticks` is cumulative.
- Fresh producer: `options:[]`, `enabled:false` on first read; read again.
- Place: `{"cmd":"place","item":"powr","cell":[40,50]}`. `cell` is where it placed. `{"cmd":"place"}` with no args places the done queue-head item; with nothing done it errors.
- Finished: a `ConstructionComplete` notification names a structure with `placement_required:true`, so place it. A `UnitReady` notification names a unit with its `cell`.
- `LevelUp` names the unit that gained a level in `item`, its id in `actor`, and its new rank in `level` (1-based).
- `NewOptions` names in `options` the options that became buildable since the last one (empty when none). An ally's has no `options`.
- Wait events: `{"cmd":"wait","timeout_ticks":500,"min_ticks":500}`. `result`: `events`, `timeout`, `paused`, `world_changed`. Events are your ordered movement, combat, production and notifications.
- A `wait` reply carries a header in `state`, not the full digest: `tick`, `game_over`, `winner`, `local_player`, `funds`, `capacity`, `power`, `known_counts`, `threats`, `unit_counts`, `units` (yours), `queues` (yours), and `powers` when an opponent's power timer is visible to you. It has no map. `state` with `detail:"summary"` returns the same header; `state` with no `detail` is the full digest.
- Map: `{"cmd":"map_state"}` writes `map-state.png`, readable with the file Read tool. `{"cmd":"map_state","format":"text"}` returns the grid inline (a space is unexplored); screenshots go to `screenshots/`.
- Always AttackMove to advance; use Move only when you must not fire (retreat, reposition, scout past contact).
- Discover orders: `{"cmd":"orders","actor":12}` -> `orders`, every name the actor takes. Use it to find `Repair` (vehicle at a fix depot), `Dock` (harvester at a refinery) and the player actor's `RepairBuilding`.
- Repair: `{"cmd":"order","actor":<your player actor>,"order":"RepairBuilding","target_actor":<building id>,"on":true}`. One building per call. It drains `funds` as it heals, so check `funds` first. It stays on until you send `on:false`.
- Primary producer: `{"cmd":"order","actor":<building>,"order":"PrimaryProducer","on":true}` makes the building the exit for its queue type, and `on:false` clears it. `on` is required.
- A structure repair holds only while the building is damaged, so it ends at full health: read its `repairing` flag again before you count on it.
- Vision comes only from your units; scout.
- `path.eta_ticks` is a floor.
- A Move reply's `path` and an AttackMove reply's `outcome` say `no_path` when the cell is unreachable: pick another cell. AttackMove `outcome:null` planned no path in time (it may have engaged a target): read the state before you reissue it.
- An Attack reply's `outcome` is `started` or `no_valid_target` with `reason`. `reason:"target is hidden under fog: …"`: scout the target, then attack.
- Sell refunds `RefundPercent` of the cost (default 50), scaled by the building's health: repair before you sell. `{"cmd":"order","actor":<id>,"order":"Sell"}`.
- Power: `power` is `{provided, drained, excess, state}`. `state` is `Normal` (provided ≥ drained), `Low` or `Critical`. Low power disables defenses such as TSLA, AGUN and SAM; PBOX, HBOX, GUN and FTUR keep firing.
- Stats: `fs_grep` `^\^Artillery:|^\^TeslaWeapon:` in `mods/ra/weapons/`. `Range: 12c0` is 12 cells; `7c0` is 7.
- Queue past your funds: `{"cmd":"order","actor":<queue actor>,"order":"StartProduction","item":"e1","extra_data":1}`. `build` refuses an item you cannot afford; `StartProduction` queues it, and it builds as funds arrive.
- Costs compare against `funds`, the spendable total (`cash_funds + resource_funds`). `cash_funds` is only the uncapped pool; `resource_funds` is only the harvested pool, capped by `resource_funds_capacity`. A `SilosNeeded` notification means you are above 80% of that cap, and a harvester stalls at the dock once it is full: build a silo or spend.
- `powers` lists each support power you can see, with its charge. Your own are always listed. An opponent's silo countdown is listed when the engine shows you its timer. A charging power is not ready, and `remaining_ticks` says when it will be. An empty list does not mean no opponent power is charging.
- Group orders are partial: a matched actor that is dead, not owned, or refuses the name is skipped with its `error`, and the rest are ordered. `skipped` lists them, and is absent when none were skipped. The group is refused only when no matched actor can take the order.
- `queued:true` appends to one actor's own activity queue; it does not make a group wait for its other members.
- Unit and structure rows have no `pos`. `damage` appears only when a unit is below full health.
- Husks (`*.husk`) are not in `units`, `unit_counts`, `known_counts` or `threats`; `actors` still lists them.
- A `healed` event marks a medic at work. A repair does not raise it.

## Play

- Avoid `digest:false` unless you need more detail. It drops `state` and the map keys from the reply, header included, so the reply gets thinner, not richer. For more detail, call `state`.
- Prefer long waits over polling: `timeout_ticks` is an integer 0-1000. Call `state` for enemy IDs beyond `threats`. Use the wait header, `production` and `look` for routine monitoring.
- A `known_counts` of zero means you have not seen any, not that there are none.
- Fog and shroud: a structure you have seen stays visible there, and units will attack it, but it gets no state updates: its units row is the snapshot from when you last saw it (AgentObservation.cs:74; FrozenUnderFog.cs:82, :109). Units keep attacking after it is destroyed unless you scout it again. An event's payload carries the values at the moment it was sent (a damaged or healed event on a fogged structure gives its hp after the hit), so it can be newer than the units row's snapshot.
- Hidden artillery can hit your base from fog.
- Attacked from the shroud: `attacker:null` with `attacker_shrouded:true` is a real but unseen attacker. `attacker_bearing` points from the victim at it (null when the firer died before the shot landed).
- NoBuild `reason:"exit_blocked"` on a war factory: `SetRallyPoint` its `producer` to a cell clear of the exit: `{"cmd":"order","actor":<producer>,"order":"SetRallyPoint","cell":[x,y]}`.
- Before a long wait, give an idle unit a cheap order: `{"cmd":"order","actor":<unit>,"order":"Move","cell":[x,y]}` (scouting past contact).

## Harvesting economy

- Payment is per bale, on unload, into the ore pool: a docked harvester unloads one bale per tick
  (BaleUnloadDelay 1, mods/ra/rules/vehicles.yaml:324) and the refinery credits bale x value as
  each bale leaves (Refinery.cs:55-91), capped by silo headroom. A full load is HARV capacity 20
  (vehicles.yaml:329-331) x Ore 25 / Gems 50 (mods/ra/rules/player.yaml:4-6) = 500 / 1000 credits,
  paid over ~20 ticks, not in one event.
- income_per_s is not harvester income: it is the trailing-60-s average of every earned credit
  (per-bale harvest, crates, bounties, sell refunds, spy theft), floored to integer, diluted in a
  world's first minute, and about 0 with full silos while parked harvesters still hold ore.
  spend_per_s is the full-power rate: under Low/Critical power items advance about one tick in
  three (LowPowerModifier 300, player.yaml:17-88), so the real drain is about a third — the
  production comparison advice holds only at full power.
- Estimate trip income yourself: cycle = out + load + back + unload = ~30.9 x d + 120 ticks for a
  one-way distance d cells (travel ~14.2 ticks/cell empty and ~16.7 loaded: HARV Speed 72
  (vehicles.yaml:338), and a full harvester moves at 85% of that, since FullyLoadedSpeed 85 is a
  speed-modifier percent, not a speed (Harvester.cs:44,281-283); load 20 bales x (1 harvest tick +
  BaleLoadDelay 4); unload 20). At the default speed (25 ticks/s) one harvester on ore at d = 5/10/15
  yields roughly 45 / 29 / 21 credits per second — a lower bound (no terrain, contention or dock queue).
- One dock per refinery (structures.yaml:1297-1300; DockHost.cs:68) with at most 3 reservations
  queued (DockHost.cs:27-28), and each refinery brings its own free harvester (FreeActor,
  structures.yaml:1305-1307): refineries and harvesters scale together; build silos to bank more.
- The field is finite: a cell holds at most 12 ore / 3 gems units (world.yaml:209,214), each
  harvest takes exactly one (HarvestResource.cs:94), and ore does not regrow. Harvesters claim
  cells against each other (HarvestResource.cs:52,108): spread patches rather than stacking.
- Full silos stall the harvester at the dock — it accepts 0 bales and keeps docking
  (Harvester.cs:185-201; Refinery.cs:64-70). SilosNeeded fires above 80% of capacity
  (ResourceStorageWarning.cs:23-24), not only at the cap.
- A Move or Stop cancels auto-harvest: re-issue Harvest (it re-queues itself after each docking).
  Auto-search reaches 15 cells from the refinery, 8 from the harvester (vehicles.yaml:325-326).

## Enemy structure intel

- The fog-gated structure inventory is the full digest: state's units carries every known actor,
  enemy structures included, at their frozen (last-seen) cell and hp while fogged, and live while you see
  them (AgentObservation.cs:58-74; AgentStateDump.cs:332-341), and players[].known_counts is the per-type
  count of what you know. threats is a top-15 by standoff, at most 3 per type
  (structures included) — a warning list, not an inventory.
- actors has no fog gate: it lists every live actor matching the filters, so an enemy owner leaks
  structures you have never seen. Never point it at an enemy owner.
- Known is stale until re-scouted: a seen-once structure stays known at its last-seen cell and hp,
  known_counts counts the destroyed-but-unscouted, and units keep attacking the dead one (the fog
  rules above). Re-scout before you count on a structure or commit an attack. A destroyed structure
  stays listed until its cell is seen again (FrozenActorLayer.cs:331; AgentObservation.cs:90).
