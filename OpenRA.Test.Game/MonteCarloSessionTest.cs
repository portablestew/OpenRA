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
using System.Globalization;
using System.Linq;
using NUnit.Framework;
using OpenRA.Traits;

namespace OpenRA.Test
{
	/// <summary>
	/// A real Monte Carlo session: the driver runs on a live scenario world, ticked the way Game.LogicTick ticks it. The
	/// session prints the instrumentation readout of docs/18 and a fingerprint of the outcome, so that a change to the
	/// driver's bookkeeping can be shown not to alter it. The counter identities of docs/18 §3 are asserted here.
	/// </summary>
	[TestFixture]
	sealed class MonteCarloSessionTest
	{
		const int SessionTicks = 300;

		Func<Actor, bool> savedPendingCheck;

		[OneTimeSetUp]
		public void InitializeMod()
		{
			HeadlessMod.Require();
		}

		[SetUp]
		public void SetUp()
		{
			savedPendingCheck = MonteCarloDriver.HasPendingAgentOrder;
			MonteCarloMode.Clear();
			MonteCarloMode.Toggle();
			MonteCarloDriver.HasPendingAgentOrder = _ => false;
			MonteCarloDriver.ForgetDecisions();
			MonteCarloInstrumentation.Reset();
		}

		[TearDown]
		public void TearDown()
		{
			MonteCarloMode.Clear();
			MonteCarloDriver.HasPendingAgentOrder = savedPendingCheck;
			MonteCarloDriver.ForgetDecisions();
		}

		[TestCase(RolloutScenarios.Rung.S0, TestName = "A session on the S0 fight reads out its driver metrics and keeps the counter identities")]
		[TestCase(RolloutScenarios.Rung.S4, TestName = "A session on the S4 build-up reads out its driver metrics and keeps the counter identities")]
		public void SessionReadout(RolloutScenarios.Rung rung)
		{
			using var hw = RolloutScenarios.Create(rung);
			var unit = hw.World.Actors.First(a => a.Owner == hw.LocalPlayer && !a.IsDead && a.IsInWorld && a.Info.HasTraitInfo<IMoveInfo>());
			hw.World.Selection.Add(unit);

			for (var i = 0; i < SessionTicks; i++)
			{
				hw.TickOnce();
				MonteCarloDriver.Tick(hw.OrderManager);
			}

			var alive = !unit.IsDead && unit.IsInWorld;
			var state = alive ? $"at={unit.Location} hp={unit.TraitOrDefault<IHealth>()?.HP ?? 0}" : "dead";
			TestContext.Progress.WriteLine($"FINGERPRINT rung={rung} sync={hw.World.SyncHash()} unit=#{unit.ActorID} {state} ticks={SessionTicks}");

			var s = MonteCarloInstrumentation.Read();
			TestContext.Progress.WriteLine(Readout(rung, s));

			Assert.That(s.Due, Is.EqualTo(SessionTicks / MonteCarloDriver.CadenceTicks), "The cadence did not fire once per interval.");
			Assert.That(s.Due, Is.EqualTo(s.Refused + s.Abandoned + s.ForkRefusals + s.CompletedDecisions),
				"The due decisions do not add up to their outcomes.");
			Assert.That(s.Abandoned, Is.Zero, "A decision was abandoned in a clean session.");
			Assert.That(s.CompletedDecisions, Is.GreaterThan(0), "No decision completed, so the readout is not from real decisions.");
			Assert.That(s.ForkRequests, Is.EqualTo(s.CompletedRollouts + s.ForkRefusals),
				"The fork requests do not match the completed rollouts and refusals.");
			Assert.That(s.RolloutTicks, Is.EqualTo(MonteCarloSinglePly.Horizon * s.CompletedRollouts),
				"A completed rollout did not run its full horizon.");
			Assert.That(s.Issued + s.IssueSkipped, Is.EqualTo(s.CompletedDecisions), "Issued and skipped decisions do not add up.");
			Assert.That(s.IssueSkipped, Is.GreaterThanOrEqualTo(s.HoldWinners), "A Hold winner was counted as issued.");
			if (s.ForkRefusals == 0)
				Assert.That(s.Candidates, Is.EqualTo(s.CompletedRollouts), "A candidate did not get exactly one fork.");
		}

		[TestCase(TestName = "A session with the Monte Carlo mode off counts nothing")]
		public void ModeOffCountsNothing()
		{
			using var hw = RolloutScenarios.Create(RolloutScenarios.Rung.S0);
			var unit = hw.World.Actors.First(a => a.Owner == hw.LocalPlayer && !a.IsDead && a.IsInWorld && a.Info.HasTraitInfo<IMoveInfo>());
			hw.World.Selection.Add(unit);
			MonteCarloMode.Clear();

			for (var i = 0; i < SessionTicks; i++)
			{
				hw.TickOnce();
				MonteCarloDriver.Tick(hw.OrderManager);
			}

			var s = MonteCarloInstrumentation.Read();
			Assert.That(s.Due, Is.Zero, "The cadence fired with the mode off.");
			Assert.That(s.CompletedDecisions, Is.Zero, "A decision completed with the mode off.");
			Assert.That(s.ForkRequests, Is.Zero, "A fork was requested with the mode off.");
		}

		static string Readout(RolloutScenarios.Rung rung, MonteCarloInstrumentation.Snapshot s)
		{
			static string F(double value, string format = "F3") => double.IsNaN(value) ? "N/A" : value.ToString(format, CultureInfo.InvariantCulture);
			return $"READOUT rung={rung} due={s.Due} refused={s.Refused} abandoned={s.Abandoned} forkRefusals={s.ForkRefusals} " +
				$"completedDecisions={s.CompletedDecisions} holdWinners={s.HoldWinners} issued={s.Issued} issueSkipped={s.IssueSkipped} " +
				$"forkRequests={s.ForkRequests} completedRollouts={s.CompletedRollouts} candidates={s.Candidates} " +
				$"M1 forksPerDecision={F(s.ForksPerDecision)} M2 candidatesPerFork={F(s.CandidatesPerFork)} " +
				"M3 treeReuseHitRate=N/A(no tree) " +
				$"M4 effectiveDepth={F(s.EffectiveDepth, "F2")} " +
				$"M5 meanDecisionMs={F(s.MeanDecisionMs)} maxDecisionMs={F(s.MaxDecisionMs)} decisionsPerSecond={F(s.DecisionsPerSecond, "F2")} " +
				$"M6 meanEvaluationMs={F(s.MeanEvaluationMs)} rolloutsPerSecond={F(s.RolloutsPerSecond, "F2")}";
		}
	}
}
