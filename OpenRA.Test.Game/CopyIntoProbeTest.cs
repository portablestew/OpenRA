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
using System.Diagnostics.Tracing;
using System.Linq;
using System.Threading;
using NUnit.Framework;

namespace OpenRA.Test
{
	/// <summary>
	/// Measure-only probe for step 42 (copy-into against the current clone). It measures the production fork
	/// (<see cref="WorldForks.ForkForRollout"/>, the ObjectGraphCloner shape) on S4 for time and bytes, and samples
	/// the bytes it allocates by type. Nothing here changes production code. The copy-into shape is not built: the
	/// docs record why. The CPU profile that attributes time inside the fork is taken with the EventPipe environment
	/// variables (docs/20), not in this file.
	/// <para>
	/// This is a benchmark, not a guard, so it is <c>[Explicit]</c>. Run it deliberately:
	/// <code>build-and-run.ps1 -Configuration Release -Tests -Filter "FullyQualifiedName~CopyIntoProbeTest" -PerTest</code>
	/// </para>
	/// </summary>
	[TestFixture]
	sealed class CopyIntoProbeTest
	{
		/// <summary>Timed forks, as in RolloutForkBenchmarkTest, so the numbers are comparable to the landed F.</summary>
		const int Samples = 100;

		/// <summary>Forks sampled for the allocation breakdown.</summary>
		const int AllocationForks = 20;

		/// <summary>Types printed in the allocation breakdown.</summary>
		const int TopTypes = 25;

		[OneTimeSetUp]
		public void InitializeMod()
		{
			HeadlessMod.Require();
		}

		[Test]
		[Explicit("Copy-into vs clone probe at S4 (step 42). Run deliberately with: " +
			"build-and-run.ps1 -Configuration Release -Tests -Filter \"FullyQualifiedName~CopyIntoProbeTest\" -PerTest")]
		public void CloneShapeAtS4()
		{
			using var parent = RolloutScenarios.Create(RolloutScenarios.Rung.S4);
			var preconditions = RolloutScenarios.AssertQuiet(parent, RolloutScenarios.Rung.S4);
			var active = RolloutScenarios.ActiveActorCount(parent.World);
			var total = parent.World.Actors.Count();

			// Warm-up on a separate identical parent and on this one, so no timed sample pays the JIT, the cloner's
			// reflection cache or first-touch allocation.
			using (var warm = RolloutScenarios.Create(RolloutScenarios.Rung.S4))
			{
				RolloutScenarios.AssertQuiet(warm, RolloutScenarios.Rung.S4);
				for (var i = 0; i < 5; i++)
					Assert.That(WorldForks.ForkForRollout(warm.OrderManager), Is.Not.Null, "The warm-up fork was refused.");
			}

			for (var i = 0; i < 5; i++)
				Assert.That(WorldForks.ForkForRollout(parent.OrderManager), Is.Not.Null, "The warm-up fork was refused.");

			var forkMs = new List<double>(Samples);
			var forkBytes = new List<double>(Samples);
			var pauseBefore = GC.GetTotalPauseDuration();
			var collectionsBefore = GC.CollectionCount(0);
			for (var i = 0; i < Samples; i++)
			{
				var stopwatch = Stopwatch.StartNew();
				var bytesBefore = GC.GetAllocatedBytesForCurrentThread();
				var fork = WorldForks.ForkForRollout(parent.OrderManager);
				var bytesAfter = GC.GetAllocatedBytesForCurrentThread();
				stopwatch.Stop();

				Assert.That(fork, Is.Not.Null, "The rollout fork was refused.");
				forkMs.Add(stopwatch.Elapsed.TotalMilliseconds);
				forkBytes.Add(bytesAfter - bytesBefore);
			}

			var gcPauseMsPerFork = (GC.GetTotalPauseDuration() - pauseBefore).TotalMilliseconds / Samples;
			var gen0PerFork = (double)(GC.CollectionCount(0) - collectionsBefore) / Samples;

			Report(parent, preconditions, active, total, forkMs, forkBytes);
			TestContext.Progress.WriteLine($"CLONE-GC gcPauseMsPerFork={gcPauseMsPerFork:F3} gen0PerFork={gen0PerFork:F2} (pause measured over the {Samples} timed forks, no forced GC)");
			ReportAllocationsByType(parent);
		}

		static void Report(HeadlessWorld parent, string preconditions, int active, int total, List<double> ms, List<double> bytes)
		{
			TestContext.Progress.WriteLine(string.Empty);
			TestContext.Progress.WriteLine("== Copy-into probe, shape A: production clone (WorldForks.ForkForRollout), rung S4 ==");
			TestContext.Progress.WriteLine($"  {preconditions}");
			TestContext.Progress.WriteLine($"  counts: active {active} / total {total}; parent sync {parent.World.SyncHash()}");
			TestContext.Progress.WriteLine($"  method: {Samples} timed forks after warm-up; p95 nearest-rank; alloc = GC.GetAllocatedBytesForCurrentThread() delta around one call, no forced GC");
			TestContext.Progress.WriteLine($"CLONE-A samples={ms.Count} mean={ms.Average():F3}ms min={ms.Min():F3}ms p95={P95(ms):F3}ms " +
				$"allocMeanB={bytes.Average():F0} allocMinB={bytes.Min():F0} allocP95B={P95(bytes):F0}");
		}

		/// <summary>
		/// Samples GC allocation events (one per roughly 100 KB allocated, per the runtime's GCAllocationTick) across
		/// <see cref="AllocationForks"/> forks and prints the top types by sampled bytes. This is an allocation sampling
		/// profile, not an exact count: each event carries the type of the allocation that crossed the sampling boundary.
		/// </summary>
		static void ReportAllocationsByType(HeadlessWorld parent)
		{
			using var sampler = new AllocationSampler();
			for (var i = 0; i < AllocationForks; i++)
				Assert.That(WorldForks.ForkForRollout(parent.OrderManager), Is.Not.Null, "The sampled fork was refused.");

			// EventPipe delivers events on a background thread; wait for the tail before reading the table.
			Thread.Sleep(1000);
			var (events, bytesByType, totalBytes) = sampler.Snapshot();

			TestContext.Progress.WriteLine(string.Empty);
			TestContext.Progress.WriteLine($"== Copy-into probe, allocation sample: {AllocationForks} forks, GCAllocationTick events = {events}, sampled bytes = {totalBytes:N0} ==");
			if (events == 0)
			{
				TestContext.Progress.WriteLine("ALLOC-SAMPLE none: no GCAllocationTick events were delivered; the breakdown is unavailable.");
				return;
			}

			foreach (var (type, bytes) in bytesByType.OrderByDescending(kv => kv.Value).Take(TopTypes))
				TestContext.Progress.WriteLine($"ALLOC-TOP type={type} bytes={bytes:N0} share={100.0 * bytes / totalBytes:F2}%");
		}

		static double P95(List<double> samples)
		{
			var sorted = samples.OrderBy(s => s).ToList();
			var rank = (95 * sorted.Count + 99) / 100;
			return sorted[rank - 1];
		}

		/// <summary>Collects GCAllocationTick events from the runtime's GC keyword, summing sampled bytes by type name.</summary>
		sealed class AllocationSampler : EventListener
		{
			const EventKeywords GCKeyword = (EventKeywords)0x1;
			readonly object gate = new();
			readonly Dictionary<string, ulong> bytesByType = new();
			long events;
			ulong totalBytes;

			protected override void OnEventSourceCreated(EventSource source)
			{
				if (source.Name == "Microsoft-Windows-DotNETRuntime")
					EnableEvents(source, EventLevel.Verbose, GCKeyword);
			}

			protected override void OnEventWritten(EventWrittenEventArgs e)
			{
				if (e.EventName == null || !e.EventName.StartsWith("GCAllocationTick", StringComparison.Ordinal))
					return;

				var typeIndex = IndexOf(e.PayloadNames, "TypeName");
				var amountIndex = IndexOf(e.PayloadNames, "AllocationAmount64");
				if (amountIndex < 0)
					amountIndex = IndexOf(e.PayloadNames, "AllocationAmount");
				if (typeIndex < 0 || amountIndex < 0)
					return;

				var type = e.Payload[typeIndex] as string ?? "?";
				var amount = Convert.ToUInt64(e.Payload[amountIndex]);
				lock (gate)
				{
					events++;
					totalBytes += amount;
					bytesByType[type] = bytesByType.GetValueOrDefault(type) + amount;
				}
			}

			public (long Events, Dictionary<string, ulong> Bytes, ulong Total) Snapshot()
			{
				lock (gate)
					return (events, new Dictionary<string, ulong>(bytesByType), totalBytes);
			}

			static int IndexOf(System.Collections.ObjectModel.ReadOnlyCollection<string> names, string name)
			{
				for (var i = 0; i < names.Count; i++)
					if (names[i] == name)
						return i;

				return -1;
			}
		}
	}
}
