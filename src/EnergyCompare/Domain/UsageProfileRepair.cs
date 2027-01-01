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
    internal const int MaximumGapHours = 3;
    private static int MaximumEstimatedHours(Period p) => Math.Min(48, Math.Max(3, p.Hours / 200));

    private enum Source { None, Register, Day, Month, Interpolation }
    private sealed class Candidate(long start, UsageAmounts? interpolation)
    {
        public long Start { get; } = start;
        public UsageAmounts? Interpolation { get; } = interpolation;
        public decimal?[] Values { get; } = new decimal?[3];
        public Source[] Sources { get; } = new Source[3];
        public decimal? Low { get; set; }
        public void Set(int metric, decimal amount, Source source)
        {
            Values[metric] = amount;
            Sources[metric] = source;
        }
    }

    public static void FillSmallGaps(Period period, Dictionary<long, UsageHour> hours,
        IReadOnlyDictionary<long, ConsumptionInterval> hourly,
        IReadOnlyDictionary<long, ConsumptionInterval[]> completeMinutes,
        IReadOnlyDictionary<DateOnly, ConsumptionInterval> daily,
        IReadOnlyDictionary<string, ConsumptionInterval> monthly, DataQuality quality)
    {
        var missing = period.Hours - hours.Count;
        var candidates = new Dictionary<long, Candidate>();
        if (missing <= MaximumEstimatedHours(period))
        {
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
                    UsageAmounts? interpolated = before is not null && after is not null
                        ? UsageAmounts.From(before) + (UsageAmounts.From(after) - UsageAmounts.From(before)) * ((i + 1m) / (length + 1m))
                        : null;
                    long start = first + i * 3600L;
                    candidates.Add(start, new(start, interpolated));
                }
            }
        }

        // Scan original hourly gaps, including those wholly or partly restored
        // using minute rows. P1 register deltas belong to the later record.
        // The register span therefore covers missing intervals AND the next
        // existing interval, not the earlier anchor's interval.
        for (long t = period.Start; t < period.End;)
        {
            if (hourly.ContainsKey(t)) { t += 3600; continue; }
            var first = t;
            while (t < period.End && !hourly.ContainsKey(t)) t += 3600;
            if (t == period.End || !hourly.TryGetValue(first - 3600, out var left) ||
                !hourly.TryGetValue(t, out var right) || !hours.TryGetValue(t, out var following)) continue;
            var missingStarts = Enumerable.Range(0, (int)((t - first) / 3600)).Select(i => first + i * 3600L).ToArray();
            if (missingStarts.Any(start => !hours.ContainsKey(start) && !candidates.ContainsKey(start))) continue;
            var gaps = missingStarts.Where(candidates.ContainsKey).Select(start => candidates[start]).ToArray();
            var recovered = missingStarts.Where(hours.ContainsKey).Select(start => hours[start]).ToArray();
            RepairFromRegisters(left, right, gaps, recovered, following,
                completeMinutes.GetValueOrDefault(t), hours, quality);
        }

        // Independent totals constrain only quantities not already reconstructed
        // from higher-priority sources. Do not alter measured values to force a
        // daily or monthly match, or apply a residual to an incomplete scope.
        var byDay = hours.Values.GroupBy(h => DutchTime.Date(h.Start)).ToDictionary(g => g.Key, g => g.ToArray());
        foreach (var group in candidates.Values.GroupBy(c => DutchTime.Date(c.Start)))
        {
            var day = group.Key;
            var observed = byDay.GetValueOrDefault(day) ?? [];
            var gaps = group.OrderBy(c => c.Start).ToArray();
            long expected = (DutchTime.Midnight(day.AddDays(1)) - DutchTime.Midnight(day)) / 3600;
            if (observed.Length + gaps.Length == expected && daily.TryGetValue(day, out var reference))
                ApplyTotal(observed, gaps, UsageAmounts.From(reference), Source.Day);
        }
        var byMonth = hours.Values.GroupBy(h => DutchTime.Month(h.Start)).ToDictionary(g => g.Key, g => g.ToArray());
        foreach (var group in candidates.Values.GroupBy(c => DutchTime.Month(c.Start)))
        {
            var gaps = group.OrderBy(c => c.Start).ToArray();
            var date = DutchTime.Date(gaps[0].Start);
            var first = new DateOnly(date.Year, date.Month, 1);
            if (first < period.From || first.AddMonths(1) > period.ToExclusive) continue;
            var observed = byMonth.GetValueOrDefault(group.Key) ?? [];
            long expected = (DutchTime.Midnight(first.AddMonths(1)) - DutchTime.Midnight(first)) / 3600;
            if (observed.Length + gaps.Length == expected && monthly.TryGetValue(group.Key, out var reference))
                ApplyTotal(observed, gaps, UsageAmounts.From(reference), Source.Month);
        }

        foreach (var gap in candidates.Values)
        {
            for (int metric = 0; metric < 3; metric++)
                if (gap.Values[metric] is null && gap.Interpolation is UsageAmounts interpolated)
                    gap.Set(metric, interpolated.Get(metric), Source.Interpolation);
            if (gap.Values[0] is not decimal take || gap.Values[1] is not decimal feed || gap.Values[2] is not decimal gas)
                continue;
            hours.Add(gap.Start, new(gap.Start, take, feed, gas, gap.Low, null, true));
            quality.InterpolatedHours++;
            if (gap.Sources.Contains(Source.Register)) quality.RegisterDerivedHours++;
            if (gap.Sources.Contains(Source.Day)) quality.DailyDerivedHours++;
            if (gap.Sources.Contains(Source.Month)) quality.MonthlyDerivedHours++;
        }
    }

    // Subtract individual registers first: a reset of one tariff register must
    // not be masked by a positive change in the other.
    private static decimal? Difference(decimal? before, decimal? after) =>
        before is >= 0 && after is >= 0 && after >= before ? after - before : null;

    private static void RepairFromRegisters(ConsumptionInterval left, ConsumptionInterval right,
        Candidate[] gaps, UsageHour[] recovered, UsageHour following, ConsumptionInterval[]? minutes,
        Dictionary<long, UsageHour> hours, DataQuality quality)
    {
        var low = Difference(left.LowRegister, right.LowRegister);
        decimal?[] totals =
        [
            Difference(left.HighRegister, right.HighRegister) + low,
            Difference(left.ExportHighRegister, right.ExportHighRegister) + Difference(left.ExportLowRegister, right.ExportLowRegister),
            Difference(left.GasRegister, right.GasRegister)
        ];
        var recoveredAmounts = UsageAmounts.Sum(recovered.Select(UsageAmounts.From));
        var followingAmounts = UsageAmounts.From(following);
        var minuteAmounts = minutes is null ? (UsageAmounts?)null : UsageAmounts.Sum(minutes.Select(UsageAmounts.From));
        var next = new[] { following.ImportKwh, following.ExportKwh, following.GasM3 };
        var usedRegisters = new bool[3];
        for (int metric = 0; metric < 3; metric++)
        {
            if (totals[metric] is not decimal span) continue;
            // A zero-initialized placeholder register cannot be a valid
            // cumulative reading after a nonzero delta in the anchor hour.
            bool zeroAnchor = metric switch
            {
                0 => left.HighRegister == 0 && left.LowRegister == 0,
                1 => left.ExportHighRegister == 0 && left.ExportLowRegister == 0,
                _ => left.GasRegister == 0
            };
            if (zeroAnchor && UsageAmounts.From(left).Get(metric) > 0) continue;
            decimal known = recoveredAmounts.Get(metric);
            decimal reported = followingAmounts.Get(metric);
            decimal remaining = span - known;
            if (remaining < 0 && !Profile.Close(span, known)) continue;
            remaining = Math.Max(0, remaining);
            decimal maxPerHour = Math.Max(metric == 2 ? 5m : 25m, 2 * UsageAmounts.From(left).Get(metric));
            if (span > maxPerHour * (gaps.Length + recovered.Length + 1L)) continue;

            // When the following record includes the accumulated change since
            // the last available register reading, its delta can cover the
            // whole span. Never add that consumption a second time.
            bool catchUp = reported > 0 && (Profile.Close(reported, span) ||
                (reported > remaining && reported < span));
            decimal? precise = minuteAmounts?.Get(metric);
            if (precise is decimal exact && (Profile.Close(exact, reported) || catchUp))
            {
                // Complete minutes outrank aggregated/catch-up hour data.
                if (exact > remaining && !Profile.Close(exact, remaining)) continue;
                var rest = Math.Max(0, remaining - exact);
                if (gaps.Length == 0 && !Profile.Close(rest, 0)) continue;
                if (rest > maxPerHour * gaps.Length && gaps.Length > 0) continue;
                next[metric] = exact;
                AllocateGaps(gaps, metric, rest, Source.Register, maxPerHour);
            }
            else if (catchUp)
            {
                // It is impossible to know which hour supplied a catch-up
                // delta. Spread the measured remaining volume over the unknown
                // hours and the following record, not over minute-recovered hours.
                if (remaining > maxPerHour * (gaps.Length + 1L)) continue;
                // Do not use the possibly inflated catch-up delta as a
                // shape estimate. Equal allocation is conservative.
                var weights = new decimal[gaps.Length + 1];
                var shares = Allocate(remaining, weights, maxPerHour);
                for (int i = 0; i < gaps.Length; i++) gaps[i].Set(metric, shares[i], Source.Register);
                next[metric] = shares[^1];
            }
            else
            {
                // A normal subsequent delta is already measured: preserve it,
                // using only the register residual for unmeasured intervals.
                if (reported > remaining && !Profile.Close(reported, remaining)) continue;
                var residual = Math.Max(0, remaining - reported);
                if (gaps.Length == 0 && !Profile.Close(residual, 0)) continue;
                if (residual > maxPerHour * gaps.Length && gaps.Length > 0) continue;
                AllocateGaps(gaps, metric, residual, Source.Register, maxPerHour);
            }
            usedRegisters[metric] = true;
        }

        // Preserve the aggregate off-peak and peak register differences too,
        // provided known minute/retained hourly splits reconcile. Allocate any
        // remaining off-peak volume proportionally over unknown import volumes.
        decimal? nextLow = next[0] == following.ImportKwh ? following.LowImportKwh : null;
        if (minutes is not null && minuteAmounts is UsageAmounts ma && Profile.Close(ma.ImportKwh, next[0]) &&
            minutes.All(r => r.LowImportKwh.HasValue || r.ImportKwh == 0))
            nextLow = minutes.Sum(r => r.LowImportKwh ?? 0);
        if (usedRegisters[0] && low is decimal offPeak && recovered.All(h => h.LowImportKwh.HasValue || h.ImportKwh == 0))
        {
            decimal remainingLow = offPeak - recovered.Sum(h => h.LowImportKwh ?? 0) - (nextLow ?? 0);
            decimal[] unknownImport = gaps.Select(g => g.Values[0]!.Value).Concat(nextLow is null ? [next[0]] : Array.Empty<decimal>()).ToArray();
            var capacity = unknownImport.Sum();
            if ((remainingLow >= 0 || Profile.Close(remainingLow, 0)) &&
                (remainingLow <= capacity || Profile.Close(remainingLow, capacity)))
            {
                var shares = Allocate(Math.Clamp(remainingLow, 0, capacity), unknownImport, decimal.MaxValue);
                for (int i = 0; i < gaps.Length; i++) gaps[i].Low = Math.Min(shares[i], unknownImport[i]);
                if (nextLow is null) nextLow = Math.Min(shares[^1], next[0]);
            }
        }

        if (nextLow is decimal value) nextLow = Math.Clamp(value, 0, next[0]);
        bool changed = next[0] != following.ImportKwh || next[1] != following.ExportKwh || next[2] != following.GasM3;
        if (changed || nextLow != following.LowImportKwh)
        {
            // Complete minute distributions are used only when they reconcile
            // with the final electricity quantities. No minute records are made up.
            var finalMinutes = minuteAmounts is UsageAmounts m && Profile.Close(m.ImportKwh, next[0]) &&
                Profile.Close(m.ExportKwh, next[1]) ? minutes : null;
            if (following.Minutes is null && finalMinutes is not null) quality.HoursWithMinuteData++;
            if (following.Minutes is not null && finalMinutes is null) quality.HoursWithMinuteData--;
            hours[following.Start] = new(following.Start, next[0], next[1], next[2], nextLow, finalMinutes, changed);
            if (changed) quality.RegisterAdjustedHours++;
        }
    }

    private static void ApplyTotal(UsageHour[] observed, Candidate[] gaps, UsageAmounts total, Source source)
    {
        var known = UsageAmounts.Sum(observed.Select(UsageAmounts.From));
        for (int metric = 0; metric < 3; metric++)
        {
            var unresolved = gaps.Where(g => g.Values[metric] is null).ToArray();
            if (unresolved.Length == 0) continue;
            decimal recorded = known.Get(metric) + gaps.Sum(g => g.Values[metric] ?? 0);
            decimal residual = total.Get(metric) - recorded;
            if (residual < 0 && !Profile.Close(recorded, total.Get(metric))) continue;
            residual = Math.Max(0, residual);
            decimal observedMax = observed.Select(h => UsageAmounts.From(h).Get(metric)).DefaultIfEmpty().Max();
            decimal interpolatedMax = unresolved.Max(g => g.Interpolation?.Get(metric) ?? 0);
            decimal maxPerHour = Math.Max(metric == 2 ? 5m : 25m, 2 * Math.Max(observedMax, interpolatedMax));
            if (residual > maxPerHour * unresolved.Length) continue;
            AllocateGaps(unresolved, metric, residual, source, maxPerHour);
        }
    }

    private static void AllocateGaps(Candidate[] gaps, int metric, decimal total, Source source, decimal maximum)
    {
        var shares = Allocate(total, gaps.Select(g => g.Interpolation?.Get(metric) ?? 0).ToArray(), maximum);
        for (int i = 0; i < gaps.Length; i++) gaps[i].Set(metric, shares[i], source);
    }

    private static decimal[] Allocate(decimal total, decimal[] weights, decimal maximum)
    {
        if (weights.Length == 0) return [];
        decimal sum = weights.Sum();
        if (sum > 0 && weights.Any(w => total * (w / sum) > maximum)) sum = 0;
        var values = new decimal[weights.Length];
        decimal remaining = total;
        for (int i = 0; i < weights.Length; i++)
        {
            var amount = i == weights.Length - 1 ? remaining :
                sum > 0 ? total * (weights[i] / sum) : total / weights.Length;
            values[i] = Math.Clamp(amount, 0, remaining);
            remaining -= values[i];
        }
        return values;
    }
}
