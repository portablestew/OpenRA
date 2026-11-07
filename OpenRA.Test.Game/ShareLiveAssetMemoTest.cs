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

using NUnit.Framework;
using OpenRA.Support;

namespace OpenRA.Test
{
	/// <summary>
	/// The differential guard for the memoized share policy (<see cref="WorldForks.ShareLiveAsset"/>). The memo replaces
	/// a per-call evaluation with a per-runtime-type answer, so it must agree with the per-call policy
	/// (<see cref="WorldForks.ComputeShareLiveAsset"/>) on every value a clone meets. The first check compares the answers
	/// on every recorded policy call of a rung's clone. The second compares two whole clones, one per policy: the same
	/// object count, no unsupported values, and the same sync hash.
	/// </summary>
	[TestFixture]
	sealed class ShareLiveAssetMemoTest
	{
		[OneTimeSetUp]
		public void InitializeMod()
		{
			HeadlessMod.Require();
		}

		[TestCase(RolloutScenarios.Rung.Idle, TestName = "The memoized share policy answers every recorded call of an idle clone as the per-call policy does")]
		[TestCase(RolloutScenarios.Rung.S0, TestName = "The memoized share policy answers every recorded call of a mid-combat clone as the per-call policy does")]
		[TestCase(RolloutScenarios.Rung.S1, TestName = "The memoized share policy answers every recorded call of a clone with a production queue as the per-call policy does")]
		[TestCase(RolloutScenarios.Rung.S2, TestName = "The memoized share policy answers every recorded call of a clone with a harvester and refinery as the per-call policy does")]
		[TestCase(RolloutScenarios.Rung.S3, TestName = "The memoized share policy answers every recorded call of a clone with two platoons in combat as the per-call policy does")]
		[TestCase(RolloutScenarios.Rung.S4, TestName = "The memoized share policy answers every recorded call of a mid-game build-up clone as the per-call policy does")]
		public void MemoAnswersEveryRecordedCall(RolloutScenarios.Rung rung)
		{
			using var parent = RolloutScenarios.Create(rung);
			var values = RolloutFieldCopyProbeTest.MeasureCoverage(parent.World, recordPolicyValues: true).PolicyValues;

			var disagreements = 0;
			foreach (var value in values)
				if (WorldForks.ShareLiveAsset(value) != WorldForks.ComputeShareLiveAsset(value))
					disagreements++;

			Assert.That(disagreements, Is.Zero,
				$"{rung}: the memoized share policy disagreed with the per-call policy on {disagreements} of {values.Count} recorded calls.");
		}

		[TestCase(RolloutScenarios.Rung.Idle, TestName = "A clone of an idle world under the memoized policy matches one under the per-call policy")]
		[TestCase(RolloutScenarios.Rung.S0, TestName = "A clone of a mid-combat world under the memoized policy matches one under the per-call policy")]
		[TestCase(RolloutScenarios.Rung.S1, TestName = "A clone of a world with a production queue under the memoized policy matches one under the per-call policy")]
		[TestCase(RolloutScenarios.Rung.S2, TestName = "A clone of a world with a harvester and refinery under the memoized policy matches one under the per-call policy")]
		[TestCase(RolloutScenarios.Rung.S3, TestName = "A clone of a world with two platoons in combat under the memoized policy matches one under the per-call policy")]
		[TestCase(RolloutScenarios.Rung.S4, TestName = "A clone of a mid-game build-up under the memoized policy matches one under the per-call policy")]
		public void MemoCloneMatchesPerCallClone(RolloutScenarios.Rung rung)
		{
			using var parent = RolloutScenarios.Create(rung);

			var memoCloner = new ObjectGraphCloner(WorldForks.ShareLiveAsset, WorldForks.DropUiSubscriber);
			var memoClone = memoCloner.Clone(parent.World);

			var referenceCloner = new ObjectGraphCloner(WorldForks.ComputeShareLiveAsset, WorldForks.DropUiSubscriber);
			var referenceClone = referenceCloner.Clone(parent.World);

			Assert.That(memoCloner.Unsupported.Count, Is.Zero, "The memoized clone met a value it cannot copy.");
			Assert.That(referenceCloner.Unsupported.Count, Is.Zero, "The per-call clone met a value it cannot copy.");
			Assert.That(memoCloner.ClonedObjectCount, Is.EqualTo(referenceCloner.ClonedObjectCount),
				$"{rung}: the memoized clone registered a different number of instances.");
			Assert.That(memoClone.SyncHash(), Is.EqualTo(referenceClone.SyncHash()),
				$"{rung}: the memoized clone's sync hash differs from the per-call clone's.");
		}
	}
}
