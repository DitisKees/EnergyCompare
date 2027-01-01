using System.Globalization;
using System.Text;
using EnergyCompare.Data;
using EnergyCompare.Domain;
using Microsoft.EntityFrameworkCore;

namespace EnergyCompare.Services;

public sealed record SettingsInput(string P1BaseUrl, bool TimestampIsEnd, bool AutomaticSync, string MarketSource, string? EntsoeToken);
public sealed record ImportRequest(string Kind, DateOnly From, DateOnly ToExclusive);
public sealed record CompareRequest(List<Period> Periods, int TaxYear, decimal ElectricityScenario = 0, decimal GasScenario = 0, bool IncludeBonus = true);
public sealed record ComparePeriod(Period Period, DataQuality Quality, int HourPriceCoverage, int QuarterPriceCoverage, int GasPriceCoverage, List<CalculationResult> Contracts);
public sealed record CombineRequest(int ElectricityContractId, int GasContractId, string Name);

public static class Api
{
    public static void MapEnergyApi(this WebApplication app)
    {
        var api = app.MapGroup("/api");
        api.MapGet("/meta", async (AppDb db, CancellationToken ct) =>
        {
            var query = db.Consumption.Where(x => x.Minutes == 60);
            var first = await query.Select(x => (long?)x.Start).MinAsync(ct);
            var last = await query.Select(x => (long?)x.Start).MaxAsync(ct);
            var years = await db.TaxRates.OrderByDescending(x => x.Year).Select(x => x.Year).ToListAsync(ct);
            return Results.Ok(new { today = DutchTime.Today, first = first.HasValue ? DutchTime.Date(first.Value) : (DateOnly?)null,
                last = last.HasValue ? DutchTime.Date(last.Value) : (DateOnly?)null, taxYears = years });
        });
        api.MapGet("/settings", async (AppDb db, IConfiguration cfg, CancellationToken ct) =>
        {
            var s = await db.Settings.SingleAsync(ct);
            return Results.Ok(new { p1BaseUrl = string.IsNullOrWhiteSpace(s.P1BaseUrl) ? cfg["P1Monitor:BaseUrl"] ?? "" : s.P1BaseUrl,
                s.TimestampIsEnd, s.AutomaticSync, s.MarketSource, hasEntsoeToken = !string.IsNullOrEmpty(s.EntsoeToken) });
        });
        api.MapPut("/settings", async (SettingsInput input, AppDb db, CancellationToken ct) =>
        {
            if (!string.IsNullOrWhiteSpace(input.P1BaseUrl)) P1MonitorClient.BaseUri(input.P1BaseUrl);
            if (input.MarketSource is not ("EnergyZero" or "ENTSO-E")) throw new ArgumentException("Onbekende prijsbron.");
            var s = await db.Settings.SingleAsync(ct);
            if (s.TimestampIsEnd != input.TimestampIsEnd && await db.Consumption.AnyAsync(ct))
                throw new ArgumentException("Tijdstempelinterpretatie kan niet worden gewijzigd zolang meetgegevens aanwezig zijn; wis eerst de meetcache.");
            s.P1BaseUrl = input.P1BaseUrl?.Trim() ?? "";
            s.TimestampIsEnd = input.TimestampIsEnd;
            s.AutomaticSync = input.AutomaticSync;
            s.MarketSource = input.MarketSource;
            if (input.EntsoeToken is not null) s.EntsoeToken = input.EntsoeToken.Trim();
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
        api.MapDelete("/consumption", async (AppDb db, CancellationToken ct) =>
        {
            if (await db.Imports.AnyAsync(i => i.Status == "Queued" || i.Status == "Running", ct))
                throw new ArgumentException("Wacht eerst tot de import is afgerond.");
            await db.Consumption.ExecuteDeleteAsync(ct);
            return Results.NoContent();
        });
        api.MapGet("/taxes", (AppDb db, CancellationToken ct) => db.TaxRates.AsNoTracking().OrderByDescending(t => t.Year).ToListAsync(ct));
        api.MapPut("/taxes/{year:int}", async (int year, TaxRate input, AppDb db, CancellationToken ct) =>
        {
            if (year < 2022 || year > 2100 || input.Vat < 0 || input.Vat > 1 || input.Reduction < 0 ||
                new[] { input.ElectricityFirst, input.ElectricitySecond, input.ElectricityThird, input.ElectricityFourth,
                    input.GasFirst, input.GasSecond, input.GasThird, input.GasFourth }.Any(x => x < 0 || x > 10))
                throw new ArgumentException("Ongeldige belastingtarieven.");
            // Rules beyond 2026 always model separate take and feed-in.
            if (year >= 2027 && input.NetMetering) throw new ArgumentException("De wettelijke salderingsregeling is per 2027 vervallen.");
            input.Year = year;
            var old = await db.TaxRates.FindAsync([year], ct);
            if (old is null) db.TaxRates.Add(input); else db.Entry(old).CurrentValues.SetValues(input);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
        api.MapGet("/grid", (AppDb db, CancellationToken ct) => db.GridFees.AsNoTracking().OrderByDescending(f => f.Year).ToListAsync(ct));
        api.MapPut("/grid/{year:int}", async (int year, GridFee input, AppDb db, CancellationToken ct) =>
        {
            if (year < 2022 || year > 2100 || input.ElectricityAnnual < 0 || input.GasAnnual < 0 ||
                input.ElectricityAnnual > 10000 || input.GasAnnual > 10000)
                throw new ArgumentException("Ongeldige netbeheerkosten.");
            input.Year = year;
            var old = await db.GridFees.FindAsync([year], ct);
            if (old is null) db.GridFees.Add(input); else db.Entry(old).CurrentValues.SetValues(input);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
        api.MapGet("/contracts", (AppDb db, CancellationToken ct) => db.Contracts.AsNoTracking()
            .Include(c => c.FeedInTiers).OrderBy(c => c.Name).ToListAsync(ct));
        api.MapPost("/contracts", async (Contract input, AppDb db, CancellationToken ct) =>
        {
            ValidateContract(input);
            input.Id = 0;
            FreshTiers(input);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (input.IsReference) await db.Contracts.Where(c => c.IsReference).ExecuteUpdateAsync(s => s.SetProperty(c => c.IsReference, false), ct);
            db.Contracts.Add(input);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Results.Created($"/api/contracts/{input.Id}", input);
        });
        api.MapPut("/contracts/{id:int}", async (int id, Contract input, AppDb db, CancellationToken ct) =>
        {
            ValidateContract(input);
            input.Id = id;
            FreshTiers(input);
            var old = await db.Contracts.Include(c => c.FeedInTiers).FirstOrDefaultAsync(c => c.Id == id, ct);
            if (old is null) return Results.NotFound();
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (input.IsReference)
                await db.Contracts.Where(c => c.IsReference && c.Id != id).ExecuteUpdateAsync(s => s.SetProperty(c => c.IsReference, false), ct);
            db.FeedInTiers.RemoveRange(old.FeedInTiers);
            db.Entry(old).CurrentValues.SetValues(input);
            old.FeedInTiers = input.FeedInTiers;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Results.Ok(old);
        });
        api.MapDelete("/contracts/{id:int}", async (int id, AppDb db, CancellationToken ct) =>
        {
            var count = await db.Contracts.Where(c => c.Id == id).ExecuteDeleteAsync(ct);
            return count == 0 ? Results.NotFound() : Results.NoContent();
        });
        api.MapPost("/contracts/combine", async (CombineRequest input, AppDb db, CancellationToken ct) =>
        {
            var electric = await db.Contracts.AsNoTracking().Include(c => c.FeedInTiers)
                .FirstOrDefaultAsync(c => c.Id == input.ElectricityContractId, ct);
            var gas = await db.Contracts.AsNoTracking().FirstOrDefaultAsync(c => c.Id == input.GasContractId, ct);
            if (electric is null || gas is null) return Results.NotFound();
            if (electric.QuoteTaxYear != gas.QuoteTaxYear)
                throw new ArgumentException("Combineer contracten met hetzelfde belastingjaar voor de ingevoerde tarieven.");
            electric.Id = 0; electric.Name = input.Name; electric.IsReference = false;
            electric.GasSupplier = gas.GasSupplier;
            electric.GasMode = gas.GasMode; electric.GasBasis = gas.GasBasis;
            electric.GasRate = gas.GasRate; electric.GasMarkup = gas.GasMarkup;
            electric.GasMonthlyFee = gas.GasMonthlyFee; electric.GasBonus = gas.GasBonus;
            electric.Notes = $"Combinatie: stroom uit {input.ElectricityContractId}, gas uit {input.GasContractId}. Controleer of een combinatiebonus nog geldt.";
            ValidateContract(electric); FreshTiers(electric);
            db.Contracts.Add(electric);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/contracts/{electric.Id}", electric);
        });
        api.MapGet("/imports", (AppDb db, CancellationToken ct) => db.Imports.AsNoTracking().OrderByDescending(i => i.Id).Take(30).ToListAsync(ct));
        api.MapPost("/imports", async (ImportRequest request, AppDb db, IConfiguration cfg, CancellationToken ct) =>
        {
            var period = new Period(request.From, request.ToExclusive); period.Validate();
            if (request.Kind is not ("P1" or "Prices" or "Both")) throw new ArgumentException("Onbekend importtype.");
            if (request.Kind is "P1" or "Both")
            {
                var setting = await db.Settings.SingleAsync(ct);
                P1MonitorClient.BaseUri(string.IsNullOrWhiteSpace(setting.P1BaseUrl) ? cfg["P1Monitor:BaseUrl"] ?? "" : setting.P1BaseUrl);
            }
            if (await db.Imports.AnyAsync(i => i.Status == "Queued" || i.Status == "Running", ct))
                return Results.Conflict(new { error = "Er loopt al een import. Wacht tot deze klaar is." });
            var kinds = request.Kind == "Both" ? new[] { "P1", "Prices" } : new[] { request.Kind };
            foreach (var kind in kinds) db.Imports.Add(new ImportRun { Kind = kind, From = request.From, ToExclusive = request.ToExclusive });
            await db.SaveChangesAsync(ct);
            return Results.Accepted();
        });
        api.MapPost("/prices/csv", async (HttpRequest req, AppDb db, Importer importer, CancellationToken ct) =>
        {
            if (!req.HasFormContentType) throw new ArgumentException("Upload een CSV-bestand.");
            if (await db.Imports.AnyAsync(i => i.Status == "Queued" || i.Status == "Running", ct))
                return Results.Conflict(new { error = "Er loopt al een import." });
            var form = await req.ReadFormAsync(ct);
            var file = form.Files.GetFile("file");
            if (file is null || file.Length == 0 || file.Length > 20_000_000)
                throw new ArgumentException("Kies een CSV-bestand van maximaal 20 MB.");
            using var reader = new StreamReader(file.OpenReadStream());
            var prices = await ParseCsv(reader, ct);
            var count = await importer.StorePrices(prices, ct);
            db.Imports.Add(new ImportRun { Kind = "CSV", Status = "Completed", From = DutchTime.Date(prices.Min(p => p.Start)),
                ToExclusive = DutchTime.Date(prices.Max(p => p.End)).AddDays(1), Records = count, Completed = 1, Total = 1,
                FinishedUtc = DateTime.UtcNow, Message = "CSV-marktprijzen geïmporteerd." });
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { count });
        }).DisableAntiforgery();

        api.MapPost("/compare", async (CompareRequest request, AppDb db, CancellationToken ct) =>
        {
            if (request.Periods is null || request.Periods.Count is < 1 or > 5)
                throw new ArgumentException("Kies één tot vijf afzonderlijke perioden.");
            if (request.ElectricityScenario is < -100 or > 300 || request.GasScenario is < -100 or > 300)
                throw new ArgumentException("Scenario moet tussen -100% en +300% liggen.");
            var tax = await db.TaxRates.AsNoTracking().SingleOrDefaultAsync(t => t.Year == request.TaxYear, ct)
                ?? throw new ArgumentException("Onbekend belastingjaar.");
            var grid = await db.GridFees.AsNoTracking().SingleOrDefaultAsync(f => f.Year == request.TaxYear, ct);
            var rates = await db.TaxRates.AsNoTracking().ToDictionaryAsync(t => t.Year, ct);
            var contracts = await db.Contracts.AsNoTracking().Include(c => c.FeedInTiers).ToListAsync(ct);
            var results = new List<ComparePeriod>();
            foreach (var period in request.Periods.Distinct())
            {
                period.Validate(366);
                // Include the immediately preceding cached hourly meter reading as
                // a possible anchor, without including its consumption in the period.
                var rows = await db.Consumption.AsNoTracking().Where(r => r.Start < period.End &&
                    (r.Start >= period.Start || (r.Minutes == 60 && r.Start == period.Start - 3600))).ToListAsync(ct);
                var market = await db.Prices.AsNoTracking().Where(p => p.Start < period.End && p.End > period.Start).ToListAsync(ct);
                var profile = Profile.Create(period, rows);
                var book = new PriceBook(market);
                var calculator = new Calculator();
                var hourCount = 0; var quarterCount = 0; var gasCount = 0;
                for (var t = period.Start; t < period.End; t += 3600)
                {
                    if (book.Hourly(t).HasValue) hourCount++;
                    if (Enumerable.Range(0, 4).All(i => book.Quarter(t + i * 900L).HasValue)) quarterCount++;
                    if (book.Gas(t).HasValue) gasCount++;
                }
                var calculated = contracts.Select(c => calculator.Calculate(c, profile, book, tax, rates.GetValueOrDefault(c.QuoteTaxYear),
                        grid, request.ElectricityScenario, request.GasScenario, request.IncludeBonus))
                    .OrderBy(r => !r.Valid).ThenBy(r => r.Cost?.Total ?? decimal.MaxValue).ToList();
                results.Add(new(period, profile.Quality, hourCount, quarterCount, gasCount, calculated));
            }
            return Results.Ok(results);
        });

        api.MapGet("/consumption.csv", async (DateOnly from, DateOnly toExclusive, AppDb db, CancellationToken ct) =>
        {
            var period = new Period(from, toExclusive); period.Validate();
            var data = await db.Consumption.AsNoTracking().Where(r => r.Minutes == 60 && r.Start >= period.Start && r.Start < period.End)
                .OrderBy(r => r.Start).ToListAsync(ct);
            var csv = new StringBuilder("start_utc;afname_kwh;teruglevering_kwh;gas_m3;afname_dal_kwh\r\n");
            foreach (var r in data) csv.AppendLine(FormattableString.Invariant($"{DateTimeOffset.FromUnixTimeSeconds(r.Start):O};{r.ImportKwh};{r.ExportKwh};{r.GasM3};{r.LowImportKwh}"));
            return Results.File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", "verbruik.csv");
        });
    }

    private static void FreshTiers(Contract c)
    {
        c.FeedInTiers = c.FeedInTiers.Select(t => new FeedInTier { FromKwh = t.FromKwh, AnnualFee = t.AnnualFee }).ToList();
    }

    private static void ValidateContract(Contract c)
    {
        c.Name = c.Name?.Trim() ?? "";
        if (c.Name.Length is 0 or > 120 || c.ElectricitySupplier?.Length > 120 || c.GasSupplier?.Length > 120 ||
            c.Term?.Length > 120 || c.Notes?.Length > 5000) throw new ArgumentException("Contractnaam ontbreekt of tekst is te lang.");
        c.ElectricitySupplier ??= ""; c.GasSupplier ??= ""; c.Term ??= ""; c.Notes ??= "";
        if (c.ElectricityMode is not (TariffMode.Fixed or TariffMode.DynamicHour or TariffMode.DynamicQuarter) ||
            c.GasMode is not (TariffMode.Fixed or TariffMode.DynamicDay) ||
            !Enum.IsDefined(c.ElectricityBasis) || !Enum.IsDefined(c.GasBasis) || !Enum.IsDefined(c.ExportMode) ||
            !Enum.IsDefined(c.NettingAllocation))
            throw new ArgumentException("Ongeldige contracttariefstructuur.");
        if (c.QuoteTaxYear < 2022 || c.QuoteTaxYear > 2100 || c.ExportMultiplier < 0 || c.ExportMultiplier > 2 ||
            new[] { c.ElectricityMonthlyFee, c.GasMonthlyFee, c.ExportCostPerKwh, c.ExportAnnualFee, c.ElectricityBonus, c.GasBonus }.Any(x => x < 0 || x > 10000) ||
            new[] { c.ElectricityRate, c.LowElectricityRate, c.GasRate, c.ElectricityMarkup, c.GasMarkup, c.ExportRate, c.ExportMarkup }.Any(x => x < -100 || x > 100))
            throw new ArgumentException("Ongeldige contractbedragen.");
        c.FeedInTiers ??= [];
        if (c.FeedInTiers.Count > 100 || c.FeedInTiers.Any(t => t.FromKwh < 0 || t.AnnualFee < 0 || t.AnnualFee > 100000) ||
            c.FeedInTiers.Select(t => t.FromKwh).Distinct().Count() != c.FeedInTiers.Count)
            throw new ArgumentException("Ongeldige of dubbele startgrenzen voor terugleverstaffels.");
    }

    public static async Task<List<MarketPrice>> ParseCsv(TextReader reader, CancellationToken ct)
    {
        var header = (await reader.ReadLineAsync(ct))?.Trim().TrimStart('\uFEFF') ?? "";
        var delimiter = header.Contains(';') ? ';' : ',';
        if (!header.Split(delimiter).Select(s => s.Trim().ToLowerInvariant()).SequenceEqual(new[] { "kind", "start", "end", "price" }))
            throw new FormatException("CSV verwacht kolommen: kind;start;end;price (kale EUR/kWh of EUR/m³).");
        var result = new List<MarketPrice>();
        int lineNo = 1;
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            lineNo++;
            if (string.IsNullOrWhiteSpace(line)) continue;
            var fields = line.Split(delimiter).Select(x => x.Trim().Trim('"')).ToArray();
            if (fields.Length != 4 || !Enum.TryParse<EnergyKind>(fields[0], true, out var kind) || !Enum.IsDefined(kind) ||
                !ExplicitOffset(fields[1]) || !ExplicitOffset(fields[2]) ||
                !DateTimeOffset.TryParse(fields[1], CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) ||
                !DateTimeOffset.TryParse(fields[2], CultureInfo.InvariantCulture, DateTimeStyles.None, out var end) ||
                !decimal.TryParse(delimiter == ';' ? fields[3].Replace(',', '.') : fields[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var price))
                throw new FormatException($"CSV regel {lineNo}: ongeldig energietype, ISO-tijdstempel (met offset) of prijs.");
            var row = new MarketPrice { Kind = kind, Start = start.ToUnixTimeSeconds(), End = end.ToUnixTimeSeconds(), Price = price, Source = "CSV" };
            PriceValidation.Validate(row); result.Add(row);
            if (result.Count > 350_000) throw new FormatException("CSV bevat te veel prijsregels.");
        }
        if (result.Count == 0) throw new FormatException("CSV is leeg.");
        return result;
    }

    private static bool ExplicitOffset(string s) => s.EndsWith("Z", StringComparison.OrdinalIgnoreCase) ||
        (s.Length >= 6 && (s[^6] is '+' or '-') && s[^3] == ':');
}
