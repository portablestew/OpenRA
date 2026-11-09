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
using System.Globalization;
using System.Linq;
using NUnit.Framework;
using OpenRA.Network;
using OpenRA.Traits;

namespace OpenRA.Test
{
	/// <summary>
	/// The step-41 probes of docs/19 §1 row 41.3, measure-only. Each candidate's rollout is replayed exactly as
	/// <see cref="MonteCarloSinglePly"/> runs it (fork, resolve the order, tick the horizon), with the score components
	/// read after every tick. The replayed final score must equal the evaluator's candidate score, or the probe is not
	/// measuring the evaluator. The probe changes no production code and asks the evaluator for nothing new.
	/// </summary>
	[TestFixture]
	sealed class MonteCarloProbeTest
	{
		[OneTimeSetUp]
		public void InitializeMod()
		{
			HeadlessMod.Require();
		}

		[SetUp]
		public void ClearWindow()
		{
			WorldForks.Clear();
		}

		[TearDown]
		public void ClearWindowAfter()
		{
			WorldForks.Clear();
		}

		static readonly int[] ParentTicks = [300, 600, 900, RolloutBuildUp.WindowTicks];
		static readonly int[] CutoffTicks = [5, 10, 15, 20, 25, 30, 35];
		const int Horizon = MonteCarloSinglePly.Horizon;

		sealed record Rollout(MonteCarloCandidateKind Kind, string Label, uint Sync40, double Score, double RefScore,
			int Own, int Enemy, bool Died, List<(int Tick, int Own, int Enemy, bool Died)> Changes);

		sealed record Position(int Parent, uint ParentSync, int Pos, uint UnitId, MonteCarloDecision Decision, List<Rollout> Rolls);

		[TestCase(TestName = "The step-41 probes replay every candidate of the widened S4 corpus and measure reuse, dedupe and cutoff")]
		public void WidenedProbes()
		{
			var positions = new List<Position>();
			var lines = new List<string>();
			using var hw = RolloutBuildUp.Create((w, tick) =>
			{
				if (Array.IndexOf(ParentTicks, tick) < 0)
					return;

				var parentSync = w.World.SyncHash();
				var units = w.World.Actors
					.Where(a => a.Owner == w.LocalPlayer && a.Info.Name == "e1" && a.IsInWorld && !a.IsDead)
					.OrderBy(a => a.ActorID)
					.ToList();
				foreach (var unit in units)
				{
					var decision = MonteCarloSinglePly.Evaluate(w.OrderManager, unit, w.LocalPlayer);
					Assert.That(decision, Is.Not.Null, $"The evaluator returned no decision for #{unit.ActorID} at window tick {tick}.");
					Assert.That(w.World.SyncHash(), Is.EqualTo(parentSync), "The evaluator changed the parent.");

					var visible = w.World.Actors
						.Where(a => IsVisibleEnemy(unit, a, w.LocalPlayer))
						.Select(a => (Id: a.ActorID, StartHp: HpOf(a)))
						.ToList();

					var rolls = new List<Rollout>(decision.Candidates.Count);
					foreach (var c in decision.Candidates)
						rolls.Add(Replay(w.OrderManager, unit, visible, c));

					Assert.That(w.World.SyncHash(), Is.EqualTo(parentSync), "The probe replay changed the parent.");
					positions.Add(new Position(tick, unchecked((uint)parentSync), positions.Count, unit.ActorID, decision, rolls));
				}
			});

			var root = hw.World.SyncHash();
			var all = positions.SelectMany(p => p.Rolls).ToList();

			// VERIFY: the replay is the evaluator. Every candidate's replayed score and winner must match the evaluator's.
			var scoreMatches = positions.Sum(p => p.Rolls.Count(r => r.Score == r.RefScore));
			var winnerMatches = positions.Count(p => WinnerIndex(p.Rolls.Select(r => r.Score).ToList()) == IndexOf(p.Decision, p.Decision.Winner));
			lines.Add($"PROBE-VERIFY root={root} positions={positions.Count} rollouts={all.Count} scoreMatches={scoreMatches} winnerMatches={winnerMatches}");
			Assert.That(scoreMatches, Is.EqualTo(all.Count), "A replayed score differs from the evaluator's, so the probe is not the evaluator.");
			Assert.That(winnerMatches, Is.EqualTo(positions.Count), "A replayed winner differs from the evaluator's.");

			foreach (var p in positions)
			{
				foreach (var r in p.Rolls)
				{
					var changes = r.Changes.Count == 0 ? "-" : string.Join(",", r.Changes.Select(c => $"{c.Tick}:{c.Own}/{c.Enemy}/{(c.Died ? 1 : 0)}"));
					lines.Add($"PROBE-ROLLOUT parent={p.Parent} pos={p.Pos:D3} unit=#{p.UnitId} kind={r.Kind} label={r.Label} sync40={r.Sync40} " +
						$"score={r.Score.ToString("R", CultureInfo.InvariantCulture)} ref={r.RefScore.ToString("R", CultureInfo.InvariantCulture)} " +
						$"own={r.Own} enemy={r.Enemy} died={(r.Died ? 1 : 0)} changes={changes}");
				}
			}

			// A: tree reuse. Does a parent state recur across decisions, and do rollouts end in an already-seen state?
			var parentSyncs = positions.GroupBy(p => p.Parent).Select(g => g.First().ParentSync).ToList();
			lines.Add($"PROBE-A parents={parentSyncs.Count} distinctParentSync={parentSyncs.Distinct().Count()} " +
				$"decisionsPerParent={string.Join(",", positions.GroupBy(p => p.Parent).Select(g => $"{g.Key}:{g.Count()}"))}");
			var reuse = new Dictionary<MonteCarloCandidateKind, int>();
			var rollsPerKind = all.GroupBy(r => r.Kind).ToDictionary(g => g.Key, g => g.Count());
			var reuseTotal = 0;
			var holdDistinct = 0;
			foreach (var g in positions.GroupBy(p => p.Parent))
			{
				var seen = new HashSet<uint>();
				var seenHold = new HashSet<uint>();
				foreach (var p in g)
					foreach (var r in p.Rolls)
					{
						if (!seen.Add(r.Sync40))
						{
							reuse[r.Kind] = reuse.GetValueOrDefault(r.Kind) + 1;
							reuseTotal++;
						}

						if (r.Kind == MonteCarloCandidateKind.Hold)
							seenHold.Add(r.Sync40);
					}

				holdDistinct += seenHold.Count;
			}

			lines.Add($"PROBE-A corpusSenseReuse hits={reuseTotal} of rollouts={all.Count} rate={(double)reuseTotal / all.Count:F4} " +
				$"hold={reuse.GetValueOrDefault(MonteCarloCandidateKind.Hold)}/{rollsPerKind.GetValueOrDefault(MonteCarloCandidateKind.Hold)} " +
				$"move={reuse.GetValueOrDefault(MonteCarloCandidateKind.Move)}/{rollsPerKind.GetValueOrDefault(MonteCarloCandidateKind.Move)} " +
				$"attack={reuse.GetValueOrDefault(MonteCarloCandidateKind.Attack)}/{rollsPerKind.GetValueOrDefault(MonteCarloCandidateKind.Attack)} " +
				$"holdDistinctStatesPerParentSum={holdDistinct}");

			// B: dedupe. Within one decision, do two candidates end in the same fork state, and does that state fix the score?
			var dupDecisions = 0;
			var dupRollouts = 0;
			var dupScoreMismatch = 0;
			var pairKinds = new Dictionary<string, int>();
			foreach (var p in positions)
			{
				var groups = p.Rolls.GroupBy(r => r.Sync40).Where(g => g.Count() > 1).ToList();
				if (groups.Count > 0)
					dupDecisions++;
				foreach (var g in groups)
				{
					dupRollouts += g.Count() - 1;
					if (g.Select(r => r.Score).Distinct().Count() > 1)
						dupScoreMismatch++;
					var key = string.Join("+", g.Select(r => r.Kind).OrderBy(k => k));
					pairKinds[key] = pairKinds.GetValueOrDefault(key) + 1;
				}
			}

			lines.Add($"PROBE-B decisions={positions.Count} decisionsWithSharedState={dupDecisions} duplicateRollouts={dupRollouts} " +
				$"of rollouts={all.Count} sharedStateWithDifferentScore={dupScoreMismatch} " +
				$"groups={string.Join(",", pairKinds.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value}"))}");

			// C: early cutoff. Settle tick, and what a cutoff at T would have changed in the score and the winner.
			var settle = all.Select(r => r.Changes.Count == 0 ? 0 : r.Changes[^1].Tick).ToList();
			lines.Add($"PROBE-C settleTick median={Median(settle.Select(s => (double)s).ToList())} p95={Pct(settle.Select(s => (double)s).ToList(), 0.95)} " +
				$"max={settle.Max()} rollouts={all.Count}");
			foreach (var t in CutoffTicks)
			{
				var settledByT = all.Count(r => (r.Changes.Count == 0 ? 0 : r.Changes[^1].Tick) <= t);
				var deltas = all.Select(r => Math.Abs(ScoreAt(r, t) - r.Score)).ToList();
				var lossy = deltas.Where(d => d != 0).ToList();
				var flips = positions.Count(p =>
					WinnerIndex(p.Rolls.Select(r => ScoreAt(r, t)).ToList()) != WinnerIndex(p.Rolls.Select(r => r.Score).ToList()));
				lines.Add($"PROBE-C T={t} saved={(double)(Horizon - t) / Horizon:F4} settledByT={settledByT}/{all.Count} " +
					$"lossyRollouts={lossy.Count}/{all.Count} maxAbsDelta={(deltas.Count == 0 ? 0 : deltas.Max()).ToString("R", CultureInfo.InvariantCulture)} " +
					$"medianAbsDeltaLossy={(lossy.Count == 0 ? 0 : Median(lossy)).ToString("R", CultureInfo.InvariantCulture)} " +
					$"winnerFlips={flips}/{positions.Count}");

				var variedPos = positions.Where(p => p.Rolls.Select(r => r.Score).Distinct().Count() > 1).ToList();
				var variedDeltas = variedPos.SelectMany(p => p.Rolls.Select(r => Math.Abs(ScoreAt(r, t) - r.Score))).ToList();
				var variedFlips = variedPos.Count(p =>
					WinnerIndex(p.Rolls.Select(r => ScoreAt(r, t)).ToList()) != WinnerIndex(p.Rolls.Select(r => r.Score).ToList()));
				lines.Add($"PROBE-C T={t} varied positions={variedPos.Count} rollouts={variedDeltas.Count} winnerFlips={variedFlips}/{variedPos.Count} " +
					$"absDelta median={Median(variedDeltas).ToString("R", CultureInfo.InvariantCulture)} " +
					$"p95={Pct(variedDeltas, 0.95).ToString("R", CultureInfo.InvariantCulture)} " +
					$"max={variedDeltas.Max().ToString("R", CultureInfo.InvariantCulture)}");
				lines.Add($"PROBE-C T={t} all rollouts absDelta p95={Pct(deltas, 0.95).ToString("R", CultureInfo.InvariantCulture)}");
			}

			foreach (var line in lines)
				TestContext.Progress.WriteLine(line);
		}

		/// <summary>
		/// Replays one candidate's rollout as <see cref="MonteCarloSinglePly"/> runs it, and reads the score components after
		/// every tick. A change list entry is written only when a component changes, so the list is the full score trajectory.
		/// </summary>
		static Rollout Replay(OrderManager om, Actor unit, List<(uint Id, int StartHp)> visible, MonteCarloCandidate c)
		{
			var unitStartHp = HpOf(unit);
			var fork = WorldForks.ForkForRollout(om);
			Assert.That(fork, Is.Not.Null, "The probe's fork was refused.");
			var forkUnit = fork.GetActorById(unit.ActorID);
			var watched = visible.ConvertAll(e => (Actor: fork.GetActorById(e.Id), e.StartHp));
			var order = c.Kind switch
			{
				MonteCarloCandidateKind.Move => new Order("Move", forkUnit, Target.FromCell(fork, c.Destination.Value), false),
				MonteCarloCandidateKind.Attack => new Order("Attack", forkUnit, Target.FromActor(fork.GetActorById(c.TargetActorId.Value)), false),
				_ => null,
			};

			var changes = new List<(int Tick, int Own, int Enemy, bool Died)>();
			var last = (Own: 0, Enemy: 0, Died: false);
			WorldForks.EnterRolloutScope();
			try
			{
				if (order != null)
					forkUnit.ResolveOrder(order);
				for (var t = 1; t <= Horizon; t++)
				{
					fork.Tick();
					var died = forkUnit.IsDead;
					var own = (died ? 0 : HpOf(forkUnit)) - unitStartHp;
					var enemy = watched.Sum(e => e.StartHp - (e.Actor == null || e.Actor.IsDead ? 0 : HpOf(e.Actor)));
					if (own != last.Own || enemy != last.Enemy || died != last.Died)
					{
						changes.Add((t, own, enemy, died));
						last = (own, enemy, died);
					}
				}
			}
			finally
			{
				WorldForks.ExitRolloutScope();
			}

			var unitDied = last.Died;
			var ownHpDelta = last.Own;
			var enemyHpLost = last.Enemy;
			var score = ownHpDelta + MonteCarloSinglePly.EnemyHpWeight * enemyHpLost - (unitDied ? MonteCarloSinglePly.DeathPenalty : 0);
			var sync40 = fork.SyncHash();
			return new Rollout(c.Kind, c.Label, unchecked((uint)sync40), score, c.Score, ownHpDelta, enemyHpLost, unitDied, changes);
		}

		/// <summary>The score the rollout would have had if it stopped at tick <paramref name="t"/>: the components as of that tick.</summary>
		static double ScoreAt(Rollout r, int t)
		{
			var own = 0;
			var enemy = 0;
			var died = false;
			foreach (var c in r.Changes)
			{
				if (c.Tick > t)
					break;
				(own, enemy, died) = (c.Own, c.Enemy, c.Died);
			}

			return own + MonteCarloSinglePly.EnemyHpWeight * enemy - (died ? MonteCarloSinglePly.DeathPenalty : 0);
		}

		/// <summary>The evaluator's winner rule: the first candidate with the strictly highest score (Hold is first).</summary>
		static int WinnerIndex(List<double> scores)
		{
			var best = 0;
			for (var i = 1; i < scores.Count; i++)
				if (scores[i] > scores[best])
					best = i;
			return best;
		}

		static int IndexOf(MonteCarloDecision d, MonteCarloCandidate c) => d.Candidates.ToList().IndexOf(c);

		static bool IsVisibleEnemy(Actor unit, Actor other, Player viewer) =>
			other.Owner != null
			&& !other.IsDead
			&& other.TraitOrDefault<IHealth>() != null
			&& unit.Owner.RelationshipWith(other.Owner) == PlayerRelationship.Enemy
			&& other.CanBeViewedByPlayer(viewer);

		static int HpOf(Actor actor) => actor.TraitOrDefault<IHealth>()?.HP ?? 0;

		static double Median(List<double> values)
		{
			var s = values.OrderBy(v => v).ToList();
			var n = s.Count;
			return n % 2 == 1 ? s[n / 2] : (s[n / 2 - 1] + s[n / 2]) / 2;
		}

		static double Pct(List<double> values, double q)
		{
			var s = values.OrderBy(v => v).ToList();
			return s[(int)Math.Ceiling(q * s.Count) - 1];
		}
	}
}
