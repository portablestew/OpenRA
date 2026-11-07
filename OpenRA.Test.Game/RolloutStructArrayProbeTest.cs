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
	/// Cycle 3 probe (docs/2-plan.md step 5.3): the struct-array path of <see cref="ObjectGraphCloner"/>. Every struct element
	/// of a cloned array goes through <c>GetValue</c>, the share policy (boxed), and <c>SetValue</c>, even when the element
	/// type holds no references and could be block-copied. This measures that population on the S2 clone graph: shape A is
	/// the production per-element loop over reference-free struct arrays, shape B is one <c>Array.Copy</c> per array.
	/// Reference-holding struct arrays cannot be block-copied (their elements need remapping), so they are counted but not
	/// timed. F is the production <c>ForkForRollout</c> on the same world, after the same warm-up as the cycle-1 probe.
	/// </summary>
	[TestFixture]
	sealed class RolloutStructArrayProbeTest
	{
		const BindingFlags FieldFlags =
			BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

		const int Passes = 20;

		static readonly Dictionary<Type, bool> HoldsReferencesCache = new();

		[OneTimeSetUp]
		public void InitializeMod()
		{
			HeadlessMod.Require();
		}

		[TestCase(RolloutScenarios.Rung.S2)]
		[TestCase(RolloutScenarios.Rung.S4)]
		[Explicit("Cycle 3 probe: struct-array copy per element versus block copy, on the rung's clone graph. Run with: " +
			"build-and-run.ps1 -Tests -Configuration Release -Filter \"FullyQualifiedName~RolloutStructArrayProbeTest\"")]
		public void StructArrayPerElementVersusBlockCopy(RolloutScenarios.Rung rung)
		{
			using var parent = RolloutScenarios.Create(rung);

			var arrays = new List<Array>();
			var census = new Census();
			Gather(parent.World, arrays, census, new HashSet<object>(ReferenceEqualityComparer.Instance));

			var free = arrays.Where(a => IsStructArray(a) && !HoldsReferences(a.GetType().GetElementType())).ToList();
			var elements = free.Sum(a => (long)a.Length);

			var forkMs = RolloutFieldCopyProbeTest.TimeFork(parent.OrderManager, out var gcGen0, out var gcGen1, out var gcGen2);

			var perElementMs = new List<double>(Passes);
			var blockMs = new List<double>(Passes);
			for (var pass = 0; pass <= Passes; pass++)
			{
				var stopwatch = Stopwatch.StartNew();
				var a = CopyPerElement(free);
				stopwatch.Stop();
				if (pass > 0)
					perElementMs.Add(stopwatch.Elapsed.TotalMilliseconds);
				GC.KeepAlive(a);

				stopwatch.Restart();
				var b = CopyBlock(free);
				stopwatch.Stop();
				if (pass > 0)
					blockMs.Add(stopwatch.Elapsed.TotalMilliseconds);
				GC.KeepAlive(b);
			}

			var mismatches = Verify(free);
			Assert.That(mismatches, Is.Zero, "The per-element copy or the block copy did not reproduce every element.");

			var top = census.ByElementType.OrderByDescending(kv => kv.Value.Elements).Take(6)
				.Select(kv => $"{kv.Key} ({kv.Value.Arrays} arrays, {kv.Value.Elements} elements)");

			TestContext.Progress.WriteLine(string.Empty);
			TestContext.Progress.WriteLine($"== Cycle 3 probe: struct-array copy, per element vs block copy (rung {rung}, Release floor) ==");
			TestContext.Progress.WriteLine($"  clone graph (mirror walk): arrays={census.Arrays} struct arrays={census.StructArrays} " +
				$"(reference-free {census.FreeStructArrays}, reference-holding {census.RefStructArrays}) " +
				$"struct elements: reference-free {census.FreeElements}, reference-holding {census.RefElements}");
			TestContext.Progress.WriteLine($"  share-policy calls on the walk: {census.PolicyCalls}");
			var plain = census.PlainByType.OrderByDescending(kv => kv.Value.Objects).Take(12)
				.Select(kv => $"{kv.Key.Replace("OpenRA.Mods.Common.", "").Replace("OpenRA.", "")} x{kv.Value.Objects} ({kv.Value.Fields} fields)");
			TestContext.Progress.WriteLine($"  plain objects by type, top by count (total {census.PlainByType.Values.Sum(v => (long)v.Objects)}): {string.Join("; ", plain)}");
			TestContext.Progress.WriteLine($"  reference-free struct element types, top by elements: {string.Join("; ", top)}");
			TestContext.Progress.WriteLine($"  population timed (reference-free struct arrays): arrays={free.Count} elements={elements}");
			TestContext.Progress.WriteLine($"  shape A per-element (GetValue + share policy + SetValue, {Passes} passes): mean {perElementMs.Average(),9:F3} ms, min {perElementMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  shape B block copy (Array.Copy per array, {Passes} passes):                  mean {blockMs.Average(),9:F3} ms, min {blockMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  ratio A/B: mean {perElementMs.Average() / blockMs.Average(),6:F2}x, min {perElementMs.Min() / blockMs.Min(),6:F2}x");
			TestContext.Progress.WriteLine($"  production F ForkForRollout on the same world: mean {forkMs.Average(),9:F3} ms, min {forkMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  shape A min / F min (struct-array share of F, reference-free): {perElementMs.Min() / forkMs.Min() * 100,6:F1}%");
			TestContext.Progress.WriteLine($"  GC collections during the timed F window: gen0={gcGen0} gen1={gcGen1} gen2={gcGen2}");
		}

		[TestCase(RolloutScenarios.Rung.S2)]
		[TestCase(RolloutScenarios.Rung.S4)]
		[Explicit("Cycle 3 probe: reference-holding struct arrays, per-field reflection versus block copy where every reference " +
			"field is already shared. Run with: build-and-run.ps1 -Tests -Configuration Release -Filter \"FullyQualifiedName~RolloutStructArrayProbeTest\"")]
		public void ReferenceHoldingStructArrayPerFieldVersusBlockCopy(RolloutScenarios.Rung rung)
		{
			using var parent = RolloutScenarios.Create(rung);

			var arrays = new List<Array>();
			var census = new Census();
			Gather(parent.World, arrays, census, new HashSet<object>(ReferenceEqualityComparer.Instance));

			var held = arrays.Where(a => IsStructArray(a) && HoldsReferences(a.GetType().GetElementType())).ToList();
			var applicable = held.Where(IsBlockCopyExact).ToList();
			var elements = applicable.Sum(a => (long)a.Length);
			var heldElements = held.Sum(a => (long)a.Length);

			var forkMs = RolloutFieldCopyProbeTest.TimeFork(parent.OrderManager, out var gcGen0, out var gcGen1, out var gcGen2);

			var perFieldMs = new List<double>(Passes);
			var blockMs = new List<double>(Passes);
			for (var pass = 0; pass <= Passes; pass++)
			{
				var stopwatch = Stopwatch.StartNew();
				var a = CopyPerField(applicable);
				stopwatch.Stop();
				if (pass > 0)
					perFieldMs.Add(stopwatch.Elapsed.TotalMilliseconds);
				GC.KeepAlive(a);

				stopwatch.Restart();
				var b = CopyBlock(applicable);
				stopwatch.Stop();
				if (pass > 0)
					blockMs.Add(stopwatch.Elapsed.TotalMilliseconds);
				GC.KeepAlive(b);
			}

			var mismatches = VerifyPerField(applicable);
			Assert.That(mismatches, Is.Zero, "The per-field copy or the block copy did not reproduce every element.");

			TestContext.Progress.WriteLine(string.Empty);
			TestContext.Progress.WriteLine($"== Cycle 3 probe: reference-holding struct arrays, per-field vs block copy (rung {rung}, Release floor) ==");
			TestContext.Progress.WriteLine($"  reference-holding struct arrays on the walk: {held.Count} arrays, {heldElements} elements");
			TestContext.Progress.WriteLine($"  block-copy applicable (every reference field already shared): {applicable.Count} arrays, {elements} elements");
			TestContext.Progress.WriteLine($"  shape A per-field (production CloneFieldsInto shape on each boxed element, {Passes} passes): mean {perFieldMs.Average(),9:F3} ms, min {perFieldMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  shape B block copy (Array.Copy per applicable array, {Passes} passes): mean {blockMs.Average(),9:F3} ms, min {blockMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  ratio A/B: mean {perFieldMs.Average() / blockMs.Average(),6:F2}x, min {perFieldMs.Min() / blockMs.Min(),6:F2}x");
			TestContext.Progress.WriteLine($"  production F ForkForRollout on the same world: mean {forkMs.Average(),9:F3} ms, min {forkMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  shape A min / F min (share of F, applicable population): {perFieldMs.Min() / forkMs.Min() * 100,6:F1}%");
			TestContext.Progress.WriteLine($"  GC collections during the timed F window: gen0={gcGen0} gen1={gcGen1} gen2={gcGen2}");
		}

		[TestCase(RolloutScenarios.Rung.S2)]
		[TestCase(RolloutScenarios.Rung.S4)]
		[Explicit("Cycle 3 probe: clone registration (allocate plus dictionary insert) with the default-capacity map versus a pre-sized map. " +
			"Run with: build-and-run.ps1 -Tests -Configuration Release -Filter \"FullyQualifiedName~RolloutStructArrayProbeTest\"")]
		public void ClonesRegistrationDefaultVersusPresized(RolloutScenarios.Rung rung)
		{
			using var parent = RolloutScenarios.Create(rung);

			var census = new Census();
			Gather(parent.World, new List<Array>(), census, new HashSet<object>(ReferenceEqualityComparer.Instance));
			var population = census.PlainObjects.Concat(census.ArrayObjects).ToList();

			var forkMs = RolloutFieldCopyProbeTest.TimeFork(parent.OrderManager, out var gcGen0, out var gcGen1, out var gcGen2);

			var defaultMs = new List<double>(Passes);
			var presizedMs = new List<double>(Passes);
			for (var pass = 0; pass <= Passes; pass++)
			{
				var stopwatch = Stopwatch.StartNew();
				Register(population, new Dictionary<object, object>(ReferenceEqualityComparer.Instance));
				stopwatch.Stop();
				if (pass > 0)
					defaultMs.Add(stopwatch.Elapsed.TotalMilliseconds);

				stopwatch.Restart();
				Register(population, new Dictionary<object, object>(population.Count, ReferenceEqualityComparer.Instance));
				stopwatch.Stop();
				if (pass > 0)
					presizedMs.Add(stopwatch.Elapsed.TotalMilliseconds);
			}

			TestContext.Progress.WriteLine(string.Empty);
			TestContext.Progress.WriteLine($"== Cycle 3 probe: clone registration, default-capacity vs pre-sized map (rung {rung}, Release floor) ==");
			TestContext.Progress.WriteLine($"  population: plain objects {census.PlainObjects.Count} + arrays {census.ArrayObjects.Count} = {population.Count} registrations per clone");
			TestContext.Progress.WriteLine($"  shape A default-capacity map (allocate + TryGetValue + Add, {Passes} passes): mean {defaultMs.Average(),9:F3} ms, min {defaultMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  shape B pre-sized map (same work, capacity = population, {Passes} passes):   mean {presizedMs.Average(),9:F3} ms, min {presizedMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  ratio A/B: mean {defaultMs.Average() / presizedMs.Average(),6:F2}x, min {defaultMs.Min() / presizedMs.Min(),6:F2}x");
			TestContext.Progress.WriteLine($"  production F ForkForRollout on the same world: mean {forkMs.Average(),9:F3} ms, min {forkMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  shape A min / F min (share of F): {defaultMs.Min() / forkMs.Min() * 100,6:F1}%");
			TestContext.Progress.WriteLine($"  GC collections during the timed F window: gen0={gcGen0} gen1={gcGen1} gen2={gcGen2}");
		}

		static int Register(List<object> population, Dictionary<object, object> clones)
		{
			foreach (var original in population)
			{
				if (clones.TryGetValue(original, out _))
					continue;

				var clone = original is Array array
					? Array.CreateInstance(array.GetType().GetElementType(), array.Length)
					: RuntimeHelpers.GetUninitializedObject(original.GetType());
				clones.Add(original, clone);
			}

			return clones.Count;
		}

		/// <summary>A struct array can be block-copied exactly when no field holds a struct that references, and every reference field is shared by the policy.</summary>
		static bool IsBlockCopyExact(Array array)
		{
			var fields = FieldsOf(array.GetType().GetElementType());
			foreach (var field in fields)
			{
				if (field.FieldType.IsValueType && !field.FieldType.IsPrimitive && !field.FieldType.IsEnum && HoldsReferences(field.FieldType))
					return false;
			}

			for (var i = 0; i < array.Length; i++)
			{
				var value = array.GetValue(i);
				if (value == null)
					continue;

				foreach (var field in fields)
				{
					if (field.FieldType.IsValueType)
						continue;

					var reference = field.GetValue(value);
					if (reference != null && reference is not string && !WorldForks.ShareLiveAsset(reference))
						return false;
				}
			}

			return true;
		}

		/// <summary>The production shape for a struct element: the boxed value's fields are copied in place, each through the policy, then stored.</summary>
		static List<Array> CopyPerField(List<Array> sources)
		{
			var clones = new List<Array>(sources.Count);
			foreach (var source in sources)
			{
				var elementType = source.GetType().GetElementType();
				var fields = FieldsOf(elementType);
				var clone = Array.CreateInstance(elementType, source.Length);
				for (var i = 0; i < source.Length; i++)
				{
					var boxed = source.GetValue(i);
					if (boxed != null)
					{
						_ = WorldForks.ShareLiveAsset(boxed);
						foreach (var field in fields)
						{
							var value = field.GetValue(boxed);
							if (value != null && value is not string && !field.FieldType.IsPrimitive && !field.FieldType.IsEnum)
								_ = WorldForks.ShareLiveAsset(value);

							field.SetValue(boxed, value);
						}
					}

					clone.SetValue(boxed, i);
				}

				clones.Add(clone);
			}

			return clones;
		}

		static int VerifyPerField(List<Array> sources)
		{
			var mismatches = 0;
			var perField = CopyPerField(sources);
			var block = CopyBlock(sources);
			for (var k = 0; k < sources.Count; k++)
				for (var i = 0; i < sources[k].Length; i++)
				{
					var source = sources[k].GetValue(i);
					if (!Equals(source, perField[k].GetValue(i)))
						mismatches++;

					if (!Equals(source, block[k].GetValue(i)))
						mismatches++;
				}

			return mismatches;
		}

		static readonly Dictionary<Type, FieldInfo[]> FieldsByType = new();

		static FieldInfo[] FieldsOf(Type type)
		{
			if (!FieldsByType.TryGetValue(type, out var fields))
			{
				fields = type.GetFields(FieldFlags);
				FieldsByType[type] = fields;
			}

			return fields;
		}

		/// <summary>The production per-element path: each element is fetched boxed, passed through the share policy, and stored back.</summary>
		static List<Array> CopyPerElement(List<Array> sources)
		{
			var clones = new List<Array>(sources.Count);
			foreach (var source in sources)
			{
				var elementType = source.GetType().GetElementType();
				var clone = Array.CreateInstance(elementType, source.Length);
				for (var i = 0; i < source.Length; i++)
				{
					var value = source.GetValue(i);
					if (value != null)
					{
						_ = WorldForks.ShareLiveAsset(value);
						_ = HoldsReferences(elementType);
					}

					clone.SetValue(value, i);
				}

				clones.Add(clone);
			}

			return clones;
		}

		static List<Array> CopyBlock(List<Array> sources)
		{
			var clones = new List<Array>(sources.Count);
			foreach (var source in sources)
			{
				var clone = Array.CreateInstance(source.GetType().GetElementType(), source.Length);
				Array.Copy(source, clone, source.Length);
				clones.Add(clone);
			}

			return clones;
		}

		static int Verify(List<Array> sources)
		{
			var mismatches = 0;
			var perElement = CopyPerElement(sources);
			var block = CopyBlock(sources);
			for (var k = 0; k < sources.Count; k++)
				for (var i = 0; i < sources[k].Length; i++)
				{
					var source = sources[k].GetValue(i);
					if (!Equals(source, perElement[k].GetValue(i)))
						mismatches++;

					if (!Equals(source, block[k].GetValue(i)))
						mismatches++;
				}

			return mismatches;
		}

		static bool IsStructArray(Array array)
		{
			var elementType = array.GetType().GetElementType();
			return elementType.IsValueType && !elementType.IsPrimitive && !elementType.IsEnum;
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

		sealed class Census
		{
			public int Arrays;
			public int StructArrays;
			public int FreeStructArrays;
			public int RefStructArrays;
			public long FreeElements;
			public long RefElements;
			public long PolicyCalls;
			public readonly Dictionary<string, (int Arrays, long Elements)> ByElementType = new();
			public readonly Dictionary<string, (int Objects, long Fields)> PlainByType = new();
			public readonly List<object> PlainObjects = new();
			public readonly List<object> ArrayObjects = new();
		}

		/// <summary>Walks the parent graph the way the cloner does, collecting every array and counting struct elements.</summary>
		static void Gather(object value, List<Array> arrays, Census c, HashSet<object> visited)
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
						Gather(entry.Target, arrays, c, visited);

				return;
			}

			c.PolicyCalls++;
			if (WorldForks.ShareLiveAsset(value))
				return;

			if (type.IsValueType)
			{
				if (HoldsReferences(type))
					foreach (var field in type.GetFields(FieldFlags))
						Gather(field.GetValue(value), arrays, c, visited);

				return;
			}

			if (!visited.Add(value))
				return;

			if (value is Array array)
			{
				c.Arrays++;
				c.ArrayObjects.Add(array);
				var elementType = type.GetElementType();
				if (elementType.IsPrimitive || elementType.IsEnum)
					return;

				if (IsStructArray(array))
				{
					c.StructArrays++;
					var holds = HoldsReferences(elementType);
					if (holds)
					{
						c.RefStructArrays++;
						c.RefElements += array.Length;
					}
					else
					{
						c.FreeStructArrays++;
						c.FreeElements += array.Length;
					}

					arrays.Add(array);

					var key = elementType.FullName + (holds ? " [holds references]" : " [reference-free]");
					var entry = c.ByElementType.GetValueOrDefault(key);
					c.ByElementType[key] = (entry.Arrays + 1, entry.Elements + array.Length);
				}

				for (var i = 0; i < array.Length; i++)
					Gather(array.GetValue(i), arrays, c, visited);

				return;
			}

			if (value is IDictionary dictionary && !dictionary.IsReadOnly)
			{
				foreach (DictionaryEntry entry in dictionary)
				{
					Gather(entry.Key, arrays, c, visited);
					Gather(entry.Value, arrays, c, visited);
				}

				return;
			}

			if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(HashSet<>))
			{
				foreach (var item in (IEnumerable)value)
					Gather(item, arrays, c, visited);

				return;
			}

			var plainFields = type.GetFields(FieldFlags).Concat(BaseFields(type)).ToArray();
			c.PlainObjects.Add(value);
			var plainEntry = c.PlainByType.GetValueOrDefault(type.FullName);
			c.PlainByType[type.FullName] = (plainEntry.Objects + 1, plainEntry.Fields + plainFields.Length);
			foreach (var field in plainFields)
				Gather(field.GetValue(value), arrays, c, visited);
		}

		static IEnumerable<FieldInfo> BaseFields(Type type)
		{
			for (var t = type.BaseType; t != null && t != typeof(object); t = t.BaseType)
				foreach (var field in t.GetFields(FieldFlags))
					yield return field;
		}
	}
}
