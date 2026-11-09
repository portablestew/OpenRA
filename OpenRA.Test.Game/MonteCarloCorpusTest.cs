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
using System.Security.Cryptography;
using System.Text;
using NUnit.Framework;
using OpenRA.Traits;

namespace OpenRA.Test
{
	/// <summary>
	/// The fixed S4 position corpus of docs/19 §2: one frozen S4 fork point, and every live local e1 at that point as a
	/// position. Prints a CORPUS-ROOT line, one CORPUS line per position and a CORPUS-SUMMARY line with the count and a
	/// digest, so the corpus can be regenerated and compared run to run. <see cref="WidenedCorpus"/> is the amendment of
	/// docs/19 §2: the same position shape at four decision points of the S4 window.
	/// </summary>
	[TestFixture]
	sealed class MonteCarloCorpusTest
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

		[TestCase(TestName = "The S4 position corpus is reproducible and every position leaves the parent unchanged")]
		public void Corpus()
		{
			using var hw = RolloutBuildUp.Create();
			var root = hw.World.SyncHash();
			var units = hw.World.Actors
				.Where(a => a.Owner == hw.LocalPlayer && a.Info.Name == "e1" && a.IsInWorld && !a.IsDead)
				.OrderBy(a => a.ActorID)
				.ToList();
			Assert.That(units.Count, Is.GreaterThan(0), "The S4 corpus has no live local e1 to decide for.");

			var lines = new List<string> { $"CORPUS-ROOT sync={root} positions={units.Count}" };
			for (var i = 0; i < units.Count; i++)
			{
				var unit = units[i];
				var before = hw.World.SyncHash();
				var decision = MonteCarloSinglePly.Evaluate(hw.OrderManager, unit, hw.LocalPlayer);
				Assert.That(decision, Is.Not.Null, $"The evaluator returned no decision for #{unit.ActorID}.");
				Assert.That(hw.World.SyncHash(), Is.EqualTo(before), $"Evaluating #{unit.ActorID} changed the parent.");

				var candidates = string.Join(" | ", decision.Candidates.Select(c =>
					$"{c.Kind}:{c.Label}:{(c.Destination.HasValue ? $"{c.Destination.Value.X},{c.Destination.Value.Y}" : "-")}:" +
					$"{(c.TargetActorId.HasValue ? c.TargetActorId.Value.ToString(CultureInfo.InvariantCulture) : "-")}:" +
					c.Score.ToString("R", CultureInfo.InvariantCulture)));
				lines.Add($"CORPUS pos={i:D3} unit=#{unit.ActorID} at={unit.Location.X},{unit.Location.Y} " +
					$"winner={decision.Winner.Kind}:{decision.Winner.Label} candidates=[{candidates}]");
			}

			var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines)))).Substring(0, 16);
			foreach (var line in lines)
				TestContext.Progress.WriteLine(line);
			TestContext.Progress.WriteLine($"CORPUS-SUMMARY root={root} positions={units.Count} digest={digest}");
		}

		/// <summary>The window ticks at which a live parent is taken: three earlier decision points, and the fork point (parent #1 of docs/19 §2).</summary>
		static readonly int[] ParentTicks = [300, 600, 900, RolloutBuildUp.WindowTicks];

		sealed record Decided(int Tick, MonteCarloDecision Decision);

		[TestCase(TestName = "The widened S4 position corpus is reproducible across four parents and every position leaves its parent unchanged")]
		public void WidenedCorpus()
		{
			var lines = new List<string>();
			var decided = new List<Decided>();
			using var hw = RolloutBuildUp.Create((w, tick) =>
			{
				if (Array.IndexOf(ParentTicks, tick) < 0)
					return;

				var parentSync = w.World.SyncHash();
				var units = w.World.Actors
					.Where(a => a.Owner == w.LocalPlayer && a.Info.Name == "e1" && a.IsInWorld && !a.IsDead)
					.OrderBy(a => a.ActorID)
					.ToList();
				lines.Add($"CORPUS-PARENT tick={tick} sync={parentSync} units={units.Count}");
				foreach (var unit in units)
				{
					var decision = MonteCarloSinglePly.Evaluate(w.OrderManager, unit, w.LocalPlayer);
					Assert.That(decision, Is.Not.Null, $"The evaluator returned no decision for #{unit.ActorID} at window tick {tick}.");
					Assert.That(w.World.SyncHash(), Is.EqualTo(parentSync), $"Evaluating #{unit.ActorID} at window tick {tick} changed the parent.");

					decided.Add(new Decided(tick, decision));
					lines.Add(PositionLine(decided.Count - 1, tick, unit, decision));
				}
			});

			Assert.That(decided.Count, Is.GreaterThan(0), "The widened S4 corpus has no live local e1 to decide for.");
			var root = hw.World.SyncHash();
			lines.Insert(0, $"CORPUS-ROOT sync={root} parents={ParentTicks.Length} positions={decided.Count}");

			var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", lines)))).Substring(0, 16);
			foreach (var line in lines)
				TestContext.Progress.WriteLine(line);

			foreach (var tick in ParentTicks)
			{
				var parent = decided.Where(d => d.Tick == tick).ToList();
				TestContext.Progress.WriteLine($"CORPUS-DIVERSITY tick={tick} positions={parent.Count} varied={parent.Count(d => Varied(d.Decision))}");
			}

			var tied = decided.Where(d => !Varied(d.Decision)).Select(d => d.Decision).ToList();
			var tiedZero = tied.Count(d => d.Candidates.All(c => Outcome(c) == "0,0,0"));
			var tiedSame = tied.Count(d => Outcome(d.Candidates[0]) != "0,0,0" && d.Candidates.All(c => Outcome(c) == Outcome(d.Candidates[0])));
			var tiedDifferent = tied.Count - tiedZero - tiedSame;
			var winners = decided.GroupBy(d => d.Decision.Winner.Kind).OrderBy(g => g.Key.ToString(), StringComparer.Ordinal)
				.Select(g => $"{g.Key}={g.Count()}");
			TestContext.Progress.WriteLine($"CORPUS-DIVERSITY total positions={decided.Count} varied={decided.Count(d => Varied(d.Decision))} " +
				$"tied={tied.Count} tiedZeroOutcome={tiedZero} tiedSameOutcome={tiedSame} tiedDifferentOutcome={tiedDifferent} winners={string.Join(",", winners)}");
			TestContext.Progress.WriteLine($"CORPUS-SUMMARY root={root} parents={ParentTicks.Length} positions={decided.Count} digest={digest}");
		}

		static bool Varied(MonteCarloDecision decision) => decision.Candidates.Select(c => c.Score).Distinct().Count() > 1;

		static string Outcome(MonteCarloCandidate c) => $"{c.OwnHpDelta},{c.EnemyHpLost},{(c.UnitDied ? 1 : 0)}";

		static string PositionLine(int index, int tick, Actor unit, MonteCarloDecision decision)
		{
			var candidates = string.Join(" | ", decision.Candidates.Select(c =>
				$"{c.Kind}:{c.Label}:{(c.Destination.HasValue ? $"{c.Destination.Value.X},{c.Destination.Value.Y}" : "-")}:" +
				$"{(c.TargetActorId.HasValue ? c.TargetActorId.Value.ToString(CultureInfo.InvariantCulture) : "-")}:" +
				$"{c.Score.ToString("R", CultureInfo.InvariantCulture)}:own={c.OwnHpDelta},enemy={c.EnemyHpLost},died={(c.UnitDied ? 1 : 0)}"));
			return $"CORPUS pos={index:D3} parent={tick} unit=#{unit.ActorID} at={unit.Location.X},{unit.Location.Y} " +
				$"winner={decision.Winner.Kind}:{decision.Winner.Label} candidates=[{candidates}]";
		}
	}
}
