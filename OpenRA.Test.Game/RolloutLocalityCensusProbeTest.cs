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
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using OpenRA.Traits;

namespace OpenRA.Test
{
	/// <summary>
	/// Cycle 7.1 probe (docs/2-plan.md §5, the locality-bubble candidate; MR-1): a census of the S4 clone graph split by
	/// reachability. The active root set is the harness's <c>IsActive</c> actors (about 114 at S4). The frozen root set is the
	/// other non-player actors (scenery and any non-active actor). Each walk follows the cloner's branches but stops at
	/// world-level infrastructure (<c>World</c>, <c>Map</c>, <c>Player</c>, <c>OrderManager</c>), which every bubble would keep,
	/// and it does not enter another actor, so a shared container that holds every actor does not link all actors together.
	/// The frozen-only set is what is reachable from the frozen roots and from no active actor. Shape A times a per-object
	/// clone emulation (allocation, registration, reflection field copy) over the whole registered graph. Shape B times the
	/// same work with the frozen-only objects removed, as a bubble that replaces them with proxies would.
	/// F is the production <c>ForkForRollout</c> on the same world. Shares are within-run only.
	/// </summary>
	[TestFixture]
	sealed class RolloutLocalityCensusProbeTest
	{
		const BindingFlags FieldFlags =
			BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

		const int Passes = 20;

		static readonly Dictionary<Type, bool> HoldsReferencesCache = new();
		static readonly Dictionary<Type, FieldInfo[]> FieldsByType = new();

		[OneTimeSetUp]
		public void InitializeMod()
		{
			HeadlessMod.Require();
		}

		[TestCase(RolloutScenarios.Rung.S4)]
		[Explicit("Cycle 7.1 probe: census of the clone graph by reachability from active actors versus the frozen remainder, with a timed clone emulation of each population. Run with: " +
			"build-and-run.ps1 -Tests -Configuration Release -Filter \"FullyQualifiedName~RolloutLocalityCensusProbeTest\"")]
		public void LocalityCensusActiveVersusFrozen(RolloutScenarios.Rung rung)
		{
			using var parent = RolloutScenarios.Create(rung);
			var world = parent.World;

			var all = new Reach();
			Walk(world, all, cut: false);

			var player = world.Map.Rules.Actors[SystemActors.Player];
			var actors = world.Actors.ToList();
			var active = actors.Where(RolloutScenarios.IsActive).ToList();
			var playerActors = actors.Where(a => a.Info == player).ToList();
			var frozen = actors.Where(a => !RolloutScenarios.IsActive(a) && a.Info != player).ToList();

			var fromActive = new Reach();
			foreach (var actor in active)
				WalkActor(actor, fromActive);

			var fromFrozen = new Reach();
			foreach (var actor in frozen)
				WalkActor(actor, fromFrozen);

			var activeSet = new HashSet<object>(fromActive.Registered, ReferenceEqualityComparer.Instance);
			var frozenOnly = fromFrozen.Registered.Where(o => !activeSet.Contains(o)).ToList();
			var frozenOnlySet = new HashSet<object>(frozenOnly, ReferenceEqualityComparer.Instance);
			var keep = all.Registered.Where(o => !frozenOnlySet.Contains(o)).ToList();
			var infrastructure = all.Registered.Count - fromActive.Registered.Count - frozenOnly.Count;

			var allFields = FieldCount(all.Registered);
			var frozenOnlyFields = FieldCount(frozenOnly);
			var activeFields = FieldCount(fromActive.Registered);

			var forkMs = RolloutFieldCopyProbeTest.TimeFork(parent.OrderManager, out var gcGen0, out var gcGen1, out var gcGen2);

			var aMs = new List<double>(Passes);
			var bMs = new List<double>(Passes);
			for (var pass = 0; pass <= Passes; pass++)
			{
				var stopwatch = Stopwatch.StartNew();
				var a = CloneWork(all.Registered);
				stopwatch.Stop();
				if (pass > 0)
					aMs.Add(stopwatch.Elapsed.TotalMilliseconds);
				GC.KeepAlive(a);

				stopwatch.Restart();
				var b = CloneWork(keep);
				stopwatch.Stop();
				if (pass > 0)
					bMs.Add(stopwatch.Elapsed.TotalMilliseconds);
				GC.KeepAlive(b);
			}

			var removableMin = aMs.Min() - bMs.Min();
			var registered = all.Registered.Count;

			TestContext.Progress.WriteLine(string.Empty);
			TestContext.Progress.WriteLine($"== Cycle 7.1 probe: locality census, reachability from active actors vs frozen remainder (rung {rung}, Release floor) ==");
			TestContext.Progress.WriteLine($"  actors in world {actors.Count}: active {active.Count}, frozen (non-active, non-player) {frozen.Count}, player {playerActors.Count}");
			TestContext.Progress.WriteLine($"  registered per clone (mirror walk, infrastructure included): {registered} (plain {all.Plain}, arrays {all.Arrays}, dictionaries {all.Dictionaries}, hashsets {all.HashSets}); field iterations {allFields}");
			TestContext.Progress.WriteLine($"  reachable from active actors, infrastructure cut: {fromActive.Registered.Count} registered, field iterations {activeFields}");
			TestContext.Progress.WriteLine($"  reachable from frozen remainder, infrastructure cut: {fromFrozen.Registered.Count} registered");
			TestContext.Progress.WriteLine($"  frozen only (reachable from the frozen remainder, from no active actor): {frozenOnly.Count} registered ({frozenOnly.Count * 100.0 / registered:F1}% of registered), field iterations {frozenOnlyFields} ({frozenOnlyFields * 100.0 / allFields:F1}%)");
			TestContext.Progress.WriteLine($"  infrastructure and shared (reached by neither walk): {infrastructure} registered");
			TestContext.Progress.WriteLine($"  clone emulation per object (allocation, registration, reflection field copy; {Passes} passes): shape A all {registered} registered objects: mean {aMs.Average(),9:F3} ms, min {aMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  shape B with frozen-only objects removed ({keep.Count} objects): mean {bMs.Average(),9:F3} ms, min {bMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  ratio A/B: mean {aMs.Average() / bMs.Average(),6:F2}x, min {aMs.Min() / bMs.Min(),6:F2}x");
			TestContext.Progress.WriteLine($"  production F ForkForRollout on the same world: mean {forkMs.Average(),9:F3} ms, min {forkMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  shape A min / F min (clone emulation share of F, within-run): {aMs.Min() / forkMs.Min() * 100,6:F1}%");
			TestContext.Progress.WriteLine($"  removable frozen-only work (shape A min - shape B min) / F min (within-run ceiling): {removableMin / forkMs.Min() * 100,6:F1}%");
			TestContext.Progress.WriteLine($"  GC collections during the timed F window: gen0={gcGen0} gen1={gcGen1} gen2={gcGen2}");
		}

		/// <summary>The per-object clone emulation: allocate, register, and copy each plain object's fields by reflection; arrays are allocated and copied.</summary>
		static int CloneWork(List<object> objects)
		{
			var clones = new Dictionary<object, object>(ReferenceEqualityComparer.Instance);
			foreach (var original in objects)
			{
				if (original is Array array)
				{
					var copy = Array.CreateInstance(array.GetType().GetElementType(), array.Length);
					Array.Copy(array, copy, array.Length);
					clones.Add(original, copy);
					continue;
				}

				var type = original.GetType();
				var clone = RuntimeHelpers.GetUninitializedObject(type);
				foreach (var field in FieldsOf(type))
					field.SetValue(clone, field.GetValue(original));

				clones.Add(original, clone);
			}

			return clones.Count;
		}

		static long FieldCount(IEnumerable<object> objects)
		{
			long count = 0;
			foreach (var o in objects)
				if (o is not Array && o is not IDictionary && o is not Delegate)
					count += FieldsOf(o.GetType()).Length;

			return count;
		}

		sealed class Reach
		{
			public readonly HashSet<object> Visited = new(ReferenceEqualityComparer.Instance);
			public readonly List<object> Registered = new();
			public int Plain;
			public int Arrays;
			public int Dictionaries;
			public int HashSets;
		}

		/// <summary>
		/// Walks one actor's own state: the actor is registered, and each of its fields is walked with the cut. Another actor
		/// is never entered, so a shared container that holds every actor (the actor map, for one) does not make all actors
		/// reachable from each other.
		/// </summary>
		static void WalkActor(Actor actor, Reach r)
		{
			if (!r.Visited.Add(actor))
				return;

			r.Registered.Add(actor);
			r.Plain++;
			foreach (var field in FieldsOf(actor.GetType()))
				Walk(field.GetValue(actor), r, cut: true);
		}

		/// <summary>Walks the graph the way <c>ObjectGraphCloner</c> does. With <paramref name="cut"/>, world-level infrastructure and other actors are not entered.</summary>
		static void Walk(object value, Reach r, bool cut)
		{
			if (value == null)
				return;

			var type = value.GetType();
			if (type.IsPrimitive || type.IsEnum || value is string)
				return;

			if (value is Delegate del)
			{
				foreach (var entry in del.GetInvocationList())
					if (entry.Target != null && !WorldForks.DropUiSubscriber(entry.Target))
						Walk(entry.Target, r, cut);

				return;
			}

			if (WorldForks.ShareLiveAsset(value))
				return;

			if (cut && value is World or Map or Player or Network.OrderManager or Actor)
				return;

			if (type.IsValueType)
			{
				if (HoldsReferences(type))
					foreach (var field in FieldsOf(type))
						Walk(field.GetValue(value), r, cut);

				return;
			}

			if (!r.Visited.Add(value))
				return;

			r.Registered.Add(value);

			if (value is Array array)
			{
				r.Arrays++;
				var elementType = type.GetElementType();
				if (elementType.IsPrimitive || elementType.IsEnum)
					return;

				for (var i = 0; i < array.Length; i++)
					Walk(array.GetValue(i), r, cut);

				return;
			}

			if (value is IDictionary dictionary && !dictionary.IsReadOnly)
			{
				r.Dictionaries++;
				foreach (DictionaryEntry entry in dictionary)
				{
					Walk(entry.Key, r, cut);
					Walk(entry.Value, r, cut);
				}

				return;
			}

			if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(HashSet<>))
			{
				r.HashSets++;
				foreach (var item in (IEnumerable)value)
					Walk(item, r, cut);

				return;
			}

			r.Plain++;
			foreach (var field in FieldsOf(type))
				Walk(field.GetValue(value), r, cut);
		}

		static FieldInfo[] FieldsOf(Type type)
		{
			if (!FieldsByType.TryGetValue(type, out var fields))
			{
				var list = new List<FieldInfo>();
				for (var t = type; t != null && t != typeof(object); t = t.BaseType)
					list.AddRange(t.GetFields(FieldFlags));

				fields = list.ToArray();
				FieldsByType[type] = fields;
			}

			return fields;
		}

		static bool HoldsReferences(Type type)
		{
			if (type.IsPrimitive || type.IsEnum)
				return false;

			if (HoldsReferencesCache.TryGetValue(type, out var holds))
				return holds;

			holds = type.GetFields(FieldFlags).Any(f => !f.FieldType.IsValueType || HoldsReferences(f.FieldType));
			HoldsReferencesCache[type] = holds;
			return holds;
		}
	}
}
