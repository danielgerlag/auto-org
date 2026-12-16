using AutoOrg.Core;
using AutoOrg.Verify;

namespace AutoOrg.Tests;

public class NumericPartitionTests
{
    [Fact]
    public void EveryRuntimeComparisonVectorSurvivesCompletion()
    {
        // Exhaust small contiguous binary64 domains, not a sample based on EqualityEdge.
        CheckWindow(0, [-double.Epsilon, -0.0, double.Epsilon], equality: false);
        CheckWindow(0, [double.Epsilon, 0, -double.Epsilon, 0]);
        CheckWindow(double.MinValue, [double.MinValue, Math.BitIncrement(double.MinValue)]);
        CheckWindow(double.MaxValue, [double.MaxValue, Math.BitDecrement(double.MaxValue)]);
        CheckWindow(1.0, [1.0, Math.BitIncrement(1.0), Math.BitIncrement(Math.BitIncrement(1.0))]);
        CheckWindow(1e-9, [0, 2e-9]);
        CheckWindow(-1e-9, [0, -2e-9]);
        CheckWindow(1.0 - 1e-9, [1.0, Math.BitIncrement(1.0)]);
        CheckWindow(1.0 + 1e-9, [1.0, Math.BitIncrement(1.0)]);

        // At c = 1e-9, c - x rounds back to c until x exceeds half an ULP of c.
        double halfUlp = (Math.BitIncrement(1e-9) - 1e-9) / 2;
        CheckWindow(halfUlp, [1e-9]);
        CheckWindow(-halfUlp, [-1e-9]);
    }

    private static void CheckWindow(double center, double[] cuts, bool equality = true)
    {
        double min = center, max = center;
        for (int i = 0; i < 16; i++)
        {
            if (min > double.MinValue) min = Math.BitDecrement(min);
            if (max < double.MaxValue) max = Math.BitIncrement(max);
        }

        string[] ops = equality ? ["<", "<=", ">", ">=", "==", "!="] : ["<", "<=", ">", ">="];
        var atoms = (from c in cuts from op in ops
                     select new BinaryExpr(op, new IdentExpr("x"), new LiteralExpr(c))).ToArray();
        bool[] Vector(double x)
        {
            var env = new Dictionary<string, object?> { ["x"] = x };
            return atoms.Select(a => (bool)ExprEvaluator.Evaluate(a, env)!).ToArray();
        }

        var samples = new SortedSet<double> { center };
        NumericPartition.Complete(samples, cuts, equality, min, max);
        Assert.Contains(center, samples);
        Assert.All(samples, x => Assert.InRange(x, min, max));
        var vectors = samples.Select(Vector).ToArray();
        bool[]? previous = null;
        for (double x = min; x <= max; x = Math.BitIncrement(x))
        {
            var expected = Vector(x);
            Assert.True(vectors.Any(v => v.SequenceEqual(expected)),
                $"No representative for {x:R} in [{min:R}, {max:R}]");

            // Clip to each transition so even a one-ULP error cannot hide behind a midpoint.
            if (previous is not null && !previous.SequenceEqual(expected))
            {
                var pair = new SortedSet<double>();
                NumericPartition.Complete(pair, cuts, equality, Math.BitDecrement(x), x);
                Assert.Equal(new[] { Math.BitDecrement(x), x }, pair);
            }
            previous = expected;
        }
    }

    [Fact]
    public void DecisionAnalysisFindsGapAndOverlapInsideRoundedSubtractionSliver()
    {
        var spec = AorgParser.Parse("""
            org Edge {
              decision Gap(x: Float) -> Bool by table(first) {
                when (0.0 < x && x < 0.000000001) implies (x == 0.000000001) => true
              }
              decision Overlap(x: Float) -> Bool by table(unique) {
                when true => true
                when !(x <= 0.0 || x >= 0.000000001) && 0.000000001 != x => false
              }
            }
            """);
        var env = new Dictionary<string, object?> { ["x"] = double.Epsilon };
        Assert.Equal(false, ExprEvaluator.Evaluate(spec.Decisions[0].Rows[0].Condition, env));
        Assert.Equal(true, ExprEvaluator.Evaluate(spec.Decisions[1].Rows[1].Condition, env));

        var proofs = DecisionIntervalProver.VerifyAll(spec);
        var gap = Assert.Single(proofs, p => p.DecisionName == "Gap");
        var overlap = Assert.Single(proofs, p => p.PropertyName == "UniversalMutualExclusion");
        Assert.False(gap.Proved);
        Assert.False(overlap.Proved);
        Assert.Contains("x=", gap.Counterexample);
        Assert.Contains("x=", overlap.Counterexample);
        Assert.True(Assert.Single(proofs, p => p.DecisionName == "Overlap" &&
            p.PropertyName == "UniversalCompleteness").Proved);
    }
}
