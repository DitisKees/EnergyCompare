namespace EnergyCompare.Domain;

public enum EnergyKind { Electricity, Gas }
public enum TariffMode { Fixed, DynamicHour, DynamicQuarter, DynamicDay }
public enum RateBasis { ExcludingVatAndTax, IncludingVat, AllIn }
public enum ExportMode { Fixed, MarketMinusFee, None }
public enum NettingAllocation { Proportional, HighFirst, LowFirst }

public sealed class ConsumptionInterval
{
    public long Start { get; set; }
    // 1 = minute, 60 = hour, 1440 = calendar day, 43200 = calendar month.
    // The last two are independent validation totals, not uniform-duration intervals.
    public int Minutes { get; set; }
    public decimal ImportKwh { get; set; }
    public decimal ExportKwh { get; set; }
    public decimal GasM3 { get; set; }
    public decimal? LowImportKwh { get; set; }
    public decimal? HighRegister { get; set; }
    public decimal? LowRegister { get; set; }
    public decimal? ExportHighRegister { get; set; }
    public decimal? ExportLowRegister { get; set; }
    public decimal? GasRegister { get; set; }
    public string Source { get; set; } = "P1-monitor";
}

public sealed class MarketPrice
{
    public EnergyKind Kind { get; set; }
    public long Start { get; set; }
    public long End { get; set; }
    // EUR/kWh or EUR/m³, excluding VAT, tax and supplier fees.
    public decimal Price { get; set; }
    public string Source { get; set; } = "EnergyZero";
}

public sealed class Contract
{
    public int Id { get; set; }
    public string Name { get; set; } = "";
    public string ElectricitySupplier { get; set; } = "";
    public string GasSupplier { get; set; } = "";
    public bool IsReference { get; set; }
    public string Term { get; set; } = "";
    public string Notes { get; set; } = "";
    public TariffMode ElectricityMode { get; set; }
    public TariffMode GasMode { get; set; }
    public bool DualRate { get; set; }
    public decimal ElectricityRate { get; set; }
    public decimal LowElectricityRate { get; set; }
    public decimal GasRate { get; set; }
    public RateBasis ElectricityBasis { get; set; } = RateBasis.AllIn;
    public RateBasis GasBasis { get; set; } = RateBasis.AllIn;
    // The year of the tax included in quoted all-in fixed rates.
    public int QuoteTaxYear { get; set; } = 2027;
    // Dynamic add-ons are always entered ex VAT/ex tax.
    public decimal ElectricityMarkup { get; set; }
    public decimal GasMarkup { get; set; }
    public ExportMode ExportMode { get; set; } = ExportMode.Fixed;
    // Actual compensation in EUR/kWh; fixed rate is the final received amount.
    public decimal ExportRate { get; set; }
    public decimal ExportMarkup { get; set; }
    // Explicit multiplier for market-based feed-in: usually 1.0; if contract pays
    // VAT inclusive use 1.21; fixed compensation is unaffected.
    public decimal ExportMultiplier { get; set; } = 1m;
    // All recurring charges below are gross (final invoice amounts).
    public decimal ElectricityMonthlyFee { get; set; }
    public decimal GasMonthlyFee { get; set; }
    public decimal ExportCostPerKwh { get; set; }
    public decimal ExportAnnualFee { get; set; }
    public List<FeedInTier> FeedInTiers { get; set; } = [];
    public decimal ElectricityBonus { get; set; }
    public decimal GasBonus { get; set; }
    public NettingAllocation NettingAllocation { get; set; }
    // Optional contract-specific annual commercial netting before 2027.
    // Fixed contracts may net supplier delivery charges; dynamic contracts use
    // interval-priced compensation and annual tax netting.
    public bool FixedCommercialNetting { get; set; } = true;
}

public sealed class FeedInTier
{
    public int Id { get; set; }
    public int ContractId { get; set; }
    public decimal FromKwh { get; set; }
    public decimal AnnualFee { get; set; }
}

public sealed class TaxRate
{
    public int Year { get; set; }
    public decimal Vat { get; set; } = 0.21m;
    public decimal ElectricityFirst { get; set; }
    public decimal ElectricitySecond { get; set; }
    public decimal ElectricityThird { get; set; }
    public decimal ElectricityFourth { get; set; }
    public decimal GasFirst { get; set; }
    public decimal GasSecond { get; set; }
    public decimal GasThird { get; set; }
    public decimal GasFourth { get; set; }
    public decimal Reduction { get; set; }
    public bool NetMetering { get; set; }
    public string Source { get; set; } = "";
}

public sealed class GridFee
{
    public int Year { get; set; }
    public decimal ElectricityAnnual { get; set; }
    public decimal GasAnnual { get; set; }
}

public sealed class AppSettings
{
    public int Id { get; set; } = 1;
    public string P1BaseUrl { get; set; } = "";
    public bool TimestampIsEnd { get; set; }
    public bool AutomaticSync { get; set; }
    public string MarketSource { get; set; } = "EnergyZero";
    // Only needed for ENTSO-E, which supplies electricity, not gas.
    public string EntsoeToken { get; set; } = "";
}

public sealed class ImportRun
{
    public int Id { get; set; }
    public string Kind { get; set; } = "";
    public string Status { get; set; } = "Queued";
    public DateOnly From { get; set; }
    public DateOnly ToExclusive { get; set; }
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? FinishedUtc { get; set; }
    public int Completed { get; set; }
    public int Total { get; set; }
    public int Records { get; set; }
    public string Message { get; set; } = "";
}

public sealed record Period(DateOnly From, DateOnly ToExclusive)
{
    public long Start => DutchTime.Midnight(From);
    public long End => DutchTime.Midnight(ToExclusive);
    public int Days => ToExclusive.DayNumber - From.DayNumber;
    public int Hours => checked((int)((End - Start) / 3600));
    // Fees represent annual rates under the selected scenario; a full calendar
    // year (including leap years) always has an annual factor of one.
    public decimal AnnualFactor => Dates().GroupBy(d => d.Year)
        .Sum(g => (decimal)g.Count() / (DateTime.IsLeapYear(g.Key) ? 366 : 365));
    public void Validate(int maxDays = 1100)
    {
        if (Days <= 0 || Days > maxDays || From.Year < 2000 || ToExclusive > DutchTime.Today)
            throw new ArgumentException("Kies een geldige, afgesloten periode (maximaal drie jaar).");
    }
    public IEnumerable<DateOnly> Dates() => Enumerable.Range(0, Days).Select(From.AddDays);
}

public static class DutchTime
{
    public static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Europe/Amsterdam");
    public static DateOnly Today => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Zone).DateTime);
    public static long Midnight(DateOnly day) => At(day, 0);
    public static long At(DateOnly day, int hour) => new DateTimeOffset(
        day.ToDateTime(new TimeOnly(hour, 0)), Zone.GetUtcOffset(day.ToDateTime(new TimeOnly(hour, 0))))
        .ToUnixTimeSeconds();
    public static DateTimeOffset Local(long unix) => TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeSeconds(unix), Zone);
    public static DateOnly Date(long unix) => DateOnly.FromDateTime(Local(unix).DateTime);
    public static long GasDay(long unix)
    {
        var local = Local(unix);
        var date = DateOnly.FromDateTime(local.DateTime);
        return At(local.Hour < 6 ? date.AddDays(-1) : date, 6);
    }
    public static string Month(long unix) => Local(unix).ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
}
