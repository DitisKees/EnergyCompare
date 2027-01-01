using System.Data.Common;
using System.Globalization;
using EnergyCompare.Data;
using EnergyCompare.Domain;
using Microsoft.EntityFrameworkCore;

namespace EnergyCompare.Services;

public sealed class Importer(AppDb db, P1MonitorClient p1, EnergyZeroClient energyZero, EntsoeClient entsoe,
    IConfiguration config)
{
    public async Task ImportP1(ImportRun run, AppSettings settings, CancellationToken ct)
    {
        var url = string.IsNullOrWhiteSpace(settings.P1BaseUrl) ? config["P1Monitor:BaseUrl"] ?? "" : settings.P1BaseUrl;
        var period = new Period(run.From, run.ToExclusive);
        var age = DutchTime.Today.DayNumber - period.From.DayNumber;
        var warnings = new List<string>();
        // P1's documented defaults: 1096 hourly days, 31 minute days.
        var specs = new (int Minutes, int Limit, string Name)[]
        {
            (60, Math.Clamp((age + 2) * 25, 50, 28000), "uur"),
            (1, Math.Clamp((age + 1) * 1500, 1500, 47000), "minuut"),
            (1440, age + 2, "dag"), (43200, age / 28 + 3, "maand")
        };
        run.Total = specs.Length;
        await db.SaveChangesAsync(ct);
        foreach (var spec in specs)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var values = await p1.FetchAsync(url, spec.Minutes, spec.Limit, settings.TimestampIsEnd, ct);
                var filtered = values.Where(r => r.Start >= period.Start && r.Start < period.End &&
                    IsClosed(r)).ToList();
                await StoreConsumption(filtered, ct);
                run.Records += filtered.Count;
                if (filtered.Count == 0) warnings.Add($"Geen {spec.Name}gegevens voor deze periode.");
                if (spec.Minutes == 60 && filtered.Count != period.Hours)
                    warnings.Add($"{filtered.Count} van {period.Hours} verwachte uren opgehaald. Controleer retentie/API-limiet.");
            }
            catch (Exception ex) when (ex is HttpRequestException or FormatException or System.Text.Json.JsonException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                warnings.Add($"P1-monitor {spec.Name}: {SafeMessage(ex)}");
            }
            run.Completed++;
            await db.SaveChangesAsync(ct);
        }
        run.Message = warnings.Count > 0 ? string.Join(" ", warnings) : "Alle gevraagde intervallen opgehaald.";
        run.Status = warnings.Count == 0 ? "Completed" : run.Records > 0 ? "Partial" : "Failed";
    }

    private static bool IsClosed(ConsumptionInterval r)
    {
        var today = DutchTime.Today;
        return r.Minutes switch
        {
            43200 => DutchTime.Date(r.Start).AddMonths(1) <= today,
            1440 => DutchTime.Date(r.Start).AddDays(1) <= today,
            _ => r.Start + r.Minutes * 60L <= DutchTime.Midnight(today)
        };
    }

    public async Task ImportPrices(ImportRun run, AppSettings settings, CancellationToken ct)
    {
        var period = new Period(run.From, run.ToExclusive);
        var existing = await db.Prices.AsNoTracking().Where(p => p.Start >= period.Start - 86400 * 2 && p.Start < period.End).ToListAsync(ct);
        var keys = existing.Select(p => (p.Kind, p.Start, p.End)).ToHashSet();
        var dates = period.Dates().ToArray();
        run.Total = dates.Length * 2 + 1;
        await db.SaveChangesAsync(ct);
        var errors = new List<string>();
        int failed = 0, consecutive = 0;
        EnergyKind? previousKind = null;
        var stoppedKinds = new HashSet<EnergyKind>();
        var work = dates.Select(d => (Day: d, Kind: EnergyKind.Electricity))
            .Concat(dates.Prepend(period.From.AddDays(-1)).Select(d => (Day: d, Kind: EnergyKind.Gas)));
        foreach (var (day, kind) in work)
        {
            ct.ThrowIfCancellationRequested();
            if (previousKind != kind) { consecutive = 0; previousKind = kind; }
            if (stoppedKinds.Contains(kind)) continue;
            var quarter = day >= new DateOnly(2025, 10, 1);
            if (Complete(keys, kind, day, quarter))
            {
                run.Completed++;
                if (run.Completed % 10 == 0) await db.SaveChangesAsync(ct);
                continue;
            }
            try
            {
                bool useEntsoe = kind == EnergyKind.Electricity && settings.MarketSource == "ENTSO-E";
                List<MarketPrice> values;
                if (useEntsoe) values = await entsoe.FetchAsync(settings.EntsoeToken, day, ct);
                else
                {
                    try { values = await energyZero.FetchAsync(kind, day, quarter, ct); }
                    catch (HttpRequestException) when (kind == EnergyKind.Electricity && quarter)
                    {
                        // An hour contract may still be calculable. Never substitute
                        // hourly prices for actual quarter prices from Oct 2025 onward.
                        values = await energyZero.FetchAsync(kind, day, false, ct);
                    }
                }
                // Cache only complete historical observations; overlapping returned
                // dates are intentionally reused across requests.
                var filtered = values.Where(p => p.Start < period.End &&
                    p.End > period.Start && p.End <= DutchTime.Midnight(DutchTime.Today.AddDays(1))).ToList();
                var stored = await StorePrices(filtered, ct);
                run.Records += stored;
                foreach (var p in filtered) keys.Add((p.Kind, p.Start, p.End));
                if (!Complete(keys, kind, day, quarter))
                {
                    failed++;
                    if (errors.Count < 8) errors.Add($"{day:yyyy-MM-dd} {kind}: onvolledige prijsdekking.");
                }
                consecutive = 0;
            }
            catch (Exception ex) when (ex is HttpRequestException or FormatException or System.Text.Json.JsonException or System.Xml.XmlException or TaskCanceledException or ArgumentException or InvalidOperationException && !ct.IsCancellationRequested)
            {
                failed++; consecutive++;
                if (errors.Count < 8) errors.Add($"{day:yyyy-MM-dd} {kind}: {SafeMessage(ex)}");
            }
            run.Completed++;
            if (consecutive >= 5)
            {
                errors.Add($"Gestopt voor {kind} na vijf opeenvolgende fouten; herstart later of kies CSV/ENTSO-E.");
                stoppedKinds.Add(kind);
            }
            await db.SaveChangesAsync(ct);
            await Task.Delay(180, ct);
        }
        run.Status = failed == 0 && run.Completed == run.Total ? "Completed" : run.Records > 0 || keys.Count > 0 ? "Partial" : "Failed";
        run.Message = failed == 0 ? "Marktprijzen beschikbaar; reeds opgeslagen prijzen hergebruikt." :
            $"{failed} onvolledige of mislukte prijsdagen. {string.Join(" ", errors)}";
    }

    private static bool Complete(HashSet<(EnergyKind Kind, long Start, long End)> keys, EnergyKind kind, DateOnly day, bool quarter)
    {
        if (kind == EnergyKind.Gas) return keys.Contains((kind, DutchTime.At(day, 6), DutchTime.At(day.AddDays(1), 6)));
        var step = quarter ? 900 : 3600;
        for (long t = DutchTime.Midnight(day); t < DutchTime.Midnight(day.AddDays(1)); t += step)
            if (!keys.Contains((kind, t, t + step)) &&
                (quarter || !Enumerable.Range(0, 4).All(i => keys.Contains((kind, t + 900L * i, t + 900L * (i + 1)))))) return false;
        return true;
    }

    // Bulk upserts use one prepared SQLite statement in one transaction. Raw
    // decimal strings preserve EF Core's lossless SQLite decimal mapping.
    public async Task StoreConsumption(IEnumerable<ConsumptionInterval> values, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var connection = db.Database.GetDbConnection();
            await using var tx = await connection.BeginTransactionAsync(ct);
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO Consumption (Start,Minutes,ImportKwh,ExportKwh,GasM3,LowImportKwh,HighRegister,LowRegister,ExportHighRegister,ExportLowRegister,GasRegister,Source)
                VALUES ($start,$minutes,$import,$export,$gas,$low,$hiReg,$loReg,$ehi,$elo,$gReg,$source)
                ON CONFLICT (Minutes,Start) DO UPDATE SET ImportKwh=excluded.ImportKwh,ExportKwh=excluded.ExportKwh,
                GasM3=excluded.GasM3,LowImportKwh=CASE WHEN excluded.LowImportKwh IS NOT NULL THEN excluded.LowImportKwh WHEN excluded.ImportKwh=Consumption.ImportKwh THEN Consumption.LowImportKwh ELSE NULL END,HighRegister=excluded.HighRegister,
                LowRegister=excluded.LowRegister,ExportHighRegister=excluded.ExportHighRegister,
                ExportLowRegister=excluded.ExportLowRegister,GasRegister=excluded.GasRegister,Source=excluded.Source;
                """;
            var names = new[] { "$start", "$minutes", "$import", "$export", "$gas", "$low", "$hiReg", "$loReg", "$ehi", "$elo", "$gReg", "$source" };
            foreach (var n in names) { var p = cmd.CreateParameter(); p.ParameterName = n; cmd.Parameters.Add(p); }
            foreach (var r in values)
            {
                Set(cmd, r.Start, r.Minutes, r.ImportKwh, r.ExportKwh, r.GasM3, r.LowImportKwh,
                    r.HighRegister, r.LowRegister, r.ExportHighRegister, r.ExportLowRegister, r.GasRegister, r.Source);
                await cmd.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    public async Task<int> StorePrices(IEnumerable<MarketPrice> values, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            var connection = db.Database.GetDbConnection();
            await using var tx = await connection.BeginTransactionAsync(ct);
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO Prices (Kind,Start,End,Price,Source) VALUES ($kind,$start,$end,$price,$source)
                ON CONFLICT (Kind,Start,End) DO UPDATE SET Price=excluded.Price,Source=excluded.Source
                WHERE Prices.Source != 'CSV' OR excluded.Source = 'CSV';
                """;
            foreach (var n in new[] { "$kind", "$start", "$end", "$price", "$source" })
            { var p = cmd.CreateParameter(); p.ParameterName = n; cmd.Parameters.Add(p); }
            int count = 0;
            // Conflicting duplicates from one response are not silently resolved.
            foreach (var group in values.GroupBy(p => (p.Kind, p.Start, p.End)))
            {
                var r = group.First();
                if (group.Any(p => p.Price != r.Price)) throw new FormatException("Conflicterende prijzen voor hetzelfde interval.");
                PriceValidation.Validate(r);
                Set(cmd, (int)r.Kind, r.Start, r.End, r.Price, r.Source);
                count += await cmd.ExecuteNonQueryAsync(ct);
            }
            await tx.CommitAsync(ct);
            return count;
        }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    private static void Set(DbCommand cmd, params object?[] values)
    {
        for (int i = 0; i < values.Length; i++)
            cmd.Parameters[i].Value = values[i] switch
            {
                null => DBNull.Value,
                decimal d => d.ToString(CultureInfo.InvariantCulture),
                _ => values[i]!
            };
    }

    private static string SafeMessage(Exception ex) => ex is HttpRequestException or TaskCanceledException
        ? ex is TaskCanceledException ? "Time-out bij ophalen." : (ex.StatusCodeOrNull() is int s ? $"HTTP {s}." : ex.Message.Split('?')[0])
        : ex.Message;
}

internal static class HttpErrorExtensions
{
    internal static int? StatusCodeOrNull(this Exception ex) => ex is HttpRequestException h && h.StatusCode.HasValue ? (int)h.StatusCode.Value : null;
}
