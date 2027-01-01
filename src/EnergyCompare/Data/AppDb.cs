using EnergyCompare.Domain;
using Microsoft.EntityFrameworkCore;

namespace EnergyCompare.Data;

public sealed class AppDb(DbContextOptions<AppDb> options) : DbContext(options)
{
    public DbSet<ConsumptionInterval> Consumption => Set<ConsumptionInterval>();
    public DbSet<MarketPrice> Prices => Set<MarketPrice>();
    public DbSet<Contract> Contracts => Set<Contract>();
    public DbSet<FeedInTier> FeedInTiers => Set<FeedInTier>();
    public DbSet<TaxRate> TaxRates => Set<TaxRate>();
    public DbSet<GridFee> GridFees => Set<GridFee>();
    public DbSet<AppSettings> Settings => Set<AppSettings>();
    public DbSet<ImportRun> Imports => Set<ImportRun>();
    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<ConsumptionInterval>().HasKey(x => new { x.Minutes, x.Start });
        b.Entity<MarketPrice>().HasKey(x => new { x.Kind, x.Start, x.End });
        b.Entity<MarketPrice>().HasIndex(x => x.Start);
        b.Entity<Contract>().HasMany(x => x.FeedInTiers).WithOne()
            .HasForeignKey(x => x.ContractId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<TaxRate>().HasKey(x => x.Year);
        b.Entity<GridFee>().HasKey(x => x.Year);
        b.Entity<AppSettings>().HasKey(x => x.Id);
    }

    public async Task InitializeAsync()
    {
        await Database.EnsureCreatedAsync();
        await Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;");
        if (!await Settings.AnyAsync()) Settings.Add(new AppSettings());
        var years = await TaxRates.Select(x => x.Year).ToListAsync();
        foreach (var tax in DefaultTaxes.All())
            if (!years.Contains(tax.Year)) TaxRates.Add(tax);
        foreach (var run in await Imports.Where(x => x.Status == "Queued" || x.Status == "Running").ToListAsync())
        {
            run.Status = "Interrupted";
            run.Message = "Applicatie herstart; import kan veilig opnieuw worden uitgevoerd.";
            run.FinishedUtc = DateTime.UtcNow;
        }
        await SaveChangesAsync();
    }
}

public static class DefaultTaxes
{
    // Private household standard energy tax rates, excluding VAT.
    // 2026/27 Eindejaarsbericht Financiën (tables 7–8) and Rijksoverheid.
    // Source details also documented in README.
    public static TaxRate[] All() =>
    [
        new() { Year = 2026, ElectricityFirst = .09161m, ElectricitySecond = .06671m,
            ElectricityThird = .03735m, ElectricityFourth = .00379m,
            GasFirst = .60066m, GasSecond = .33085m, GasThird = .21396m, GasFourth = .05313m,
            Reduction = 519.80m, NetMetering = true, Source = "Eindejaarsbericht financiën 2027, tabellen 7 en 8 (2026)" },
        new() { Year = 2027, ElectricityFirst = .08802m, ElectricitySecond = .06782m,
            ElectricityThird = .03779m, ElectricityFourth = .00383m,
            GasFirst = .61628m, GasSecond = .35010m, GasThird = .22848m, GasFourth = .05444m,
            Reduction = 519.58m, NetMetering = false, Source = "Staatscourant 2026, 41510 / Eindejaarsbericht financiën 2027" }
    ];
}
