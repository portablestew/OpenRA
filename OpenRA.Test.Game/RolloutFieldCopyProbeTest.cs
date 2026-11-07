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
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using OpenRA.Traits;

namespace OpenRA.Test
{
	/// <summary>
	/// Cycle 1 probe (docs/2-plan.md step 5.2): the field-copy primitive of <see cref="ObjectGraphCloner"/> in its current
	/// shape (reflection, one <c>FieldInfo.GetValue</c>/<c>SetValue</c> per field) against a compiled per-type copier over the
	/// same field sets, on the S1 object graph. The probe times only the copy loop; both shapes copy into pre-allocated
	/// instances, so allocation is outside the timed region. The production <c>ForkForRollout</c> is timed on the same
	/// world, so the copy loop's share of F is measured in the same run.
	/// </summary>
	[TestFixture]
	sealed class RolloutFieldCopyProbeTest
	{
		const BindingFlags FieldFlags =
			BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

		const int Passes = 20;
		const int ForkSamples = 10;

		[OneTimeSetUp]
		public void InitializeMod()
		{
			HeadlessMod.Require();
		}

		[Test]
		[Explicit("Cycle 1 probe: reflection field copy versus a compiled per-type copier. Run with: " +
			"build-and-run.ps1 -Tests -Configuration Release -Filter \"FullyQualifiedName~RolloutFieldCopyProbeTest\"")]
		public void FieldCopyReflectionVersusCompiled()
		{
			using var parent = RolloutScenarios.Create(RolloutScenarios.Rung.S1);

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
			var copiers = new Action<object, object>[objects.Count];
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
			for (var i = 0; i < objects.Count; i++)
			{
				if (!compiled.TryGetValue(types[i], out var copier))
				{
					copier = CompileCopier(types[i], fieldsByType[types[i]]);
					compiled[types[i]] = copier;
				}

				copiers[i] = copier;
			}

			// Correctness of both shapes: every copied field matches its source. Primitives compare by value, reference
			// fields by identity (a copy shares the referenced object), and structs field by field, because
			// Target's own Equals is not reflexive on its default value.
			var checkA = AllocateClones(types);
			var checkB = AllocateClones(types);
			for (var i = 0; i < objects.Count; i++)
			{
				foreach (var field in fieldsByType[types[i]])
					field.SetValue(checkA[i], field.GetValue(objects[i]));

				copiers[i](objects[i], checkB[i]);
			}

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

			Assert.That(mismatchesA, Is.Zero, "The reflection copy did not reproduce every field.");
			Assert.That(mismatchesB, Is.Zero, "The compiled copier did not reproduce every field.");

			// F is timed before the copy passes, so the passes' allocations do not inflate it.
			var forkMs = new List<double>(ForkSamples);
			for (var i = 0; i <= ForkSamples; i++)
			{
				var stopwatch = Stopwatch.StartNew();
				var fork = WorldForks.ForkForRollout(parent.OrderManager);
				stopwatch.Stop();
				Assert.That(fork, Is.Not.Null, "The rollout fork was refused.");
				if (i > 0)
					forkMs.Add(stopwatch.Elapsed.TotalMilliseconds);
			}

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
			TestContext.Progress.WriteLine("== Cycle 1 probe: field copy, reflection vs compiled (rung S1, Release floor) ==");
			TestContext.Progress.WriteLine($"  objects={objects.Count} types={fieldsByType.Count} field copies per pass={fieldOps} mismatches: reflection={mismatchesA} compiled={mismatchesB}");
			TestContext.Progress.WriteLine($"  shape A reflection (ObjectGraphCloner.cs:340-341 loop, {Passes} passes): mean {reflectionMs.Average(),9:F3} ms, min {reflectionMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  shape B compiled per-type IL copier (same fields, {Passes} passes):     mean {compiledMs.Average(),9:F3} ms, min {compiledMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  ratio A/B: mean {reflectionMs.Average() / compiledMs.Average(),6:F2}x, min {reflectionMs.Min() / compiledMs.Min(),6:F2}x");
			TestContext.Progress.WriteLine($"  production F ForkForRollout on the same world ({ForkSamples} samples): mean {forkMs.Average(),9:F3} ms, min {forkMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  copy loop share of F (shape A min / F min): {reflectionMs.Min() / forkMs.Min() * 100,6:F1}%");
		}

		static FieldInfo[] ComputeFields(Type type)
		{
			var fields = new List<FieldInfo>();
			for (var t = type; t != null && t != typeof(object); t = t.BaseType)
				fields.AddRange(t.GetFields(FieldFlags));

			return fields.ToArray();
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
