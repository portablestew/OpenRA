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

using System.Diagnostics;

namespace OpenRA
{
	/// <summary>
	/// Counters for the Monte Carlo driver and its evaluator, written on the game thread as they run. They are observation
	/// only: no branch reads them, so recording them changes no decision, order or rollout. See docs/18-instrumentation.md.
	/// </summary>
	static class MonteCarloInstrumentation
	{
		internal static long Due;
		internal static long Refused;
		internal static long Abandoned;
		internal static long ForkRefusals;
		internal static long ForkRequests;
		internal static long CompletedRollouts;
		internal static long RolloutTicks;
		internal static long CompletedDecisions;
		internal static long Candidates;
		internal static long Issued;
		internal static long IssueSkipped;
		internal static long HoldWinners;
		internal static long DecisionTicks;
		internal static long MaxDecisionTicks;
		internal static long EvaluationTicks;

		internal static void Reset()
		{
			Due = 0;
			Refused = 0;
			Abandoned = 0;
			ForkRefusals = 0;
			ForkRequests = 0;
			CompletedRollouts = 0;
			RolloutTicks = 0;
			CompletedDecisions = 0;
			Candidates = 0;
			Issued = 0;
			IssueSkipped = 0;
			HoldWinners = 0;
			DecisionTicks = 0;
			MaxDecisionTicks = 0;
			EvaluationTicks = 0;
		}

		internal static void RolloutCompleted(int ticks)
		{
			CompletedRollouts++;
			RolloutTicks += ticks;
		}

		internal static void DecisionCompleted(MonteCarloCandidateKind winner, int candidates, bool issued, long decisionTicks, long evaluationTicks)
		{
			CompletedDecisions++;
			Candidates += candidates;
			if (winner == MonteCarloCandidateKind.Hold)
				HoldWinners++;

			if (issued)
				Issued++;
			else
				IssueSkipped++;

			DecisionTicks += decisionTicks;
			if (decisionTicks > MaxDecisionTicks)
				MaxDecisionTicks = decisionTicks;

			EvaluationTicks += evaluationTicks;
		}

		internal static Snapshot Read()
		{
			return new Snapshot(Due, Refused, Abandoned, ForkRefusals, ForkRequests, CompletedRollouts, RolloutTicks,
				CompletedDecisions, Candidates, Issued, IssueSkipped, HoldWinners, DecisionTicks, MaxDecisionTicks, EvaluationTicks);
		}

		/// <summary>A copy of the counters, with the derived metrics of docs/18 §2. Times are in Stopwatch ticks.</summary>
		internal readonly record struct Snapshot(long Due, long Refused, long Abandoned, long ForkRefusals, long ForkRequests,
			long CompletedRollouts, long RolloutTicks, long CompletedDecisions, long Candidates, long Issued, long IssueSkipped,
			long HoldWinners, long DecisionTicks, long MaxDecisionTicks, long EvaluationTicks)
		{
			/// <summary>M1: forks requested per completed decision. NaN when no decision completed.</summary>
			public double ForksPerDecision => CompletedDecisions > 0 ? (double)ForkRequests / CompletedDecisions : double.NaN;

			/// <summary>M2: candidate orders per fork requested. NaN when no fork was requested.</summary>
			public double CandidatesPerFork => ForkRequests > 0 ? (double)Candidates / ForkRequests : double.NaN;

			/// <summary>M4: rollout ticks per completed rollout. NaN when no rollout completed.</summary>
			public double EffectiveDepth => CompletedRollouts > 0 ? (double)RolloutTicks / CompletedRollouts : double.NaN;

			/// <summary>M5: mean decision wall time per completed decision, in milliseconds.</summary>
			public double MeanDecisionMs => CompletedDecisions > 0 ? Milliseconds(DecisionTicks) / CompletedDecisions : double.NaN;

			/// <summary>M5: the largest decision wall time, in milliseconds.</summary>
			public double MaxDecisionMs => Milliseconds(MaxDecisionTicks);

			/// <summary>M5: completed decisions per second of decision wall time.</summary>
			public double DecisionsPerSecond => DecisionTicks > 0 ? CompletedDecisions / Seconds(DecisionTicks) : double.NaN;

			/// <summary>M6: mean evaluation wall time per completed decision, in milliseconds.</summary>
			public double MeanEvaluationMs => CompletedDecisions > 0 ? Milliseconds(EvaluationTicks) / CompletedDecisions : double.NaN;

			/// <summary>M6: completed rollouts per second of evaluation wall time. Not comparable to decisions per second.</summary>
			public double RolloutsPerSecond => EvaluationTicks > 0 ? CompletedRollouts / Seconds(EvaluationTicks) : double.NaN;

			static double Seconds(long ticks) => (double)ticks / Stopwatch.Frequency;

			static double Milliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;
		}
	}
}
