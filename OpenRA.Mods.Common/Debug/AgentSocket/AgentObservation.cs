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

using System.Collections.Generic;
using System.Linq;
using OpenRA.Mods.Common.Traits;
using OpenRA.Primitives;
using OpenRA.Traits;

namespace OpenRA.Mods.Common.AgentSocket
{
	/// <summary>
	/// One actor as the observer is shown it. Live is the live actor when the row is read live, and null when it is read from
	/// the observer's FrozenUnderFog snapshot. Cell, Center, Hp and Damage come from the same source as the row.
	/// </summary>
	public sealed class ObservedActor
	{
		public ObservedActor(uint id, ActorInfo info, Player owner, CPos cell, WPos center, int? hp, DamageState? damage, Actor live)
		{
			Id = id;
			Info = info;
			Owner = owner;
			Cell = cell;
			Center = center;
			Hp = hp;
			Damage = damage;
			Live = live;
		}

		public uint Id { get; }
		public ActorInfo Info { get; }
		public Player Owner { get; }
		public CPos Cell { get; }
		public WPos Center { get; }
		public int? Hp { get; }
		public DamageState? Damage { get; }
		public Actor Live { get; }
	}

	/// <summary>
	/// What the observer's state reports, actor by actor: the fog policy (P2.2) with the values a FrozenUnderFog snapshot holds.
	/// An own actor is always live. Another player's actor is live when the observer sees it, or when the satellite draws its
	/// dot. While it is fogged, and the observer holds a valid snapshot of it, it is read from that snapshot: the cell and hp it
	/// had when the observer last saw it, and the owner it had then. A destroyed structure whose snapshot the observer still
	/// holds is listed from the snapshot too, since FrozenActorLayer keeps a fogged entry until the observer sees its cell again.
	/// </summary>
	public static class AgentObservation
	{
		/// <summary>
		/// The actors the observer reports, live or from a snapshot. Empty without an observer. Scenery and husks are left out; a crate
		/// is scenery, so it is left out unless keepCrates, for a reply that lists crates as collectables.
		/// </summary>
		public static IEnumerable<ObservedActor> Known(World world, Player observer, bool keepCrates = false)
		{
			if (observer == null)
				yield break;

			var layer = observer.PlayerActor.TraitOrDefault<FrozenActorLayer>();
			var listed = new HashSet<uint>();
			foreach (var actor in world.Actors)
			{
				if (actor.OccupiesSpace == null || actor.IsDead || Left(actor.Info, actor.Owner, keepCrates))
					continue;

				var frozen = layer?.FromID(actor.ActorID);
				ObservedActor row = null;
				if (actor.Owner == observer)
					row = Live(actor);
				else if (frozen is { IsValid: true, Visible: true })
					row = FromSnapshot(world.Map, frozen);
				else if (AgentFog.Known(actor, observer))
					row = Live(actor);

				if (row != null)
				{
					listed.Add(actor.ActorID);
					yield return row;
				}
			}

			if (layer == null)
				yield break;

			// A destroyed actor the snapshot still holds. A live actor is handled above, so only a dead one is listed here.
			foreach (var frozen in layer.FrozenActorsInRegion(world.Map.AllCells, onlyVisible: true).DistinctBy(f => f.ID))
			{
				if (frozen.Actor != null || listed.Contains(frozen.ID))
					continue;

				if (Left(frozen.Info, frozen.Owner, keepCrates))
					continue;

				yield return FromSnapshot(world.Map, frozen);
			}
		}

		static bool Left(ActorInfo info, Player owner, bool keepCrates)
		{
			return AgentStateDump.IsHuskInfo(info) || (AgentStateDump.IsSceneryInfo(info, owner) && !(keepCrates && info.HasTraitInfo<CrateInfo>()));
		}

		/// <summary>The live actor's row: its own cell, centre and health.</summary>
		public static ObservedActor Live(Actor actor)
		{
			var health = actor.TraitOrDefault<IHealth>();
			return new ObservedActor(actor.ActorID, actor.Info, actor.Owner, actor.Location, actor.CenterPosition,
				health?.HP, health?.DamageState, actor);
		}

		static ObservedActor FromSnapshot(Map map, FrozenActor frozen)
		{
			// The footprint is projected. The top-left cell is the least X and least Y of the cells it unprojects to.
			var cells = frozen.Footprint.SelectMany(puv => map.Unproject(puv)).Select(uv => uv.ToCPos(map)).ToArray();
			var cell = new CPos(cells.Min(c => c.X), cells.Min(c => c.Y));

			var hasHealth = frozen.Info.HasTraitInfo<IHealthInfo>();
			return new ObservedActor(frozen.ID, frozen.Info, frozen.Owner, cell, frozen.CenterPosition,
				hasHealth ? frozen.HP : null, hasHealth ? frozen.DamageState : null, null);
		}
	}
}
