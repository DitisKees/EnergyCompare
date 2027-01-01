namespace EnergyCompare.Domain;

/// <summary>Separate physical quantities: never net import against export.</summary>
public readonly record struct UsageAmounts(decimal ImportKwh, decimal ExportKwh, decimal GasM3)
{
    public static UsageAmounts From(UsageHour h) => new(h.ImportKwh, h.ExportKwh, h.GasM3);
    public static UsageAmounts From(ConsumptionInterval r) => new(r.ImportKwh, r.ExportKwh, r.GasM3);
    public static UsageAmounts Sum(IEnumerable<UsageAmounts> values)
    {
        var sum = default(UsageAmounts);
        foreach (var value in values) sum += value;
        return sum;
    }
    public static UsageAmounts operator +(UsageAmounts a, UsageAmounts b) =>
        new(a.ImportKwh + b.ImportKwh, a.ExportKwh + b.ExportKwh, a.GasM3 + b.GasM3);
    public static UsageAmounts operator -(UsageAmounts a, UsageAmounts b) =>
        new(a.ImportKwh - b.ImportKwh, a.ExportKwh - b.ExportKwh, a.GasM3 - b.GasM3);
    public static UsageAmounts operator *(UsageAmounts a, decimal factor) =>
        new(a.ImportKwh * factor, a.ExportKwh * factor, a.GasM3 * factor);
    public static UsageAmounts Abs(UsageAmounts a) =>
        new(Math.Abs(a.ImportKwh), Math.Abs(a.ExportKwh), Math.Abs(a.GasM3));
    internal decimal Get(int metric) => metric switch { 0 => ImportKwh, 1 => ExportKwh, _ => GasM3 };
}

internal static class UsageProfileRepair
{
    // At most three adjacent missing hours and a small period-wide budget.
    // Complete minute records are recovered separately, without this budget.
    internal const int MaximumGapHours = 3;
    private static int MaximumEstimatedHours(Period p) => Math.Min(48, Math.Max(3, p.Hours / 200));

    private sealed record Candidate(long Start, UsageAmounts? Interpolation);
    private sealed record Repair(long Start, UsageAmounts Amounts, bool UsesDailyTotal);

    public static void FillSmallGaps(Period period, Dictionary<long, UsageHour> hours,
        IReadOnlyDictionary<DateOnly, ConsumptionInterval> daily, DataQuality quality)
    {
        var missing = period.Hours - hours.Count;
        if (missing == 0 || missing > MaximumEstimatedHours(period)) return;
        var candidates = new List<Candidate>();
        for (long t = period.Start; t < period.End;)
        {
            if (hours.ContainsKey(t)) { t += 3600; continue; }
            var first = t;
            while (t < period.End && !hours.ContainsKey(t)) t += 3600;
            int length = (int)((t - first) / 3600);
            if (length > MaximumGapHours) continue;
            hours.TryGetValue(first - 3600, out var before);
            hours.TryGetValue(t, out var after);
            for (int i = 0; i < length; i++)
            {
                // Use both original/fully measured neighbours, never previously
                // interpolated values. At period edges an independent day total
                // is required; one-sided extrapolation alone is insufficient.
                UsageAmounts? interpolated = before is not null && after is not null
                    ? UsageAmounts.From(before) + (UsageAmounts.From(after) - UsageAmounts.From(before)) * ((i + 1m) / (length + 1m))
                    : null;
                candidates.Add(new(first + i * 3600L, interpolated));
            }
        }
        // Plan all repairs before inserting; nearby gaps never use earlier estimates.
        var observedByDay = hours.Values.GroupBy(h => DutchTime.Date(h.Start)).ToDictionary(g => g.Key, g => g.ToArray());
        var repairs = new List<Repair>();
        foreach (var group in candidates.GroupBy(c => DutchTime.Date(c.Start)))
        {
            var day = group.Key;
            var gaps = group.OrderBy(c => c.Start).ToArray();
            var observed = observedByDay.GetValueOrDefault(day) ?? [];
            var dayHours = (DutchTime.Midnight(day.AddDays(1)) - DutchTime.Midnight(day)) / 3600;
            var estimates = new decimal?[gaps.Length, 3];
            var usedDay = new bool[gaps.Length];
            for (int i = 0; i < gaps.Length; i++)
                for (int metric = 0; metric < 3; metric++)
                    estimates[i, metric] = gaps[i].Interpolation?.Get(metric);

            // Allocate an independently observed day residual only if ALL its
            // missing hours are eligible. No residual is allocated into a partial
            // subset of a larger unrepairable gap.
            if (observed.Length + gaps.Length == dayHours && daily.TryGetValue(day, out var reference))
            {
                var known = UsageAmounts.Sum(observed.Select(UsageAmounts.From));
                var total = UsageAmounts.From(reference);
                for (int metric = 0; metric < 3; metric++)
                {
                    var recorded = known.Get(metric);
                    var dayTotal = total.Get(metric);
                    var residual = dayTotal - recorded;
                    // Accept tiny rounding negatives, not materially negative
                    // residuals. Use an explicit physical plausibility guard so
                    // a bad day total cannot create a huge artificial EV/gas spike.
                    if (residual < 0 && !Profile.Close(recorded, dayTotal)) continue;
                    residual = Math.Max(0, residual);
                    var observedMax = observed.Length == 0 ? 0m : observed.Max(h => UsageAmounts.From(h).Get(metric));
                    var interpolatedMax = gaps.Max(g => g.Interpolation?.Get(metric) ?? 0m);
                    var maxPerHour = Math.Max(metric == 2 ? 5m : 25m, 2 * Math.Max(observedMax, interpolatedMax));
                    if (residual > maxPerHour * gaps.Length) continue;
                    var weights = gaps.Select(g => g.Interpolation?.Get(metric) ?? 0m).ToArray();
                    var weightSum = weights.Sum();
                    if (weightSum > 0 && weights.Any(w => residual * w / weightSum > maxPerHour))
                        weightSum = 0; // evenly distribute rather than invent a concentrated spike
                    // Use the time profile of neighbouring measurements to
                    // apportion the residual (equal split when no shape exists).
                    decimal remaining = residual;
                    for (int i = 0; i < gaps.Length; i++)
                    {
                        var amount = i == gaps.Length - 1 ? remaining :
                            weightSum > 0 ? residual * weights[i] / weightSum : residual / gaps.Length;
                        // At very high decimal precision, cap rounding at remaining
                        // so the last interval never becomes negative.
                        amount = Math.Clamp(amount, 0m, remaining);
                        estimates[i, metric] = amount;
                        remaining -= amount;
                        usedDay[i] = true;
                    }
                }
            }

            for (int i = 0; i < gaps.Length; i++)
            {
                if (estimates[i, 0] is not decimal take || estimates[i, 1] is not decimal feed || estimates[i, 2] is not decimal gas)
                    continue;
                repairs.Add(new(gaps[i].Start, new(take, feed, gas), usedDay[i]));
            }
        }
        foreach (var repair in repairs)
        {
            var a = repair.Amounts;
            // Do not fabricate a minute distribution or low/high registers.
            hours.Add(repair.Start, new(repair.Start, a.ImportKwh, a.ExportKwh, a.GasM3, null, null, true));
            quality.InterpolatedHours++;
            if (repair.UsesDailyTotal) quality.DailyDerivedHours++;
        }
    }
}
