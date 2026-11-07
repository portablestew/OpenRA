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
using NUnit.Framework;

namespace OpenRA.Test
{
	/// <summary>
	/// The Monte Carlo rollout harness (docs/2-plan.md §2–§4): the production fork and the rollout tick, measured on the
	/// scenario rungs Idle, S0, S1, S2, S3 and S4. F is one <see cref="WorldForks.ForkForRollout"/> call. T is the bare
	/// <c>World.Tick()</c> the evaluator runs, inside a rollout scope over the production horizon. Each rung is asserted
	/// against its active-actor target before anything is timed, and every timed region is free of sync hashes and of
	/// vitality reads.
	/// <para>
	/// Rollout forks are never disposed. They share the parent's OrderManager, and disposing one would dispose it under the
	/// parent. The forks are dropped unreferenced, as the evaluator drops them.
	/// </para>
	/// <para>
	/// This is a benchmark, not a guard, so it is <c>[Explicit]</c>. Run it deliberately:
	/// <code>build-and-run.ps1 -Tests -Filter "FullyQualifiedName~RolloutForkBenchmarkTest"</code>
	/// </para>
	/// </summary>
	[TestFixture]
	sealed class RolloutForkBenchmarkTest
	{
		/// <summary>
		/// S0's active-actor target: the two starting MCVs (one per playable slot, the lobby's default mcvonly starting units)
		/// plus the two rung-5 e1s. Recorded at landing from the observed count; the rung is exact, not a floor. A change here
		/// is a recorded edit of the scenario, not a fix. The printed composition shows the makeup behind the number.
		/// </summary>
		const int S0ActiveActors = 4;

		/// <summary>
		/// Samples for F, one fresh fork each. 100 is the smallest count at which a nearest-rank p95 is not just the
		/// second-largest sample (with 25, the p95 is the 24th of 25); five samples lie above the p95 at 100.
		/// </summary>
		const int ForkSamples = 100;

		/// <summary>Samples for T, each a fresh fork ticked over the production horizon.</summary>
		const int TickSamples = 100;

		[OneTimeSetUp]
		public void InitializeMod()
		{
			HeadlessMod.Require();
		}

		[Test]
		[Explicit("Rollout-fork benchmark: reports F and T per scenario rung instead of guarding them. Run deliberately with: " +
			"build-and-run.ps1 -Tests -Filter \"FullyQualifiedName~RolloutForkBenchmarkTest\"")]
		public void ForkAndRolloutTickPerRung()
		{
			Measure(RolloutScenarios.Rung.Idle);
			var s0 = Measure(RolloutScenarios.Rung.S0);
			var s1 = Measure(RolloutScenarios.Rung.S1);
			Measure(RolloutScenarios.Rung.S2);
			Measure(RolloutScenarios.Rung.S3);
			Measure(RolloutScenarios.Rung.S4);

			Assert.That(s1.Active, Is.GreaterThanOrEqualTo(s0.Active + RolloutScenarios.ProductionAddedActors),
				"S1 must add its queue host and its placed POWR to S0's active actors (plan §3).");
		}

		sealed class RungResult
		{
			public string Name;
			public int Active;
			public int Total;
			public string Composition;
			public string Preconditions;
			public string Runtime;
			public List<double> ForkMs;
			public List<double> ForkBytes;
			public List<double> TickMs;
			public List<double> TickBytes;
		}

		static RungResult Measure(RolloutScenarios.Rung rung)
		{
			using var parent = RolloutScenarios.Create(rung);
			var preconditions = RolloutScenarios.AssertQuiet(parent, rung);
			var playerId = parent.LocalPlayer.PlayerActor.ActorID;
			var active = RolloutScenarios.ActiveActorCount(parent.World);
			var total = parent.World.Actors.Count();

			if (rung == RolloutScenarios.Rung.S0)
				Assert.That(active, Is.EqualTo(S0ActiveActors),
					$"S0's active-actor target is {S0ActiveActors}, observed {active}. The rung changed; record the edit in the plan.");

			// A separate, identical parent warms the JIT, the file cache and the cloner's reflection, so no sample pays them.
			using (var warm = RolloutScenarios.Create(rung))
			{
				RolloutScenarios.AssertQuiet(warm, rung);
				var warmFork = WorldForks.ForkForRollout(warm.OrderManager);
				Assert.That(warmFork, Is.Not.Null, "The warm-up fork was refused.");
				RolloutTickMs(warmFork);
			}

			var forkMs = new List<double>(ForkSamples);
			var forkBytes = new List<double>(ForkSamples);
			for (var i = 0; i < ForkSamples; i++)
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

			var tickMs = new List<double>(TickSamples);
			var tickBytes = new List<double>(TickSamples);
			for (var i = 0; i < TickSamples; i++)
			{
				var fork = WorldForks.ForkForRollout(parent.OrderManager);
				Assert.That(fork, Is.Not.Null, "The rollout fork was refused.");
				Assert.That(fork.IsRollout, Is.True, "The rollout fork is not marked as a rollout.");

				var healthBefore = RolloutScenarios.ActiveHealth(fork);
				var remainingBefore = RolloutScenarios.MidBuildRemaining(fork, playerId);

				var (ms, bytes) = RolloutTickMs(fork);
				tickMs.Add(ms);
				tickBytes.Add(bytes);

				AssertLive(rung, fork, healthBefore, remainingBefore, playerId);
			}

			var result = new RungResult
			{
				Name = rung.ToString(),
				Active = active,
				Total = total,
				Composition = RolloutScenarios.ActiveComposition(parent.World),
				Preconditions = preconditions,
				Runtime = RuntimeLine(),
				ForkMs = forkMs,
				ForkBytes = forkBytes,
				TickMs = tickMs,
				TickBytes = tickBytes,
			};

			Report(result, rung);
			return result;
		}

		/// <summary>
		/// Runs the production rollout step over the horizon inside a rollout scope and returns the mean ms and the allocated
		/// bytes per tick. The scope, the timer and the allocation counter wrap the ticks only, so the reads that check
		/// vitality are outside the measured region.
		/// </summary>
		static (double Ms, double Bytes) RolloutTickMs(World fork)
		{
			WorldForks.EnterRolloutScope();
			try
			{
				var stopwatch = Stopwatch.StartNew();
				var bytesBefore = GC.GetAllocatedBytesForCurrentThread();
				for (var i = 0; i < MonteCarloSinglePly.Horizon; i++)
					fork.Tick();

				var bytesAfter = GC.GetAllocatedBytesForCurrentThread();
				stopwatch.Stop();
				return (stopwatch.Elapsed.TotalMilliseconds / MonteCarloSinglePly.Horizon,
					(double)(bytesAfter - bytesBefore) / MonteCarloSinglePly.Horizon);
			}
			finally
			{
				WorldForks.ExitRolloutScope();
			}
		}

		/// <summary>
		/// Vitality for a timed sample: combat lowers the active HP on S0 and S1, and on S1 the mid-build POWR advances.
		/// A sample that did not move is a dead world, and the benchmark fails rather than report it.
		/// </summary>
		static void AssertLive(RolloutScenarios.Rung rung, World fork, int healthBefore, int? remainingBefore, uint playerId)
		{
			if (rung == RolloutScenarios.Rung.Idle)
				return;

			Assert.That(RolloutScenarios.ActiveHealth(fork), Is.LessThan(healthBefore),
				$"{rung}: no active HP was lost over the horizon, so the combat is not live.");

			if (rung is not (RolloutScenarios.Rung.S1 or RolloutScenarios.Rung.S2 or RolloutScenarios.Rung.S3))
				return;

			// A POWR that finishes inside the horizon is no longer queued as mid-build, which counts as advancing: it reads as 0.
			Assert.That(remainingBefore, Is.Not.Null, $"{rung}: the mid-build POWR was not in the fork's queue.");
			Assert.That(RolloutScenarios.MidBuildRemaining(fork, playerId) ?? 0, Is.LessThan(remainingBefore),
				$"{rung}: the mid-build POWR's remaining time did not advance over the horizon.");
		}

		static string RuntimeLine()
		{
#if DEBUG
			const string Configuration = "Debug";
#else
			const string Configuration = "Release";
#endif
			var runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription;
			var pgo = Environment.GetEnvironmentVariable("DOTNET_TieredPGO") ?? "unset (runtime default)";
			var tiered = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "unset (runtime default)";
			return $"configuration={Configuration} runtime={runtime} serverGC={System.Runtime.GCSettings.IsServerGC} " +
				$"DOTNET_TieredPGO={pgo} DOTNET_TieredCompilation={tiered} processors={Environment.ProcessorCount}";
		}

		static void Report(RungResult r, RolloutScenarios.Rung rung)
		{
			TestContext.Progress.WriteLine(string.Empty);
			TestContext.Progress.WriteLine($"== Rollout fork benchmark: rung {r.Name} (production path: WorldForks.ForkForRollout) ==");
			TestContext.Progress.WriteLine($"  environment: {r.Runtime}");
			TestContext.Progress.WriteLine($"  {r.Preconditions}");
			TestContext.Progress.WriteLine($"  counts: active {r.Active} ({CountTarget(rung)}: {r.Composition}) / total {r.Total} (scenery and players included)");
			TestContext.Progress.WriteLine($"  method: {ForkSamples} F and {TickSamples} T samples after warm-up; p95 = nearest-rank over the samples " +
				"(sorted[ceil(0.95 n) - 1]); alloc = GC.GetAllocatedBytesForCurrentThread() delta around one call, no forced GC");
			var f = $"  F  ForkForRollout ({r.ForkMs.Count,3} samples):";
			TestContext.Progress.WriteLine($"{f} mean {r.ForkMs.Average(),9:F3} ms, min {r.ForkMs.Min(),9:F3} ms, p95 {P95(r.ForkMs),9:F3} ms, " +
				$"alloc mean {r.ForkBytes.Average(),12:N0} B/fork, p95 {P95(r.ForkBytes),12:N0} B/fork");
			var t = $"  T  bare Tick x{MonteCarloSinglePly.Horizon} in scope ({r.TickMs.Count,3} samples):";
			TestContext.Progress.WriteLine($"{t} mean {r.TickMs.Average(),9:F3} ms/tick, min {r.TickMs.Min(),9:F3} ms/tick, p95 {P95(r.TickMs),9:F3} ms/tick, " +
				$"alloc mean {r.TickBytes.Average(),12:N0} B/tick, p95 {P95(r.TickBytes),12:N0} B/tick");
		}

		/// <summary>Nearest-rank 95th percentile: the smallest sample with at least 95% of the samples at or below it.</summary>
		static double P95(List<double> samples)
		{
			var sorted = samples.OrderBy(s => s).ToList();
			var rank = (95 * sorted.Count + 99) / 100;
			return sorted[rank - 1];
		}

		static string CountTarget(RolloutScenarios.Rung rung) => rung switch
		{
			RolloutScenarios.Rung.S0 => $"target {S0ActiveActors}, asserted exact",
			RolloutScenarios.Rung.S1 => $"target >= S0 + {RolloutScenarios.ProductionAddedActors}, asserted",
			RolloutScenarios.Rung.S2 => $"target >= {RolloutScenarios.S2ActiveFloor}, asserted",
			RolloutScenarios.Rung.S3 => $"target >= {RolloutScenarios.S3ActiveFloor}, asserted",
			RolloutScenarios.Rung.S4 => $"target >= {RolloutBuildUp.TargetActive}, asserted",
			_ => "no target",
		};
	}
}
