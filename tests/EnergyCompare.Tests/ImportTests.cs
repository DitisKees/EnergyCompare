using System.Text.Json;
using System.Xml.Linq;
using EnergyCompare.Data;
using EnergyCompare.Domain;
using EnergyCompare.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace EnergyCompare.Tests;

public sealed class ImportTests
{
    [Fact]
    public void P1ParseHandlesRegistersAndTimestamps()
    {
        using var doc=JsonDocument.Parse("""
        [
          {"TIMESTAMP_UTC":1767225600,"CONSUMPTION_DELTA_KWH":0.5,"PRODUCTION_DELTA_KWH":0.1,"CONSUMPTION_GAS_DELTA_M3":0.2,"CONSUMPTION_KWH_HIGH":100.5,"CONSUMPTION_KWH_LOW":200},
          {"TIMESTAMP_UTC":1767229200,"CONSUMPTION_DELTA_KWH":0.8,"PRODUCTION_DELTA_KWH":0,"CONSUMPTION_GAS_DELTA_M3":0.3,"CONSUMPTION_KWH_HIGH":100.8,"CONSUMPTION_KWH_LOW":200.5}
        ]
        """);
        var rows=P1MonitorClient.Parse(doc.RootElement,60,false);
        Assert.Equal(2,rows.Count);Assert.Equal(.5m,rows[1].LowImportKwh);
        Assert.Equal(.1m,rows[0].ExportKwh);
    }

    [Fact]
    public void P1DoesNotTreatMissingFieldsAsZero()
    {
        using var doc=JsonDocument.Parse("""[{"TIMESTAMP_UTC":1767225600,"CONSUMPTION_DELTA_KWH":1}]""");
        Assert.Throws<FormatException>(()=>P1MonitorClient.Parse(doc.RootElement,60,false));
    }
    [Fact]
    public void NegativeMeterResetIsNotCountedAsZero()
    {
        using var doc=JsonDocument.Parse("""[{"TIMESTAMP_UTC":1767225600,"CONSUMPTION_DELTA_KWH":-1,"PRODUCTION_DELTA_KWH":0,"CONSUMPTION_GAS_DELTA_M3":0}]""");
        Assert.Empty(P1MonitorClient.Parse(doc.RootElement,60,false));
    }

    [Fact]
    public void P1LocalRepeatedHourRequiresUtc()
    {
        using var doc=JsonDocument.Parse("""[{"TIMESTAMP_LOCAL":"2026-10-25 02:00:00","CONSUMPTION_DELTA_KWH":1,"PRODUCTION_DELTA_KWH":0,"CONSUMPTION_GAS_DELTA_M3":0}]""");
        Assert.Throws<FormatException>(()=>P1MonitorClient.Parse(doc.RootElement,60,false));
    }

    [Fact]
    public void EnergyZeroParsesRawBase_NotAllIn()
    {
        using var doc=JsonDocument.Parse("""
         {"base":[{"start":"2026-01-01T00:00:00Z","end":"2026-01-01T00:15:00Z","price":{"value":"-0.123"}}],
          "all_in_with_vat":[{"price":{"value":"0.4"}}]}
        """);
        Assert.Equal(-.123m,EnergyZeroClient.Parse(doc.RootElement,EnergyKind.Electricity).Single().Price);
        using var wrong=JsonDocument.Parse("""{"all_in_with_vat":[]}""");
        Assert.Throws<FormatException>(()=>EnergyZeroClient.Parse(wrong.RootElement,EnergyKind.Electricity));
    }

    [Fact]
    public void EntsoeConvertsEuroPerMwhAndExpandsBlockCurve()
    {
        var doc=XDocument.Parse("""
        <Publication_MarketDocument xmlns="urn:iec62325:test">
          <TimeSeries><currency_Unit.name>EUR</currency_Unit.name><price_Measure_Unit.name>MWH</price_Measure_Unit.name><curveType>A03</curveType>
            <Period><timeInterval><start>2026-01-01T00:00Z</start><end>2026-01-01T01:00Z</end></timeInterval><resolution>PT15M</resolution>
            <Point><position>1</position><price.amount>100</price.amount></Point><Point><position>3</position><price.amount>-50</price.amount></Point>
            </Period></TimeSeries></Publication_MarketDocument>
        """);
        var rows=EntsoeClient.Parse(doc);
        Assert.Equal(4,rows.Count);Assert.Equal(.1m,rows[1].Price);Assert.Equal(-.05m,rows[3].Price);
    }

    [Fact]
    public async Task CsvRequiresExplicitOffsetAndValidInterval()
    {
        var csv=new StringReader("kind;start;end;price\nElectricity;2026-01-01T00:00:00+01:00;2026-01-01T00:15:00+01:00;-0,03");
        Assert.Equal(-.03m,(await Api.ParseCsv(csv,CancellationToken.None)).Single().Price);
        var invalid=new StringReader("kind;start;end;price\nElectricity;2026-01-01T00:00:00;2026-01-01T00:15:00;1");
        await Assert.ThrowsAsync<FormatException>(()=>Api.ParseCsv(invalid,CancellationToken.None));
    }

    [Fact]
    public async Task SqliteBulkUpsertPreservesDecimalsAndCsvOverridesApi()
    {
        var options=new DbContextOptionsBuilder<AppDb>().UseSqlite("Data Source=:memory:").Options;
        await using var db=new AppDb(options);await db.Database.OpenConnectionAsync();await db.InitializeAsync();
        using var http=new HttpClient();
        var importer=new Importer(db,new(http),new(http),new(http),new ConfigurationBuilder().Build());
        var day=new DateOnly(2026,1,1);
        var r=new ConsumptionInterval {Start=DutchTime.Midnight(day),Minutes=60,ImportKwh=1.234567890m,ExportKwh=.3m,GasM3=.025m};
        await importer.StoreConsumption([r],CancellationToken.None);
        r.ImportKwh=2.345678901m;
        await importer.StoreConsumption([r],CancellationToken.None);
        Assert.Equal(2.345678901m,(await db.Consumption.AsNoTracking().SingleAsync()).ImportKwh);
        var p=new MarketPrice{Kind=EnergyKind.Electricity,Start=r.Start,End=r.Start+3600,Price=.123456789m,Source="CSV"};
        await importer.StorePrices([p],CancellationToken.None);p.Price=.2m;p.Source="EnergyZero";
        await importer.StorePrices([p],CancellationToken.None);
        Assert.Equal(.123456789m,(await db.Prices.AsNoTracking().SingleAsync()).Price);
    }
}
