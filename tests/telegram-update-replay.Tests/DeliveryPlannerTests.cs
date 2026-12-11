using TelegramUpdateReplay;

namespace TelegramUpdateReplay.Tests;

public class DeliveryPlannerTests
{
    private static List<CorpusEntry> Corpus(params int[] offsets) =>
        offsets.Select((o, i) => TestData.Update(i + 1, "m" + i, o)).ToList();

    [Fact]
    public void Plan_Speed0_HasNoDelays_AndKeepsOrder()
    {
        var plan = DeliveryPlanner.Plan(Corpus(0, 10, 20), 0, TimeSpan.FromSeconds(5));

        Assert.All(plan, p => Assert.Equal(TimeSpan.Zero, p.Delay));
        Assert.Equal([0, 1, 2], plan.Select(p => p.OriginalIndex));
    }

    [Fact]
    public void Plan_SpeedScalesGaps_AndCapsAtMaxGap()
    {
        var plan = DeliveryPlanner.Plan(Corpus(0, 4, 104), 2, TimeSpan.FromSeconds(5));

        Assert.Equal(TimeSpan.Zero, plan[0].Delay);
        Assert.Equal(TimeSpan.FromSeconds(2), plan[1].Delay);
        Assert.Equal(TimeSpan.FromSeconds(5), plan[2].Delay);
    }

    [Fact]
    public void Plan_ClockGoingBackwards_YieldsZeroDelay()
    {
        var plan = DeliveryPlanner.Plan(Corpus(10, 5), 1, TimeSpan.FromSeconds(5));

        Assert.Equal(TimeSpan.Zero, plan[1].Delay);
    }

    [Fact]
    public void Plan_FullDuplicateRate_DeliversEveryUpdateTwice()
    {
        var chaos = new ChaosOptions { DuplicateRate = 1 };

        var plan = DeliveryPlanner.Plan(Corpus(0, 1, 2), 1, TimeSpan.FromSeconds(5), chaos);

        Assert.Equal(6, plan.Count);
        Assert.Equal(3, plan.Count(p => p.IsDuplicate));
        Assert.All(plan.Where(p => p.IsDuplicate), p => Assert.Equal(TimeSpan.Zero, p.Delay));
        Assert.Equal([0, 0, 1, 1, 2, 2], plan.Select(p => p.OriginalIndex));
    }

    [Fact]
    public void Plan_FullReorderRate_SwapsAdjacentPairs()
    {
        var plan = DeliveryPlanner.Plan(Corpus(0, 1, 2, 3, 4), 0, TimeSpan.Zero, new ChaosOptions { ReorderRate = 1 });

        Assert.Equal([1, 0, 3, 2, 4], plan.Select(p => p.OriginalIndex));
    }

    [Fact]
    public void Plan_SameSeed_IsDeterministic_DifferentSeedDiffers()
    {
        var corpus = Corpus(Enumerable.Range(0, 50).ToArray());
        List<int> Run(int seed) => DeliveryPlanner.Plan(corpus, 0, TimeSpan.Zero, new ChaosOptions { Seed = seed, DuplicateRate = 0.3, ReorderRate = 0.3 })
            .Select(p => p.OriginalIndex).ToList();

        Assert.Equal(Run(7), Run(7));
        Assert.NotEqual(Run(7), Run(8));
    }

    [Theory]
    [InlineData(-0.1, 0)]
    [InlineData(0, 1.5)]
    public void Plan_InvalidRates_Throw(double duplicate, double reorder)
    {
        var chaos = new ChaosOptions { DuplicateRate = duplicate, ReorderRate = reorder };

        Assert.Throws<ArgumentOutOfRangeException>(() => DeliveryPlanner.Plan(Corpus(0), 0, TimeSpan.Zero, chaos));
    }

    [Fact]
    public void Plan_TinySpeed_ClampsToMaxGapInsteadOfOverflowing()
    {
        var updates = new List<CorpusEntry> { TestData.Update(1, "a", 0), TestData.Update(2, "b", 10) };

        var plan = DeliveryPlanner.Plan(updates, 1e-12, TimeSpan.FromSeconds(5));

        Assert.Equal(TimeSpan.FromSeconds(5), plan[1].Delay);
    }

    [Fact]
    public void Plan_NaNSpeed_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DeliveryPlanner.Plan(Corpus(0, 1), double.NaN, TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Plan_NegativeMaxGap_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => DeliveryPlanner.Plan(Corpus(0, 1), 1, TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void Validate_NegativeRetryAfter_NamesRetryAfterSeconds()
    {
        var ex = Assert.Throws<ArgumentOutOfRangeException>(() => new ChaosOptions { RetryAfterSeconds = -1 }.Validate());

        Assert.Equal("RetryAfterSeconds", ex.ParamName);
    }

    [Fact]
    public void Validate_NaNRate_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ChaosOptions { DuplicateRate = double.NaN }.Validate());
    }

    [Fact]
    public void AssignUpdateIds_FillsMissingIdsAfterMaximum()
    {
        var withoutId = TestData.TextUpdate(0, 1, "x");
        withoutId.Remove("update_id");
        var corpus = new List<CorpusEntry> { TestData.Update(50, "a"), CorpusEntry.ForUpdate(withoutId, DateTimeOffset.UnixEpoch) };

        var result = DeliveryPlanner.AssignUpdateIds(corpus);

        Assert.Equal(51, result[1].UpdateId);
        Assert.Null(corpus[1].UpdateId);
    }

    private const int SeedCount = 200;

    private static List<CorpusEntry> RandomCorpus(Random rng, int count)
    {
        var offset = 0;
        var corpus = new List<CorpusEntry>(count);
        for (var i = 0; i < count; i++)
        {
            // Steps cover clock going back (-5), equal timestamps (0), small gaps and occasional large jumps.
            offset += rng.Next(10) == 0 ? rng.Next(0, 100_000) : rng.Next(-5, 30);
            corpus.Add(TestData.Update(i + 1, "m" + i, offset));
        }

        return corpus;
    }

    private static (List<CorpusEntry> Corpus, double Speed, TimeSpan MaxGap, ChaosOptions Chaos) RandomScenario(int seed)
    {
        var rng = new Random(seed);
        var corpus = RandomCorpus(rng, rng.Next(0, 61));
        var speed = rng.Next(5) == 0 ? 0 : rng.NextDouble() * 10;
        var maxGap = TimeSpan.FromSeconds(rng.Next(0, 120));
        var chaos = new ChaosOptions { Seed = seed, DuplicateRate = rng.NextDouble(), ReorderRate = rng.NextDouble() };
        return (corpus, speed, maxGap, chaos);
    }

    private static List<CorpusEntry> MixedUpdates(int seed)
    {
        var rng = new Random(seed);
        var updates = new List<CorpusEntry>();
        for (var i = 0; i < rng.Next(0, 40); i++)
        {
            long? id = rng.Next(3) == 0 ? null : rng.Next(1, 50);
            var body = TestData.TextUpdate(1, 1, "m" + i);
            if (id is null)
            {
                body.Remove("update_id");
            }
            else
            {
                body["update_id"] = id.Value;
            }

            updates.Add(CorpusEntry.ForUpdate(body, DateTimeOffset.UnixEpoch));
        }

        return updates;
    }

    [Fact]
    public void Plan_ContainsEveryOriginalAtLeastOnce_AndNonDuplicatesExactlyOnce()
    {
        for (var seed = 0; seed < SeedCount; seed++)
        {
            var (corpus, speed, maxGap, chaos) = RandomScenario(seed);
            var plan = DeliveryPlanner.Plan(corpus, speed, maxGap, chaos);

            Assert.True(plan.Select(p => p.OriginalIndex).Distinct().Count() == corpus.Count,
                $"seed {seed}: some update was never delivered");
            var originals = plan.Where(p => !p.IsDuplicate).Select(p => p.OriginalIndex).OrderBy(i => i).ToList();
            Assert.True(originals.SequenceEqual(Enumerable.Range(0, corpus.Count)),
                $"seed {seed}: non-duplicate deliveries are not exactly one per update");
            Assert.True(plan.All(p => ReferenceEquals(p.Entry, corpus[p.OriginalIndex])),
                $"seed {seed}: a delivery does not carry the corpus entry at its OriginalIndex");
        }
    }

    [Fact]
    public void Plan_DuplicateFollowsItsOriginal()
    {
        for (var seed = 0; seed < SeedCount; seed++)
        {
            var (corpus, speed, maxGap, chaos) = RandomScenario(seed);
            var plan = DeliveryPlanner.Plan(corpus, speed, maxGap, chaos);

            for (var i = 0; i < plan.Count; i++)
            {
                if (!plan[i].IsDuplicate)
                {
                    continue;
                }

                Assert.True(i > 0 && !plan[i - 1].IsDuplicate && plan[i - 1].OriginalIndex == plan[i].OriginalIndex,
                    $"seed {seed}: duplicate of update {plan[i].OriginalIndex} at plan position {i} does not directly follow its original");
            }
        }
    }

    [Fact]
    public void Plan_ReorderOnlySwapsNeighbours()
    {
        for (var seed = 0; seed < SeedCount; seed++)
        {
            var (corpus, speed, maxGap, chaos) = RandomScenario(seed);
            var plan = DeliveryPlanner.Plan(corpus, speed, maxGap, chaos);

            // Duplicates are excluded so the position is the update's place in the reordered sequence.
            var position = 0;
            foreach (var delivery in plan.Where(p => !p.IsDuplicate))
            {
                Assert.True(Math.Abs(position - delivery.OriginalIndex) <= 1,
                    $"seed {seed}: update {delivery.OriginalIndex} was moved to reordered position {position}");
                position++;
            }
        }
    }

    [Fact]
    public void Plan_NoChaos_IsIdentityWithZeroDuplicates()
    {
        for (var seed = 0; seed < SeedCount; seed++)
        {
            var (corpus, speed, maxGap, _) = RandomScenario(seed);
            var plan = DeliveryPlanner.Plan(corpus, speed, maxGap, new ChaosOptions { Seed = seed });

            Assert.True(plan.Select(p => p.OriginalIndex).SequenceEqual(Enumerable.Range(0, corpus.Count)),
                $"seed {seed}: plan without chaos is not the corpus order");
            Assert.True(plan.All(p => !p.IsDuplicate), $"seed {seed}: plan without chaos contains duplicates");
        }
    }

    [Fact]
    public void Plan_SameSeedSameResult_DifferentSeedUsuallyDiffers()
    {
        var corpus = Corpus(0, 1, 2, 3, 4, 5, 6, 7, 8, 9);
        List<int> Order(int seed) => DeliveryPlanner.Plan(corpus, 0, TimeSpan.Zero, new ChaosOptions { Seed = seed, ReorderRate = 0.5 })
            .Select(p => p.OriginalIndex).ToList();

        var orders = new HashSet<string>();
        for (var seed = 0; seed < SeedCount; seed++)
        {
            var first = Order(seed);
            Assert.True(first.SequenceEqual(Order(seed)), $"seed {seed}: same seed produced a different order");
            orders.Add(string.Join(",", first));
        }

        Assert.True(orders.Count > 50, $"seeds 0..199 produced only {orders.Count} distinct orders");
    }

    [Fact]
    public void Plan_DelaysAreWithinBounds()
    {
        for (var seed = 0; seed < SeedCount; seed++)
        {
            var (corpus, speed, maxGap, chaos) = RandomScenario(seed);
            var plan = DeliveryPlanner.Plan(corpus, speed, maxGap, chaos);

            if (plan.Count > 0)
            {
                Assert.True(plan[0].Delay == TimeSpan.Zero, $"seed {seed}: first delivery has delay {plan[0].Delay}");
            }

            foreach (var delivery in plan)
            {
                Assert.True(delivery.Delay >= TimeSpan.Zero && delivery.Delay <= maxGap,
                    $"seed {seed}: delay {delivery.Delay} is outside 0..{maxGap} for update {delivery.OriginalIndex}");
                if (delivery.IsDuplicate)
                {
                    Assert.True(delivery.Delay == TimeSpan.Zero, $"seed {seed}: duplicate of update {delivery.OriginalIndex} has delay {delivery.Delay}");
                }
            }

            if (speed == 0)
            {
                Assert.True(plan.All(p => p.Delay == TimeSpan.Zero), $"seed {seed}: speed 0 produced a non-zero delay");
            }
        }
    }

    [Fact]
    public void Plan_NegativeGap_BecomesZero()
    {
        for (var seed = 0; seed < SeedCount; seed++)
        {
            var rng = new Random(seed);
            var offset = 1_000_000;
            var corpus = new List<CorpusEntry>();
            for (var i = 0; i < rng.Next(2, 61); i++)
            {
                offset -= rng.Next(1, 50);
                corpus.Add(TestData.Update(i + 1, "m" + i, offset));
            }

            // Reorder would break the strictly decreasing clock, so only duplicates are enabled here.
            var chaos = new ChaosOptions { Seed = seed, DuplicateRate = rng.NextDouble() };
            var plan = DeliveryPlanner.Plan(corpus, 1, TimeSpan.FromSeconds(60), chaos);

            Assert.True(plan.Where(p => !p.IsDuplicate).All(p => p.Delay == TimeSpan.Zero),
                $"seed {seed}: a backwards clock produced a non-zero delay");
        }
    }

    [Fact]
    public void Plan_RateZeroDrawsNoRandomNumbers_SoSeedDoesNotChangeOrder()
    {
        var corpus = RandomCorpus(new Random(99), 60);
        List<(int, bool, TimeSpan)> Run(int seed) => DeliveryPlanner.Plan(corpus, 1, TimeSpan.FromSeconds(30), new ChaosOptions { Seed = seed, DuplicateRate = 0, ReorderRate = 0 })
            .Select(p => (p.OriginalIndex, p.IsDuplicate, p.Delay)).ToList();

        var baseline = Run(0);
        for (var seed = 1; seed < SeedCount; seed++)
        {
            Assert.True(Run(seed).SequenceEqual(baseline), $"seed {seed}: plan with both rates 0 differs from seed 0");
        }
    }

    [Fact]
    public void Plan_DoesNotMutateInput()
    {
        for (var seed = 0; seed < SeedCount; seed++)
        {
            var (corpus, speed, maxGap, chaos) = RandomScenario(seed);
            var entries = corpus.ToList();
            var bodies = corpus.Select(e => e.Body.ToJsonString()).ToList();

            DeliveryPlanner.Plan(corpus, speed, maxGap, chaos);

            Assert.True(corpus.SequenceEqual(entries), $"seed {seed}: Plan changed the update list");
            Assert.True(corpus.Select(e => e.Body.ToJsonString()).SequenceEqual(bodies), $"seed {seed}: Plan changed an update body");
        }
    }

    [Fact]
    public void AssignUpdateIds_PreservesExisting_AndIsMonotonicForMissing()
    {
        for (var seed = 0; seed < SeedCount; seed++)
        {
            var input = MixedUpdates(seed);
            var existingMax = input.Where(e => e.UpdateId is not null).Select(e => e.UpdateId!.Value).DefaultIfEmpty(0).Max();

            var result = DeliveryPlanner.AssignUpdateIds(input);

            Assert.True(result.Count == input.Count, $"seed {seed}: result count changed");
            var next = existingMax + 1;
            for (var i = 0; i < input.Count; i++)
            {
                if (input[i].UpdateId is { } existing)
                {
                    Assert.True(result[i].UpdateId == existing, $"seed {seed}: existing update_id {existing} at index {i} was changed");
                }
                else
                {
                    Assert.True(result[i].UpdateId == next, $"seed {seed}: missing update_id at index {i} got {result[i].UpdateId}, expected {next}");
                    next++;
                }
            }

            var again = DeliveryPlanner.AssignUpdateIds(result);
            Assert.True(again.Select(e => e.Body.ToJsonString()).SequenceEqual(result.Select(e => e.Body.ToJsonString())),
                $"seed {seed}: running AssignUpdateIds twice changed the output");
        }
    }

    [Fact]
    public void AssignUpdateIds_DoesNotMutateOriginalBodies()
    {
        for (var seed = 0; seed < SeedCount; seed++)
        {
            var input = MixedUpdates(seed);
            var ids = input.Select(e => e.UpdateId).ToList();
            var bodies = input.Select(e => e.Body.ToJsonString()).ToList();

            DeliveryPlanner.AssignUpdateIds(input);

            Assert.True(input.Select(e => e.UpdateId).SequenceEqual(ids), $"seed {seed}: original update_id values changed");
            Assert.True(input.Select(e => e.Body.ToJsonString()).SequenceEqual(bodies), $"seed {seed}: original bodies changed");
        }
    }

    [Fact]
    public void Plan_VeryLargeSpeed()
    {
        var plan = DeliveryPlanner.Plan(Corpus(0, 10, 20), 1e12, TimeSpan.FromSeconds(5));

        Assert.Equal(3, plan.Count);
        Assert.All(plan, p => Assert.Equal(TimeSpan.Zero, p.Delay));
    }

    [Fact]
    public void Plan_MaxGapZero()
    {
        var plan = DeliveryPlanner.Plan(Corpus(0, 100, 1000), 1, TimeSpan.Zero);

        Assert.All(plan, p => Assert.Equal(TimeSpan.Zero, p.Delay));
    }
}
