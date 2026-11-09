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
using OpenRA.Support;
using OpenRA.Traits;

namespace OpenRA.Test
{
	/// <summary>
	/// Step 43 typed-clone top-N spike (docs/21 §5 rec 2), measure-only. The production <see cref="ObjectGraphCloner"/> lives in
	/// OpenRA.Game and cannot take a typed copier, so this probe carries a copy of its clone walk (<see cref="TypedCloneWalker"/>)
	/// with one hook: a hand-compiled per-type copier for the top plain types of the S4 mirror-walk census. Every other value goes
	/// through the reflection path, as production does. Three clones of the S4 world are timed in interleaved order: the
	/// production cloner (F as production measures it), the walker with reflection only (fidelity of the walker to production),
	/// and the walker with the typed copiers. A lockstep structural comparison checks the typed clone against the production clone.
	/// </summary>
	[TestFixture]
	sealed class TypedCloneSpikeProbeTest
	{
		const int TopN = 12;
		const int Warmup = 30;
		const int Samples = 100;
		const int TickSamples = 25;
		const int TicksPerSample = 40;

		[OneTimeSetUp]
		public void InitializeMod()
		{
			HeadlessMod.Require();
		}

		[Test]
		[Explicit("Step 43 typed-clone top-N spike: measure-only. Run with: " +
			"build-and-run.ps1 -Configuration Release -Tests -Filter \"FullyQualifiedName~TypedCloneSpikeProbeTest\" -PerTest")]
		public void TypedCloneTopNAtS4()
		{
			using var parent = RolloutScenarios.Create(RolloutScenarios.Rung.S4);
			var preconditions = RolloutScenarios.AssertQuiet(parent, RolloutScenarios.Rung.S4);
			var world = parent.World;

			var census = new TypedCloneWalker(WorldForks.ShareLiveAsset, WorldForks.DropUiSubscriber, null) { Census = new Dictionary<Type, int>() };
			census.CloneWorld(world);
			var plainInstances = census.Census.Values.Sum();
			var plainFieldIterations = census.Census.Sum(kv => (long)kv.Value * RolloutFieldCopyProbeTest.ComputeFields(kv.Key).Length);
			var topTypes = census.Census.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key.FullName, StringComparer.Ordinal).Take(TopN).Select(kv => kv.Key).ToList();
			var topInstances = topTypes.Sum(t => census.Census[t]);
			var topFieldIterations = topTypes.Sum(t => (long)census.Census[t] * RolloutFieldCopyProbeTest.ComputeFields(t).Length);

			var typed = new Dictionary<Type, Action<object, object, TypedCloneWalker>>();
			foreach (var type in topTypes)
				typed[type] = CompileTypedCopier(type, RolloutFieldCopyProbeTest.ComputeFields(type));

			var shapes = new Func<CloneRun>[]
			{
				() => RunProduction(world),
				() => RunWalker(world, null),
				() => RunWalker(world, typed),
			};
			var names = new[] { "production", "walker-reflection", "walker-typed" };
			var samples = new List<Sample>[3] { new(), new(), new() };

			for (var i = 0; i < Warmup; i++)
				for (var k = 0; k < 3; k++)
					Time(shapes[k]);

			for (var i = 0; i < Samples; i++)
				for (var k = 0; k < 3; k++)
				{
					var s = (i + k) % 3;
					samples[s].Add(Time(shapes[s]));
				}

			var tickP = TickMs(() => RunProduction(world).World);
			var tickT = TickMs(() => RunWalker(world, typed).World);

			var prod = RunProduction(world);
			var reflection = RunWalker(world, null);
			var typedRun = RunWalker(world, typed);

			var lockA = new Lockstep();
			lockA.Compare(prod.World, reflection.World, "World");
			var lockB = new Lockstep();
			lockB.Compare(prod.World, typedRun.World, "World");

			TestContext.Progress.WriteLine(string.Empty);
			TestContext.Progress.WriteLine($"== Typed-clone top-N spike (step 43): S4 (production path: WorldForks.ForkForRollout clone) ==");
			TestContext.Progress.WriteLine($"  preconditions: {preconditions}");
			TestContext.Progress.WriteLine($"  census (mirror walk, S4): plain instances={plainInstances} plain field iterations={plainFieldIterations}");
			TestContext.Progress.WriteLine($"  top {TopN} by instance count (typed): instances={topInstances} field iterations={topFieldIterations} share of plain field iterations={100.0 * topFieldIterations / plainFieldIterations:F1}%");
			foreach (var t in topTypes)
				TestContext.Progress.WriteLine($"    {t.FullName} x{census.Census[t]} (fields {RolloutFieldCopyProbeTest.ComputeFields(t).Length})");

			TestContext.Progress.WriteLine($"  coverage: production registered={prod.Registered} unsupported={prod.Unsupported} | reflection walker registered={reflection.Registered} unsupported={reflection.Unsupported} | typed walker registered={typedRun.Registered} typed instances={typedRun.Typed} (of {topInstances} census instances of the top {TopN})");
			TestContext.Progress.WriteLine($"  differential (lockstep structural compare vs production clone): reflection pairs={lockA.Pairs} mismatches={lockA.Mismatches} | typed pairs={lockB.Pairs} mismatches={lockB.Mismatches} | typed pairs == production registered: {lockB.Pairs == prod.Registered}");
			foreach (var first in lockB.First)
				TestContext.Progress.WriteLine($"    typed mismatch: {first}");

			var stats = new Stats[3];
			for (var k = 0; k < 3; k++)
			{
				stats[k] = new Stats(samples[k]);
				TestContext.Progress.WriteLine($"  clone {names[k],-17} ({Samples} samples after {Warmup} warm-up): mean {stats[k].MeanMs,9:F3} ms, min {stats[k].MinMs,9:F3} ms, p95 {stats[k].P95Ms,9:F3} ms, alloc mean {stats[k].MeanBytes,12:N0} B/clone, GC pause mean {stats[k].MeanPauseMs:F3} ms/clone");
			}

			var paired = Enumerable.Range(0, Samples).Select(i => samples[1][i].Ms - samples[2][i].Ms).ToList();
			var pairedMean = paired.Average();
			var pairedSd = Math.Sqrt(paired.Sum(d => (d - pairedMean) * (d - pairedMean)) / (paired.Count - 1));
			var pairedSe = pairedSd / Math.Sqrt(paired.Count);
			var pairedSorted = paired.OrderBy(d => d).ToList();
			TestContext.Progress.WriteLine($"  paired per-round dF (reflection minus typed, {Samples} rounds): mean {pairedMean:F3} ms, sd {pairedSd:F3} ms, se {pairedSe:F3} ms, median {pairedSorted[Samples / 2]:F3} ms, rounds with dF > 0: {paired.Count(d => d > 0)}/{Samples}");
			var fTypedMinusRefl = stats[1].MeanMs - stats[2].MeanMs;
			var fTypedMinusRefl_min = stats[1].MinMs - stats[2].MinMs;
			var s40 = stats[0].MeanMs + 40 * tickP.Mean;
			var deltaAlloc = stats[1].MeanBytes - stats[2].MeanBytes;
			var deltaPause = stats[1].MeanPauseMs - stats[2].MeanPauseMs;
			var share = (double)topFieldIterations / plainFieldIterations;
			TestContext.Progress.WriteLine($"  tick (T, production fork, {TickSamples} samples x {TicksPerSample} ticks): mean {tickP.Mean:F4} ms/tick, min {tickP.Min:F4} ms/tick | typed fork: mean {tickT.Mean:F4} ms/tick, min {tickT.Min:F4} ms/tick");
			TestContext.Progress.WriteLine($"  row 3 measured slice (typed copiers on the top {TopN} types only): dF mean {fTypedMinusRefl:F3} ms, dF min {fTypedMinusRefl_min:F3} ms, dAlloc {deltaAlloc:N0} B/clone, dGC pause {deltaPause:F3} ms/clone");
			TestContext.Progress.WriteLine($"  row 3 current-build S(40) basis: F mean (production) {stats[0].MeanMs:F3} ms + 40 x T mean {tickP.Mean:F4} = {s40:F3} ms");
			TestContext.Progress.WriteLine($"  row 3 floor (measured slice, {100 * share:F1}% of plain field iterations): dS(40) = {fTypedMinusRefl:F3} ms = {100 * fTypedMinusRefl / s40:F2}% of S(40); gain = S/(S-dS)-1 = {100 * (s40 / (s40 - fTypedMinusRefl) - 1):F2}%");
			var ceiling = fTypedMinusRefl / share;
			TestContext.Progress.WriteLine($"  row 3 ceiling (linear extrapolation of the slice to all plain field iterations): dS(40) = {ceiling:F3} ms = {100 * ceiling / s40:F2}% of S(40); gain = {100 * (s40 / (s40 - ceiling) - 1):F2}%");
			TestContext.Progress.WriteLine($"  walker fidelity: reflection walker mean {stats[1].MeanMs:F3} ms vs production mean {stats[0].MeanMs:F3} ms ({100 * (stats[1].MeanMs / stats[0].MeanMs - 1):+0.0;-0.0}%)");
			TestContext.Progress.WriteLine($"  GC pause by shape (mean ms/clone): production {stats[0].MeanPauseMs:F3}, reflection {stats[1].MeanPauseMs:F3}, typed {stats[2].MeanPauseMs:F3}");

			Assert.That(lockB.Mismatches, Is.Zero, "The typed clone does not match the production clone: a mismatch is a result, not a reason to alter the spike.");
			Assert.That(typedRun.Typed, Is.EqualTo(topInstances), "The typed copiers did not handle every census instance of the top types.");
		}

		/// <summary>Clones through the production cloner with the production policy, as <c>WorldForks.CloneChecked</c> does.</summary>
		static CloneRun RunProduction(World world)
		{
			var cloner = new ObjectGraphCloner(WorldForks.ShareLiveAsset, WorldForks.DropUiSubscriber);
			var fork = cloner.Clone(world);
			return new CloneRun(fork, cloner.ClonedObjectCount, 0, cloner.Unsupported.Count);
		}

		static CloneRun RunWalker(World world, IReadOnlyDictionary<Type, Action<object, object, TypedCloneWalker>> typed)
		{
			var walker = new TypedCloneWalker(WorldForks.ShareLiveAsset, WorldForks.DropUiSubscriber, typed);
			var fork = walker.CloneWorld(world);
			return new CloneRun(fork, walker.ClonedObjectCount, walker.TypedInstances, walker.Unsupported);
		}

		static Sample Time(Func<CloneRun> clone)
		{
			var pauseBefore = GC.GetTotalPauseDuration();
			var bytesBefore = GC.GetAllocatedBytesForCurrentThread();
			var stopwatch = Stopwatch.StartNew();
			var run = clone();
			stopwatch.Stop();
			var bytes = GC.GetAllocatedBytesForCurrentThread() - bytesBefore;
			var pause = (GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds;
			Assert.That(run.World, Is.Not.Null, "The clone was refused.");
			return new Sample(stopwatch.Elapsed.TotalMilliseconds, bytes, pause);
		}

		static TickStats TickMs(Func<World> fork)
		{
			var ms = new List<double>(TickSamples);
			for (var i = 0; i < TickSamples; i++)
			{
				var world = fork();
				world.IsRollout = true;
				WorldForks.EnterRolloutScope();
				try
				{
					var stopwatch = Stopwatch.StartNew();
					for (var t = 0; t < TicksPerSample; t++)
						world.Tick();

					stopwatch.Stop();
					ms.Add(stopwatch.Elapsed.TotalMilliseconds / TicksPerSample);
				}
				finally
				{
					WorldForks.ExitRolloutScope();
				}
			}

			return new TickStats(ms.Average(), ms.Min());
		}

		/// <summary>
		/// Hand-compiles a copier for one type: for every declared or inherited field, a typed load and store, a call back into
		/// the walker for a reference field, and the reflection fallback for a struct that holds a reference.
		/// </summary>
		internal static Action<object, object, TypedCloneWalker> CompileTypedCopier(Type type, FieldInfo[] fields)
		{
			var method = new DynamicMethod("typed_" + type.Name, typeof(void),
				[typeof(FieldInfo[]), typeof(object), typeof(object), typeof(TypedCloneWalker)],
				typeof(TypedCloneSpikeProbeTest).Module, skipVisibility: true);
			var il = method.GetILGenerator();
			var cloneValue = typeof(TypedCloneWalker).GetMethod(nameof(TypedCloneWalker.CloneValue))!;
			var copyReflect = typeof(TypedCloneWalker).GetMethod(nameof(TypedCloneWalker.CopyFieldReflect))!;

			for (var k = 0; k < fields.Length; k++)
			{
				var field = fields[k];
				var owner = field.DeclaringType!;
				var fieldType = field.FieldType;

				if (TypedCloneWalker.IsDirect(fieldType))
				{
					il.Emit(OpCodes.Ldarg_2);
					il.Emit(OpCodes.Castclass, owner);
					il.Emit(OpCodes.Ldarg_1);
					il.Emit(OpCodes.Castclass, owner);
					il.Emit(OpCodes.Ldfld, field);
					il.Emit(OpCodes.Stfld, field);
				}
				else if (fieldType.IsValueType)
				{
					il.Emit(OpCodes.Ldarg_3);
					il.Emit(OpCodes.Ldarg_1);
					il.Emit(OpCodes.Ldarg_2);
					il.Emit(OpCodes.Ldarg_0);
					il.Emit(OpCodes.Ldc_I4, k);
					il.Emit(OpCodes.Ldelem_Ref);
					il.Emit(OpCodes.Call, copyReflect);
				}
				else
				{
					il.Emit(OpCodes.Ldarg_2);
					il.Emit(OpCodes.Castclass, owner);
					il.Emit(OpCodes.Ldarg_3);
					il.Emit(OpCodes.Ldarg_1);
					il.Emit(OpCodes.Castclass, owner);
					il.Emit(OpCodes.Ldfld, field);
					il.Emit(OpCodes.Call, cloneValue);
					il.Emit(OpCodes.Castclass, fieldType);
					il.Emit(OpCodes.Stfld, field);
				}
			}

			il.Emit(OpCodes.Ret);
			return (Action<object, object, TypedCloneWalker>)method.CreateDelegate(typeof(Action<object, object, TypedCloneWalker>), fields);
		}

		/// <summary>
		/// A copy of <c>ObjectGraphCloner</c>'s clone walk (same branches, same registration order, same share policy calls) with
		/// one hook: <c>typed</c>, a per-type copier used in place of the reflection field loop for the types it names.
		/// </summary>
		internal sealed class TypedCloneWalker
		{
			static readonly Dictionary<Type, FieldInfo[]> FieldsCache = new();
			static readonly Dictionary<Type, bool> HoldsRefsCache = new();
			static readonly Dictionary<Type, (PropertyInfo Property, ConstructorInfo Constructor)> ComparerCache = new();
			static readonly Dictionary<Type, MethodInfo> AddCache = new();

			readonly Dictionary<object, object> clones = new(ReferenceEqualityComparer.Instance);
			readonly Func<object, bool> shareInstance;
			readonly Func<object, bool> dropSubscriber;
			readonly IReadOnlyDictionary<Type, Action<object, object, TypedCloneWalker>> typed;

			public int ClonedObjectCount;
			public int TypedInstances;
			public int Unsupported;
			public Dictionary<Type, int> Census;

			public TypedCloneWalker(Func<object, bool> shareInstance, Func<object, bool> dropSubscriber,
				IReadOnlyDictionary<Type, Action<object, object, TypedCloneWalker>> typed)
			{
				this.shareInstance = shareInstance;
				this.dropSubscriber = dropSubscriber;
				this.typed = typed;
			}

			public World CloneWorld(World root)
			{
				return (World)CloneValue(root);
			}

			public static bool IsDirect(Type fieldType)
			{
				return fieldType.IsPrimitive || fieldType.IsEnum || fieldType == typeof(string)
					|| (fieldType.IsValueType && !HoldsReferences(fieldType));
			}

			public object CloneValue(object value)
			{
				if (value == null)
					return null;

				var type = value.GetType();
				if (type.IsPrimitive || type.IsEnum || value is string)
					return value;

				if (value is Delegate del)
					return CloneDelegate(del, type);

				if (shareInstance(value))
					return value;

				if (type.IsValueType)
				{
					if (HoldsReferences(type))
						CloneFieldsInto(value, value, type);

					return value;
				}

				if (clones.TryGetValue(value, out var existing))
					return existing;

				if (value is Array array)
					return CloneArray(array, type);

				if (value is IDictionary dictionary && !dictionary.IsReadOnly)
					return CloneDictionary(dictionary, type);

				if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(HashSet<>))
					return CloneHashSet(value, type);

				var clone = RuntimeHelpers.GetUninitializedObject(type);
				RegisterClone(value, clone);
				if (Census != null)
					Census[type] = Census.GetValueOrDefault(type) + 1;

				CloneFieldsInto(value, clone, type);
				return clone;
			}

			public void CopyFieldReflect(object original, object clone, FieldInfo field)
			{
				field.SetValue(clone, CloneValue(field.GetValue(original)));
			}

			void CloneFieldsInto(object original, object clone, Type type)
			{
				if (typed != null && typed.TryGetValue(type, out var copier))
				{
					TypedInstances++;
					copier(original, clone, this);
					return;
				}

				foreach (var field in FieldsOf(type))
					field.SetValue(clone, CloneValue(field.GetValue(original)));
			}

			object CloneDelegate(Delegate del, Type type)
			{
				if (clones.TryGetValue(del, out var existing))
					return existing;

				var invocationList = del.GetInvocationList();
				if (invocationList.Length > 1)
				{
					var entries = new List<Delegate>(invocationList.Length);
					foreach (var entry in invocationList)
					{
						var cloned = (Delegate)CloneDelegate(entry, entry.GetType());
						if (cloned != null)
							entries.Add(cloned);
					}

					if (entries.Count == 0)
						return null;

					return RegisterClone(del, Delegate.Combine(entries.ToArray()));
				}

				if (del.Target == null)
					return RegisterClone(del, del);

				if (dropSubscriber(del.Target))
					return null;

				var clonedTarget = CloneValue(del.Target);
				try
				{
					return RegisterClone(del, Delegate.CreateDelegate(type, clonedTarget, del.Method));
				}
				catch (ArgumentException)
				{
					Unsupported++;
					return null;
				}
			}

			object CloneArray(Array array, Type type)
			{
				if (type.GetArrayRank() != 1)
				{
					Unsupported++;
					return null;
				}

				var elementType = type.GetElementType();
				var clone = Array.CreateInstance(elementType, array.Length);
				RegisterClone(array, clone);

				if (elementType.IsPrimitive || elementType.IsEnum)
					Array.Copy(array, clone, array.Length);
				else if (!elementType.IsValueType)
				{
					var source = (object[])array;
					var target = (object[])clone;
					for (var i = 0; i < source.Length; i++)
						target[i] = CloneValue(source[i]);
				}
				else
					for (var i = 0; i < array.Length; i++)
						clone.SetValue(CloneValue(array.GetValue(i)), i);

				return clone;
			}

			object CloneDictionary(IDictionary dictionary, Type type)
			{
				var clone = (IDictionary)CreateWithComparer(type, dictionary);
				RegisterClone(dictionary, clone);

				foreach (DictionaryEntry entry in dictionary)
					clone.Add(CloneValue(entry.Key), CloneValue(entry.Value));

				return clone;
			}

			object CloneHashSet(object set, Type type)
			{
				var clone = CreateWithComparer(type, set);
				RegisterClone(set, clone);

				var add = AddMethod(type);
				foreach (var item in (IEnumerable)set)
					add.Invoke(clone, [CloneValue(item)]);

				return clone;
			}

			object RegisterClone(object original, object clone)
			{
				if (clones.TryGetValue(original, out var existing))
					return existing;

				clones.Add(original, clone);
				ClonedObjectCount++;
				return clone;
			}

			static object CreateWithComparer(Type type, object source)
			{
				var (comparerProperty, ctor) = ComparerAccess(type);
				if (comparerProperty != null && ctor != null)
				{
					var comparer = comparerProperty.GetValue(source);
					if (comparer != null)
						return ctor.Invoke([comparer]);
				}

				return Activator.CreateInstance(type);
			}

			static (PropertyInfo Property, ConstructorInfo Constructor) ComparerAccess(Type type)
			{
				if (ComparerCache.TryGetValue(type, out var access))
					return access;

				var comparerProperty = type.GetProperty("Comparer", BindingFlags.Instance | BindingFlags.Public);
				access = comparerProperty == null ? (null, null) : (comparerProperty, type.GetConstructor([comparerProperty.PropertyType]));
				ComparerCache[type] = access;
				return access;
			}

			static MethodInfo AddMethod(Type type)
			{
				if (AddCache.TryGetValue(type, out var add))
					return add;

				add = type.GetMethod(nameof(HashSet<object>.Add), BindingFlags.Instance | BindingFlags.Public);
				AddCache[type] = add;
				return add;
			}

			static FieldInfo[] FieldsOf(Type type)
			{
				if (FieldsCache.TryGetValue(type, out var fields))
					return fields;

				fields = RolloutFieldCopyProbeTest.ComputeFields(type);
				FieldsCache[type] = fields;
				return fields;
			}

			static bool HoldsReferences(Type type)
			{
				if (HoldsRefsCache.TryGetValue(type, out var holds))
					return holds;

				holds = false;
				foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
				{
					var fieldType = field.FieldType;
					if (fieldType.IsPrimitive || fieldType.IsEnum)
						continue;

					if (fieldType.IsValueType)
					{
						if (HoldsReferences(fieldType))
						{
							holds = true;
							break;
						}

						continue;
					}

					holds = true;
					break;
				}

				HoldsRefsCache[type] = holds;
				return holds;
			}
		}

		/// <summary>
		/// Lockstep structural comparison of two clones of the same world: pairs each reference instance of the first graph with
		/// one of the second, so a shared or aliased instance must be aliased the same way in both.
		/// </summary>
		sealed class Lockstep
		{
			readonly Dictionary<object, object> map = new(ReferenceEqualityComparer.Instance);
			readonly HashSet<object> mapped = new(ReferenceEqualityComparer.Instance);

			public int Mismatches;
			public readonly List<string> First = new();

			public int Pairs => map.Count;

			public void Compare(object p, object b, string path)
			{
				if (ReferenceEquals(p, b))
					return;

				if (p == null || b == null)
				{
					Mismatch(path, "null on one side only");
					return;
				}

				var type = p.GetType();
				if (type != b.GetType())
				{
					Mismatch(path, $"type {type.Name} vs {b.GetType().Name}");
					return;
				}

				if (type.IsPrimitive || type.IsEnum || p is string)
				{
					if (!Equals(p, b))
						Mismatch(path, $"value {p} vs {b}");

					return;
				}

				if (type.IsValueType)
				{
					foreach (var field in RolloutFieldCopyProbeTest.ComputeFields(type))
						Compare(field.GetValue(p), field.GetValue(b), $"{path}.{field.Name}");

					return;
				}

				if (map.TryGetValue(p, out var existing))
				{
					if (!ReferenceEquals(existing, b))
						Mismatch(path, "identity: the first graph shares an instance the second does not");

					return;
				}

				if (mapped.Contains(b))
				{
					Mismatch(path, "identity: the second graph shares an instance the first does not");
					return;
				}

				map.Add(p, b);
				mapped.Add(b);

				if (p is Delegate dp)
				{
					var ep = dp.GetInvocationList();
					var eb = ((Delegate)b).GetInvocationList();
					if (ep.Length != eb.Length)
					{
						Mismatch(path, $"delegate entries {ep.Length} vs {eb.Length}");
						return;
					}

					for (var i = 0; i < ep.Length; i++)
					{
						if (ep[i].Method != eb[i].Method)
							Mismatch($"{path}[{i}]", "delegate method");

						Compare(ep[i].Target, eb[i].Target, $"{path}[{i}].Target");
					}

					return;
				}

				if (p is Array ap)
				{
					var ab = (Array)b;
					if (ap.Length != ab.Length)
					{
						Mismatch(path, $"array length {ap.Length} vs {ab.Length}");
						return;
					}

					for (var i = 0; i < ap.Length; i++)
						Compare(ap.GetValue(i), ab.GetValue(i), $"{path}[{i}]");

					return;
				}

				if (p is IDictionary dictP)
				{
					var dictB = (IDictionary)b;
					if (dictP.Count != dictB.Count)
					{
						Mismatch(path, $"dictionary count {dictP.Count} vs {dictB.Count}");
						return;
					}

					var entriesB = dictB.Keys.Cast<object>().Zip(dictB.Values.Cast<object>()).ToList();
					var index = 0;
					foreach (DictionaryEntry entry in dictP)
					{
						Compare(entry.Key, entriesB[index].First, $"{path}.Key[{index}]");
						Compare(entry.Value, entriesB[index].Second, $"{path}.Value[{index}]");
						index++;
					}

					return;
				}

				if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(HashSet<>))
				{
					var itemsP = ((IEnumerable)p).Cast<object>().ToList();
					var itemsB = ((IEnumerable)b).Cast<object>().ToList();
					if (itemsP.Count != itemsB.Count)
					{
						Mismatch(path, $"set count {itemsP.Count} vs {itemsB.Count}");
						return;
					}

					for (var i = 0; i < itemsP.Count; i++)
						Compare(itemsP[i], itemsB[i], $"{path}[{i}]");

					return;
				}

				foreach (var field in RolloutFieldCopyProbeTest.ComputeFields(type))
					Compare(field.GetValue(p), field.GetValue(b), $"{path}.{field.Name}");
			}

			void Mismatch(string path, string reason)
			{
				Mismatches++;
				if (First.Count < 10)
					First.Add($"{path}: {reason}");
			}
		}

		sealed record Sample(double Ms, long Bytes, double PauseMs);

		sealed record CloneRun(World World, int Registered, int Typed, int Unsupported);

		sealed record TickStats(double Mean, double Min);

		sealed class Stats
		{
			public readonly double MeanMs;
			public readonly double MinMs;
			public readonly double P95Ms;
			public readonly double MeanBytes;
			public readonly double MeanPauseMs;

			public Stats(List<Sample> samples)
			{
				MeanMs = samples.Average(s => s.Ms);
				MinMs = samples.Min(s => s.Ms);
				var sorted = samples.Select(s => s.Ms).OrderBy(x => x).ToList();
				P95Ms = sorted[(95 * sorted.Count + 99) / 100 - 1];
				MeanBytes = samples.Average(s => (double)s.Bytes);
				MeanPauseMs = samples.Average(s => s.PauseMs);
			}
		}
	}
}
