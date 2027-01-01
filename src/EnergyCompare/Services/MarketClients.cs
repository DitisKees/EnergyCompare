using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using EnergyCompare.Domain;

namespace EnergyCompare.Services;

public sealed class EnergyZeroClient(HttpClient http)
{
    private static readonly string[] Paths = ["https://public.api.energyzero.nl/v1/prices", "https://public.api.energyzero.nl/public/v1/prices"];
    public async Task<List<MarketPrice>> FetchAsync(EnergyKind kind, DateOnly day, bool quarter, CancellationToken ct)
    {
        var interval = kind == EnergyKind.Gas ? "DAY" : quarter ? "QUARTER" : "HOUR";
        var type = kind == EnergyKind.Gas ? "GAS" : "ELECTRICITY";
        foreach (var path in Paths)
        {
            var url = $"{path}?date={day:dd-MM-yyyy}&interval=INTERVAL_{interval}&energyType=ENERGY_TYPE_{type}";
            using var response = await http.GetAsync(url, ct);
            if (response.StatusCode == HttpStatusCode.NotFound) continue;
            if (response.StatusCode == HttpStatusCode.BadRequest)
            {
                using var alternate = await http.GetAsync(url.Replace("energyType=", "energy_type="), ct);
                if (alternate.IsSuccessStatusCode)
                {
                    using var data = JsonDocument.Parse(await alternate.Content.ReadAsStreamAsync(ct));
                    return Parse(data.RootElement, kind);
                }
                if (alternate.StatusCode == HttpStatusCode.NotFound) continue;
                throw new HttpRequestException($"EnergyZero: HTTP {(int)alternate.StatusCode}, {day:yyyy-MM-dd}.");
            }
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"EnergyZero: HTTP {(int)response.StatusCode}, {day:yyyy-MM-dd}.");
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
            return Parse(doc.RootElement, kind);
        }
        throw new HttpRequestException("EnergyZero prijsendpoint niet beschikbaar.");
    }

    public static List<MarketPrice> Parse(JsonElement root, EnergyKind kind)
    {
        if (!root.TryGetProperty("base", out var entries) || entries.ValueKind != JsonValueKind.Array)
            throw new FormatException("EnergyZero: kale marktprijzen ('base') ontbreken. All-in tarieven worden niet geïmporteerd.");
        var list = new List<MarketPrice>();
        foreach (var row in entries.EnumerateArray())
        {
            var start = DateTimeOffset.Parse(row.GetProperty("start").GetString()!, CultureInfo.InvariantCulture);
            var end = DateTimeOffset.Parse(row.GetProperty("end").GetString()!, CultureInfo.InvariantCulture);
            var price = row.GetProperty("price");
            if (price.ValueKind == JsonValueKind.Object) price = price.GetProperty("value");
            if (!decimal.TryParse(price.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
                throw new FormatException("EnergyZero: marktprijs is ongeldig.");
            var p = new MarketPrice { Kind = kind, Start = start.ToUnixTimeSeconds(), End = end.ToUnixTimeSeconds(),
                Price = value, Source = "EnergyZero" };
            PriceValidation.Validate(p);
            list.Add(p);
        }
        return list;
    }
}

public sealed class EntsoeClient(HttpClient http)
{
    public async Task<List<MarketPrice>> FetchAsync(string token, DateOnly day, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token)) throw new ArgumentException("Voor ENTSO-E is een API-token nodig.");
        var from = DateTimeOffset.FromUnixTimeSeconds(DutchTime.Midnight(day)).ToString("yyyyMMddHHmm");
        var to = DateTimeOffset.FromUnixTimeSeconds(DutchTime.Midnight(day.AddDays(1))).ToString("yyyyMMddHHmm");
        var url = $"https://web-api.tp.entsoe.eu/api?securityToken={Uri.EscapeDataString(token)}&documentType=A44&in_Domain=10YNL----------L&out_Domain=10YNL----------L&periodStart={from}&periodEnd={to}";
        using var response = await http.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"ENTSO-E: HTTP {(int)response.StatusCode}.");
        return Parse(XDocument.Parse(await response.Content.ReadAsStringAsync(ct)));
    }

    public static List<MarketPrice> Parse(XDocument doc)
    {
        var result = new List<MarketPrice>();
        foreach (var series in doc.Descendants().Where(x => x.Name.LocalName == "TimeSeries"))
        {
            string? Child(XElement x, string name) => x.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;
            if (Child(series, "currency_Unit.name") != "EUR" || Child(series, "price_Measure_Unit.name") != "MWH")
                throw new FormatException("ENTSO-E: verwachte eenheid EUR/MWh ontbreekt.");
            var curve = Child(series, "curveType");
            foreach (var period in series.Elements().Where(x => x.Name.LocalName == "Period"))
            {
                var interval = period.Elements().First(x => x.Name.LocalName == "timeInterval");
                var start = DateTimeOffset.Parse(Child(interval, "start")!, CultureInfo.InvariantCulture).ToUnixTimeSeconds();
                var end = DateTimeOffset.Parse(Child(interval, "end")!, CultureInfo.InvariantCulture).ToUnixTimeSeconds();
                int seconds = Child(period, "resolution") switch { "PT60M" => 3600, "PT15M" => 900, _ => throw new FormatException("ENTSO-E: onbekende resolutie.") };
                var points = period.Elements().Where(x => x.Name.LocalName == "Point")
                    .Select(x => (Position: int.Parse(Child(x, "position")!, CultureInfo.InvariantCulture),
                        Price: decimal.Parse(Child(x, "price.amount")!, NumberStyles.Float, CultureInfo.InvariantCulture) / 1000m))
                    .OrderBy(x => x.Position).ToArray();
                for (int i = 0; i < points.Length; i++)
                {
                    var p = points[i];
                    var first = start + (p.Position - 1) * (long)seconds;
                    // A03 is a variable-sized block curve: the price is constant
                    // until the next point. A01 explicitly supplies each interval.
                    var until = curve == "A03" ? (i + 1 < points.Length ? start + (points[i + 1].Position - 1) * (long)seconds : end)
                        : first + seconds;
                    if (first < start || until > end || until <= first) throw new FormatException("ENTSO-E: ongeldige intervalpositie.");
                    for (var t = first; t < until; t += seconds)
                    {
                        var price = new MarketPrice { Kind = EnergyKind.Electricity, Start = t, End = t + seconds, Price = p.Price, Source = "ENTSO-E" };
                        PriceValidation.Validate(price);
                        result.Add(price);
                    }
                }
            }
        }
        if (result.Count == 0) throw new FormatException("ENTSO-E: geen day-ahead prijzen gevonden.");
        return result;
    }
}

public static class PriceValidation
{
    public static void Validate(MarketPrice p)
    {
        if (p.Start < 0 || p.End <= p.Start || p.End > 4102444800L ||
            p.Price < -100m || p.Price > 100m) throw new FormatException("Ongeldige marktprijs of periode.");
        if (p.Kind == EnergyKind.Electricity)
        {
            if (p.End - p.Start is not (900 or 3600) || p.Start % (p.End - p.Start) != 0)
                throw new FormatException("Stroomprijzen moeten op uur- of kwartiergrenzen liggen.");
        }
        else if (p.Kind == EnergyKind.Gas)
        {
            if (p.Start != DutchTime.GasDay(p.Start) || p.End != DutchTime.At(DutchTime.Date(p.Start).AddDays(1), 6))
                throw new FormatException("Gasprijzen moeten een volledige Nederlandse gasdag 06:00–06:00 beslaan.");
        }
        else throw new FormatException("Onbekend energietype.");
    }
}
