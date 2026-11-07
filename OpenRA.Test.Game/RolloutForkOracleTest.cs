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
using NUnit.Framework;

namespace OpenRA.Test
{
	/// <summary>
	/// The rollout-fork oracle (docs/2-plan.md §4 step 3.2): a fork taken with <see cref="WorldForks.ForkForRollout"/> from a
	/// quiet parent must evolve tick-for-tick like its parent when both are advanced by the bare <c>World.Tick()</c> that the
	/// evaluator runs. This is a new instrument shape, not the rung-4/5 oracle: a shared-OrderManager fork cannot be driven
	/// through the order pipeline, because that would drive the parent's pipeline a second time. The fork's ticks run inside
	/// a rollout scope, as production's do, and the parent's ticks run outside it.
	/// <para>
	/// The oracle runs in the default suite and covers the idle control plus every landed rung (S0, S1, S2, S3, S4), so each rung's
	/// state is held to the same faithfulness bar as the one the benchmark times.
	/// </para>
	/// </summary>
	[TestFixture]
	sealed class RolloutForkOracleTest
	{
		[OneTimeSetUp]
		public void InitializeMod()
		{
			HeadlessMod.Require();
		}

		[TestCase(RolloutScenarios.Rung.Idle, TestName = "A rollout fork of an idle world ticks identically to its parent")]
		[TestCase(RolloutScenarios.Rung.S0, TestName = "A rollout fork mid-combat (S0) ticks identically to its parent")]
		[TestCase(RolloutScenarios.Rung.S1, TestName = "A rollout fork with a mid-build production queue (S1) ticks identically to its parent")]
		[TestCase(RolloutScenarios.Rung.S2, TestName = "A rollout fork with a harvester working an ore field (S2) ticks identically to its parent")]
		[TestCase(RolloutScenarios.Rung.S3, TestName = "A rollout fork with two platoons in combat (S3) ticks identically to its parent")]
		[TestCase(RolloutScenarios.Rung.S4, TestName = "A rollout fork of a mid-game build-up (S4) ticks identically to its parent")]
		public void ForkForRolloutMatchesParentTickForTick(RolloutScenarios.Rung rung)
		{
			using var parent = RolloutScenarios.Create(rung);
			var preconditions = RolloutScenarios.AssertQuiet(parent, rung);

			var fork = WorldForks.ForkForRollout(parent.OrderManager);
			Assert.That(fork, Is.Not.Null, "The rollout fork was refused.");
			Assert.That(fork.IsRollout, Is.True, "The rollout fork is not marked as a rollout.");

			const int Horizon = MonteCarloSinglePly.Horizon;
			var parentHashes = new List<int>(Horizon);
			var parentTicks = new List<int>(Horizon);
			for (var i = 0; i < Horizon; i++)
			{
				parent.World.Tick();
				parentTicks.Add(parent.World.WorldTick);
				parentHashes.Add(parent.World.SyncHash());
			}

			var forkHashes = new List<int>(Horizon);
			WorldForks.EnterRolloutScope();
			try
			{
				for (var i = 0; i < Horizon; i++)
				{
					fork.Tick();
					forkHashes.Add(fork.SyncHash());
				}
			}
			finally
			{
				WorldForks.ExitRolloutScope();
			}

			Assert.That(forkHashes, Is.EqualTo(parentHashes),
				$"{preconditions}\n{FirstDivergence(parentTicks, parentHashes, forkHashes)}");
		}

		/// <summary>Names the first tick at which the fork's sync hash differs from the parent's, or reports that none did.</summary>
		static string FirstDivergence(IReadOnlyList<int> parentTicks, IReadOnlyList<int> parentHashes, IReadOnlyList<int> forkHashes)
		{
			var first = Enumerable.Range(0, parentHashes.Count).FirstOrDefault(i => parentHashes[i] != forkHashes[i], -1);
			if (first < 0)
				return "The fork and its parent agree on every tick.";

			return $"The fork diverged from its parent at the first divergent tick: world tick {parentTicks[first]} " +
				$"(Horizon step {first + 1}): parent sync {parentHashes[first]}, fork sync {forkHashes[first]}.";
		}
	}
}
