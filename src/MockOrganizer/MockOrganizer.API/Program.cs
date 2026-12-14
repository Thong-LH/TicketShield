using TicketShield.AntiBot.Verification;
using Microsoft.EntityFrameworkCore;
using MockOrganizer.API.Data;
using MockOrganizer.API.Resale;
using MockOrganizer.API.AntiBotScoring;
using MockOrganizer.API.Gate;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);
var allowedOrigins = (builder.Configuration["Cors:AllowedOrigins"] ?? "http://localhost:3000,http://localhost:5173")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
var resaleEnabled = builder.Services.AddOrganizerResale(builder.Configuration);
if (resaleEnabled && builder.Environment.IsDevelopment()
    && !builder.Configuration.GetSection("Kestrel:Endpoints").Exists())
{
    var httpPort = builder.Configuration.GetValue("HttpPort", 5001);
    var grpcPort = builder.Configuration.GetValue("OrganizerResale:DevelopmentGrpcPort", 5004);
    builder.WebHost.ConfigureKestrel(k =>
    {
        k.Listen(System.Net.IPAddress.Loopback, httpPort, endpoint => endpoint.Protocols = HttpProtocols.Http1);
        k.Listen(System.Net.IPAddress.Loopback, grpcPort, endpoint => endpoint.Protocols = HttpProtocols.Http2);
    });
}

// Add services to the container.
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
    {
        policy.WithOrigins(allowedOrigins).AllowAnyMethod().AllowAnyHeader().WithExposedHeaders("Retry-After");
    });
});
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient("captcha", client => client.Timeout = TimeSpan.FromSeconds(10));
builder.Services.AddSingleton<TicketShield.AntiBot.Verification.ChallengeVerificationService>();
builder.Services.AddControllers()
    .AddJsonOptions(options =>
    {
        options.JsonSerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
    });
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// US-8.3 & US-8.4 (SCRUM-257, SCRUM-259, SCRUM-260): Cấu hình Anti-Bot, Policy Manager và Analytics Collector
builder.Services.Configure<AntiBotScoringOptions>(
    builder.Configuration.GetSection(AntiBotScoringOptions.SectionName));
builder.Services.AddSingleton<IAntiBotPolicyManager, AntiBotPolicyManager>();
builder.Services.AddSingleton<IAntiBotAnalyticsCollector, AntiBotAnalyticsCollector>();

builder.Services.AddSingleton<MockOrganizer.API.Services.ISessionTokenService, MockOrganizer.API.Services.SessionTokenService>();
builder.Services.AddSingleton<MockOrganizer.API.Services.IEventMediaStore, MockOrganizer.API.Services.EventMediaStore>();

// BE-PIPE-8.2.2 (SCRUM-252): Redis Sliding Window Counter cho burst_rate_10s và device_account_overlap
var redisConnectionString = builder.Configuration.GetValue<string>("Redis:ConnectionString") ?? "localhost:6379";
var redisEnabled = builder.Configuration.GetValue<bool>("Redis:Enabled", true);

builder.Services.AddSingleton<IConnectionMultiplexer>(sp =>
{
    if (!redisEnabled) return null!;
    try
    {
        var configuration = ConfigurationOptions.Parse(redisConnectionString);
        configuration.AbortOnConnectFail = false;
        configuration.ConnectTimeout = 1000;
        configuration.SyncTimeout = 1000;
        return ConnectionMultiplexer.Connect(configuration);
    }
    catch (Exception ex)
    {
        var logger = sp.GetService<ILogger<Program>>();
        logger?.LogWarning(ex, "Failed to connect to Redis at {Connection}. Will fallback to In-Memory Sliding Window.", redisConnectionString);
        return null!;
    }
});
builder.Services.AddSingleton<MockOrganizer.API.Services.IRedisSlidingWindowService, MockOrganizer.API.Services.RedisSlidingWindowService>();

// SCRUM-247: Chặn replay checkout bằng nonce dùng một lần (Redis SET NX, fallback In-Memory)
builder.Services.AddSingleton<MockOrganizer.API.Services.IReplayGuardService, MockOrganizer.API.Services.ReplayGuardService>();

// SCRUM-403: Bộ đếm vi phạm thống nhất và thang Cooldown lũy tiến (Technical Memo v5)
builder.Services.AddSingleton<IAntiBotViolationTracker, AntiBotViolationTracker>();

builder.Services.AddScoped<MockOrganizer.API.Services.IServerTransactionTelemetryService, MockOrganizer.API.Services.ServerTransactionTelemetryService>();

builder.Services.AddScoped<GateScanService>();
builder.Services.AddHttpClient<ITicketUsedNotifier, HttpTicketUsedNotifier>(client =>
{
    var coreBaseUrl = builder.Configuration["CoreWebhook:BaseUrl"] ?? "http://localhost:5003";
    client.BaseAddress = new Uri(coreBaseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(2);
});

builder.Services.AddHttpClient<IEventCancelledNotifier, HttpEventCancelledNotifier>(client =>
{
    var coreBaseUrl = builder.Configuration["CoreWebhook:BaseUrl"] ?? "http://localhost:5003";
    client.BaseAddress = new Uri(coreBaseUrl.TrimEnd('/') + "/");
    // Core winds down every resale of the event before it answers.
    client.Timeout = TimeSpan.FromSeconds(60);
});

builder.Services.AddHttpClient(MockOrganizer.API.Controllers.OrganizerDisputesController.CoreClientName, client =>
{
    var coreBaseUrl = builder.Configuration["CoreWebhook:BaseUrl"] ?? "http://localhost:5003";
    client.BaseAddress = new Uri(coreBaseUrl.TrimEnd('/') + "/");
    client.Timeout = TimeSpan.FromSeconds(15);
});

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? "Host=localhost;Port=5432;Database=organizer_db;Username=postgres;Password=12345";

builder.Services.AddDbContext<OrganizerDbContext>(options =>
    options.UseNpgsql(connectionString));

var app = builder.Build();
if (resaleEnabled)
{
    using var resaleScope = app.Services.CreateScope();
    try
    {
        await resaleScope.ServiceProvider.GetRequiredService<ResaleStore>().Database.MigrateAsync();
    }
    catch (Exception ex)
    {
        app.Logger.LogWarning(ex, "ResaleStore migration skipped or already applied.");
    }
    app.MapGrpcService<OrganizerResaleGrpcService>();
}

// Auto-migrate and seed database on startup (Zero-CLI needed for teammates)
using (var scope = app.Services.CreateScope())
{
    var services = scope.ServiceProvider;
    var logger = services.GetRequiredService<ILogger<Program>>();
    try
    {
        var dbContext = services.GetRequiredService<OrganizerDbContext>();
        // Startup:DataMode (env STARTUP__DATAMODE): Keep (default) keeps all data and only moves the
        // demo dates; Reset restores the demo data set like before.
        var keepExistingData = !string.Equals(app.Configuration["Startup:DataMode"], "Reset", StringComparison.OrdinalIgnoreCase);
        await OrganizerDatabaseSeeder.SeedOrganizerAsync(dbContext, keepExistingData: keepExistingData);
        if (resaleEnabled)
        {
            await DemoResaleBindingSeeder.SeedAsync(
                services.GetRequiredService<ResaleStore>(),
                services.GetRequiredService<ResaleOptions>());
        }
        logger.LogInformation("Organizer database auto-migrated and verified successfully (startup data mode: {Mode}).",
            keepExistingData ? "Keep" : "Reset");
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "An error occurred while auto-migrating Organizer database.");
    }
}

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

app.UseCors();
app.UseMiddleware<CooldownStoreErrorMiddleware>();
app.UseAuthorization();
app.MapControllers();

app.MapGet("/", () => Results.Content(MockOrganizer.API.Portal.PortalHtml.Html, "text/html"));
app.MapGet("/portal", () => Results.Content(MockOrganizer.API.Portal.PortalHtml.Html, "text/html"));

app.Run();
