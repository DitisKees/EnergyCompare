using EnergyCompare.Data;
using EnergyCompare.Domain;
using Xunit;

namespace EnergyCompare.Tests;

public sealed class CalculatorTests
{
    private static readonly TaxRate Tax27 = DefaultTaxes.All().Single(t => t.Year == 2027);
    private static readonly TaxRate Tax26 = DefaultTaxes.All().Single(t => t.Year == 2026);
    private static readonly GridFee ZeroGrid = new() { Year = 2027 };
    private static Period OneDay => new(new DateOnly(2026, 1, 1), new DateOnly(2026, 1, 2));
    private static Profile ProfileWith(Period period, decimal import, decimal export, decimal gas, bool missing = false, bool minute = false)
    {
        var rows = new List<ConsumptionInterval>();
        for (long t = period.Start; t < period.End; t += 3600)
        {
            if (missing && t == period.Start) continue;
            var first = t == period.Start;
            rows.Add(new() { Start=t, Minutes=60, ImportKwh=first?import:0, ExportKwh=first?export:0, GasM3=first?gas:0, LowImportKwh=first?import:0 });
            if (minute && first)
                for(int i=0;i<60;i++) rows.Add(new() { Start=t+i*60, Minutes=1,
                    ImportKwh=i==0?import:0, ExportKwh=i==15?export:0 });
        }
        return Profile.Create(period, rows);
    }
    private static Contract Fixed() => new()
    {
        Name="Vast", ElectricityMode=TariffMode.Fixed, GasMode=TariffMode.Fixed,
        ElectricityRate=.15m, GasRate=.50m, ElectricityBasis=RateBasis.ExcludingVatAndTax, GasBasis=RateBasis.ExcludingVatAndTax,
        ExportRate=.06m, ExportMode=ExportMode.Fixed
    };
    private static CalculationResult Calc(Contract c, Profile profile, MarketPrice[]? prices = null, TaxRate? tax = null,
        GridFee? grid = null, decimal scenario = 0m, bool bonus = true) =>
        new Calculator().Calculate(c, profile, new PriceBook(prices ?? []), tax ?? Tax27, Tax27, grid ?? ZeroGrid, scenario, 0, bonus);
    private static void EqualMoney(decimal expected, decimal actual) => Assert.Equal(expected, actual, 8);

    [Fact]
    public void Fixed2027_UsesGrossImportAndSeparateExport()
    {
        var p=ProfileWith(OneDay,10,4,3);
        var r=Calc(Fixed(),p);
        Assert.True(r.Valid);
        EqualMoney(10*.15m*1.21m,r.Cost!.Electricity);
        EqualMoney(3*.50m*1.21m,r.Cost.Gas);
        EqualMoney(10*Tax27.ElectricityFirst*1.21m,r.Cost.ElectricityTax);
        EqualMoney(4*.06m,r.Cost.ExportCompensation);
    }

    [Fact]
    public void AllInQuote_IsNotTaxedTwice()
    {
        var c=Fixed();c.ElectricityBasis=RateBasis.AllIn;c.ElectricityRate=(.15m+Tax27.ElectricityFirst)*1.21m;
        var r=Calc(c,ProfileWith(OneDay,10,0,0));
        Assert.True(r.Valid);
        EqualMoney(10*c.ElectricityRate,r.Cost!.Electricity+r.Cost.ElectricityTax);
    }

    [Fact]
    public void Fixed2026_AnnualNettingAndExcessCompensation()
    {
        var c=Fixed();
        var r=Calc(c,ProfileWith(OneDay,10,12,0),tax:Tax26);
        Assert.True(r.Valid);
        EqualMoney(0,r.Cost!.Electricity);
        EqualMoney(0,r.Cost.ElectricityTax);
        EqualMoney(2*.06m,r.Cost.ExportCompensation);
    }

    [Fact]
    public void DynamicQuarterUsesMeasuredDistribution_AndNegativePrices()
    {
        var c=Fixed();c.ElectricityMode=TariffMode.DynamicQuarter;c.ElectricityMarkup=.02m;c.ExportMode=ExportMode.MarketMinusFee;c.ExportMarkup=.01m;
        var p=ProfileWith(OneDay,4,2,0,minute:true);
        var prices=new[] {-.10m,.20m,.50m,.90m}.Select((a,i)=>new MarketPrice
            {Kind=EnergyKind.Electricity,Start=OneDay.Start+i*900,End=OneDay.Start+(i+1)*900,Price=a}).ToArray();
        var result=Calc(c,p,prices);
        Assert.True(result.Valid);
        Assert.Equal(0,result.EstimatedQuarterHours);
        EqualMoney(4*(-.10m+.02m)*1.21m,result.Cost!.Electricity);
        EqualMoney(2*(.20m-.01m),result.Cost.ExportCompensation);
    }

    [Fact]
    public void DynamicQuarterUsesUniformEstimateWhenOnlyHourAvailable()
    {
        var c=Fixed();c.ElectricityMode=TariffMode.DynamicQuarter;
        var p=ProfileWith(OneDay,4,0,0);
        var prices=new[] {0m,.2m,.4m,.6m}.Select((a,i)=>new MarketPrice{Kind=EnergyKind.Electricity,
            Start=OneDay.Start+i*900,End=OneDay.Start+(i+1)*900,Price=a}).ToArray();
        var r=Calc(c,p,prices);
        Assert.True(r.Valid);
        Assert.Equal(1,r.EstimatedQuarterHours);
        EqualMoney(4*.3m*1.21m,r.Cost!.Electricity);
    }

    [Fact]
    public void ScenarioOnlyChangesMarketComponent()
    {
        var c=Fixed();c.ElectricityMode=TariffMode.DynamicHour;c.ElectricityMarkup=.03m;c.ExportMode=ExportMode.MarketMinusFee;c.ExportMarkup=.02m;
        var p=ProfileWith(OneDay,10,4,0);
        MarketPrice[] prices=[new(){Kind=EnergyKind.Electricity,Start=OneDay.Start,End=OneDay.Start+3600,Price=.20m}];
        var r=Calc(c,p,prices,scenario:50);
        Assert.True(r.Valid);
        EqualMoney(10*(.30m+.03m)*1.21m,r.Cost!.Electricity);
        EqualMoney(4*(.30m-.02m),r.Cost.ExportCompensation);
        EqualMoney(10*Tax27.ElectricityFirst*1.21m,r.Cost.ElectricityTax);
    }

    [Fact]
    public void GasBeforeSixUsesPreviousGasDay()
    {
        var c=Fixed();c.GasMode=TariffMode.DynamicDay;c.GasMarkup=.10m;
        var before=DutchTime.At(OneDay.From.AddDays(-1),6);
        var after=DutchTime.At(OneDay.From,6);
        MarketPrice[] prices=[new(){Kind=EnergyKind.Gas,Start=before,End=after,Price=.4m},
            new(){Kind=EnergyKind.Gas,Start=after,End=DutchTime.At(OneDay.From.AddDays(1),6),Price=.8m}];
        var r=Calc(c,ProfileWith(OneDay,0,0,5),prices);
        Assert.True(r.Valid);
        EqualMoney(5*(.4m+.1m)*1.21m,r.Cost!.Gas);
    }

    [Fact]
    public void MissingUsageOrPriceBlocksComparison()
    {
        var r=Calc(Fixed(),ProfileWith(OneDay,2,0,0,missing:true));
        Assert.False(r.Valid);Assert.Null(r.Cost);
        var dynamic=Fixed();dynamic.ElectricityMode=TariffMode.DynamicHour;
        r=Calc(dynamic,ProfileWith(OneDay,2,0,0));
        Assert.False(r.Valid);Assert.Null(r.Cost);
    }

    [Fact]
    public void QuarterPricesMustExistAfterMarketSwitch()
    {
        var c=Fixed();c.ElectricityMode=TariffMode.DynamicQuarter;
        MarketPrice[] prices=[new(){Kind=EnergyKind.Electricity,Start=OneDay.Start,End=OneDay.Start+3600,Price=.2m}];
        Assert.False(Calc(c,ProfileWith(OneDay,2,0,0),prices).Valid);
    }

    [Fact]
    public void GridFeesStaffelAndBonusAreAnnualAndNotMultipliedByUsage()
    {
        var p=new Period(new DateOnly(2026,1,1),new DateOnly(2027,1,1));
        var c=Fixed();c.FeedInTiers=[new(){FromKwh=0,AnnualFee=0},new(){FromKwh=1000,AnnualFee=100},new(){FromKwh=2000,AnnualFee=200}];
        c.ElectricityMonthlyFee=10;c.GasMonthlyFee=5;c.ElectricityBonus=100;c.GasBonus=50;
        var grid=new GridFee{Year=2027,ElectricityAnnual=400,GasAnnual=250};
        var r=Calc(c,ProfileWith(p,1500,1500,500),grid:grid);
        Assert.True(r.Valid);
        EqualMoney(120,r.Cost!.FixedElectricity);EqualMoney(60,r.Cost.FixedGas);
        EqualMoney(100,r.Cost.ExportCost);EqualMoney(400,r.Cost.GridElectricity);
        EqualMoney(250,r.Cost.GridGas);EqualMoney(150,r.Cost.Bonus);
        EqualMoney(r.Cost.Total,r.Months.Sum(m=>m.Cost.Total));
        EqualMoney(0,Calc(c,ProfileWith(p,1500,1500,500),grid:grid,bonus:false).Cost!.Bonus);
    }

    [Fact]
    public void MissingGridPreventsFullBill()
    {
        var r=new Calculator().Calculate(Fixed(),ProfileWith(OneDay,1,0,0),new PriceBook([]),Tax27,Tax27,null,0,0,true);
        Assert.False(r.Valid);
    }

    [Fact]
    public void TaxBandsAndDst()
    {
        EqualMoney(10_000*Tax27.ElectricityFirst+100*Tax27.ElectricitySecond,Calculator.ElectricityTax(10100,Tax27));
        var spring=new Period(new DateOnly(2026,3,29),new DateOnly(2026,3,30));
        var autumn=new Period(new DateOnly(2026,10,25),new DateOnly(2026,10,26));
        Assert.Equal(23,spring.Hours);Assert.Equal(25,autumn.Hours);
        Assert.Equal(25,ProfileWith(autumn,1,0,0).Quality.MeasuredHours);
    }
}
