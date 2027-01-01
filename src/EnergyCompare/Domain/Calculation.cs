namespace EnergyCompare.Domain;

public sealed record UsageMonth(string Month, decimal ImportKwh, decimal ExportKwh, decimal GasM3);
public sealed class DataQuality
{
    public int ExpectedHours { get; set; }
    public int MeasuredHours { get; set; }
    // Preserve the actual number of missing hourly records, even after repair.
    public int MissingHours => ExpectedHours - MeasuredHours;
    public int RecoveredMinuteHours { get; set; }
    public int InterpolatedHours { get; set; }
    public int RegisterDerivedHours { get; set; }
    public int RegisterAdjustedHours { get; set; }
    public int DailyDerivedHours { get; set; }
    public int MonthlyDerivedHours { get; set; }
    public int AvailableHours => MeasuredHours + RecoveredMinuteHours + InterpolatedHours;
    public int UnresolvedHours => ExpectedHours - AvailableHours;
    public int HoursWithMinuteData { get; set; }
    public int MissingDailyChecks { get; set; }
    public int MismatchedDays { get; set; }
    public int MismatchedMonths { get; set; }
    public UsageAmounts DailyDeviation { get; set; }
    public UsageAmounts MonthlyDeviation { get; set; }
    public bool SignificantMismatch { get; set; }
    public UsageAmounts EstimatedUsage { get; set; }
    public List<string> MissingHourExamples { get; } = [];
    public List<string> MismatchExamples { get; } = [];
    public decimal ImportKwh { get; set; }
    public decimal ExportKwh { get; set; }
    public decimal GasM3 { get; set; }
    public List<string> Issues { get; } = [];
    public List<UsageMonth> Months { get; set; } = [];
}

public sealed record UsageHour(long Start, decimal ImportKwh, decimal ExportKwh, decimal GasM3,
    decimal? LowImportKwh, ConsumptionInterval[]? Minutes, bool IsEstimated = false);

public sealed class Profile
{
    public required Period Period { get; init; }
    public required List<UsageHour> Hours { get; init; }
    public required DataQuality Quality { get; init; }

    public static Profile Create(Period period, IReadOnlyList<ConsumptionInterval> rows)
    {
        var quality = new DataQuality { ExpectedHours = period.Hours };
        var hoursByStart = rows.Where(r => r.Minutes == 60).ToDictionary(r => r.Start);
        var mins = rows.Where(r => r.Minutes == 1).GroupBy(r => r.Start / 3600 * 3600)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.Start).ToArray());
        var hours = new Dictionary<long, UsageHour>();
        var completeMinutes = new Dictionary<long, ConsumptionInterval[]>();
        var daily = rows.Where(r => r.Minutes == 1440).ToDictionary(r => DutchTime.Date(r.Start));
        var monthly = rows.Where(r => r.Minutes == 43200).ToDictionary(r => DutchTime.Month(r.Start));
        for (long t = period.Start; t < period.End; t += 3600)
        {
            var fullMinutes = mins.TryGetValue(t, out var m) && m.Length == 60 &&
                m.Select((r, i) => r.Start == t + i * 60L && r.ImportKwh >= 0 && r.ExportKwh >= 0 && r.GasM3 >= 0).All(x => x)
                ? m : null;
            if (fullMinutes is not null) completeMinutes.Add(t, fullMinutes);
            if (!hoursByStart.TryGetValue(t, out var h))
            {
                if (quality.MissingHourExamples.Count < 8) quality.MissingHourExamples.Add(DutchTime.Local(t).ToString("yyyy-MM-dd HH:mm zzz"));
                // Full minute coverage is measured data, not interpolation.
                if (fullMinutes is null) continue;
                var sums = UsageAmounts.Sum(fullMinutes.Select(UsageAmounts.From));
                decimal? low = fullMinutes.All(r => r.LowImportKwh.HasValue || r.ImportKwh == 0)
                    ? fullMinutes.Sum(r => r.LowImportKwh ?? 0) : null;
                hours[t] = new(t, sums.ImportKwh, sums.ExportKwh, sums.GasM3, low, fullMinutes);
                quality.RecoveredMinuteHours++;
                quality.HoursWithMinuteData++;
                continue;
            }
            quality.MeasuredHours++;
            ConsumptionInterval[]? precise = null;
            if (fullMinutes is not null &&
                Close(fullMinutes.Sum(x => x.ImportKwh), h.ImportKwh) &&
                Close(fullMinutes.Sum(x => x.ExportKwh), h.ExportKwh))
            {
                precise = fullMinutes;
                quality.HoursWithMinuteData++;
            }
            hours[t] = new(t, h.ImportKwh, h.ExportKwh, h.GasM3, h.LowImportKwh, precise);
        }

        // Estimates are only used in this calculation; never written to SQLite.
        UsageProfileRepair.FillSmallGaps(period, hours, hoursByStart, completeMinutes, daily, monthly, quality);

        var sorted = hours.Values.OrderBy(h => h.Start).ToList();
        var sum = UsageAmounts.Sum(sorted.Select(UsageAmounts.From));
        quality.ImportKwh = sum.ImportKwh;
        quality.ExportKwh = sum.ExportKwh;
        quality.GasM3 = sum.GasM3;
        quality.EstimatedUsage = UsageAmounts.Sum(sorted.Where(h => h.IsEstimated).Select(UsageAmounts.From));
        quality.Months = sorted.GroupBy(x => DutchTime.Month(x.Start))
            .Select(g => new UsageMonth(g.Key, g.Sum(x => x.ImportKwh), g.Sum(x => x.ExportKwh), g.Sum(x => x.GasM3))).ToList();

        var days = sorted.GroupBy(h => DutchTime.Date(h.Start)).ToDictionary(g => g.Key, g => g.ToArray());
        foreach (var date in period.Dates())
        {
            if (!daily.TryGetValue(date, out var total)) { quality.MissingDailyChecks++; continue; }
            if (!days.TryGetValue(date, out var d)) continue;
            if (d.Length != (DutchTime.Midnight(date.AddDays(1)) - DutchTime.Midnight(date)) / 3600) continue;
            var measured = UsageAmounts.Sum(d.Select(UsageAmounts.From));
            var reference = UsageAmounts.From(total);
            if (!Matches(measured, reference))
            {
                quality.MismatchedDays++;
                quality.DailyDeviation += UsageAmounts.Abs(measured - reference);
                if (quality.MismatchExamples.Count < 8) quality.MismatchExamples.Add($"dag {date:yyyy-MM-dd}");
            }
        }
        foreach (var group in sorted.GroupBy(h => DutchTime.Month(h.Start)))
        {
            var date = DutchTime.Date(group.First().Start);
            var first = new DateOnly(date.Year, date.Month, 1);
            if (first < period.From || first.AddMonths(1) > period.ToExclusive) continue;
            if (!monthly.TryGetValue(group.Key, out var total) ||
                group.Count() != (DutchTime.Midnight(first.AddMonths(1)) - DutchTime.Midnight(first)) / 3600) continue;
            var measured = UsageAmounts.Sum(group.Select(UsageAmounts.From));
            var reference = UsageAmounts.From(total);
            if (!Matches(measured, reference))
            {
                quality.MismatchedMonths++;
                quality.MonthlyDeviation += UsageAmounts.Abs(measured - reference);
                if (quality.MismatchExamples.Count < 8) quality.MismatchExamples.Add($"maand {group.Key}");
            }
        }
        // Check the *absolute* deviations separately for daily/monthly checks;
        // opposite differences must not cancel, nor should days and months be double counted.
        quality.SignificantMismatch = Significant(quality.DailyDeviation, sum) || Significant(quality.MonthlyDeviation, sum);
        if (quality.RecoveredMinuteHours > 0) quality.Issues.Add($"{quality.RecoveredMinuteHours} ontbrekende uurmetingen hersteld uit volledige minuutmetingen.");
        if (quality.InterpolatedHours > 0)
        {
            quality.Issues.Add($"{quality.InterpolatedHours} ontbrekende uurmetingen aangevuld, waarvan {quality.RegisterDerivedHours} met meterstanden, {quality.DailyDerivedHours} met dagtotalen en {quality.MonthlyDerivedHours} met maandtotalen (bronnen kunnen overlappen). De overige hoeveelheden zijn geïnterpoleerd.");
        }
        if (quality.RegisterAdjustedHours > 0)
            quality.Issues.Add($"{quality.RegisterAdjustedHours} uurrecords na een meetgat gecorrigeerd op basis van meterstanden om dubbeltelling of een onjuiste uurverdeling te voorkomen.");
        if (quality.InterpolatedHours > 0 || quality.RegisterAdjustedHours > 0)
            quality.Issues.Add($"Hoeveelheden in gereconstrueerde uren (tijdverdeling mogelijk geschat): {Describe(quality.EstimatedUsage)}. De oorspronkelijke meetdata zijn ongewijzigd.");
        if (quality.UnresolvedHours > 0) quality.Issues.Add($"{quality.UnresolvedHours} uurmetingen ontbreken nog; grotere of onvoldoende onderbouwde gaten blokkeren de berekening.");
        if (quality.MissingDailyChecks > 0) quality.Issues.Add($"Voor {quality.MissingDailyChecks} dagen is geen onafhankelijk dagtotaal beschikbaar.");
        if (quality.MismatchedDays > 0) quality.Issues.Add($"{quality.MismatchedDays} dagtotalen wijken af (som absolute verschillen: {Describe(quality.DailyDeviation)}).");
        if (quality.MismatchedMonths > 0) quality.Issues.Add($"{quality.MismatchedMonths} maandtotalen wijken af (som absolute verschillen: {Describe(quality.MonthlyDeviation)}).");
        if (quality.MismatchedDays > 0 || quality.MismatchedMonths > 0)
            quality.Issues.Add(quality.SignificantMismatch
                ? "De afwijkingen overschrijden de tolerantie: 1% van het periodetotaal per energiestroom (minimaal 0,1 kWh of m³). Controleer de import."
                : "De afwijkingen blijven binnen de tolerantie (1% van het periodetotaal per energiestroom, minimaal 0,1 kWh of m³). De vergelijking blijft beschikbaar; dag- en maandafwijkingen leiden niet tot herschaling.");
        if (quality.MissingHourExamples.Count > 0) quality.Issues.Add("Voorbeelden oorspronkelijk ontbrekende uren: " + string.Join(", ", quality.MissingHourExamples));
        if (quality.MismatchExamples.Count > 0) quality.Issues.Add("Voorbeelden afwijkende totalen: " + string.Join(", ", quality.MismatchExamples));
        return new Profile { Period = period, Hours = sorted, Quality = quality };
    }

    private static string Describe(UsageAmounts a) =>
        FormattableString.Invariant($"{a.ImportKwh:0.###} kWh afname, {a.ExportKwh:0.###} kWh teruglevering, {a.GasM3:0.###} m³ gas");

    private static bool Matches(UsageAmounts a, UsageAmounts b) =>
        Close(a.ImportKwh, b.ImportKwh) && Close(a.ExportKwh, b.ExportKwh) && Close(a.GasM3, b.GasM3);

    private static bool Significant(UsageAmounts difference, UsageAmounts usage) =>
        difference.ImportKwh > Math.Max(.1m, usage.ImportKwh * .01m) ||
        difference.ExportKwh > Math.Max(.1m, usage.ExportKwh * .01m) ||
        difference.GasM3 > Math.Max(.1m, usage.GasM3 * .01m);

    // Per register: max 0.02 units or 0.2%. P1 deltas sometimes have rounding error.
    internal static bool Close(decimal a, decimal b) => Math.Abs(a - b) <= Math.Max(.02m, Math.Abs(b) * .002m);
}

public sealed class PriceBook(IEnumerable<MarketPrice> values)
{
    private readonly Dictionary<(EnergyKind Kind, long Start, long End), MarketPrice> prices =
        values.ToDictionary(p => (p.Kind, p.Start, p.End));
    public decimal? Quarter(long start) => Value(EnergyKind.Electricity, start, start + 900);
    public decimal? Hourly(long start)
    {
        var hour = Value(EnergyKind.Electricity, start, start + 3600);
        if (hour.HasValue) return hour;
        var quarters = Enumerable.Range(0, 4).Select(i => Quarter(start + i * 900L)).ToArray();
        return quarters.All(p => p.HasValue) ? quarters.Average(p => p!.Value) : null;
    }
    public decimal? Gas(long start)
    {
        var gasDay = DutchTime.GasDay(start);
        return Value(EnergyKind.Gas, gasDay, DutchTime.At(DutchTime.Date(gasDay).AddDays(1), 6));
    }
    private decimal? Value(EnergyKind kind, long start, long end) =>
        prices.TryGetValue((kind, start, end), out var p) ? p.Price : null;
}

public sealed class CostBreakdown
{
    public decimal Electricity { get; set; }
    public decimal Gas { get; set; }
    public decimal ElectricityTax { get; set; }
    public decimal GasTax { get; set; }
    public decimal ExportCompensation { get; set; }
    public decimal ExportCost { get; set; }
    public decimal FixedElectricity { get; set; }
    public decimal FixedGas { get; set; }
    public decimal GridElectricity { get; set; }
    public decimal GridGas { get; set; }
    public decimal TaxReduction { get; set; }
    public decimal Bonus { get; set; }
    public decimal Total => Electricity + Gas + ElectricityTax + GasTax - ExportCompensation +
        ExportCost + FixedElectricity + FixedGas + GridElectricity + GridGas - TaxReduction - Bonus;
    public void Add(CostBreakdown other)
    {
        Electricity += other.Electricity; Gas += other.Gas; ElectricityTax += other.ElectricityTax;
        GasTax += other.GasTax; ExportCompensation += other.ExportCompensation; ExportCost += other.ExportCost;
        FixedElectricity += other.FixedElectricity; FixedGas += other.FixedGas; GridElectricity += other.GridElectricity;
        GridGas += other.GridGas; TaxReduction += other.TaxReduction; Bonus += other.Bonus;
    }
}

public sealed record MonthCost(string Month, CostBreakdown Cost);
public sealed class CalculationResult
{
    public int Id { get; init; }
    public required string Name { get; init; }
    public bool IsReference { get; init; }
    public bool Valid => Errors.Count == 0;
    public List<string> Errors { get; } = [];
    public List<string> Warnings { get; } = [];
    public int EstimatedQuarterHours { get; set; }
    public int EstimatedTariffHours { get; set; }
    public int MissingPriceHours { get; set; }
    public CostBreakdown? Cost { get; set; }
    public List<MonthCost> Months { get; set; } = [];
}

public sealed class Calculator
{
    // All values returned are inclusive of VAT. Compensation and recurring costs
    // are entered as actual gross cashflows (no double VAT or energy tax).
    public CalculationResult Calculate(Contract c, Profile profile, PriceBook prices,
        TaxRate tax, TaxRate? quoteTax, GridFee? grid, decimal electricityScenario, decimal gasScenario,
        bool includeBonus)
    {
        var result = new CalculationResult { Id = c.Id, Name = c.Name, IsReference = c.IsReference };
        var q = profile.Quality;
        if (q.UnresolvedHours > 0) result.Errors.Add($"{q.UnresolvedHours} ontbrekende uurmetingen konden niet betrouwbaar worden aangevuld.");
        if (q.SignificantMismatch)
            result.Errors.Add("Uurdata wijken te veel af van dag-/maandtotalen. Controleer de import.");
        else if (q.MismatchedDays > 0 || q.MismatchedMonths > 0)
            result.Warnings.Add("Kleine afwijkingen tussen uurdata en dag-/maandtotalen; geen herschaling op basis van deze afwijkingen.");
        if (q.InterpolatedHours > 0)
            result.Warnings.Add($"{q.InterpolatedHours} uurmetingen geschat of gereconstrueerd uit meterstanden, dag-/maandtotalen of aangrenzende uren. Zie gegevenskwaliteit.");
        if (q.RegisterAdjustedHours > 0)
            result.Warnings.Add($"{q.RegisterAdjustedHours} uurrecords na een meetgat gecorrigeerd; de verdeling over uren kan geschat zijn.");
        if (q.MissingDailyChecks > 0) result.Warnings.Add("Niet alle dagtotalen konden worden gecontroleerd.");
        if (grid is null) result.Errors.Add("Vul eerst de centrale netbeheerkosten voor dit belastingjaar in.");
        if (quoteTax is null && ((c.ElectricityMode == TariffMode.Fixed && c.ElectricityBasis != RateBasis.ExcludingVatAndTax) ||
            (c.GasMode == TariffMode.Fixed && c.GasBasis != RateBasis.ExcludingVatAndTax)))
            result.Errors.Add("Belastingjaar van opgegeven tarieven ontbreekt.");
        if (result.Errors.Count > 0) return result;
        var vat = 1m + tax.Vat;
        var commercialNetting = tax.NetMetering && c.ElectricityMode == TariffMode.Fixed && c.FixedCommercialNetting;
        var netted = tax.NetMetering ? Math.Min(q.ImportKwh, q.ExportKwh) : 0m;
        var low = 0m;
        var high = 0m;
        var monthCosts = profile.Period.Dates().Select(d => d.ToString("yyyy-MM")).Distinct()
            .ToDictionary(m => m, _ => new CostBreakdown());
        var monthUsage = q.Months.ToDictionary(x => x.Month);
        var electricityFixed = NetRate(c.ElectricityRate, c.ElectricityBasis, quoteTax, EnergyKind.Electricity);
        var electricityLow = c.DualRate ? NetRate(c.LowElectricityRate, c.ElectricityBasis, quoteTax, EnergyKind.Electricity) : electricityFixed;
        var gasFixed = NetRate(c.GasRate, c.GasBasis, quoteTax, EnergyKind.Gas);
        foreach (var hour in profile.Hours)
        {
            var cost = monthCosts[DutchTime.Month(hour.Start)];
            var missing = false;
            decimal marketFactor = 1m + electricityScenario / 100m;
            // Under commercial annual fixed netting, only excess exports get
            // compensation; fixed delivery credit is allocated below.
            decimal exportQuantity = commercialNetting && q.ExportKwh > 0
                ? hour.ExportKwh * (q.ExportKwh - netted) / q.ExportKwh : hour.ExportKwh;
            if (c.ElectricityMode == TariffMode.Fixed)
            {
                var offPeak = c.DualRate ? hour.LowImportKwh : null;
                if (c.DualRate && !offPeak.HasValue && hour.ImportKwh != 0)
                {
                    offPeak = OffPeak(hour.Start) ? hour.ImportKwh : 0m;
                    result.EstimatedTariffHours++;
                }
                var l = offPeak ?? 0m;
                low += l; high += hour.ImportKwh - l;
                cost.Electricity += (l * electricityLow + (hour.ImportKwh - l) * electricityFixed) * vat;
                if (c.ExportMode == ExportMode.MarketMinusFee && exportQuantity != 0)
                {
                    var p = prices.Hourly(hour.Start);
                    if (p is null) missing = true;
                    else cost.ExportCompensation += exportQuantity * (p.Value * marketFactor - c.ExportMarkup) * c.ExportMultiplier;
                }
            }
            else if (c.ElectricityMode == TariffMode.DynamicHour)
            {
                if (hour.ImportKwh != 0 || (c.ExportMode == ExportMode.MarketMinusFee && exportQuantity != 0))
                {
                    var p = prices.Hourly(hour.Start);
                    if (p is null) missing = true;
                    else
                    {
                        cost.Electricity += hour.ImportKwh * (p.Value * marketFactor + c.ElectricityMarkup) * vat;
                        if (c.ExportMode == ExportMode.MarketMinusFee)
                            cost.ExportCompensation += exportQuantity * (p.Value * marketFactor - c.ExportMarkup) * c.ExportMultiplier;
                    }
                }
            }
            else if (c.ElectricityMode == TariffMode.DynamicQuarter)
            {
                var precise = hour.Minutes;
                var importMinuteSum = precise?.Sum(m => m.ImportKwh) ?? 0m;
                var exportMinuteSum = precise?.Sum(m => m.ExportKwh) ?? 0m;
                if ((hour.ImportKwh != 0 && importMinuteSum == 0) || (hour.ExportKwh != 0 && exportMinuteSum == 0))
                    result.EstimatedQuarterHours++;
                for (int i = 0; i < 4; i++)
                {
                    var imported = precise is not null && importMinuteSum > 0
                        ? hour.ImportKwh * precise.Skip(i * 15).Take(15).Sum(m => m.ImportKwh) / importMinuteSum : hour.ImportKwh / 4m;
                    var exported = precise is not null && exportMinuteSum > 0
                        ? exportQuantity * precise.Skip(i * 15).Take(15).Sum(m => m.ExportKwh) / exportMinuteSum : exportQuantity / 4m;
                    if (imported == 0 && (c.ExportMode != ExportMode.MarketMinusFee || exported == 0)) continue;
                    var p = prices.Quarter(hour.Start + 900L * i);
                    // Before the EU quarter-hour day-ahead market began, the actual
                    // historical market had hourly settlement. Use that single price.
                    if (p is null && DutchTime.Date(hour.Start) < new DateOnly(2025, 10, 1))
                        p = prices.Hourly(hour.Start);
                    if (p is null) { missing = true; continue; }
                    cost.Electricity += imported * (p.Value * marketFactor + c.ElectricityMarkup) * vat;
                    if (c.ExportMode == ExportMode.MarketMinusFee)
                        cost.ExportCompensation += exported * (p.Value * marketFactor - c.ExportMarkup) * c.ExportMultiplier;
                }
            }
            if (c.ExportMode == ExportMode.Fixed) cost.ExportCompensation += exportQuantity * c.ExportRate;
            if (c.GasMode == TariffMode.Fixed) cost.Gas += hour.GasM3 * gasFixed * vat;
            else if (hour.GasM3 != 0)
            {
                var p = prices.Gas(hour.Start);
                if (p is null) missing = true;
                else cost.Gas += hour.GasM3 * (p.Value * (1m + gasScenario / 100m) + c.GasMarkup) * vat;
            }
            if (missing) result.MissingPriceHours++;
            cost.ExportCost += hour.ExportKwh * c.ExportCostPerKwh;
        }
        if (result.MissingPriceHours > 0)
        {
            result.Errors.Add($"Voor {result.MissingPriceHours} uur met verbruik of teruglevering ontbreken benodigde marktprijzen.");
            return result;
        }
        if (result.EstimatedQuarterHours > 0)
            result.Warnings.Add($"{result.EstimatedQuarterHours} actieve uren: kwartierverbruik geschat uit uurtotalen.");
        if (result.EstimatedTariffHours > 0)
            result.Warnings.Add($"{result.EstimatedTariffHours} uur: dal-/normaalverbruik uit tijdschema geschat (23–07 uur en weekend; contract/verbruiksregister kan afwijken).");
        if (tax.NetMetering && !commercialNetting)
            result.Warnings.Add("Saldering: energiebelasting jaarlijks verrekend; commerciële terugleververgoeding op contracttarief. Controleer je contractvoorwaarden.");
        if (c.ElectricityMode == TariffMode.DynamicQuarter && profile.Period.From < new DateOnly(2025, 10, 1))
            result.Warnings.Add("Voor 1 oktober 2025 is de historische uurmarktprijs gebruikt waar kwartierprijzen ontbreken.");
        if (c.GasMode != TariffMode.Fixed)
            result.Warnings.Add("Gasprijzen op gasdag 06:00–06:00 gekoppeld aan gemeten gasverbruik per uur; eventuele metervertraging blijft aanwezig.");

        var factor = profile.Period.AnnualFactor;
        var annualExport = factor > 0 ? q.ExportKwh / factor : 0m;
        var tierFee = c.FeedInTiers.Where(x => annualExport >= x.FromKwh)
            .OrderBy(x => x.FromKwh).LastOrDefault()?.AnnualFee ?? 0m;
        decimal nettingCredit = 0m;
        if (commercialNetting && netted > 0)
        {
            var lowNetted = c.NettingAllocation switch
            {
                NettingAllocation.LowFirst => Math.Min(netted, low),
                NettingAllocation.HighFirst => Math.Max(0, netted - high),
                _ => netted * low / q.ImportKwh
            };
            nettingCredit = (lowNetted * electricityLow + (netted - lowNetted) * electricityFixed) * vat;
        }
        var eTax = ElectricityTax(Math.Max(0, q.ImportKwh - netted), tax, factor) * vat;
        var gTax = GasTax(q.GasM3, tax, factor) * vat;
        var total = new CostBreakdown();
        var daysPerMonth = profile.Period.Dates().GroupBy(d => d.ToString("yyyy-MM"))
            .ToDictionary(g => g.Key, g => (decimal)g.Count() / (DateTime.IsLeapYear(g.First().Year) ? 366 : 365));
        foreach (var (month, cost) in monthCosts)
        {
            var y = daysPerMonth[month];
            var usage = monthUsage.GetValueOrDefault(month);
            cost.FixedElectricity = c.ElectricityMonthlyFee * 12 * y;
            cost.FixedGas = c.GasMonthlyFee * 12 * y;
            cost.GridElectricity = grid!.ElectricityAnnual * y;
            cost.GridGas = grid.GasAnnual * y;
            cost.TaxReduction = tax.Reduction * vat * y;
            cost.ExportCost += (c.ExportAnnualFee + tierFee) * y;
            // Annual tax and netting are allocated for charts by historical usage,
            // not represented as monthly supplier settlement.
            var eShare = q.ImportKwh > 0 ? (usage?.ImportKwh ?? 0) / q.ImportKwh : 0m;
            var gShare = q.GasM3 > 0 ? (usage?.GasM3 ?? 0) / q.GasM3 : 0m;
            cost.ElectricityTax = eTax * eShare;
            cost.GasTax = gTax * gShare;
            cost.Electricity -= nettingCredit * eShare;
            if (includeBonus && month == monthCosts.Keys.First()) cost.Bonus = c.ElectricityBonus + c.GasBonus;
            total.Add(cost);
        }
        result.Cost = total;
        result.Months = monthCosts.Select(m => new MonthCost(m.Key, m.Value)).ToList();
        return result;
    }

    public static decimal NetRate(decimal rate, RateBasis basis, TaxRate? quote, EnergyKind kind)
    {
        if (basis == RateBasis.ExcludingVatAndTax || quote is null) return rate;
        return rate / (1 + quote.Vat) - (basis == RateBasis.AllIn ?
            (kind == EnergyKind.Electricity ? quote.ElectricityFirst : quote.GasFirst) : 0m);
    }
    public static decimal ElectricityTax(decimal kwh, TaxRate t, decimal factor = 1m) =>
        Banded(kwh, factor, (10000, t.ElectricityFirst), (50000, t.ElectricitySecond),
            (10000000, t.ElectricityThird), (decimal.MaxValue, t.ElectricityFourth));
    public static decimal GasTax(decimal m3, TaxRate t, decimal factor = 1m) =>
        Banded(m3, factor, (170000, t.GasFirst), (1000000, t.GasSecond),
            (10000000, t.GasThird), (decimal.MaxValue, t.GasFourth));
    private static decimal Banded(decimal amount, decimal factor, params (decimal Limit, decimal Rate)[] bands)
    {
        decimal total = 0m, previous = 0m;
        foreach (var band in bands)
        {
            var upper = band.Limit == decimal.MaxValue ? amount : band.Limit * factor;
            var taxable = Math.Max(0, Math.Min(amount, upper) - previous);
            total += taxable * band.Rate;
            if (amount <= upper) break;
            previous = upper;
        }
        return total;
    }
    public static bool OffPeak(long start)
    {
        var local = DutchTime.Local(start);
        return local.Hour < 7 || local.Hour >= 23 || local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;
    }
}
