using System.Text.Json.Serialization;
using EnergyCompare.Data;
using EnergyCompare.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddRazorPages();
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
var connection = builder.Configuration.GetConnectionString("Default") ?? "Data Source=data/energycompare.db";
var cs = new SqliteConnectionStringBuilder(connection);
if (cs.DataSource != ":memory:")
{
    var parent = Path.GetDirectoryName(Path.GetFullPath(cs.DataSource));
    if (parent is not null) Directory.CreateDirectory(parent);
}
builder.Services.AddDbContext<AppDb>(o => o.UseSqlite(connection));
builder.Services.AddHttpClient<P1MonitorClient>(c => c.Timeout = TimeSpan.FromMinutes(3))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddHttpClient<EnergyZeroClient>(c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddHttpClient<EntsoeClient>(c => c.Timeout = TimeSpan.FromSeconds(30));
builder.Services.AddScoped<Importer>();
builder.Services.AddHostedService<ImportWorker>();
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options => options.MultipartBodyLengthLimit = 20_000_000);
var app = builder.Build();
using (var scope = app.Services.CreateScope())
    await scope.ServiceProvider.GetRequiredService<AppDb>().InitializeAsync();

app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["X-Frame-Options"] = "DENY";
    context.Response.Headers["Content-Security-Policy"] = "default-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; script-src 'self'; connect-src 'self'; frame-ancestors 'none'; base-uri 'self'; form-action 'self'";
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) &&
            context.Request.Headers["X-EnergyCompare"] != "1")
        {
            context.Response.StatusCode = 403;
            await context.Response.WriteAsJsonAsync(new { error = "Ongeldige aanvraag." });
            return;
        }
    }
    try { await next(); }
    catch (Exception ex) when (ex is ArgumentException or FormatException or System.Text.Json.JsonException or BadHttpRequestException)
    {
        if (context.Response.HasStarted) throw;
        context.Response.StatusCode = 400;
        await context.Response.WriteAsJsonAsync(new { error = ex.Message });
    }
});
app.UseStaticFiles();
app.MapRazorPages();
app.MapEnergyApi();
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.Run();

public partial class Program { }
