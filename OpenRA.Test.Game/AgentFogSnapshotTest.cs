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
using System.Text.Json;
using NUnit.Framework;
using OpenRA.Traits;

namespace OpenRA.Test
{
	/// <summary>
	/// The fog snapshot (11.1): a fogged enemy structure is reported from its FrozenUnderFog snapshot, not from the live actor. The
	/// state units row and the threats row carry the cell and hp it had when the local player last saw it, and they update when it is
	/// seen again. A structure destroyed out of sight stays listed until its cell is seen again, as FrozenActorLayer keeps a fogged
	/// entry. Infantry have no snapshot in ra, so the structure is the powr building, as in AgentFogTest.
	/// </summary>
	[TestFixture]
	sealed class AgentFogSnapshotTest
	{
		const int Seed = 0x5A4A;
		const string Structure = "powr";
		const string Infantry = "e1";

		/// <summary>Ticks to let visibility, frozen snapshots and the world update.</summary>
		const int SettleTicks = 5;

		bool savedAgentSocket;

		[OneTimeSetUp]
		public void InitializeMod()
		{
			HeadlessMod.Require();
		}

		[SetUp]
		public void EnableAgentSocket()
		{
			savedAgentSocket = Game.Settings.Debug.AgentSocket;
			Game.Settings.Debug.AgentSocket = true;
		}

		[TearDown]
		public void RestoreAgentSocket()
		{
			Game.Settings.Debug.AgentSocket = savedAgentSocket;
		}

		/// <summary>The state unit row of an actor, or null when the state does not list it.</summary>
		static JsonElement? UnitRow(JsonDocument doc, uint id)
		{
			var rows = doc.RootElement.GetProperty("units").EnumerateArray()
				.Where(u => u.GetProperty("id").GetUInt32() == id).ToArray();
			return rows.Length == 0 ? null : rows[0];
		}

		/// <summary>The threat row of an actor, or null when the threats do not list it.</summary>
		static JsonElement? ThreatRow(JsonDocument doc, uint id)
		{
			var rows = doc.RootElement.GetProperty("threats").EnumerateArray()
				.Where(t => t.GetProperty("id").GetUInt32() == id).ToArray();
			return rows.Length == 0 ? null : rows[0];
		}

		/// <summary>The count of one type a player has in known_counts, or 0 when none is listed.</summary>
		static int KnownCount(JsonDocument doc, string player, string type)
		{
			var counts = doc.RootElement.GetProperty("players").EnumerateArray()
				.Single(p => p.GetProperty("name").GetString() == player).GetProperty("known_counts");
			return counts.TryGetProperty(type, out var value) ? value.GetInt32() : 0;
		}

		static bool IsCell(JsonElement row, CPos cell)
		{
			var c = row.GetProperty("cell");
			return c[0].GetInt32() == cell.X && c[1].GetInt32() == cell.Y;
		}

		[TestCase(TestName = "A fogged enemy structure reports its last-seen cell and hp in units and threats, and its live values once seen again")]
		public void FoggedStructureReportsItsSnapshot()
		{
			using var hw = HeadlessWorld.Create(Seed);
			var local = hw.LocalPlayer;
			var enemy = hw.EnemyPlayer;
			hw.Tick(SettleTicks);

			var area = hw.FindClearArea(enemy.HomeLocation, 3, 3);
			var target = hw.CreateActor(Structure, area, enemy);
			var scout = hw.CreateActor(Infantry, area + new CVec(3, 0));
			hw.Tick(SettleTicks);
			Assert.That(local.Shroud.IsVisible(target.CenterPosition), Is.True, "Precondition: the scout should make the structure visible.");

			var health = target.TraitOrDefault<IHealth>();
			var seenHp = health.HP;
			var seenCell = target.Location;
			using (var seen = AgentStateDumpTest.State())
			{
				var row = UnitRow(seen, target.ActorID);
				Assert.That(row, Is.Not.Null, "A visible enemy structure is in state units.");
				Assert.That(row.Value.GetProperty("hp").GetInt32(), Is.EqualTo(seenHp), "A visible structure reports its live hp.");
			}

			// The scout leaves: the structure fogs, and the snapshot holds the cell and hp it had when last seen.
			scout.Dispose();
			hw.Tick(SettleTicks);
			Assert.That(local.Shroud.IsVisible(target.CenterPosition), Is.False, "Precondition: the structure should be fogged again.");
			var frozen = local.PlayerActor.TraitOrDefault<FrozenActorLayer>().FromID(target.ActorID);
			Assert.That(frozen is { IsValid: true }, Is.True, "Premise: the fogged structure has a valid snapshot.");

			// Damaged while it stays fogged: the live hp falls, and the snapshot does not follow it.
			var attacker = hw.CreateActor(Infantry, hw.FindClearArea(area, 2, 2, 12), enemy);
			health.InflictDamage(target, attacker, new Damage(health.MaxHP * 3 / 4), true);
			hw.Tick(SettleTicks);
			Assert.That(target.TraitOrDefault<IHealth>().HP, Is.LessThan(seenHp), "Premise: the structure took damage.");
			Assert.That(local.Shroud.IsVisible(target.CenterPosition), Is.False, "Premise: the structure is still fogged.");

			using (var fogged = AgentStateDumpTest.State())
			{
				var row = UnitRow(fogged, target.ActorID);
				Assert.That(row, Is.Not.Null, "A fogged structure with a snapshot stays in state units.");
				Assert.That(row.Value.GetProperty("hp").GetInt32(), Is.EqualTo(seenHp),
					"A fogged structure reports the hp it had when last seen, not its live hp.");
				Assert.That(IsCell(row.Value, seenCell), Is.True, "A fogged structure reports the cell it had when last seen.");
				Assert.That(row.Value.TryGetProperty("damage", out _), Is.False,
					"A fogged structure reports the damage state it had when last seen: undamaged, so no damage key.");

				var threat = ThreatRow(fogged, target.ActorID);
				Assert.That(threat, Is.Not.Null, "A fogged enemy structure with a snapshot is among the threats.");
				Assert.That(threat.Value.GetProperty("hp").GetInt32(), Is.EqualTo(seenHp),
					"A threat read from a snapshot reports the hp it had when last seen.");
				Assert.That(IsCell(threat.Value, seenCell), Is.True, "A threat read from a snapshot reports the cell it had when last seen.");
			}

			// Seen again: the row and the snapshot take the live values, the damage included.
			var rescout = hw.CreateActor(Infantry, area + new CVec(3, 0));
			hw.Tick(SettleTicks);
			Assert.That(local.Shroud.IsVisible(target.CenterPosition), Is.True, "Precondition: the re-scout should make the structure visible.");

			var liveHp = target.TraitOrDefault<IHealth>().HP;
			var liveDamage = target.TraitOrDefault<IHealth>().DamageState.ToString();
			Assert.That(liveHp, Is.LessThan(seenHp), "Premise: the live hp is below the last-seen hp.");
			using (var reseen = AgentStateDumpTest.State())
			{
				var row = UnitRow(reseen, target.ActorID);
				Assert.That(row, Is.Not.Null, "A re-seen structure is in state units.");
				Assert.That(row.Value.GetProperty("hp").GetInt32(), Is.EqualTo(liveHp), "Once seen again, the structure reports its live hp.");
				Assert.That(row.Value.GetProperty("damage").GetString(), Is.EqualTo(liveDamage),
					"Once seen again, the structure reports its live damage state.");
			}

			Assert.That(local.PlayerActor.TraitOrDefault<FrozenActorLayer>().FromID(target.ActorID).HP, Is.EqualTo(liveHp),
				"The engine refreshes the snapshot while the structure is seen.");
			Assert.That(rescout.IsDead, Is.False, "Precondition: the re-scout is alive.");
		}

		[TestCase(TestName = "A structure destroyed out of sight stays listed in units and known_counts until its cell is seen again, as the engine keeps its snapshot")]
		public void DestroyedOutOfSightStaysListedUntilRescouted()
		{
			using var hw = HeadlessWorld.Create(Seed);
			var local = hw.LocalPlayer;
			var enemy = hw.EnemyPlayer;
			hw.Tick(SettleTicks);

			var area = hw.FindClearArea(enemy.HomeLocation, 3, 3);
			var target = hw.CreateActor(Structure, area, enemy);
			var scout = hw.CreateActor(Infantry, area + new CVec(3, 0));
			hw.Tick(SettleTicks);
			Assert.That(local.Shroud.IsVisible(target.CenterPosition), Is.True, "Precondition: the scout should make the structure visible.");

			var id = target.ActorID;
			var seenHp = target.TraitOrDefault<IHealth>().HP;
			var seenCell = target.Location;

			scout.Dispose();
			hw.Tick(SettleTicks);
			Assert.That(local.Shroud.IsVisible(target.CenterPosition), Is.False, "Precondition: the structure should be fogged.");

			using (var before = AgentStateDumpTest.State())
			{
				Assert.That(UnitRow(before, id), Is.Not.Null, "Premise: the fogged structure is in state units before it dies.");
			}

			using var beforeCounts = AgentStateDumpTest.State();
			var countBefore = KnownCount(beforeCounts, enemy.PlayerName, Structure);

			// Destroyed while no local unit sees it.
			target.Kill(target);
			hw.Tick(SettleTicks);
			Assert.That(target.IsDead, Is.True, "Premise: the structure is destroyed.");
			Assert.That(local.Shroud.IsVisible(target.CenterPosition), Is.False, "Premise: the death happened out of sight.");

			// The engine keeps a fogged entry of a dead actor, so the local player's snapshot is still valid.
			var layer = local.PlayerActor.TraitOrDefault<FrozenActorLayer>();
			var frozen = layer.FromID(id);
			Assert.That(frozen is { IsValid: true }, Is.True, "The engine keeps the local player's snapshot of a structure destroyed out of sight.");
			Assert.That(frozen.Actor, Is.Null, "The snapshot's actor is dead.");

			using (var dead = AgentStateDumpTest.State())
			{
				var row = UnitRow(dead, id);
				Assert.That(row, Is.Not.Null, "A structure destroyed out of sight stays in state units while its snapshot is held.");
				Assert.That(row.Value.GetProperty("hp").GetInt32(), Is.EqualTo(seenHp), "The destroyed structure reports the hp it had when last seen.");
				Assert.That(IsCell(row.Value, seenCell), Is.True, "The destroyed structure reports the cell it had when last seen.");
				Assert.That(KnownCount(dead, enemy.PlayerName, Structure), Is.EqualTo(countBefore),
					"The destroyed structure is still counted in known_counts while its snapshot is held.");
			}

			// Its cell is seen again: the engine drops the dead entry, and the state stops listing it.
			var rescout = hw.CreateActor(Infantry, area + new CVec(3, 0));
			hw.Tick(SettleTicks);
			Assert.That(local.Shroud.IsVisible(seenCell.ToMPos(hw.World.Map)), Is.True, "Premise: the re-scout sees the cell.");
			Assert.That(layer.FromID(id), Is.Null, "The engine removes a dead entry once its cell is seen again.");

			using var after = AgentStateDumpTest.State();
			Assert.That(UnitRow(after, id), Is.Null, "Once its cell is seen again, the destroyed structure is no longer in state units.");
			Assert.That(KnownCount(after, enemy.PlayerName, Structure), Is.EqualTo(countBefore - 1),
				"Once its cell is seen again, the destroyed structure is no longer counted.");
			Assert.That(rescout.IsDead, Is.False, "Precondition: the re-scout is alive.");
		}
	}
}
