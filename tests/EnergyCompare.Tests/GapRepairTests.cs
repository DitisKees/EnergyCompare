using EnergyCompare.Data;
using EnergyCompare.Domain;
using Xunit;

namespace EnergyCompare.Tests;

public sealed class GapRepairTests
{
    private static Period Day => new(new DateOnly(2026, 11, 1), new DateOnly(2026, 11, 2));
    private static ConsumptionInterval Hour(long start, decimal take = 1m, decimal feed = .5m, decimal gas = .2m) =>
        new() { Start = start, Minutes = 60, ImportKwh = take, ExportKwh = feed, GasM3 = gas };
    private static List<ConsumptionInterval> Hours(Period period) =>
        Enumerable.Range(0, period.Hours).Select(i => Hour(period.Start + i * 3600L)).ToList();
    private static ConsumptionInterval Total(long start, int minutes, decimal take, decimal feed, decimal gas) =>
        new() { Start = start, Minutes = minutes, ImportKwh = take, ExportKwh = feed, GasM3 = gas };
    private static CalculationResult Calculate(Profile profile, bool useDynamic = false, IEnumerable<MarketPrice>? prices = null)
    {
        var c = new Contract { Name = "Test", ElectricityMode = useDynamic ? TariffMode.DynamicHour : TariffMode.Fixed,
            GasMode = TariffMode.Fixed, ElectricityBasis = RateBasis.ExcludingVatAndTax, GasBasis = RateBasis.ExcludingVatAndTax,
            ElectricityRate = .2m, GasRate = .5m, ExportRate = .06m };
        var tax = DefaultTaxes.All().Single(t => t.Year == 2027);
        return new Calculator().Calculate(c, profile, new PriceBook(prices ?? []), tax, tax, new GridFee { Year = 2027 }, 0, 0, true);
    }

    [Fact]
    public void InternalGapInterpolatesEachEnergyStreamIndependently()
    {
        var rows = Hours(Day);
        var target = Day.Start + 5 * 3600;
        rows[4] = Hour(target - 3600, 2m, 4m, .2m);
        rows[6] = Hour(target + 3600, 4m, 2m, .8m);
        rows.RemoveAll(r => r.Start == target);
        var profile = Profile.Create(Day, rows);
        var h = profile.Hours.Single(h => h.Start == target);
        Assert.True(h.IsEstimated);
        Assert.Equal(3m, h.ImportKwh); Assert.Equal(3m, h.ExportKwh); Assert.Equal(.5m, h.GasM3);
        Assert.Null(h.LowImportKwh); Assert.Null(h.Minutes);
        Assert.Equal(23, profile.Quality.MeasuredHours);
        Assert.Equal(1, profile.Quality.MissingHours);
        Assert.Equal(1, profile.Quality.InterpolatedHours);
        Assert.Equal(0, profile.Quality.DailyDerivedHours);
        Assert.Equal(0, profile.Quality.UnresolvedHours);
        Assert.Equal(24, profile.Quality.AvailableHours);
        Assert.DoesNotContain(rows, r => r.Start == target);
        var result = Calculate(profile);
        Assert.True(result.Valid);
        Assert.Contains(result.Warnings, w => w.Contains("uurmetingen geschat"));
    }

    [Fact]
    public void DailyResidualTakesPriorityAndPreservesThreeTotals()
    {
        var rows = Hours(Day);
        var target = Day.Start + 5 * 3600;
        rows.RemoveAll(r => r.Start == target);
        // Actual missing import 6 kWh, feed-in 0 kWh, gas 0.7 m3.
        rows.Add(Total(Day.Start, 1440, 29m, 11.5m, 5.3m));
        var profile = Profile.Create(Day, rows);
        var h = profile.Hours.Single(h => h.Start == target);
        Assert.Equal(6m, h.ImportKwh); Assert.Equal(0m, h.ExportKwh); Assert.Equal(.7m, h.GasM3);
        Assert.Equal(29m, profile.Quality.ImportKwh);
        Assert.Equal(11.5m, profile.Quality.ExportKwh);
        Assert.Equal(5.3m, profile.Quality.GasM3);
        Assert.Equal(1, profile.Quality.DailyDerivedHours);
        Assert.Equal(0, profile.Quality.MismatchedDays);
        Assert.True(Calculate(profile).Valid);
    }

    [Fact]
    public void MissingFirstRepeatedWinterTimeHourUsesUtcAndDayResidual()
    {
        var period = new Period(new DateOnly(2026, 10, 25), new DateOnly(2026, 10, 26));
        var rows = Hours(period);
        var target = period.Start + 2 * 3600;
        var other = target + 3600;
        Assert.Equal(2, DutchTime.Local(target).Hour);
        Assert.Equal(2, DutchTime.Local(other).Hour);
        Assert.Equal(TimeSpan.FromHours(2), DutchTime.Local(target).Offset);
        Assert.Equal(TimeSpan.FromHours(1), DutchTime.Local(other).Offset);
        rows.RemoveAll(r => r.Start == target);
        rows.Add(Total(period.Start, 1440, 25m, 12.5m, 5m));
        var profile = Profile.Create(period, rows);
        Assert.Equal(25, profile.Hours.Count);
        Assert.Equal(1, profile.Quality.InterpolatedHours);
        Assert.True(profile.Hours.Single(h => h.Start == target).IsEstimated);
        Assert.False(profile.Hours.Single(h => h.Start == other).IsEstimated);
        Assert.Equal(0, profile.Quality.MismatchedDays);
    }

    [Fact]
    public void FullMinuteRecordsRepairHourWithoutEstimation()
    {
        var rows = Hours(Day);
        var target = Day.Start + 4 * 3600;
        rows.RemoveAll(r => r.Start == target);
        for (int i = 0; i < 60; i++) rows.Add(new ConsumptionInterval
        {
            Start = target + i * 60L, Minutes = 1,
            ImportKwh = .02m, ExportKwh = .01m, GasM3 = .003m, LowImportKwh = .02m
        });
        var profile = Profile.Create(Day, rows);
        var h = profile.Hours.Single(h => h.Start == target);
        Assert.False(h.IsEstimated);
        Assert.Equal(1.2m, h.ImportKwh); Assert.Equal(.6m, h.ExportKwh); Assert.Equal(.18m, h.GasM3);
        Assert.Equal(60, h.Minutes!.Length); Assert.Equal(1.2m, h.LowImportKwh);
        Assert.Equal(1, profile.Quality.RecoveredMinuteHours);
        Assert.Equal(0, profile.Quality.InterpolatedHours);
        Assert.Equal(0, profile.Quality.UnresolvedHours);
    }

    [Fact]
    public void LargeOrUnboundedGapRemainsBlocking()
    {
        var period = new Period(Day.From, Day.From.AddDays(100));
        var rows = Hours(period);
        rows.RemoveAll(r => r.Start >= period.Start + 3 * 3600 && r.Start < period.Start + 7 * 3600);
        var profile = Profile.Create(period, rows);
        Assert.Equal(4, profile.Quality.UnresolvedHours);
        Assert.False(Calculate(profile).Valid);
        var boundaryRows = Hours(Day);
        boundaryRows.RemoveAt(0);
        var boundary = Profile.Create(Day, boundaryRows);
        Assert.Equal(1, boundary.Quality.UnresolvedHours);
        Assert.False(Calculate(boundary).Valid);
        boundaryRows.Add(Total(Day.Start, 1440, 24m, 12m, 4.8m));
        var recoveredBoundary = Profile.Create(Day, boundaryRows);
        Assert.Equal(1, recoveredBoundary.Quality.DailyDerivedHours);
        Assert.True(Calculate(recoveredBoundary).Valid);
    }

    [Fact]
    public void MultipleSmallGapsOverBudgetAreNotFilled()
    {
        var rows = Hours(Day);
        var missing = new[] { 4, 8, 12, 16 }.Select(i => Day.Start + i * 3600L).ToHashSet();
        rows.RemoveAll(r => missing.Contains(r.Start));
        var profile = Profile.Create(Day, rows);
        Assert.Equal(4, profile.Quality.UnresolvedHours);
        Assert.Equal(0, profile.Quality.InterpolatedHours);
    }

    [Fact]
    public void MinorDailyAndMonthlyDeviationsRemainWarnings()
    {
        var period = new Period(new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 1));
        var rows = Hours(period);
        rows.Add(Total(period.Start, 1440, 25m, 12m, 4.8m));
        rows.Add(Total(period.Start, 43200, 725m, 360m, 144m));
        var profile = Profile.Create(period, rows);
        Assert.Equal(1, profile.Quality.MismatchedDays);
        Assert.Equal(1, profile.Quality.MismatchedMonths);
        Assert.Equal(1m, profile.Quality.DailyDeviation.ImportKwh);
        Assert.Equal(5m, profile.Quality.MonthlyDeviation.ImportKwh);
        Assert.False(profile.Quality.SignificantMismatch);
        Assert.Equal(720m, profile.Quality.ImportKwh); // measured values unchanged
        var result = Calculate(profile);
        Assert.True(result.Valid);
        Assert.Contains(result.Warnings, w => w.Contains("Kleine afwijkingen"));
    }

    [Fact]
    public void OpposingLargeDayDeviationsCannotCancel()
    {
        var period = new Period(Day.From, Day.From.AddDays(2));
        var rows = Hours(period);
        rows.Add(Total(period.Start, 1440, 27m, 12m, 4.8m));
        rows.Add(Total(period.Start + 86400, 1440, 21m, 12m, 4.8m));
        var profile = Profile.Create(period, rows);
        Assert.Equal(6m, profile.Quality.DailyDeviation.ImportKwh);
        Assert.True(profile.Quality.SignificantMismatch);
        Assert.False(Calculate(profile).Valid);
    }

    [Fact]
    public void CalendarYearWithMissingDstHourAndSmallDeviationsRemainsComparable()
    {
        var period = new Period(new DateOnly(2026, 1, 1), new DateOnly(2027, 1, 1));
        var rows = Hours(period);
        var target = DutchTime.Midnight(new DateOnly(2026, 10, 25)) + 7200;
        rows.RemoveAll(r => r.Start == target);
        foreach (var day in period.Dates())
        {
            var start = DutchTime.Midnight(day);
            int count = (int)((DutchTime.Midnight(day.AddDays(1)) - start) / 3600);
            decimal deviation = day.Month == 11 && day.Day <= 9 ? .5m : 0m;
            rows.Add(Total(start, 1440, count + deviation, count * .5m, count * .2m));
        }
        foreach (int month in new[] { 3, 11 })
        {
            var date = new DateOnly(2026, month, 1);
            var start = DutchTime.Midnight(date);
            int count = (int)((DutchTime.Midnight(date.AddMonths(1)) - start) / 3600);
            rows.Add(Total(start, 43200, count + 5m, count * .5m, count * .2m));
        }
        var profile = Profile.Create(period, rows);
        Assert.Equal(8760, profile.Quality.ExpectedHours);
        Assert.Equal(8759, profile.Quality.MeasuredHours);
        Assert.Equal(8760, profile.Quality.AvailableHours);
        Assert.Equal(1, profile.Quality.DailyDerivedHours);
        Assert.Equal(9, profile.Quality.MismatchedDays);
        Assert.Equal(2, profile.Quality.MismatchedMonths);
        Assert.True(Calculate(profile).Valid);
    }

    [Fact]
    public void MarketPriceForInterpolatedHourIsStillRequired()
    {
        var rows = Hours(Day);
        var target = Day.Start + 5 * 3600;
        rows.RemoveAll(r => r.Start == target);
        var profile = Profile.Create(Day, rows);
        var prices = rows.Select(r => new MarketPrice { Kind = EnergyKind.Electricity, Start = r.Start, End = r.Start + 3600, Price = .2m }).ToList();
        Assert.Equal(1, profile.Quality.InterpolatedHours);
        var result = Calculate(profile, true, prices);
        Assert.False(result.Valid);
        Assert.Equal(1, result.MissingPriceHours);
    }
}
