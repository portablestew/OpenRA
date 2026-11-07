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
	/// Cycle 2 probe (docs/2-plan.md step 5.2): the share-policy path of <see cref="ObjectGraphCloner"/>. The population is
	/// the real call sequence of the rung's clone (S1 and S4): every <c>ShareLiveAsset</c> call the production clone makes, recorded by the
	/// mirror walk in <see cref="RolloutFieldCopyProbeTest"/> (the mirror's registration count is checked against the
	/// production cloner's count there). Shape A calls the production policy once per value. Shape B answers from a
	/// per-runtime-type memo, filled from the same policy. The memo is correct only if the policy's answer depends on the
	/// runtime type alone, so the probe checks every one of the recorded calls against the memo.
	/// </summary>
	[TestFixture]
	sealed class RolloutPolicyProbeTest
	{
		const int Passes = 20;

		[OneTimeSetUp]
		public void InitializeMod()
		{
			HeadlessMod.Require();
		}

		[TestCase(RolloutScenarios.Rung.S1)]
		[TestCase(RolloutScenarios.Rung.S4)]
		[Explicit("Cycle 2 probe: the share policy per call versus a per-runtime-type memo, over the real call sequence of the rung. Run with: " +
			"build-and-run.ps1 -Tests -Configuration Release -Filter \"FullyQualifiedName~RolloutPolicyProbeTest\"")]
		public void PolicyPerCallVersusPerTypeMemo(RolloutScenarios.Rung rung)
		{
			using var parent = RolloutScenarios.Create(rung);
			var coverage = RolloutFieldCopyProbeTest.MeasureCoverage(parent.World, recordPolicyValues: true);
			var values = coverage.PolicyValues.ToArray();
			var calls = values.Length;

			var forkMs = RolloutFieldCopyProbeTest.TimeFork(parent.OrderManager, out _, out _, out _);

			var perCall = new bool[calls];
			for (var i = 0; i < calls; i++)
				perCall[i] = WorldForks.ShareLiveAsset(values[i]);

			var memo = new Dictionary<Type, bool>();
			for (var i = 0; i < calls; i++)
			{
				var type = values[i].GetType();
				if (!memo.ContainsKey(type))
					memo[type] = WorldForks.ShareLiveAsset(values[i]);
			}

			var mismatches = 0;
			for (var i = 0; i < calls; i++)
				if (memo[values[i].GetType()] != perCall[i])
					mismatches++;

			Assert.That(mismatches, Is.Zero, "The per-type memo disagreed with the policy on a recorded call: the answer is not type-only.");

			var shared = perCall.Count(x => x);
			var callMs = new List<double>(Passes);
			var memoMs = new List<double>(Passes);
			for (var pass = 0; pass <= Passes; pass++)
			{
				var stopwatch = Stopwatch.StartNew();
				var a = 0;
				for (var i = 0; i < calls; i++)
					if (WorldForks.ShareLiveAsset(values[i]))
						a++;

				stopwatch.Stop();
				if (pass > 0)
					callMs.Add(stopwatch.Elapsed.TotalMilliseconds);

				stopwatch.Restart();
				var b = 0;
				for (var i = 0; i < calls; i++)
					if (memo[values[i].GetType()])
						b++;

				stopwatch.Stop();
				if (pass > 0)
					memoMs.Add(stopwatch.Elapsed.TotalMilliseconds);

				Assert.That(b, Is.EqualTo(a), "The memo and the policy counted different shared values.");
			}

			TestContext.Progress.WriteLine(string.Empty);
			TestContext.Progress.WriteLine($"== Cycle 2 probe: share policy, production ShareLiveAsset (memoized since 1ba71375b6) vs per-type memo (rung {rung}, Release floor) ==");
			TestContext.Progress.WriteLine($"  calls per clone (recorded from the production clone's policy path): {calls}; distinct runtime types: {memo.Count}; shared (policy true): {shared}");
			TestContext.Progress.WriteLine($"  memo correctness: mismatches={mismatches} over {calls} calls");
			TestContext.Progress.WriteLine($"  shape A production ShareLiveAsset (memoized since 1ba71375b6, {Passes} passes): mean {callMs.Average(),9:F3} ms, min {callMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  shape B per-type memo, warm ({Passes} passes):      mean {memoMs.Average(),9:F3} ms, min {memoMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  ratio A/B: mean {callMs.Average() / memoMs.Average(),6:F2}x, min {callMs.Min() / memoMs.Min(),6:F2}x");
			TestContext.Progress.WriteLine($"  production F ForkForRollout on the same world, 30 warm-up forks then {forkMs.Count} samples: mean {forkMs.Average(),9:F3} ms, min {forkMs.Min(),9:F3} ms");
			TestContext.Progress.WriteLine($"  policy share of F (shape A min / F min): {callMs.Min() / forkMs.Min() * 100,6:F1}%");
			TestContext.Progress.WriteLine($"  per-call policy cost, shape A min / calls: {callMs.Min() * 1e6 / calls:F1} ns");
		}
	}
}
