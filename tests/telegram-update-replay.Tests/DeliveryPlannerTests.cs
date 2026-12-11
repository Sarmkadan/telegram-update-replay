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
}
