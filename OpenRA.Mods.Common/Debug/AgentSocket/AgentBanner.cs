#region Copyright & License Information
/*
 * Copyright (c) The OpenRA Developers and Contributors
 * This file is part of OpenRA, which is free software. It is made
 * available to you under the terms of the GNU General Public License
 * as published by the Free Software Foundation, either version 3 of
 * the License, or (at your option) any later version. For more
 * information, see COPYING.
 */
#endregion

using System;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace OpenRA.Mods.Common.AgentSocket
{
	/// <summary>
	/// Builds the banner each connection receives, and the help command's text (M11). Event payload fields are read from
	/// the DTO records, so the banner lists the keys the hub serializes. The client reads the banner up to its first blank
	/// line, so the text has no blank line except the last one.
	/// </summary>
	public static class AgentBanner
	{
		const string OverflowEvent = "overflow";

		/// <summary>The commands the dispatcher answers, with their request keys and response keys.</summary>
		static readonly (string Name, string Summary, string Example)[] Commands =
		[
			("ping", "-> tick", "{\"cmd\":\"ping\"}"),
			("help", "-> banner (this text, as one string)", "{\"cmd\":\"help\"}"),
			("state", "detail (string: \"full\", the default, or \"summary\")\n"
					+ "                -> tick, ok, cmd: a refresh ack, so this result carries no digest\n"
				+ "                -> with detail summary, the envelope's state is the header a wait reply carries: tick, game_over, winner (once the"
					+ " game is over), local_player, funds, capacity and power (yours), known_counts (by player, the types you know of each),"
					+ " threats (as below), unit_counts (units per owner), units (yours: the same rows as the full digest's own units), queues"
					+ " (yours: queue_type, actor, items in the production item keys, and blocker) and powers (see wait). It has no map or player data.\n"
					+ "                -> the full digest is the envelope's state: ok, cmd, tick, net_frame, map, ms_per_tick, paused,"
				+ " game_over, local_player,"
				+ " players, units, threats, selection\n"
				+ "                -> map is uid, title, bounds ([x, y, width, height], Map.Bounds in cells) and spawns (one per player with a home"
				+ " cell: player, faction, cell [x, y]). Your own buildings in units are id, type, cell and hp, plus repairing (true while you are among its repairers)"
				+ " and power_state (\"down\" when its PowerDown toggle is on, \"starved\" when low power applies to it; omitted when it is on)."
				+ " Every other unit has id, type, owner, cell, facing, hp, max_hp and idle; damage (its damage state) is sent only below"
					+ " full health, and activity (the current activity's class name) only while it has one. No unit row has a pos."
					+ " selection is the sorted ids of the actors your orders selected, empty when none."
				+ " players[].known_counts is the count by type of the actors you know: all of your own, and another player's only where known."
				+ " Husks (wrecks) are not in units, unit_counts or known_counts."
				+ " players[].bot is the AI type of a bot-owned player (null for a human), players[].handicap its handicap percent,"
				+ " and players[].color its #RRGGBB colour."
				+ " A player not allied with you has null funds, cash_funds, resource_funds, resource_funds_capacity and power."
				+ " funds is the spendable total, cash_funds + resource_funds: the in-game counter and the number costs compare against."
				+ " cash_funds is only the uncapped pool, and resource_funds only the harvested pool capped by resource_funds_capacity."
				+ " threats: the top 15 known enemies by standoff; structures included, so it is not a units-only list (the engine's Enemy relationship: neutral civilians and allies"
				+ " are not listed; husks are never listed; at most 3 per type; a recent attacker first), each with id, type, cell,"
				+ " hp, attack_target (the friendly it hit recently, or null: only a recent attacker has one), heading (its facing, not a bearing),"
				+ " bearing (from its closest friendly),"
				+ " friendly_id and distance (world units, 1024 per cell) of that friendly.",
				"{\"cmd\":\"state\"}"),
			("actors", "owner, type (optional filters) -> units. No fog gate: every live actor matching the filters is listed, so an enemy owner leaks structures you have never seen; for a fog-fair enemy inventory use state's units and known_counts", "{\"cmd\":\"actors\",\"type\":\"e1\"}"),
			("maps", "-> maps", "{\"cmd\":\"maps\"}"),
			("load_skirmish", "map (string: a uid or title from maps, or \"random\"; default random); speed (string: a game speed key, one of"
				+ " slowest, slower, default, fast, faster, fastest; default default); opponents (array of objects, default one"
				+ " {\"bot\":\"normal\",\"handicap\":50}; each is bot (string, an AI type the map defines) and handicap (int, 0 to 95 in steps"
				+ " of 5); an empty array is a solo world)\n"
				+ "                -> the state shape, plus skirmish (map, map_requested, speed, and opponents: each with player, bot, handicap"
				+ " and slot), once the new world is ready",
				"{\"cmd\":\"load_skirmish\"}"),
			("order", "exactly one of actor (uint), actors ([uint]), or type (string: a regex matched against the whole type name of"
				+ " each owned actor, so \"e1\" is e1 only and \"e.\" is every e-type); order (string); at most one of cell [x,y],"
				+ " pos [x,y,z], target_actor (uint); optional queued (bool), item (string), extra_data (uint), extra_location [x,y],"
				+ " on (bool; required by a toggle order such as PowerDown, RepairBuilding or PrimaryProducer, and refused for any other name),"
				+ " settle_ticks (Move and AttackMove), await (bool, default true; false is refused, since an order always waits for its outcome)\n"
					+ "                -> tick, min_effect_tick, settled, plus the order's resolution. Every order name reports the"
					+ " resolution, and nothing waits for travel or completion, which are events. Every name except an Attack and a"
					+ " DeployTransform reports valid, effect_tick and settled_ticks, and holds the settle window so trailing events"
					+ " land in this reply; valid:false adds reason and orders (the names the actor accepts)."
					+ " A Move adds path (found | no_path; null when no path was planned within 50 ticks), with the path events' metrics and no planned cells."
					+ " An Attack replaces valid, effect_tick and settled_ticks with outcome (started | no_valid_target; null when"
					+ " unsettled) and returns at the attack's start or its resolve budget, with reason when it did not start."
					+ " An AttackMove adds outcome (started | no_path; null when no path was planned within 50 ticks) and path, since its travel is not awaited."
					+ " A DeployTransform replaces valid, effect_tick and settled_ticks with outcome (completed | canceled; null when"
					+ " unsettled) and waits for the transform to end, with reason when canceled."
				+ " A toggle order adds state (on or off: the state it left once settled, or the state already held) and unchanged"
				+ " (true when that state already held, so nothing was issued)."
				+ " RepairBuilding is a toggle on the player actor, with target_actor the building: its state is on while you are"
				+ " among the building's repairers, so a building at its repairer cap stays off."
				+ " Sell on a sellable structure replaces valid, effect_tick and settled_ticks with outcome (sold; null when unsettled), and a sold event follows."
				+ " A group returns ordered (the actor ids), matched, and results (one per ordered actor: actor, valid, effect_tick, settled,"
				+ " settled_ticks, outcome, reason, orders, error; an Attack or a DeployTransform actor carries only actor,"
				+ " settled, outcome and reason). A group is partial:"
					+ " a matched actor that is dead, not owned, or refuses the name or on, or that dies before the order resolves, is skipped, and the rest are ordered."
					+ " skipped (omitted when none) lists each one with error, and orders when it refused the name."
					+ " The group is refused only when no matched actor can take it."
				+ " A name the actor does not accept is refused: ok:false, error, available (the names it accepts)."
				+ " An unknown target_actor is refused as an unknown target: ok:false, error \"Unknown target_actor <id>\", for a single order and a group alike."
				+ " Call orders to list every name an actor accepts before guessing."
				+ " The exception is Attack, which is never refused here: an attack that cannot start replies no_valid_target."
				+ " Zero or several selectors, a bad regex, or a type with no match are errors",
				"{\"cmd\":\"order\",\"actor\":12,\"order\":\"AttackMove\",\"cell\":[40,50]}"),
			("wait", "timeout_ticks (int), min_ticks (int)\n"
				+ "                -> result:\"events\"|\"timeout\"|\"paused\"|\"world_changed\";"
				+ " events are your ordered movement, combat, production and notifications"
					+ " -> the envelope's state is the summary header (tick, game_over, winner, local_player, funds, capacity, power,"
					+ " known_counts, threats, unit_counts, units (yours), queues (yours), and powers when one is shown: each other player's power"
					+ " whose timer you can see, as order, owner, remaining_ticks and ready; omitted when none), with no map. units and queues"
					+ " are the same rows state gives for your own. Call state for an enemy beyond the 15 threats for its id, and for the map and"
					+ " players' faction, colour, bot and handicap. A threat row already has its id, cell, hp and bearing",
				"{\"cmd\":\"wait\",\"timeout_ticks\":250}"),
			("orders", "actor (uint) -> type, orders (every order name the actor accepts; use it to discover orders: Sell on a sellable"
				+ " structure, a toggle's name such as PowerDown on a toggle building, RepairBuilding on the player actor, "
					+ "PrimaryProducer on a production building, and each"
				+ " support power's key on the player actor)", "{\"cmd\":\"orders\",\"actor\":12}"),
			("production", "-> player, funds, cash_funds, resource_funds, power, income_per_s, spend_per_s, queues (the local player's queues;"
				+ " see Production keys). funds is cash_funds + resource_funds, the total can_afford compares against. income_per_s is the cash"
				+ " earned per second, averaged over the last minute of game time; every earned credit counts: per-bale harvest, crates, bounties, sell refunds; about 0 with full silos while parked harvesters still hold ore. spend_per_s is what the items now building spend per second at full power; under Low or Critical power items advance about one tick in three, so the real drain is about a third. Compare the two in the power state you are in"
				+ " before queuing more. An item's eta_ticks is the ticks until it is done, counting the items ahead of it; null"
				+ " behind a finished item that waits for placement. A queue's options are listed"
				+ " only when they changed since this connection last read them (changed says whether they were); the first read after"
				+ " connect, and the first read after a world change, lists them all", "{\"cmd\":\"production\"}"),
			("production_tree", "-> the same keys as production: the full catalog, with every option of every queue in full", "{\"cmd\":\"production_tree\"}"),
			("powers", "-> powers: each support power you can see, with its charge: order (the key an order names), owner, name, description,"
				+ " ready, remaining_ticks, total_ticks, active, disabled, one_shot. Your own powers are always listed; another player's only when its"
				+ " timer is shown to you, as the engine shows it (DisplayTimerRelationships includes your relationship with its owner)."
				+ " An opponent's power is absent until its building exists, and it is absent for good when the engine hides its timer from"
				+ " you (TS's nuke has DisplayTimerRelationships None), so an empty list does not mean no opponent power is charging."
				+ " Each key is also one of the player actor's orders, and an order for a power that is not ready is refused with ok:false,"
				+ " error, ready:false and remaining_ticks", "{\"cmd\":\"powers\"}"),
			("build", "item (string); optional count (positive int, default 1)\n"
				+ "                -> ok, actor, queue_type, item, count, tick, min_effect_tick, ready, eta_ticks, add_per_s, blocked_by."
				+ " Not buildable now: ok:false, error, available (the items build accepts now: buildable and affordable; empty with low funds means unaffordable, not unbuildable: the error sentence names the cost and your funds),"
				+ " missing_prerequisites (every unmet prerequisite; null if the refusal is not about prerequisites), ready and"
				+ " eta_ticks (both null: a refused build queues nothing). On success, ready is always false, and eta_ticks is the"
				+ " ticks until the first copy queued by this request is done, counting the items ahead of it in its queue at the"
				+ " current power; null while a finished item at the head of that queue holds it until it is placed. add_per_s is"
				+ " what one copy adds to production's spend_per_s while it builds at the head of its queue (credits per second"
				+ " at full power; one copy at a time, so not times count). blocked_by names the finished item at the head of the"
				+ " queue this one joins, which holds the queue until it is placed (null when that head is not finished); a"
				+ " refusal carries it too",
				"{\"cmd\":\"build\",\"item\":\"e1\",\"count\":2}"),
			("cancel", "item (string); optional count (positive int, default 1)\n"
				+ "                -> ok, actor, queue_type, item, canceled, tick, min_effect_tick. Removes up to count queued copies of item from the"
				+ " first owned queue that holds it, last copy first. A copy in progress goes when it is the last copy. Nothing queued,"
				+ " or the producer disabled: ok:false, error",
				"{\"cmd\":\"cancel\",\"item\":\"powr\",\"count\":1}"),
			("place", "optional item (string; default: the finished item at a queue head, which holds its queue until placed); optional cell [x,y]"
				+ " (default: the producer's location)\n"
				+ "                -> ok, item, requested_cell, search_from, cell, actor, settled, tick, min_effect_tick. The nearest"
				+ " valid cell within 10 of search_from is used (cell is where it placed, not requested_cell), and the reply waits for"
				+ " the building, so actor names what it placed"
				+ " (null when unsettled, in a paused game). Not done: ok:false, error. No valid cell: ok:false, error,"
				+ " cells_checked, candidates (the nearest 8 cells, each with cell and reason), and look (the look command's reply over those"
				+ " cells, so the blockers show). A successful place has no look. A refusal has one, empty with no candidates.",
				"{\"cmd\":\"place\",\"item\":\"powr\",\"cell\":[40,50]}"),
			("deploy", "actor (uint, an mcv); optional at [x,y] (the top-left cell, anywhere on the map, no search); optional await (default"
				+ " true; false is refused, since a deploy always waits for its outcome)\n"
				+ "                -> ok, cmd, actor, requested_cell, cell, moved (true when a Move took the actor there first),"
				+ " settled, outcome (completed or canceled; null when unsettled), reason (null unless canceled), tick, min_effect_tick."
				+ " The cell is the actor's own when its footprint is valid there, else the nearest valid, reachable cell within 20. One reply covers"
				+ " the Move and the deploy. No valid cell: ok:false, error, cells_checked, candidates (the nearest 8 cells, each with cell and reason),"
				+ " and look (the look reply over those cells, so the blockers show). A successful deploy has no look."
				+ " A refusal has one, empty with no candidates.",
				"{\"cmd\":\"deploy\",\"actor\":123}"),
			("screenshot", "optional actor (uint): centre the view on that live unit first; optional dir (string): the folder to write to,\n"
				+ "                default screenshots in the workspace\n"
				+ "                -> ok, cmd, path (the PNG, already written), actor, center_px, unit_px (map pixels, not window pixels; null when no unit was asked for),"
				+ " tick. Waits for the next rendered frame to be saved, so the file exists when the reply arrives."
				+ " No window (headless), no world view, the shellmap, an unknown or dead actor, or a failed write: ok:false, error",
				"{\"cmd\":\"screenshot\",\"actor\":12,\"dir\":\"shots\"}"),
			("undo", "offset (signed int ticks) or at_tick (int); exactly one\n"
				+ "                -> tick, requested_tick, moved_ticks, held; nearest snapshot restored, window kept;"
				+ " pending orders fail with restored; last item in an array only",
				"{\"cmd\":\"undo\",\"offset\":-250}"),
			("map_state", "format png (default) or text\n"
				+ "                -> png: ok, cmd, path (map-state.png in the workspace, or null), render (ok or unavailable), reason (only when"
				+ " unavailable), map_px_per_cell (4), origin [x, y] (the top-left map cell), size [w, h] (pixels), tick. Terrain: unexplored"
				+ " black, explored but unseen darkened. The image is the discovered map state and expands as your units reveal terrain."
				+ " Overlays: blips in the owner's colour (players[].color; actors you know); selected units get a green crosshair, a yellow path ending in a red X,"
				+ " and a red line to their attack target. Writes a file\n"
				+ "                -> text: ok, cmd, format, origin [x, y], size [w, h] (cells), legend (glyph: meaning), rows (one string per map row, top"
				+ " first; a space is unexplored, a lower-case terrain letter is under fog, $ a resource, B and U your structure and unit, A an ally,"
				+ " E and X an enemy structure and unit, N neutral), tick",
				"{\"cmd\":\"map_state\",\"format\":\"text\"}"),
			("look", "at [x, y] or points [[x, y], ...] (at most 16), an optional k (0 to 100, default 20; 0 returns cells and"
				+ " summary, no actors), and an optional radius (1 to 20\n"
				+ "                cells, default 10) for the class summary\n"
				+ "                -> cells (per cell: cell, terrain, buildable, and resource and density when the cell has them), actors (the k\n"
				+ " nearest you know, of any owner: id, type, owner, cell, hp), and summary (one entry per point: pt, radius, cells, classes).\n"
				+ " With points, each actor also has dist (world units, 1024 per cell) and pt, the point it is nearest to, and the k is shared\n"
				+ " so each point gets a fair share. Scenery (trees, husks, map props, spawn markers) is left out, but a known crate is listed.\n"
				+ " buildable means a construction yard could stand on the cell. Each summary class names kind (terrain, resource or"
				+ " blocking), the engine's own class, count\n"
				+ " (cells) and nearest (cell and distance in world units); cells is how many on-map cells within radius the counts cover, so a\n"
				+ " summary is a neighbourhood, not a survey. terrain is the tileset's type (RA: Clear, Road, Rock, Water, River, Beach, Bridge,\n"
				+ " Rough, Tree, Wall, Ore, Gems), resource is the mod's type (RA: Ore, Gems, at any density), and blocking is the map-editor\n"
				+ " category the occupying actor's rules declare (RA trees are Tree), or a crate's crush class (RA: crate), counted only for\n"
				+ " actors you know, so an unseen doodad is not counted. An empty or invalid selector is ok:false, error",
				"{\"cmd\":\"look\",\"points\":[[40,50]],\"k\":5,\"radius\":10}"),
			("montecarlo", "on (bool, required) -> ok, cmd, enabled, status (off | idle | active: the Monte Carlo label's state, idle meaning on but"
				+ " the selection is not one eligible mobile unit), unit (the active unit's type, else null), selection (sorted ids). Sets the"
				+ " mode as the hotkey does; local and unsynced, issues no order",
				"{\"cmd\":\"montecarlo\",\"on\":true}"),
			("select", "actor (uint) -> ok, cmd, enabled, status, unit, selection. Replaces the selection with that one live actor, as a click"
				+ " does. Issues no order. An unknown or dead actor is ok:false, error",
				"{\"cmd\":\"select\",\"actor\":12}"),
		];

		/// <summary>Each event group, the event type it carries, and the record that defines the payload.</summary>
		static readonly (string Group, string Event, Type Payload)[] Events =
		[
			("damage", "damaged", typeof(DamagedV1)),
			("damage", "healed", typeof(HealedV1)),
			("killed", "killed", typeof(KilledV1)),
			("captured", "captured", typeof(CapturedV1)),
			("orders", "order", typeof(OrderEventV1)),
			("production", "produced", typeof(ProducedV1)),
			("production", "placed", typeof(PlacedV1)),
			("production", "sold", typeof(SoldV1)),
			("visibility", "spotted", typeof(SpottedV1)),
			("stance", "stance", typeof(StanceV1)),
			("path", "path", typeof(PathV1)),
			("activity", "activity", typeof(ActivityV1)),
			("power", "power_low", typeof(PowerEventV1)),
			("power", "power_restored", typeof(PowerEventV1)),
			("power", "power_ready", typeof(PowerReadyV1)),
			("power", "power_seen", typeof(PowerSeenV1)),
			("player", "defeated", typeof(DefeatedV1)),
			("player", "game_over", typeof(GameOverV1)),
			("notification", "notification", typeof(NotificationV1)),
			("crate", "crate", typeof(CrateV1)),
		];

		/// <summary>The command names, in banner order.</summary>
		public static string[] CommandNames => Commands.Select(c => c.Name).ToArray();

		/// <summary>The event types, one per group, in banner order. The overflow marker is not a group and is listed separately.</summary>
		public static string[] EventTypes => Events.Select(e => e.Event).Append(OverflowEvent).ToArray();

		public static string Build()
		{
			var text = new StringBuilder();
			text.Append("OpenRA agent debug socket, schema v1. Send one JSON object per line, or one JSON array of objects per line.\n");
			text.Append("A command is real JSON, never a string holding JSON.\n"
				+ " One response line per request.\n");
			text.Append("Every response but help is an envelope: results, events, state, tick, map_state_png, map_state_tick, map_state_render,\n"
					+ "    map_px_per_cell, map_origin, map_size.\n");
			text.Append("Inside results, responses echo cmd and carry ok. Errors carry ok:false and error.\n");
			text.Append("Conventions, each stated once here:\n");
			text.Append("  Bearing: 8-way N/NE/E/SE/S/SW/W/NW on map axes (+X East, +Y South),\n");
			text.Append("    from a friendly reference actor toward an enemy or target.\n");
			text.Append("    heading is an actor's own facing or motion direction, never a bearing.\n");
			text.Append("    damaged.attacker_bearing runs from the victim toward the attacker.\n");
			text.Append("  Fog: known means visible, or a FrozenUnderFog last-known snapshot,\n");
			text.Append("    and extends to radar-dot actors once a GPS satellite is launched.\n");
			text.Append("    An attacker is named only when known. Otherwise attacker, attacker_type and attacker_owner are null,\n");
			text.Append("    attacker_shrouded is true, and attacker_bearing is given.\n");
			text.Append("    The same rule holds for events: damaged, healed, killed, captured, crate, order, produced, placed, sold,"
				+ " stance, path and activity are sent only\n");
			text.Append("    for your own actors and known ones. Path and move activity are sent only while an order you issued drives the actor,\n");
			text.Append("    so an autonomous harvester stays quiet. A captor, producer, collector, attacker or order target is named only when known, else null.\n");
			text.Append("    spotted is sent once per enemy actor, when you first come to know it (visible, a last-known snapshot, or a GPS dot).\n");
			text.Append("    A re-reveal from fog is not sent again. Scenery and husks are never spotted. Its cell is its top-left cell.\n");
			text.Append("    power_low, power_restored, defeated, game_over and overflow name no actor, so they are always sent. power_ready is sent for\n");
			text.Append("    your own powers, and for another player's only when its timer is shown to you (see powers). notification is sent only for your\n");
			text.Append("    side and your allies, and the cash counter's tick notifications are not sent: cash is in state and production.\n");
			text.Append("    power_seen is sent once per power, the first time its timer is shown to you, with its key, name, remaining_ticks"
				+ " and total_ticks (see powers).\n");
			text.Append("    A notification that announces a finished item (ConstructionComplete for a structure, UnitReady for a unit) names it in item,\n");
			text.Append("    and queue_type names the queue that built it. A structure has placement_required true: place it. A unit has cell, where it was built.\n");
			text.Append("    A structure of yours also has placeable, every finished structure place accepts now, and blocked_by when items wait behind it.\n");
			text.Append("    NewOptions names in options the options that became buildable since the last one (empty when none). An ally's has no options.\n");
			text.Append("    NoBuild for a finished unit that cannot leave names item, queue_type, reason (exit_blocked, producer_paused, producer_reserved,\n");
			text.Append("    no_producer), producer (exit_blocked, producer_reserved) and blocked_by when items wait behind it. InsufficientFunds names item,\n");
			text.Append("    reason (production, repair), cost, funds, short_by, and for production queue_type and remaining_cost; the engine sends it at most\n");
			text.Append("    once per 30 s real time, so one can stand for a long stall. Keys with no known value are omitted.\n");
			text.Append("    LevelUp names item, actor (the unit's id) and level (the new rank, 1-based).\n");
			text.Append("  Null and omitted: a null key is present with no value (an unknown value, or an optional request key left out).\n");
			text.Append("    A key that does not apply is omitted:\n");
			text.Append("    dist and pt in look actors without reference points, and look on a refusal with no local player.\n");
			text.Append("Commands (request keys, then response keys):\n");
			foreach (var (name, summary, example) in Commands)
			{
				Row(text, name, 11, summary);
				Row(text, "", 11, $"example: {example}");
			}

			text.Append("Event types, in the envelope's events. Each event is one object; its event key names its type:\n");
			foreach (var (group, type, payload) in Events)
				Row(text, group, 12, $"{type}: {Fields(payload)}");

			Row(text, "(any)", 12, $"{OverflowEvent}: {Fields(typeof(OverflowV1))}");
			Row(text, "path", 12, $"metrics (in path events): {Fields(typeof(PathMetrics))}. eta_ticks is approximately path_len at"
				+ " declared speed; null without a path");
			Row(text, "activity", 12, "kind: move or transform; state: started, completed or canceled; reason (null unless the activity"
				+ " says why it ended): reached or blocked (a move completed), interrupted (a Stop or a new order canceled it),"
				+ " cannot_deploy or destroyed (a transform canceled)");

			text.Append("Player keys, in state.players:\n");
			Row(text, "player", 12, Fields(typeof(PlayerV1)));
			Row(text, "power", 12, $"{Fields(typeof(PowerV1))} (power is null without a PowerManager)");

			text.Append("Production keys, in production.queues:\n");
			Row(text, "queue", 12, Fields(typeof(ProductionQueueV1)));
			Row(text, "option", 12, Fields(typeof(ProductionOptionV1)));
			Row(text, "item", 12, Fields(typeof(ProductionItemV1)));
			Row(text, "prerequisite", 12, "all must be met; a name is met when an owned actor grants it. A ~ prefix hides the option"
				+ " until the name is met; a ! prefix inverts it (the option is unavailable while the name is met)."
				+ " techlevel.* names are tech-level gates");

			text.Append("Notes:\n");
			text.Append("  After the banner, and after every response, the server sends a lone > line as a prompt: it is your turn.\n");
			text.Append("  A > line is not a response and not an event; skip lines that are just >.\n");
			text.Append("  An array is one request: the items run in order and results is one JSON array, one result per item.\n");
			text.Append("  The envelope: results (the request's result, or the array), events (the turn's events, each once: the first 2 of each type and name in full,"
				+ " then {event, aggregated, tick_from, tick_to, actors, name}), state (the digest: the fields the state\n"
				+ "    row lists), tick (the game clock after the request). The map image: map_state_png (its workspace path, or\n");
			text.Append("    null), map_state_tick (the tick it was rendered at, equal to tick after a world-changing request), map_state_render\n");
			text.Append("    (ok or unavailable), and map_px_per_cell, map_origin, map_size (its geometry).\n"
				+ "    A marker's aggregated is the true count of its events, and a marker may cover a single event. actors is always present:\n"
				+ "    up to 10 of the distinct actors they covered, and [] when they name none. name is the notification or power name they share,\n"
				+ "    and is left out when there is none.\n"
				+ "    A damaged or healed marker for one victim also has damage_total (the hits summed), hp_from (HP before its first suppressed hit;"
				+ " for a heal, HP after its first heal), hp_to (HP after its last) and attackers (the known attackers or healers). A marker past"
				+ " the first 10 victims has damage_total and attackers only. Each of these is left out when it has no value.\n"
				+ "    A notification's marker is per name and item, and carries the latest suppressed one's item, queue_type, reason, cost,"
				+ " remaining_cost, funds, short_by, producer, blocked_by, cell, placement_required, options, placeable, actor and level, each left out when unknown.\n"
				+ "    A connection's first envelope has initial:true, its state in full, and no events from before its first request.\n"
				+ "    The static data (state.map, state.ms_per_tick, and players' faction, color, bot and handicap) rides with the state until a world change (an undo,\n"
				+ "    a load_skirmish, a new world) or a reconnect; in the envelopes between, those keys are null.\n"
				+ " With no world loaded, tick, state and\n");
			text.Append("    the image are null, and render is unavailable.\n");
			text.Append("  Add \"digest\":false to an object request to drop state and the map keys. An array drops them only when every item sets it.\n");
			text.Append("  Selection: an issued order selects its actor, so world.Selection is the actors a request ordered (an array: their union).\n");
			text.Append("    A request with no order leaves the selection alone.\n");
			text.Append("  A failing item does not stop the rest. A slow awaited item delays the response until it settles or its tick budget runs out.\n");
			text.Append("  order min_effect_tick is a lower bound (tick + 1). The order applies on or after it; network frame delay can make it later.\n");
			text.Append("  An order or a deploy always waits for its outcome: await:false is refused, and wait takes no job.\n");
			text.Append("  An overflow event is sent before the events that follow it. dropped counts the events a full queue discarded.\n");
			text.Append("  healed is any heal other than a repair: a medic's, for one. A repair, by a depot or a structure's own"
				+ " repair, raises neither damaged nor healed. A husk's damage and death are not sent.\n");
			text.Append("  The player actor is production.queues[].actor; each support power's key (see powers) is one of its orders.\n");
			text.Append('\n');
			return text.ToString();
		}

		static void Row(StringBuilder text, string head, int width, string body)
		{
			text.Append("  ").Append(head.PadRight(width)).Append(' ').Append(body).Append('\n');
		}

		/// <summary>The wire keys of a payload record, in declaration order. The event key is omitted: each line names it.</summary>
		static string Fields(Type payload)
		{
			var parameters = payload.GetConstructors(BindingFlags.Public | BindingFlags.Instance)[0].GetParameters();
			return string.Join(", ", parameters
				.Where(p => p.Name != "Event")
				.Select(p => JsonNamingPolicy.SnakeCaseLower.ConvertName(p.Name)));
		}
	}
}
