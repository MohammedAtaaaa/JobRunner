using JobRunner.Api.Data;
using JobRunner.Api.Demo;
using JobRunner.Api.Workers;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Container hosts (Render included) hand the app a port to listen on.
var port = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrWhiteSpace(port))
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

builder.Services.AddControllers();
builder.Services.AddOpenApi();

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseNpgsql(ConnectionString.FromConfiguration(builder.Configuration)));

// Demo mode is off unless JobRunner:Demo:Enabled is set to true.
var demo = builder.Configuration.GetSection(DemoOptions.SectionName).Get<DemoOptions>() ?? new DemoOptions();

builder.Services.AddSingleton(demo);
builder.Services.AddSingleton<DemoWorkerControl>();
builder.Services.AddSingleton<DemoRateLimiter>();

if (demo.Enabled)
    builder.Services.AddHostedService<DemoSeeder>();

builder.Services.AddHostedService<JobWorker>();
builder.Services.AddHostedService<RecurringScheduler>();

var app = builder.Build();

// The app is only reachable through the host's proxy, which is not in the default known-proxy
// list, so trust the forwarded client address. The global caps in DemoRateLimiter are the
// backstop if someone spoofs X-Forwarded-For.
var forwarded = new ForwardedHeadersOptions
{
    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto
};
forwarded.KnownIPNetworks.Clear();
forwarded.KnownProxies.Clear();
app.UseForwardedHeaders(forwarded);

if (app.Configuration.GetValue("JobRunner:AutoMigrate", false))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    await db.Database.MigrateAsync();
}

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

if (demo.Enabled)
{
    app.Logger.LogWarning(
        "PUBLIC DEMO IS ON: /demo/* is reachable and POST /jobs, POST /recurring and dashboard retry are locked.");
}

app.UseAuthorization();
app.MapControllers();
app.MapGet("/", () => Results.Redirect("/dashboard"));
app.Run();
