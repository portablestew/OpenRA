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
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using OpenRA.Network;
using OpenRA.Support;
using OpenRA.Traits;

namespace OpenRA.Test
{
	/// <summary>
	/// Cycle 1 probe (docs/2-plan.md step 5.2): the field-copy primitive of <see cref="ObjectGraphCloner"/> in its current
	/// shape (reflection, one <c>FieldInfo.GetValue</c>/<c>SetValue</c> per field) against a compiled per-type copier over the
	/// same field sets, on the S1 object graph. The copy population is the enumerated set (world actors and their traits),
	/// which is a subset of the full clone graph. The coverage section measures the full graph: the production cloner's own
	/// registration count, and the field iterations of a mirror walk of <c>CloneValue</c> whose registration count is checked
	/// against the production count. Production <c>ForkForRollout</c> is timed on the same world after a warm-up.
	/// </summary>
	[TestFixture]
	sealed class RolloutFieldCopyProbeTest
	{
		const BindingFlags FieldFlags =
			BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

		const int Passes = 20;
		const int ForkSamples = 25;

		/// <summary>Untimed forks before the F samples. The default is the probe convention; PROBE_FORK_WARMUP overrides it for the ablation.</summary>
		static readonly int ForkWarmup = int.Parse(Environment.GetEnvironmentVariable("PROBE_FORK_WARMUP") ?? "30");

		[OneTimeSetUp]
		public void InitializeMod()
		{
			HeadlessMod.Require();
		}

		[TestCase(RolloutScenarios.Rung.S1)]
		[TestCase(RolloutScenarios.Rung.S4)]
		[Explicit("Cycle 1 probe: reflection field copy versus a compiled per-type copier, with full-graph coverage. Run with: " +
			"build-and-run.ps1 -Tests -Configuration Release -Filter \"FullyQualifiedName~RolloutFieldCopyProbeTest\"")]
		public void FieldCopyReflectionVersusCompiled(RolloutScenarios.Rung rung)
		{
			using var parent = RolloutScenarios.Create(rung);

			var objects = new List<object>();
			var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
			foreach (var actor in parent.World.Actors)
			{
				if (seen.Add(actor))
					objects.Add(actor);

				foreach (var trait in actor.TraitsImplementing<object>())
					if (seen.Add(trait))
						objects.Add(trait);
			}

			var fieldsByType = new Dictionary<Type, FieldInfo[]>();
			var types = new Type[objects.Count];
			var fieldOps = 0;
			for (var i = 0; i < objects.Count; i++)
			{
				var type = objects[i].GetType();
				types[i] = type;
				if (!fieldsByType.TryGetValue(type, out var fields))
				{
					fields = ComputeFields(type);
					fieldsByType[type] = fields;
				}

				fieldOps += fields.Length;
			}

			var compiled = new Dictionary<Type, Action<object, object>>();
			var copiers = new Action<object, object>[objects.Count];
			for (var i = 0; i < objects.Count; i++)
			{
				if (!compiled.TryGetValue(types[i], out var copier))
				{
					copier = CompileCopier(types[i], fieldsByType[types[i]]);
					compiled[types[i]] = copier;
				}

				copiers[i] = copier;
			}

			var coverage = MeasureCoverage(parent.World);

			var forkMs = TimeFork(parent.OrderManager, out var gcGen0, out var gcGen1, out var gcGen2);

			var (mismatchesA, mismatchesB) = VerifyCopies(objects, types, fieldsByType, copiers);
			Assert.That(mismatchesA, Is.Zero, "The reflection copy did not reproduce every field.");
			Assert.That(mismatchesB, Is.Zero, "The compiled copier did not reproduce every field.");

			var reflectionMs = new List<double>(Passes);
			var compiledMs = new List<double>(Passes);
			for (var pass = 0; pass <= Passes; pass++)
			{
				var dstA = AllocateClones(types);
				var stopwatch = Stopwatch.StartNew();
				for (var i = 0; i < objects.Count; i++)
					foreach (var field in fieldsByType[types[i]])
						field.SetValue(dstA[i], field.GetValue(objects[i]));

				stopwatch.Stop();
				if (pass > 0)
					reflectionMs.Add(stopwatch.Elapsed.TotalMilliseconds);

				var dstB = AllocateClones(types);
				stopwatch.Restart();
				for (var i = 0; i < objects.Count; i++)
					copiers[i](objects[i], dstB[i]);

				stopwatch.Stop();
				if (pass > 0)
					compiledMs.Add(stopwatch.Elapsed.TotalMilliseconds);
			}

			TestContext.Progress.WriteLine(string.Empty);
			TestContext.Progress.WriteLine($"== Cycle 1 probe: field copy, reflection vs compiled (rung {rung}, Release floor) ==");
			TestContext.Progress.WriteLine($"  coverage (full clone graph): production ClonedObjectCount={coverage.ProductionRegistered} unsupported={coverage.ProductionUnsupported} | " +
				$"mirror registered={coverage.Registered} (plain {coverage.Plain}, arrays {coverage.Arrays}, dictionaries {coverage.Dictionaries}, hashsets {coverage.HashSets}, delegates {coverage.Delegates})");
			TestContext.Progress.WriteLine($"  coverage (field iterations): plain objects {coverage.PlainFieldIterations} + struct values with references {coverage.StructFieldIterations} = {coverage.PlainFieldIterations + coverage.StructFieldIterations}");
			TestContext.Progress.WriteLine($"  coverage (share policy): ShareLiveAsset calls per clone = {coverage.PolicyCalls}");
			TestContext.Progress.WriteLine($"  probe enumeration (copy population): objects={objects.Count} types={fieldsByType.Count} field copies per pass={fieldOps} mismatches: reflection={mismatchesA} compiled={mismatchesB}");
			TestContext.Progress.WriteLine($"  shape A reflection (ObjectGraphCloner.cs:340-341 loop, {Passes} passes): mean {reflectionMs.Average(),9:F3} ms, min {reflectionMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  shape B compiled per-type IL copier (same fields, {Passes} passes):     mean {compiledMs.Average(),9:F3} ms, min {compiledMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  ratio A/B: mean {reflectionMs.Average() / compiledMs.Average(),6:F2}x, min {reflectionMs.Min() / compiledMs.Min(),6:F2}x");
			TestContext.Progress.WriteLine($"  production F ForkForRollout on the same world, {ForkWarmup} warm-up forks then {ForkSamples} samples: mean {forkMs.Average(),9:F3} ms, min {forkMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  F series (ms): first {string.Join(" ", forkMs.Take(3).Select(x => x.ToString("F1")))} ... last {string.Join(" ", forkMs.TakeLast(3).Select(x => x.ToString("F1")))}");
			TestContext.Progress.WriteLine($"  GC collections during the timed F window: gen0={gcGen0} gen1={gcGen1} gen2={gcGen2}");
			TestContext.Progress.WriteLine($"  per-field copy cost, shape A (min pass / enumerated field copies): {reflectionMs.Min() * 1e6 / fieldOps:F1} ns");
		}

		/// <summary>
		/// Times <see cref="WorldForks.ForkForRollout"/> after untimed warm-up forks, and reports the GC collections that
		/// occurred during the timed samples. The copy-correctness arrays are built in <see cref="VerifyCopies"/>, after this
		/// returns, so they are not live during the timed window.
		/// </summary>
		internal static List<double> TimeFork(OrderManager orderManager, out int gcGen0, out int gcGen1, out int gcGen2)
		{
			for (var i = 0; i < ForkWarmup; i++)
				Assert.That(WorldForks.ForkForRollout(orderManager), Is.Not.Null, "The warm-up fork was refused.");

			var gc0 = GC.CollectionCount(0);
			var gc1 = GC.CollectionCount(1);
			var gc2 = GC.CollectionCount(2);
			var forkMs = new List<double>(ForkSamples);
			for (var i = 0; i < ForkSamples; i++)
			{
				var stopwatch = Stopwatch.StartNew();
				var fork = WorldForks.ForkForRollout(orderManager);
				stopwatch.Stop();
				Assert.That(fork, Is.Not.Null, "The rollout fork was refused.");
				forkMs.Add(stopwatch.Elapsed.TotalMilliseconds);
			}

			gcGen0 = GC.CollectionCount(0) - gc0;
			gcGen1 = GC.CollectionCount(1) - gc1;
			gcGen2 = GC.CollectionCount(2) - gc2;
			return forkMs;
		}

		static (int ReflectionMismatches, int CompiledMismatches) VerifyCopies(List<object> objects, Type[] types,
			Dictionary<Type, FieldInfo[]> fieldsByType, Action<object, object>[] copiers)
		{
			var checkA = AllocateClones(types);
			var checkB = AllocateClones(types);
			for (var i = 0; i < objects.Count; i++)
			{
				foreach (var field in fieldsByType[types[i]])
					field.SetValue(checkA[i], field.GetValue(objects[i]));

				copiers[i](objects[i], checkB[i]);
			}

			// Correctness of both shapes: every copied field matches its source. Primitives compare by value, reference
			// fields by identity (a copy shares the referenced object), and structs field by field, because Target's own
			// Equals returned false for two copies of the same default value.
			var mismatchesA = 0;
			var mismatchesB = 0;
			for (var i = 0; i < objects.Count; i++)
				foreach (var field in fieldsByType[types[i]])
				{
					var source = field.GetValue(objects[i]);
					if (!SameValue(source, field.GetValue(checkA[i])))
						mismatchesA++;

					if (!SameValue(source, field.GetValue(checkB[i])))
						mismatchesB++;
				}

			return (mismatchesA, mismatchesB);
		}

		internal sealed class CloneCoverage
		{
			public int ProductionRegistered;
			public int ProductionUnsupported;
			public int Registered;
			public int Plain;
			public int Arrays;
			public int Dictionaries;
			public int HashSets;
			public int Delegates;
			public long PlainFieldIterations;
			public long StructFieldIterations;
			public long PolicyCalls;

			/// <summary>The value of every share-policy call, in call order, when recording is requested.</summary>
			public List<object> PolicyValues;
		}

		/// <summary>
		/// Measures the full clone graph of <paramref name="world"/>. The production cloner, with the production policy, gives
		/// the registration count. A mirror walk of <c>ObjectGraphCloner.CloneValue</c>'s branches, with the same policy,
		/// gives the field iterations; its registration count must equal the production count, or the mirror is wrong.
		/// </summary>
		internal static CloneCoverage MeasureCoverage(World world, bool recordPolicyValues = false)
		{
			var cloner = new ObjectGraphCloner(WorldForks.ShareLiveAsset, WorldForks.DropUiSubscriber);
			cloner.Clone(world);

			var coverage = new CloneCoverage
			{
				ProductionRegistered = cloner.ClonedObjectCount,
				ProductionUnsupported = cloner.Unsupported.Count,
				PolicyValues = recordPolicyValues ? new List<object>(500000) : null,
			};

			var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
			Walk(world, coverage, visited);
			Assert.That(coverage.Registered, Is.EqualTo(coverage.ProductionRegistered),
				"The mirror walk registered a different number of instances than the production cloner: the mirror is wrong.");
			return coverage;
		}

		static void Walk(object value, CloneCoverage c, HashSet<object> visited)
		{
			if (value == null)
				return;

			var type = value.GetType();
			if (type.IsPrimitive || type.IsEnum || value is string)
				return;

			if (value is Delegate del)
			{
				WalkDelegate(del, c, visited);
				return;
			}

			c.PolicyCalls++;
			c.PolicyValues?.Add(value);
			if (WorldForks.ShareLiveAsset(value))
				return;

			if (type.IsValueType)
			{
				if (StructHoldsReferences(type))
				{
					var fields = ComputeFields(type);
					c.StructFieldIterations += fields.Length;
					foreach (var field in fields)
						Walk(field.GetValue(value), c, visited);
				}

				return;
			}

			if (visited.Contains(value))
				return;

			visited.Add(value);
			c.Registered++;

			if (value is Array array)
			{
				c.Arrays++;
				var elementType = type.GetElementType();
				if (elementType.IsPrimitive || elementType.IsEnum)
					return;

				for (var i = 0; i < array.Length; i++)
					Walk(array.GetValue(i), c, visited);

				return;
			}

			if (value is IDictionary dictionary && !dictionary.IsReadOnly)
			{
				c.Dictionaries++;
				foreach (DictionaryEntry entry in dictionary)
				{
					Walk(entry.Key, c, visited);
					Walk(entry.Value, c, visited);
				}

				return;
			}

			if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(HashSet<>))
			{
				c.HashSets++;
				foreach (var item in (IEnumerable)value)
					Walk(item, c, visited);

				return;
			}

			c.Plain++;
			var plainFields = ComputeFields(type);
			c.PlainFieldIterations += plainFields.Length;
			foreach (var field in plainFields)
				Walk(field.GetValue(value), c, visited);
		}

		static void WalkDelegate(Delegate del, CloneCoverage c, HashSet<object> visited)
		{
			if (visited.Contains(del))
				return;

			var invocationList = del.GetInvocationList();
			if (invocationList.Length > 1)
			{
				foreach (var entry in invocationList)
					WalkDelegate(entry, c, visited);

				visited.Add(del);
				c.Registered++;
				c.Delegates++;
				return;
			}

			if (del.Target == null)
			{
				visited.Add(del);
				c.Registered++;
				c.Delegates++;
				return;
			}

			if (WorldForks.DropUiSubscriber(del.Target))
				return;

			visited.Add(del);
			c.Registered++;
			c.Delegates++;
			Walk(del.Target, c, visited);
		}

		static readonly Dictionary<Type, bool> StructHoldsReferencesCache = new();

		static bool StructHoldsReferences(Type type)
		{
			if (StructHoldsReferencesCache.TryGetValue(type, out var holds))
				return holds;

			holds = false;
			foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
			{
				var fieldType = field.FieldType;
				if (fieldType.IsPrimitive || fieldType.IsEnum)
					continue;

				if (fieldType.IsValueType)
				{
					if (StructHoldsReferences(fieldType))
					{
						holds = true;
						break;
					}

					continue;
				}

				holds = true;
				break;
			}

			StructHoldsReferencesCache[type] = holds;
			return holds;
		}

		static bool SameValue(object a, object b)
		{
			if (a == null || b == null)
				return a == null && b == null;

			var type = a.GetType();
			if (type != b.GetType())
				return false;

			if (type.IsPrimitive || type.IsEnum || a is string)
				return Equals(a, b);

			if (type.IsValueType)
			{
				foreach (var field in ComputeFields(type))
					if (!SameValue(field.GetValue(a), field.GetValue(b)))
						return false;

				return true;
			}

			return ReferenceEquals(a, b);
		}

		internal static FieldInfo[] ComputeFields(Type type)
		{
			var fields = new List<FieldInfo>();
			for (var t = type; t != null && t != typeof(object); t = t.BaseType)
				fields.AddRange(t.GetFields(FieldFlags));

			return fields.ToArray();
		}

		static object[] AllocateClones(Type[] types)
		{
			var clones = new object[types.Length];
			for (var i = 0; i < types.Length; i++)
				clones[i] = RuntimeHelpers.GetUninitializedObject(types[i]);

			return clones;
		}

		static Action<object, object> CompileCopier(Type type, FieldInfo[] fields)
		{
			var method = new DynamicMethod("copy_" + type.Name, typeof(void), [typeof(object), typeof(object)],
				typeof(RolloutFieldCopyProbeTest).Module, skipVisibility: true);
			var il = method.GetILGenerator();
			foreach (var field in fields)
			{
				il.Emit(OpCodes.Ldarg_1);
				il.Emit(OpCodes.Castclass, type);
				il.Emit(OpCodes.Ldarg_0);
				il.Emit(OpCodes.Castclass, type);
				il.Emit(OpCodes.Ldfld, field);
				il.Emit(OpCodes.Stfld, field);
			}

			il.Emit(OpCodes.Ret);
			return (Action<object, object>)method.CreateDelegate(typeof(Action<object, object>));
		}
	}
}
