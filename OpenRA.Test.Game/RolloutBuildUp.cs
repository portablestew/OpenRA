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
using System.Linq;
using NUnit.Framework;
using OpenRA.Traits;

namespace OpenRA.Test
{
	/// <summary>
	/// The S4 build-up (docs/2-plan.md §3, step 3.3): both sides grow to mid-game scale through real production. Each side
	/// deploys its starting MCV with a <c>DeployTransform</c> order, places its structures from its own production queues
	/// with <c>PlaceBuilding</c>, and produces its army and harvesters from those queues. Nothing is created with
	/// <c>CreateActor</c>. The local side's orders go through the order pipeline. The enemy is a bot client, so its orders
	/// are resolved on the actor directly, between ticks, as the Monte Carlo evaluator resolves candidate orders on forks.
	/// </summary>
	static class RolloutBuildUp
	{
		/// <summary>The lobby's Starting Cash, set for both players. Sized for the army and the structures, which are bought, not placed.</summary>
		public const int StartingCash = 20000;

		/// <summary>
		/// Infantry each side produces: the army. The structures and harvesters add about ten per side, so each side reaches about 90
		/// active actors at the end of the build-up. The army is sized so the fork point, after the window's combat, still holds the floor.
		/// </summary>
		public const int ArmyPerSide = 80;

		/// <summary>S4's active-actor floor (docs/2-plan.md §3): both sides together.</summary>
		public const int TargetActive = 100;

		/// <summary>Each side's active-actor floor, so neither side is an empty shell at the fork.</summary>
		public const int SideFloor = 50;

		/// <summary>Ticks in the activity window that ends at the fork point. Production, delivery and combat are observed over it.</summary>
		public const int WindowTicks = 1200;

		/// <summary>Ticks allowed for the build-up before the floors are reached.</summary>
		const int MaxBuildUpTicks = 60000;

		/// <summary>How often the driver checks the queues and retries an order that was not accepted.</summary>
		const int RetryTicks = 10;

		/// <summary>How often the driver places a finished structure. Longer than a tick so a placement resolves before it is repeated.</summary>
		const int PlaceTicks = 5;

		/// <summary>Searching radius for a structure's placement, a little wider than the S1-S3 POWR search.</summary>
		const int PlacementRadius = 14;

		/// <summary>Harvesters each side keeps: the refinery's free one, plus the two bought from the war factory.</summary>
		const int HarvestersPerSide = 3;

		/// <summary>The structures each side builds, with how many it keeps. The barracks is faction-specific and added per side.</summary>
		static (string Name, int Count)[] Structures(string barracks) =>
			[("powr", 3), (barracks, 1), ("proc", 1), ("weap", 1)];

		sealed class Builder
		{
			public Player Player;
			public Actor PlayerActor;
			public bool Local;
			public string Barracks;
			public Actor Mcv;
			public bool Deployed;
			public CPos Home;
			public CPos OreSite;
		}

		/// <summary>Builds the S4 world, runs the build-up to the floors, and runs the activity window to the fork point.</summary>
		public static HeadlessWorld Create() => Create(null);

		/// <summary>
		/// As <see cref="Create()"/>. After each window tick, <paramref name="checkpoint"/> is called with the world, quiet between
		/// ticks, and the number of window ticks run so far (1 to <see cref="WindowTicks"/>). It may read the world and fork it,
		/// but it must not change it.
		/// </summary>
		public static HeadlessWorld Create(Action<HeadlessWorld, int> checkpoint)
		{
			var w = HeadlessWorld.Create(RolloutScenarios.CombatSeed, HeadlessMod.MapUidByTitle(RolloutScenarios.S2MapTitle), StartingCash.ToString());

			Assert.That(w.EnemyPlayer, Is.Not.Null, "The selected map has only one playable slot, so there is no hostile player to build against.");

			var builders = new List<Builder>
			{
				NewBuilder(w, w.LocalPlayer, local: true),
				NewBuilder(w, w.EnemyPlayer, local: false),
			};

			var buildTicks = BuildUp(w, builders);
			var before = Observe(w, builders[0]);
			var ticksBefore = w.TicksAdvanced;

			StartCombat(w, builders);
			for (var t = 0; t < WindowTicks; t++)
			{
				Drive(w, builders);
				w.Tick(1);
				checkpoint?.Invoke(w, t + 1);
			}

			var after = Observe(w, builders[0]);
			Assert.That(w.TicksAdvanced - ticksBefore, Is.EqualTo(WindowTicks));
			AssertWindow(w, before, after, buildTicks);

			var total = RolloutScenarios.ActiveActorCount(w.World);
			Assert.That(total, Is.GreaterThanOrEqualTo(TargetActive),
				$"S4's active-actor floor is {TargetActive}; observed {total}: {RolloutScenarios.ActiveComposition(w.World)}.");
			return w;
		}

		static Builder NewBuilder(HeadlessWorld w, Player player, bool local) => new()
		{
			Player = player,
			PlayerActor = player.PlayerActor,
			Local = local,
			Barracks = player.Faction.InternalName == "soviet" ? "tent" : "barr",
			Mcv = w.World.Actors.Single(a => a.Owner == player && a.Info.Name == "mcv"),
		};

		/// <summary>Deploys both MCVs, then drives every queue until both sides reach the floors. Returns the ticks it took.</summary>
		static int BuildUp(HeadlessWorld w, List<Builder> builders)
		{
			foreach (var b in builders)
				Issue(w, b, new Order("DeployTransform", b.Mcv, false), b.Mcv);

			var start = w.TicksAdvanced;
			for (var step = 0; step < MaxBuildUpTicks && !Ready(w, builders); step++)
			{
				Drive(w, builders);
				w.Tick(1);
			}

			Assert.That(Ready(w, builders), Is.True,
				$"The build-up did not reach {TargetActive} active actors (each side {SideFloor}) within {MaxBuildUpTicks} ticks. " +
				$"Local {Active(w, builders[0])}, enemy {Active(w, builders[1])}: {RolloutScenarios.ActiveComposition(w.World)}.");

			var ticks = w.TicksAdvanced - start;
			TestContext.Progress.WriteLine($"  build-up: {ticks} ticks from the MCV deploys to active {RolloutScenarios.ActiveActorCount(w.World)} " +
				$"(local {Active(w, builders[0])}, enemy {Active(w, builders[1])}).");
			return ticks;
		}

		/// <summary>The build-up is done when each side has its full army and the floors hold. The army is the bulk of the count.</summary>
		static bool Ready(HeadlessWorld w, List<Builder> builders) =>
			RolloutScenarios.ActiveActorCount(w.World) >= TargetActive &&
			builders.All(b => Active(w, b) >= SideFloor && Owned(w, b, "e1") >= ArmyPerSide);

		static int Active(HeadlessWorld w, Builder b) =>
			w.World.Actors.Count(a => a.Owner == b.Player && RolloutScenarios.IsActive(a));

		/// <summary>
		/// One driver step. Deploys finished MCVs, queues structures and infantry that the queues are not yet holding,
		/// places finished structures, and queues the harvesters. Every order is a production or placement order.
		/// </summary>
		static void Drive(HeadlessWorld w, List<Builder> builders)
		{
			foreach (var b in builders)
			{
				if (!b.Deployed)
				{
					var fact = w.World.Actors.FirstOrDefault(a => a.Owner == b.Player && a.Info.Name == "fact" && a.IsInWorld && !a.IsDead);
					if (fact == null)
						continue;

					b.Deployed = true;
					b.Home = fact.Location;
					var ore = RolloutScenarios.NearestOre(w.World, b.Home, 20);
					Assert.That(ore, Is.Not.Null, $"No ore within 20 cells of the {(b.Local ? "local" : "enemy")} base for the refinery.");
					b.OreSite = new CPos((b.Home.X + ore.Value.X) / 2, (b.Home.Y + ore.Value.Y) / 2);
					continue;
				}

				var tick = w.TicksAdvanced;
				if (tick % RetryTicks == 0)
					RequestStructures(w, b);

				if (tick % PlaceTicks == 0)
					PlaceFinished(w, b);

				if (tick % RetryTicks == 0)
					RequestUnits(w, b);
			}
		}

		static void RequestStructures(HeadlessWorld w, Builder b)
		{
			foreach (var (name, count) in Structures(b.Barracks))
				if (Owned(w, b, name) + QueuedCount(b, name) < count)
					Issue(w, b, Order.StartProduction(b.PlayerActor, name, 1), b.PlayerActor);
		}

		/// <summary>Places one finished structure per call. The queue removes an item when its placement resolves.</summary>
		static void PlaceFinished(HeadlessWorld w, Builder b)
		{
			var done = QueueItems(b)
				.Where(i => (bool)RolloutScenarios.Property(i, "Done"))
				.Select(i => (Item: i, Name: (string)RolloutScenarios.Field(i, "Item")))
				.FirstOrDefault(x => x.Name is "powr" or "barr" or "tent" or "proc" or "weap");
			if (done.Item == null)
				return;

			var name = done.Name;
			var near = name == "proc" ? b.OreSite : b.Home;
			var footprint = RolloutScenarios.ValidPlacement(w.World, near, name, PlacementRadius);
			Issue(w, b, new Order("PlaceBuilding", b.PlayerActor, Target.FromCell(w.World, footprint), false)
			{
				TargetString = name,
				ExtraData = b.PlayerActor.ActorID,
			}, b.PlayerActor);
		}

		static void RequestUnits(HeadlessWorld w, Builder b)
		{
			if (Owned(w, b, b.Barracks) > 0 && QueuedCount(b, "e1") == 0)
			{
				var alive = Owned(w, b, "e1");
				if (alive < ArmyPerSide)
					Issue(w, b, Order.StartProduction(b.PlayerActor, "e1", ArmyPerSide - alive), b.PlayerActor);
			}

			if (Owned(w, b, "weap") > 0 && Owned(w, b, "harv") + QueuedCount(b, "harv") < HarvestersPerSide)
				Issue(w, b, Order.StartProduction(b.PlayerActor, "harv", 1), b.PlayerActor);
		}

		/// <summary>
		/// Starts the combat for the window: each side's infantry closes on the other side's infantry and attacks. The local
		/// side's orders go through the pipeline (move, then a queued attack). The enemy's are resolved on each actor.
		/// </summary>
		static void StartCombat(HeadlessWorld w, List<Builder> builders)
		{
			var local = Units(w, builders[0]);
			var enemy = Units(w, builders[1]);
			Assert.That(local.Count, Is.GreaterThan(0), "The local side has no infantry to fight with.");
			Assert.That(enemy.Count, Is.GreaterThan(0), "The enemy side has no infantry to fight with.");

			var gap = local.Min(a => enemy.Min(e => (a.Location.X - e.Location.X) * (a.Location.X - e.Location.X) + (a.Location.Y - e.Location.Y) * (a.Location.Y - e.Location.Y)));
			TestContext.Progress.WriteLine($"  combat start: nearest local to enemy infantry {Math.Sqrt(gap):F1} cells apart; local {local.Count}, enemy {enemy.Count}.");

			for (var i = 0; i < local.Count; i++)
			{
				var target = enemy[i % enemy.Count];
				w.IssueMoveOrder(local[i], target.Location);
				w.IssueOrder(new Order("Attack", local[i], Target.FromActor(target), true));
			}

			for (var j = 0; j < enemy.Count; j++)
				enemy[j].ResolveOrder(new Order("Attack", enemy[j], Target.FromActor(local[j % local.Count]), false));
		}

		/// <summary>
		/// The window observables for the local side: its Earned counter, the HP of every active actor (by ID), and its e1
		/// queue. HP is kept per actor because units produced inside the window arrive at full health and would hide a loss
		/// in a plain sum.
		/// </summary>
		static Snapshot Observe(HeadlessWorld w, Builder b)
		{
			var queued = QueueItems(b).Where(i => (string)RolloutScenarios.Field(i, "Item") == "e1").ToList();
			var first = queued.FirstOrDefault();
			return new Snapshot(
				Earned(b),
				w.World.Actors.Where(RolloutScenarios.IsActive).ToDictionary(a => a.ActorID, HpOf),
				queued.Count,
				first == null ? null : (int)RolloutScenarios.Property(first, "RemainingTime"),
				Units(w, b).Select(a => a.ActorID).ToHashSet());
		}

		sealed record Snapshot(int Earned, Dictionary<uint, int> Hp, int Queued, int? FirstRemaining, HashSet<uint> LocalUnits);

		static int HpOf(Actor a) => a.TraitOrDefault<IHealth>()?.HP ?? 0;

		static void AssertWindow(HeadlessWorld w, Snapshot before, Snapshot after, int buildTicks)
		{
			// The HP loss is over the population active at the window's start. A unit that died counts as 0 HP now.
			var startHp = before.Hp.Values.Sum();
			var endHp = before.Hp.Keys.Sum(id => after.Hp.TryGetValue(id, out var hp) ? hp : 0);

			TestContext.Progress.WriteLine($"  production: local e1 queue entries {before.Queued} -> {after.Queued}, " +
				$"first e1 item RemainingTime {before.FirstRemaining?.ToString() ?? "none"} -> {after.FirstRemaining?.ToString() ?? "none"}, over {WindowTicks} ticks");
			TestContext.Progress.WriteLine($"  delivery: local Earned {before.Earned} -> {after.Earned} (+{after.Earned - before.Earned}), over {WindowTicks} ticks");
			TestContext.Progress.WriteLine($"  combat: HP of the {before.Hp.Count} actors active at the window start {startHp} -> {endHp} (-{startHp - endHp}), over {WindowTicks} ticks");

			// Production advancing: local e1s that did not exist at the window start and are alive at the fork point.
			var produced = after.LocalUnits.Except(before.LocalUnits).Count();
			TestContext.Progress.WriteLine($"  production (units): {produced} new local e1 alive at the fork point, from the queue of {before.Queued} at the window start.");
			Assert.That(produced, Is.GreaterThan(0),
				"Production did not advance in the window: no new local e1 is alive at the fork point.");
			Assert.That(after.Earned, Is.GreaterThan(before.Earned),
				"No harvester delivery landed in the window: the local Earned counter did not rise.");
			Assert.That(endHp, Is.LessThan(startHp),
				"No HP was lost by the actors active at the window start, so the combat is not live.");
			Assert.That(buildTicks, Is.GreaterThan(0));
		}

		static int Earned(Builder b) =>
			(int)RolloutScenarios.Field(b.PlayerActor.TraitsImplementing<object>().First(t => t.GetType().Name == "PlayerResources"), "Earned");

		static List<Actor> Units(HeadlessWorld w, Builder b) =>
			w.World.Actors.Where(a => a.Owner == b.Player && a.Info.Name == "e1" && a.IsInWorld && !a.IsDead).ToList();

		static int Owned(HeadlessWorld w, Builder b, string name) =>
			w.World.Actors.Count(a => a.Owner == b.Player && a.Info.Name == name && a.IsInWorld && !a.IsDead);

		static int QueuedCount(Builder b, string name) =>
			QueueItems(b).Count(i => (string)RolloutScenarios.Field(i, "Item") == name);

		/// <summary>Every item on the player's production queues, queued or finished, read by reflection (the queue types are in OpenRA.Mods.Common).</summary>
		static IEnumerable<object> QueueItems(Builder b)
		{
			foreach (var queue in b.PlayerActor.TraitsImplementing<object>().Where(t => t.GetType().Name.EndsWith("ProductionQueue", StringComparison.Ordinal)))
			{
				var allQueued = (IEnumerable)queue.GetType().GetMethods()
					.First(m => m.Name == "AllQueued" && m.GetParameters().Length == 0)
					.Invoke(queue, null);

				foreach (var item in allQueued)
					yield return item;
			}
		}

		/// <summary>Issues an order the way the side is driven: the local side through the pipeline, the enemy by resolving it on the subject.</summary>
		static void Issue(HeadlessWorld w, Builder b, Order order, Actor subject)
		{
			if (b.Local)
				w.IssueOrder(order);
			else
				subject.ResolveOrder(order);
		}
	}
}
