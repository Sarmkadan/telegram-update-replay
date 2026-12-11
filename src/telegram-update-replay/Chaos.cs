namespace TelegramUpdateReplay;

/// <summary>
/// Failure injection applied during replay. All randomness is driven by <see cref="Seed"/>, so a failing
/// chaos run can be reproduced exactly.
/// </summary>
public sealed class ChaosOptions
{
    /// <summary>Gets or sets the random seed.</summary>
    public int Seed { get; set; } = 1;

    /// <summary>Gets or sets the probability (0..1) that an update is delivered twice.</summary>
    public double DuplicateRate { get; set; }

    /// <summary>Gets or sets the probability (0..1) that an update swaps places with the next one.</summary>
    public double ReorderRate { get; set; }

    /// <summary>Gets or sets N so the fake API rejects every N-th call with 429; 0 disables.</summary>
    public int RateLimitEveryN { get; set; }

    /// <summary>Gets or sets the <c>retry_after</c> sent with injected 429 responses.</summary>
    public int RetryAfterSeconds { get; set; } = 1;

    /// <summary>Gets whether any chaos is enabled.</summary>
    public bool Enabled => DuplicateRate > 0 || ReorderRate > 0 || RateLimitEveryN > 0;

    /// <summary>Throws if a rate is outside 0..1 or a count is negative.</summary>
    public void Validate()
    {
        if (!(DuplicateRate >= 0 && DuplicateRate <= 1))
        {
            throw new ArgumentOutOfRangeException(nameof(DuplicateRate), DuplicateRate, "Must be between 0 and 1.");
        }

        if (!(ReorderRate >= 0 && ReorderRate <= 1))
        {
            throw new ArgumentOutOfRangeException(nameof(ReorderRate), ReorderRate, "Must be between 0 and 1.");
        }

        if (RateLimitEveryN < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(RateLimitEveryN), RateLimitEveryN, "Must not be negative.");
        }

        if (RetryAfterSeconds < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(RetryAfterSeconds), RetryAfterSeconds, "Must not be negative.");
        }
    }
}

/// <summary>
/// One planned delivery of an update during replay.
/// </summary>
/// <param name="Entry">The update entry.</param>
/// <param name="OriginalIndex">Position of the update in the corpus.</param>
/// <param name="Delay">Wait before this delivery.</param>
/// <param name="IsDuplicate">True for an injected repeat delivery.</param>
public sealed record PlannedDelivery(CorpusEntry Entry, int OriginalIndex, TimeSpan Delay, bool IsDuplicate);

/// <summary>
/// Turns the updates of a corpus into an ordered delivery plan with timing and chaos applied.
/// </summary>
public static class DeliveryPlanner
{
    /// <summary>Builds the plan.</summary>
    /// <param name="updates">Update entries in corpus order.</param>
    /// <param name="speed">Replay speed: 1 keeps real gaps, 10 is ten times faster, 0 delivers without waiting.</param>
    /// <param name="maxGap">Upper bound for any single wait.</param>
    /// <param name="chaos">Optional chaos.</param>
    public static List<PlannedDelivery> Plan(IReadOnlyList<CorpusEntry> updates, double speed, TimeSpan maxGap, ChaosOptions? chaos = null)
    {
        ArgumentNullException.ThrowIfNull(updates);
        if (!double.IsFinite(speed))
        {
            throw new ArgumentOutOfRangeException(nameof(speed), speed, "Must be finite.");
        }

        ArgumentOutOfRangeException.ThrowIfNegative(speed);
        if (maxGap < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(maxGap), maxGap, "Must not be negative.");
        }

        chaos ??= new ChaosOptions();
        chaos.Validate();
        var random = new Random(chaos.Seed);

        var order = Enumerable.Range(0, updates.Count).ToList();
        for (var i = 0; i + 1 < order.Count; i++)
        {
            if (chaos.ReorderRate > 0 && random.NextDouble() < chaos.ReorderRate)
            {
                (order[i], order[i + 1]) = (order[i + 1], order[i]);
                i++;
            }
        }

        var sequence = new List<(int Index, bool Duplicate)>();
        foreach (var index in order)
        {
            sequence.Add((index, false));
            if (chaos.DuplicateRate > 0 && random.NextDouble() < chaos.DuplicateRate)
            {
                sequence.Add((index, true));
            }
        }

        var plan = new List<PlannedDelivery>(sequence.Count);
        DateTimeOffset? previous = null;
        foreach (var (index, duplicate) in sequence)
        {
            var entry = updates[index];
            var delay = TimeSpan.Zero;
            if (speed > 0 && previous is { } prev && !duplicate)
            {
                var seconds = Math.Clamp((entry.Timestamp - prev).TotalSeconds / speed, 0, maxGap.TotalSeconds);
                delay = TimeSpan.FromSeconds(seconds);
            }

            if (!duplicate)
            {
                previous = entry.Timestamp;
            }

            plan.Add(new PlannedDelivery(entry, index, delay, duplicate));
        }

        return plan;
    }

    /// <summary>
    /// Returns update entries with missing <c>update_id</c> values filled in sequentially after the largest id seen.
    /// </summary>
    public static List<CorpusEntry> AssignUpdateIds(IEnumerable<CorpusEntry> updates)
    {
        ArgumentNullException.ThrowIfNull(updates);
        var list = updates.ToList();
        var next = list.Select(u => u.UpdateId ?? 0).DefaultIfEmpty(0).Max() + 1;
        for (var i = 0; i < list.Count; i++)
        {
            if (list[i].UpdateId is null)
            {
                var body = (System.Text.Json.Nodes.JsonObject)list[i].Body.DeepClone();
                body["update_id"] = next++;
                list[i] = list[i].With(body, list[i].Response);
            }
        }

        return list;
    }
}
