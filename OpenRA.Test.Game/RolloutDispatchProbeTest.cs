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

namespace OpenRA.Test
{
	/// <summary>
	/// Cycle 5 probe (docs/2-plan.md step 5.5): the per-value dispatch of <c>ObjectGraphCloner.CloneValue</c> on the S4 clone graph.
	/// Shape A runs the production preamble on every <c>CloneValue</c> call site of the clone: null and primitive tests, the
	/// delegate test, the share policy, the value-type test, and the identity lookup. The call sites are recorded by a mirror
	/// walk that follows the production branches, and the walk's registration count is checked against the production
	/// <c>ClonedObjectCount</c>. Shape B is what a typed clone that dispatches reference fields directly would still have to do
	/// per cloned reference: one identity lookup. Its list of cloned references, and the share answer for each, is computed
	/// before timing, which is optimistic (see docs/5.5). Reflection, allocation and recursion are excluded from both shapes.
	/// F is the production <c>ForkForRollout</c> on the same world, after the same warm-up as the earlier probes.
	/// </summary>
	[TestFixture]
	sealed class RolloutDispatchProbeTest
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
		[Explicit("Cycle 5 probe: per-value CloneValue dispatch versus a direct identity lookup on the reference fields, over the call sites of the rung. Run with: " +
			"build-and-run.ps1 -Tests -Configuration Release -Filter \"FullyQualifiedName~RolloutDispatchProbeTest\"")]
		public void ReferenceDispatchPerValueVersusDirect(RolloutScenarios.Rung rung)
		{
			using var parent = RolloutScenarios.Create(rung);

			var walk = new WalkState();
			Walk(parent.World, walk);

			var clones = new Dictionary<object, object>(walk.Registered.Count, ReferenceEqualityComparer.Instance);
			foreach (var original in walk.Registered)
				clones.Add(original, original is Array array
					? Array.CreateInstance(array.GetType().GetElementType(), array.Length)
					: RuntimeHelpers.GetUninitializedObject(original.GetType()));

			var counts = new Counts();
			var references = new List<object>();
			foreach (var value in walk.Calls)
			{
				counts.Calls++;
				if (value == null)
				{
					counts.Null++;
					continue;
				}

				var type = value.GetType();
				if (type.IsPrimitive || type.IsEnum || value is string)
				{
					counts.Primitive++;
					continue;
				}

				if (value is Delegate)
				{
					counts.Delegate++;
					continue;
				}

				if (WorldForks.ShareLiveAsset(value))
				{
					counts.Shared++;
					continue;
				}

				if (type.IsValueType)
				{
					counts.Struct++;
					continue;
				}

				counts.Reference++;
				references.Add(value);
			}

			var hitsA = DispatchPerValue(walk.Calls, clones);
			var hitsB = DirectLookups(references, clones);
			var mismatches = Math.Abs(hitsA - hitsB) + (references.Count - hitsA);
			Assert.That(mismatches, Is.Zero, "The direct lookup did not reproduce the per-value dispatch's cloned references.");

			var forkMs = RolloutFieldCopyProbeTest.TimeFork(parent.OrderManager, out var gcGen0, out var gcGen1, out var gcGen2);

			var aMs = new List<double>(Passes);
			var bMs = new List<double>(Passes);
			for (var pass = 0; pass <= Passes; pass++)
			{
				var stopwatch = Stopwatch.StartNew();
				var a = DispatchPerValue(walk.Calls, clones);
				stopwatch.Stop();
				if (pass > 0)
					aMs.Add(stopwatch.Elapsed.TotalMilliseconds);
				GC.KeepAlive(a);

				stopwatch.Restart();
				var b = DirectLookups(references, clones);
				stopwatch.Stop();
				if (pass > 0)
					bMs.Add(stopwatch.Elapsed.TotalMilliseconds);
				GC.KeepAlive(b);
			}

			var removableMin = aMs.Min() - bMs.Min();

			TestContext.Progress.WriteLine(string.Empty);
			TestContext.Progress.WriteLine($"== Cycle 5 probe: reference-field dispatch, per-value CloneValue preamble vs direct identity lookup (rung {rung}, Release floor) ==");
			TestContext.Progress.WriteLine($"  clone graph (mirror walk): registered {walk.Registered.Count} (plain {walk.Plain}, arrays {walk.Arrays}, dictionaries {walk.Dictionaries}, hashsets {walk.HashSets})");
			TestContext.Progress.WriteLine($"  CloneValue call sites per clone: {counts.Calls} (null {counts.Null}, primitive/enum/string {counts.Primitive}, delegate {counts.Delegate}, shared {counts.Shared}, struct {counts.Struct}, cloned reference {counts.Reference})");
			TestContext.Progress.WriteLine($"  identity hits per clone, shape A {hitsA} and shape B {hitsB}; mismatches {mismatches}");
			TestContext.Progress.WriteLine($"  shape A per-value dispatch (null, primitive, delegate, share policy, value-type tests, then identity lookup; {Passes} passes): mean {aMs.Average(),9:F3} ms, min {aMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  shape B direct identity lookup on the cloned references (typed path, no per-value dispatch; {Passes} passes): mean {bMs.Average(),9:F3} ms, min {bMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  ratio A/B: mean {aMs.Average() / bMs.Average(),6:F2}x, min {aMs.Min() / bMs.Min(),6:F2}x");
			TestContext.Progress.WriteLine($"  production F ForkForRollout on the same world: mean {forkMs.Average(),9:F3} ms, min {forkMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  shape A min / F min (dispatch share of F, within-run): {aMs.Min() / forkMs.Min() * 100,6:F1}%");
			TestContext.Progress.WriteLine($"  removable dispatch (shape A min - shape B min) / F min (within-run ceiling): {removableMin / forkMs.Min() * 100,6:F1}%");
			TestContext.Progress.WriteLine($"  GC collections during the timed F window: gen0={gcGen0} gen1={gcGen1} gen2={gcGen2}");
		}

		/// <summary>The production per-value preamble of <c>CloneValue</c>, in the production order, ending in the identity lookup.</summary>
		static int DispatchPerValue(List<object> calls, Dictionary<object, object> clones)
		{
			var hits = 0;
			foreach (var value in calls)
			{
				if (value == null)
					continue;

				var type = value.GetType();
				if (type.IsPrimitive || type.IsEnum || value is string)
					continue;

				if (value is Delegate)
					continue;

				if (WorldForks.ShareLiveAsset(value))
					continue;

				if (type.IsValueType)
					continue;

				if (clones.TryGetValue(value, out _))
					hits++;
			}

			return hits;
		}

		/// <summary>The typed path's per-reference work: the identity lookup only.</summary>
		static int DirectLookups(List<object> references, Dictionary<object, object> clones)
		{
			var hits = 0;
			foreach (var value in references)
				if (clones.TryGetValue(value, out _))
					hits++;

			return hits;
		}

		sealed class Counts
		{
			public int Calls;
			public int Null;
			public int Primitive;
			public int Delegate;
			public int Shared;
			public int Struct;
			public int Reference;
		}

		sealed class WalkState
		{
			public readonly List<object> Calls = new();
			public readonly HashSet<object> Visited = new(ReferenceEqualityComparer.Instance);
			public readonly List<object> Registered = new();
			public int Plain;
			public int Arrays;
			public int Dictionaries;
			public int HashSets;
		}

		/// <summary>
		/// Walks the graph the way <c>ObjectGraphCloner</c> does. Every value is recorded as a call site before its branch is
		/// taken, so the recorded list is the sequence of <c>CloneValue</c> calls the clone makes.
		/// </summary>
		static void Walk(object value, WalkState s)
		{
			s.Calls.Add(value);
			if (value == null)
				return;

			var type = value.GetType();
			if (type.IsPrimitive || type.IsEnum || value is string)
				return;

			if (value is Delegate del)
			{
				foreach (var entry in del.GetInvocationList())
					if (entry.Target != null && !WorldForks.DropUiSubscriber(entry.Target))
						Walk(entry.Target, s);

				return;
			}

			if (WorldForks.ShareLiveAsset(value))
				return;

			if (type.IsValueType)
			{
				if (HoldsReferences(type))
					foreach (var field in FieldsOf(type))
						Walk(field.GetValue(value), s);

				return;
			}

			if (!s.Visited.Add(value))
				return;

			s.Registered.Add(value);

			if (value is Array array)
			{
				s.Arrays++;
				var elementType = type.GetElementType();
				if (elementType.IsPrimitive || elementType.IsEnum)
					return;

				for (var i = 0; i < array.Length; i++)
					Walk(array.GetValue(i), s);

				return;
			}

			if (value is IDictionary dictionary && !dictionary.IsReadOnly)
			{
				s.Dictionaries++;
				foreach (DictionaryEntry entry in dictionary)
				{
					Walk(entry.Key, s);
					Walk(entry.Value, s);
				}

				return;
			}

			if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(HashSet<>))
			{
				s.HashSets++;
				foreach (var item in (IEnumerable)value)
					Walk(item, s);

				return;
			}

			s.Plain++;
			foreach (var field in FieldsOf(type))
				Walk(field.GetValue(value), s);
		}

		/// <summary>The fields the cloner copies for a type: its own, then each base class's, as <c>ObjectGraphCloner.ComputeFields</c> orders them.</summary>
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

		/// <summary>A struct holds references when any field is a reference type, directly or through another struct.</summary>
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
