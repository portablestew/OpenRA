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
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using OpenRA.Traits;

namespace OpenRA.Test
{
	/// <summary>
	/// The scenario rungs the rollout-fork benchmark and oracle run on, built on <see cref="HeadlessWorld"/>. Each rung is a
	/// live parent that is prepared through the full order pipeline and then left quiet, so that
	/// <see cref="WorldForks.ForkForRollout"/> forks it the way the Monte Carlo driver does. S0 is the rung-5 two-e1 fight;
	/// S1 is S0 with a production queue, one POWR already placed and a second one mid-build during the timed window. Idle
	/// is a control with no combat and no production. S2 is S1 on A Nuclear Winter, with a refinery and a harvester working
	/// the nearest ore field, and a delivery already landed before the fork. S3 is S2 plus two platoons of twelve, one per
	/// side, with the local platoon's move-then-attack orders and the enemy's attack orders in flight at the fork point.
	/// </summary>
	static class RolloutScenarios
	{
		internal enum Rung { Idle, S0, S1, S2, S3, S4 }

		/// <summary>The map S2 is pinned to (docs/2-plan.md §3, map pinning; the title as in its map.yaml).</summary>
		public const string S2MapTitle = "A Nuclear Winter";

		/// <summary>The rung-5 combat seed, so S0 forks the same map and seed the headless-path benchmark used.</summary>
		public const int CombatSeed = 0xC0FFEE;

		public const int IdleSeed = 0xF0F0;

		/// <summary>Cells between the two combatants; well inside the M1Carbine's range so they engage promptly.</summary>
		const int Separation = 2;

		const int SettleTicks = 5;

		/// <summary>Ticks the parent advances before it is forked: the fork point, matching WorldForkTest.</summary>
		public const int TicksBeforeFork = 20;

		const int MaxBuildTicks = 3000;
		const int MaxPlaceTicks = 50;
		const int MaxQueueTicks = 10;

		/// <summary>
		/// The active actors S1 adds on top of S0: the Construction Yard that hosts the production queue, and the POWR it
		/// places. A queue cannot exist without its host, so the host is part of the rung, not an incidental extra.
		/// </summary>
		public const int ProductionAddedActors = 2;

		/// <summary>S2's active-actor floor (docs/2-plan.md §3): two starting MCVs, the S1 pieces, a refinery and a harvester.</summary>
		public const int S2ActiveFloor = 6;

		/// <summary>How far from the home base the harvester's ore field may be; the refinery goes between them.</summary>
		const int OreSearchRadius = 20;

		/// <summary>Ticks allowed for the first harvester delivery to land before the fork point.</summary>
		const int MaxDeliveryTicks = 3000;

		/// <summary>S3's active-actor floor (docs/2-plan.md §3): S2's pieces plus two platoons.</summary>
		public const int S3ActiveFloor = 30;

		/// <summary>Units per platoon, one platoon per side. Two platoons add 2 x this many active actors on top of S2.</summary>
		const int PlatoonSize = 12;

		/// <summary>Ticks the platoons fight before the fork point, so their fire is under way when the parent is forked.</summary>
		const int PlatoonTicks = 20;

		/// <summary>Builds the parent for a rung and leaves it at the fork point, quiet (see <see cref="AssertQuiet"/>).</summary>
		public static HeadlessWorld Create(Rung rung)
		{
			if (rung == Rung.Idle)
			{
				var idle = HeadlessWorld.Create(IdleSeed);
				idle.Tick(TicksBeforeFork);
				return idle;
			}

			if (rung == Rung.S4)
				return RolloutBuildUp.Create();

			var w = rung is Rung.S2 or Rung.S3
				? HeadlessWorld.Create(CombatSeed, HeadlessMod.MapUidByTitle(S2MapTitle))
				: HeadlessWorld.Create(CombatSeed);

			// The POWR is built and placed before the fight is set up, because building it takes thousands of ticks and a
			// fight set up first would be over by the fork point. The mid-build item is queued last, at the fork point.
			if (rung is Rung.S1 or Rung.S2 or Rung.S3)
				PlaceFirstPowr(w);

			// The harvester's first delivery lands before the fight is set up, so the fork is taken while the harvester
			// is working, not while it waits on a fight that a long delivery would outlast.
			if (rung is Rung.S2 or Rung.S3)
				PlaceHarvestingSetup(w);

			var (mineCell, theirsCell) = SetUpCombat(w);

			var platoons = rung == Rung.S3 ? SetUpPlatoons(w, mineCell, theirsCell) : default;
			var healthBefore = ActiveHealth(w.World);
			var ticksBefore = w.TicksAdvanced;
			if (rung == Rung.S3)
				w.Tick(PlatoonTicks);

			if (rung is Rung.S1 or Rung.S2 or Rung.S3)
				QueueMidBuildPowr(w);

			if (rung == Rung.S3)
				AssertPlatoonWindow(w, healthBefore, ticksBefore, platoons);

			var floor = rung switch { Rung.S2 => S2ActiveFloor, Rung.S3 => S3ActiveFloor, _ => 0 };
			if (floor > 0)
				Assert.That(ActiveActorCount(w.World), Is.GreaterThanOrEqualTo(floor),
					$"{rung}'s active-actor floor is {floor}; observed {ActiveActorCount(w.World)}: {ActiveComposition(w.World)}.");

			return w;
		}

		/// <summary>
		/// Places a refinery between the home base and the nearest ore, and a harvester on that ore, then ticks until the
		/// first delivery raises the player's Earned. The refinery and harvester are created directly: the rung is about
		/// their activity, not the cost of building them. Asserts assumption A2: the ore is in reach of a buildable refinery
		/// spot, and a delivery actually occurs headlessly.
		/// </summary>
		static void PlaceHarvestingSetup(HeadlessWorld w)
		{
			var home = w.LocalPlayer.HomeLocation;
			var ore = NearestOre(w.World, home, OreSearchRadius);
			Assert.That(ore, Is.Not.Null, $"A2: no ore within {OreSearchRadius} cells of the home base on '{w.World.Map.Title}'.");

			var refinery = w.CreateActor("proc", w.FindClearArea(new CPos((home.X + ore.Value.X) / 2, (home.Y + ore.Value.Y) / 2), 3, 3));
			w.CreateActor("harv", w.FindClearArea(ore.Value, 1, 1));

			var earnedBefore = Earned(w.LocalPlayer);
			var ticksBefore = w.TicksAdvanced;
			Assert.That(w.TickUntil(() => Earned(w.LocalPlayer) > earnedBefore, MaxDeliveryTicks), Is.Not.Null,
				$"A2: no harvester delivery landed within {MaxDeliveryTicks} ticks of the refinery at {refinery.Location}.");

			var distance = Math.Max(Math.Abs(ore.Value.X - home.X), Math.Abs(ore.Value.Y - home.Y));
			TestContext.Progress.WriteLine($"  A2: ore at {ore.Value}, {distance} cells from home {home}; refinery at {refinery.Location}; " +
				$"first delivery Earned {earnedBefore} -> {Earned(w.LocalPlayer)} after {w.TicksAdvanced - ticksBefore} ticks.");
		}

		/// <summary>The nearest cell, searching outward from <paramref name="near"/>, that holds a resource.</summary>
		internal static CPos? NearestOre(World world, CPos near, int radius)
		{
			var map = world.Map;
			for (var r = 0; r <= radius; r++)
				foreach (var cell in Around(near, r))
					if (map.Contains(cell) && map.Resources[cell.ToMPos(map)].Type != 0)
						return cell;

			return null;
		}

		/// <summary>The player's Earned counter, which rises only when a harvester delivers. Read by reflection: PlayerResources is in OpenRA.Mods.Common.</summary>
		static int Earned(Player player) =>
			(int)Field(player.PlayerActor.TraitsImplementing<object>().First(t => t.GetType().Name == "PlayerResources"), "Earned");

		/// <summary>
		/// The player-owned actors a rung is about: every in-world actor of a playable player, except the player actors
		/// themselves. Map scenery and neutral actors are excluded, so the count is the size of the game the rung models.
		/// </summary>
		public static int ActiveActorCount(World world) => world.Actors.Count(IsActive);

		/// <summary>The active actors grouped by type, such as "e1 x2, mcv x2", so a count can be read against its makeup.</summary>
		public static string ActiveComposition(World world) =>
			string.Join(", ", world.Actors.Where(IsActive).GroupBy(a => a.Info.Name)
				.OrderBy(g => g.Key, StringComparer.Ordinal)
				.Select(g => $"{g.Key} x{g.Count()}"));

		/// <summary>Summed HP of the active actors. Falls when combat lands, which is the vitality check for S0 and S1.</summary>
		public static int ActiveHealth(World world) =>
			world.Actors.Where(IsActive).Sum(a => a.TraitOrDefault<IHealth>()?.HP ?? 0);

		internal static bool IsActive(Actor a) =>
			a.IsInWorld && a.Owner != null && a.Owner.PlayerReference.Playable && a.Info != a.World.Map.Rules.Actors[SystemActors.Player];

		/// <summary>
		/// Remaining ticks of the mid-build POWR on the player's queues, or null when none is mid-build. The queue types
		/// are in OpenRA.Mods.Common, which this assembly does not reference, so they are read by reflection.
		/// </summary>
		public static int? MidBuildRemaining(World world, uint playerId)
		{
			var item = PowrItem(world, playerId, done: false);
			return item == null ? null : (int)Property(item, "RemainingTime");
		}

		/// <summary>
		/// Asserts the quiet state a rollout fork is taken from: the parent is between ticks, with no frame-end tasks pending,
		/// no order buffered for the next frame, no order inside any queued packet, and no immediate order. Returns the
		/// preconditions line the harness prints, which records what was asserted.
		/// </summary>
		public static string AssertQuiet(HeadlessWorld hw, Rung rung)
		{
			var world = hw.World;
			var om = hw.OrderManager;

			Assert.That(world.Paused, Is.False, "The quiet state needs an unpaused parent.");
			Assert.That(((ICollection)Field(world, "frameEndActions")).Count, Is.Zero,
				"The quiet state needs no pending frame-end tasks: the parent is not between ticks.");
			Assert.That(((List<Order>)Field(om, "localOrders")).Count, Is.Zero,
				"The quiet state needs no order buffered for the next frame.");

			foreach (var queue in ((IDictionary)Field(om, "pendingOrders")).Values)
				AssertNoOrders((IEnumerable)queue, "a queued order packet for another client");

			AssertNoOrders((IEnumerable)Field(om.Connection, "immediateOrders"), "an immediate order");
			AssertNoOrders((IEnumerable)Field(om.Connection, "orders"), "a queued order packet");

			return $"preconditions: rung={rung} map={world.Map.Uid} parentTick={world.WorldTick} paused=false " +
				"frameEndTasks=0 localOrders=0 queuedOrders=0 immediateOrders=0";
		}

		static void AssertNoOrders(IEnumerable packets, string what)
		{
			foreach (var entry in packets)
			{
				var packet = entry is ITuple tuple ? tuple[1] : entry;
				Assert.That(((MemoryStream)Field(packet, "data")).Length, Is.Zero,
					$"The quiet state is broken: {what} still carries an order.");
			}
		}

		static (CPos Mine, CPos Theirs) SetUpCombat(HeadlessWorld w)
		{
			Assert.That(w.EnemyPlayer, Is.Not.Null,
				"The selected map has only one playable slot, so there is no hostile player to fight.");

			w.Tick(SettleTicks);

			var (mineCell, _) = w.FindClearRun(w.LocalPlayer.HomeLocation, Separation);
			var theirsCell = mineCell + new CVec(Separation, 0);

			w.CreateActor("e1", mineCell);
			w.CreateActor("e1", theirsCell, w.EnemyPlayer);

			w.Tick(TicksBeforeFork);
			return (mineCell, theirsCell);
		}

		/// <summary>
		/// Two platoons, one per side, around the duel's cells. The local platoon moves to the enemy's line and then attacks;
		/// the enemy platoon attacks at once. The local platoon's orders go through the order pipeline. The enemy is a bot
		/// client, so its orders are resolved on the actors directly, between ticks, as the Monte Carlo evaluator resolves
		/// candidate orders on forks.
		/// </summary>
		static (List<Actor> Mine, List<Actor> Theirs) SetUpPlatoons(HeadlessWorld w, CPos mineCell, CPos theirsCell)
		{
			var mine = new List<Actor>(PlatoonSize);
			var theirs = new List<Actor>(PlatoonSize);
			for (var i = 0; i < PlatoonSize; i++)
			{
				mine.Add(w.CreateActor("e1", w.FindClearArea(mineCell, 1, 1)));
				theirs.Add(w.CreateActor("e1", w.FindClearArea(theirsCell, 1, 1), w.EnemyPlayer));
			}

			for (var i = 0; i < PlatoonSize; i++)
			{
				w.IssueMoveOrder(mine[i], theirsCell);
				w.IssueOrder(new Order("Attack", mine[i], Target.FromActor(theirs[i]), true));
				theirs[i].ResolveOrder(new Order("Attack", theirs[i], Target.FromActor(mine[i]), false));
			}

			return (mine, theirs);
		}

		/// <summary>
		/// Asserts that the platoon window was live: active HP fell from the moment the platoons were ordered to the fork point,
		/// and at least one platoon unit still holds an order there. Prints the window so the record carries the numbers.
		/// </summary>
		static void AssertPlatoonWindow(HeadlessWorld w, int healthBefore, int ticksBefore,
			(List<Actor> Mine, List<Actor> Theirs) platoons)
		{
			var healthAfter = ActiveHealth(w.World);
			var units = platoons.Mine.Concat(platoons.Theirs).ToList();
			var inFlight = units.Count(a => a.IsInWorld && !a.IsDead && !a.IsIdle);
			TestContext.Progress.WriteLine($"  S3 window: active HP {healthBefore} -> {healthAfter} over {w.TicksAdvanced - ticksBefore} ticks; " +
				$"platoon units holding an order at the fork point: {inFlight} of {units.Count}.");
			Assert.That(healthAfter, Is.LessThan(healthBefore), "S3: no active HP was lost in the platoon window, so the combat is not live.");
			Assert.That(inFlight, Is.GreaterThan(0), "S3: no platoon unit holds an order at the fork point.");
		}

		/// <summary>
		/// Builds a Construction Yard and has the player's queue finish and place a POWR through the real orders (the path
		/// <c>WorldForkDivergenceTest</c> proves).
		/// </summary>
		static void PlaceFirstPowr(HeadlessWorld w)
		{
			var player = w.LocalPlayer.PlayerActor;
			var fact = w.CreateActor("fact", w.FindClearArea(w.LocalPlayer.HomeLocation, 3, 3));
			w.Tick(1);

			var footprint = ValidPlacement(w.World, fact.Location);

			w.IssueOrder(Order.StartProduction(player, "powr", 1));
			Assert.That(w.TickUntil(() => PowrItem(w.World, player.ActorID, done: true) != null, MaxBuildTicks), Is.Not.Null,
				"The POWR never finished building.");

			w.IssueOrder(new Order("PlaceBuilding", player, Target.FromCell(w.World, footprint), false)
			{
				TargetString = "powr",
				ExtraData = player.ActorID,
			});
			Assert.That(w.TickUntil(() => PowrAt(w.World, footprint) != null, MaxPlaceTicks), Is.Not.Null,
				$"The PlaceBuilding order never put a POWR on {footprint}.");
		}

		/// <summary>Queues a second POWR at the fork point, so it is mid-build when the parent is forked.</summary>
		static void QueueMidBuildPowr(HeadlessWorld w)
		{
			var player = w.LocalPlayer.PlayerActor;
			w.IssueOrder(Order.StartProduction(player, "powr", 1));
			Assert.That(w.TickUntil(() => PowrItem(w.World, player.ActorID, done: false) != null, MaxQueueTicks), Is.Not.Null,
				"The second POWR never entered the production queue.");
		}

		static Actor PowrAt(World world, CPos cell) =>
			world.Actors.FirstOrDefault(a => a.Info.Name == "powr" && !a.IsDead && a.Location == cell);

		/// <summary>The first queued POWR on the player's production queues whose <c>Done</c> state is <paramref name="done"/>.</summary>
		static object PowrItem(World world, uint playerId, bool done)
		{
			var player = world.Actors.Single(a => a.ActorID == playerId);
			foreach (var queue in player.TraitsImplementing<object>().Where(t => t.GetType().Name.EndsWith("ProductionQueue", StringComparison.Ordinal)))
			{
				var allQueued = (IEnumerable)queue.GetType().GetMethods()
					.First(m => m.Name == "AllQueued" && m.GetParameters().Length == 0)
					.Invoke(queue, null);

				foreach (var item in allQueued)
					if ((string)Field(item, "Item") == "powr" && (bool)Property(item, "Done") == done)
						return item;
			}

			return null;
		}

		/// <summary>
		/// The first top-left cell, searching outward from <paramref name="near"/>, where the game's own placement rule
		/// accepts a POWR. Called by reflection because the rule lives in OpenRA.Mods.Common.
		/// </summary>
		internal static CPos ValidPlacement(World world, CPos near, string building = "powr", int maxRadius = 10)
		{
			var ai = world.Map.Rules.Actors[building];
			var bi = ai.TraitInfos<ITraitInfoInterface>().First(i => i.GetType().Name == "BuildingInfo");
			var buildingUtils = PathFinderOf(world).GetType().Assembly.GetType("OpenRA.Mods.Common.Traits.BuildingUtils");
			var canPlace = buildingUtils.GetMethod("CanPlaceBuilding");

			for (var radius = 0; radius <= maxRadius; radius++)
				foreach (var topLeft in Around(near, radius))
					if ((bool)canPlace.Invoke(null, [world, topLeft, ai, bi, null]))
						return topLeft;

			throw new InvalidOperationException($"No {building} placement found within {maxRadius} cells of {near}.");
		}

		static object PathFinderOf(World world) => world.WorldActor.TraitsImplementing<object>().First(t => t.GetType().Name == "PathFinder");

		/// <summary>The cells at exactly Chebyshev distance <paramref name="radius"/> from <paramref name="center"/>.</summary>
		static IEnumerable<CPos> Around(CPos center, int radius)
		{
			if (radius == 0)
				return [center];

			return Enumerable.Range(-radius, 2 * radius + 1)
				.SelectMany(dy => Enumerable.Range(-radius, 2 * radius + 1)
					.Where(dx => Math.Max(Math.Abs(dx), Math.Abs(dy)) == radius)
					.Select(dx => center + new CVec(dx, dy)));
		}

		const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

		internal static object Field(object target, string name)
		{
			var field = target.GetType().GetField(name, AnyInstance);
			Assert.That(field, Is.Not.Null, $"{target.GetType().Name} has no field {name}; the harness's reflection is stale.");
			return field.GetValue(target);
		}

		internal static object Property(object target, string name)
		{
			var property = target.GetType().GetProperty(name, AnyInstance);
			Assert.That(property, Is.Not.Null, $"{target.GetType().Name} has no property {name}; the harness's reflection is stale.");
			return property.GetValue(target);
		}
	}
}
