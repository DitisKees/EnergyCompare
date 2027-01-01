using System.Globalization;
using System.Text.Json;
using EnergyCompare.Domain;

namespace EnergyCompare.Services;

public sealed class P1MonitorClient(HttpClient http)
{
    public static Uri BaseUri(string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) ||
            u.Scheme is not ("http" or "https") || !string.IsNullOrEmpty(u.UserInfo) ||
            !string.IsNullOrEmpty(u.Query) || !string.IsNullOrEmpty(u.Fragment))
            throw new ArgumentException("Voer een geldige HTTP(S)-URL van P1-monitor in, zonder gebruikersnaam of querystring.");
        return new Uri(u.AbsoluteUri.TrimEnd('/') + "/");
    }

    public async Task<List<ConsumptionInterval>> FetchAsync(string baseUrl, int minutes, int limit,
        bool timestampIsEnd, CancellationToken ct)
    {
        var path = minutes switch { 1 => "minute", 60 => "hour", 1440 => "day", 43200 => "month", _ => throw new ArgumentException("Onbekend interval.") };
        var uri = new Uri(BaseUri(baseUrl), $"api/v1/powergas/{path}?limit={limit}&json=object&round=off");
        using var resp = await http.GetAsync(uri, ct);
        if (!resp.IsSuccessStatusCode)
            throw new HttpRequestException($"P1-monitor {path}: HTTP {(int)resp.StatusCode}.");
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStreamAsync(ct));
        return Parse(doc.RootElement, minutes, timestampIsEnd);
    }

    public static List<ConsumptionInterval> Parse(JsonElement root, int minutes, bool timestampIsEnd)
    {
        if (root.ValueKind != JsonValueKind.Array)
            throw new FormatException("P1-monitor gaf geen JSON-array met meetgegevens terug.");
        var rows = new Dictionary<long, ConsumptionInterval>();
        foreach (var item in root.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new FormatException("P1-monitor-record is geen JSON-object. Controleer de API-versie.");
            var fields = item.EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.OrdinalIgnoreCase);
            var utc = Timestamp(fields);
            // P1 normally uses start-of-period timestamps; alternate installations
            // may be configured explicitly. DST boundaries for calendar totals
            // use local calendar days, not 86400-second subtraction.
            if (timestampIsEnd)
                utc = minutes switch
                {
                    1440 => DutchTime.Midnight(DutchTime.Date(utc).AddDays(-1)),
                    43200 => DutchTime.Midnight(DutchTime.Date(utc).AddMonths(-1)),
                    _ => utc - minutes * 60L
                };
            var local = DutchTime.Local(utc);
            if ((minutes < 1440 && utc % (minutes * 60L) != 0) ||
                (minutes >= 1440 && (local.TimeOfDay != TimeSpan.Zero || (minutes == 43200 && local.Day != 1))))
                throw new FormatException("P1-monitor tijdstempels liggen niet op intervalgrenzen.");
            var r = new ConsumptionInterval
            {
                Start = utc, Minutes = minutes,
                ImportKwh = Required(fields, "CONSUMPTION_DELTA_KWH"),
                ExportKwh = Required(fields, "PRODUCTION_DELTA_KWH"),
                GasM3 = Required(fields, "CONSUMPTION_GAS_DELTA_M3"),
                HighRegister = Optional(fields, "CONSUMPTION_KWH_HIGH"),
                LowRegister = Optional(fields, "CONSUMPTION_KWH_LOW"),
                ExportHighRegister = Optional(fields, "PRODUCTION_KWH_HIGH"),
                ExportLowRegister = Optional(fields, "PRODUCTION_KWH_LOW"),
                GasRegister = Optional(fields, "CONSUMPTION_GAS_M3")
            };
            // Negative deltas can indicate meter replacement/reset. Never turn
            // those into zero: omit invalid intervals; the profile may recover small gaps.
            if (r.ImportKwh < 0 || r.ExportKwh < 0 || r.GasM3 < 0) continue;
            if (rows.TryGetValue(r.Start, out var old) && (old.ImportKwh != r.ImportKwh ||
                old.ExportKwh != r.ExportKwh || old.GasM3 != r.GasM3))
                throw new FormatException("Conflicterende dubbele P1-monitor-tijdstempel.");
            rows[r.Start] = r;
        }
        var sorted = rows.Values.OrderBy(r => r.Start).ToList();
        if (minutes is 60 or 1)
        {
            for (int i = 1; i < sorted.Count; i++)
            {
                var old = sorted[i - 1]; var now = sorted[i];
                if (now.Start - old.Start != minutes * 60L) continue;
                if (old.HighRegister is null || old.LowRegister is null || now.HighRegister is null || now.LowRegister is null) continue;
                var hi = now.HighRegister.Value - old.HighRegister.Value;
                var lo = now.LowRegister.Value - old.LowRegister.Value;
                // Only trust the low/high split when the registers reconcile
                // with the provided interval delta, not across gaps/resets.
                if (lo >= 0 && hi >= 0 && Math.Abs(hi + lo - now.ImportKwh) <= .002m && hi + lo > 0)
                    now.LowImportKwh = lo * now.ImportKwh / (hi + lo);
                else if (now.ImportKwh == 0) now.LowImportKwh = 0;
            }
        }
        return sorted;
    }

    private static long Timestamp(Dictionary<string, JsonElement> f)
    {
        if (f.TryGetValue("TIMESTAMP_UTC", out var utc) && long.TryParse(utc.ToString(), CultureInfo.InvariantCulture, out var unix))
        {
            if (unix < 0 || unix > 4102444800L) throw new FormatException("Ongeldige UTC-tijdstempel.");
            return unix;
        }
        if (f.TryGetValue("TIMESTAMP_LOCAL", out var local) || f.TryGetValue("TIMESTAMP", out local))
        {
            if (DateTime.TryParseExact(local.GetString(), ["yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd HH:mm", "yyyy-MM-dd HH", "yyyy-MM-dd"], CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var dt) && !DutchTime.Zone.IsAmbiguousTime(dt) && !DutchTime.Zone.IsInvalidTime(dt))
                return new DateTimeOffset(dt, DutchTime.Zone.GetUtcOffset(dt)).ToUnixTimeSeconds();
        }
        throw new FormatException("UTC-tijdstempel ontbreekt of lokale tijd is ambigu; exacte zomer-/wintertijdkoppeling onmogelijk.");
    }
    private static decimal Required(Dictionary<string, JsonElement> f, string name) =>
        Optional(f, name) ?? throw new FormatException($"P1-monitor veld {name} ontbreekt of is ongeldig.");
    private static decimal? Optional(Dictionary<string, JsonElement> f, string name)
    {
        if (!f.TryGetValue(name, out var value) ||
            !decimal.TryParse(value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var number)) return null;
        return number;
    }
}
