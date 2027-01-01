using EnergyCompare.Data;
using EnergyCompare.Domain;
using Microsoft.EntityFrameworkCore;

namespace EnergyCompare.Services;

public sealed class ImportWorker(IServiceScopeFactory scopes, ILogger<ImportWorker> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Queue lives in SQLite, so the HTTP request can return immediately.
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDb>();
                var importer = scope.ServiceProvider.GetRequiredService<Importer>();
                var settings = await db.Settings.SingleAsync(stoppingToken);
                var run = await db.Imports.Where(x => x.Status == "Queued").OrderBy(x => x.Id).FirstOrDefaultAsync(stoppingToken);
                if (run is null && settings.AutomaticSync)
                {
                    // Refresh only the recent 8 days. Initial historical backfill
                    // remains a conscious manual action.
                    var utcDay = DateTime.UtcNow.Date;
                    var last = await db.Imports.Where(x => x.Kind == "Automatic" && x.StartedUtc >= utcDay)
                        .AnyAsync(stoppingToken);
                    if (!last)
                    {
                        run = new ImportRun { Kind = "Automatic", From = DutchTime.Today.AddDays(-8), ToExclusive = DutchTime.Today };
                        db.Imports.Add(run);
                        await db.SaveChangesAsync(stoppingToken);
                    }
                }
                if (run is null) { await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken); continue; }
                run.Status = "Running";
                run.StartedUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(stoppingToken);
                try
                {
                    if (run.Kind == "P1") await importer.ImportP1(run, settings, stoppingToken);
                    else if (run.Kind == "Prices") await importer.ImportPrices(run, settings, stoppingToken);
                    else if (run.Kind == "Automatic")
                    {
                        await importer.ImportP1(run, settings, stoppingToken);
                        var p1Message = run.Message;
                        var p1Status = run.Status;
                        // Use a separate import row for the price progress.
                        db.Imports.Add(new ImportRun { Kind = "Prices", From = run.From, ToExclusive = run.ToExclusive });
                        run.Message = p1Message + " Prijsupdate ingepland.";
                        run.Status = p1Status;
                    }
                    else throw new ArgumentException("Onbekend importtype.");
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // Do not log request URLs/tokens or raw private P1 data.
                    run.Status = "Failed";
                    run.Message = ex is ArgumentException or FormatException ? ex.Message : "Import mislukt; controleer instellingen en bereikbaarheid.";
                    log.LogWarning("Import {Id} mislukt ({ErrorType}).", run.Id, ex.GetType().Name);
                }
                run.FinishedUtc = DateTime.UtcNow;
                await db.SaveChangesAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                log.LogError("Importworker fout ({Type}); opnieuw proberen.", e.GetType().Name);
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
            }
        }
    }
}
