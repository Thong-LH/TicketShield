using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Hosting;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Infrastructure.Messaging;
using TicketShield.Infrastructure.Persistence;

namespace TicketShield.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddInfrastructure(
        this IServiceCollection services, IConfiguration configuration, IHostEnvironment? environment = null)
    {
        var connectionString = configuration.GetConnectionString("DefaultConnection") 
            ?? "Host=localhost;Port=5432;Database=ticketshield_db;Username=postgres;Password=postgres";

        services.AddDbContext<TicketShieldDbContext>(options =>
            options.UseNpgsql(connectionString));

        services.AddScoped<ITicketShieldDbContext>(provider =>
            provider.GetRequiredService<TicketShieldDbContext>());

        // Notification & Template Services (Sprint MF-03)
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<IEmailTemplateService, Services.EmailTemplateService>();
        services.AddScoped<ISmtpMailSender, Services.SmtpClientMailSender>();
        services.AddScoped<Services.SmtpEmailService>();
        services.AddScoped<IEmailService>(sp => sp.GetRequiredService<Services.SmtpEmailService>());
        services.AddScoped<ITrackedEmailService>(sp => sp.GetRequiredService<Services.SmtpEmailService>());
        if (configuration.GetValue<bool?>("EmailRetry:WorkerEnabled") ?? true)
        {
            services.AddHostedService<Workers.EmailRetryWorker>();
        }
        // Dynamic Resale Fee Services (BE-CORE-2.6.2)
        services.AddMemoryCache();
        services.AddScoped<ISystemSettingRepository, Persistence.Repositories.SystemSettingRepository>();
        services.AddScoped<IResaleFeeCalculator, Services.DynamicResaleFeeCalculator>();
        services.AddScoped<IEscrowBufferSettings, Services.EscrowBufferSettings>();

        // VietQR Service (BE-CORE-3.1.2)
        services.AddSingleton<IVietQrService, Services.VietQrService>();

        // Atomic escrow handoff between settlement and dispute (SCRUM-179)
        services.AddScoped<IEscrowSettlementCas, Services.EscrowSettlementCas>();

        services.AddScoped<IEscrowPayoutSettler, Services.EscrowPayoutSettler>();
        services.AddScoped<IPayoutReportApplier, Services.PayoutReportApplier>();
        services.AddScoped<IPayoutRetryService, Services.PayoutRetryService>();
        services.AddSingleton<IPayoutRetrySchedule, Services.ConfiguredPayoutRetrySchedule>();
        services.AddScoped<IAdminAlertService, Services.AdminAlertService>();
        services.AddDisputeEvidenceStore(configuration);

        // Media Storage Service (Cloudinary - Epic 15)
        var cloudinaryOpts = configuration.GetSection(Services.CloudinaryOptions.SectionName).Get<Services.CloudinaryOptions>()
            ?? new Services.CloudinaryOptions();
        services.AddSingleton(cloudinaryOpts);
        services.AddHttpClient(Services.CloudinaryStorageService.HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddScoped<IStorageService, Services.CloudinaryStorageService>();
        services.AddHttpClient(Services.CloudinaryStorageService.SupportImageClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(10);
            client.MaxResponseContentBufferSize = TicketShield.Application.Features.Disputes.DisputeEvidenceImages.MaxBytes;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
        services.AddHttpClient<ISettlementClient, Services.HttpSettlementClient>(client =>
        {
            var baseUrl = configuration["Settlement:BaseUrl"] ?? "http://localhost:5005";
            client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
        });
        // D15: every SePay webhook is checked against SePay's own API before its money is used.
        services.AddHttpClient<ISePayTransactionVerifier, Services.SePayTransactionVerifier>(client =>
        {
            var baseUrl = configuration["SePay:ApiBaseUrl"];
            client.BaseAddress = new Uri(string.IsNullOrWhiteSpace(baseUrl)
                ? Services.SePayTransactionVerifier.DefaultBaseUrl
                : baseUrl.TrimEnd('/') + "/");
            client.Timeout = TimeSpan.FromSeconds(10);
        });
        services.AddHttpClient<IGateAccessLogClient, Services.HttpGateAccessLogClient>(client =>
        {
            var baseUrl = configuration["Organizer:BaseUrl"] ?? "http://localhost:5001";
            client.BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/");
        });
        services.AddSingleton<Workers.PayoutOutboxDispatcher>();
        services.AddHostedService(provider => provider.GetRequiredService<Workers.PayoutOutboxDispatcher>());
        services.AddSingleton<Workers.DisputeHarvestWorker>();
        services.AddHostedService(provider => provider.GetRequiredService<Workers.DisputeHarvestWorker>());
        // BR-D06: 48-hour warning and 72-hour automatic decision of open disputes (tests drive it by hand).
        if (Workers.DisputeAutoResolveWorker.Enabled(configuration))
        {
            services.AddHostedService<Workers.DisputeAutoResolveWorker>();
        }

        services.AddHostedService<Workers.AutomaticSettlementWorker>();
        services.AddHostedService<Workers.StuckSettlementWorker>();
        // BR-E06: a failed payout is retried every hour, never given up (tests that drive it by hand turn it off).
        if (Services.PayoutRetrySettings.WorkerEnabled(configuration))
        {
            services.AddHostedService<Workers.PayoutRetryWorker>();
        }

        // BR-E07: unmatched transfers go back to the sender after 72 hours (tests drive it by hand).
        if (Workers.IncomingTransferWorker.Enabled(configuration))
        {
            services.AddHostedService<Workers.IncomingTransferWorker>();
        }

        // Shared Support Auto-Close Policy (72h default + fixed UTC rollout anchor)
        services.AddSingleton<ISupportAutoClosePolicy, TicketShield.Application.Features.Support.SupportAutoClosePolicy>();

        // Auto-close Resolved support requests after inactivity window (tests can turn it off or drive it directly).
        if (Workers.SupportAutoCloseWorker.Enabled(configuration))
        {
            services.AddHostedService<Workers.SupportAutoCloseWorker>();
        }

        // Auto-Release Expired 10-Minute Listing Holds (BE-CORE-3.1.5 / BE-CORE-5.2.3)
        services.AddHostedService<Workers.ExpiredHoldReleaseWorker>();
        // BR-L04 / LST-19: at the resale cutoff listings still on sale expire and their organizer tickets unlock.
        if (configuration.GetValue<bool?>("ResaleCutoff:WorkerEnabled") ?? true)
        {
            services.AddHostedService<Workers.ResaleCutoffExpiryWorker>();
        }
        // LST-19: keep event dates / deadlines in step with the organizer without a manual "Sync".
        if (Workers.OrganizerCatalogSyncWorker.Enabled(configuration))
        {
            services.AddHostedService<Workers.OrganizerCatalogSyncWorker>();
        }
        // Refunds are simulated the same way payouts are: no real bank call, so the worker runs in every
        // environment. Without it an approved refund stays RefundQueued forever. On unless the flag says
        // false (tests that drive refunds by hand turn it off).
        if (configuration.GetValue<bool?>("Refunds:SimulateQueuedRefunds") ?? true)
        {
            services.AddHostedService<Workers.SimulatedRefundWorker>();
        }

        // GenAI Ticket Copilot (US-13.4, SCRUM-385..387)
        services.Configure<Services.Copilot.AiAssistantOptions>(
            configuration.GetSection(Services.Copilot.AiAssistantOptions.SectionName));
        services.AddSingleton<IPromptSanitizer, Services.Copilot.PromptSanitizer>();
        services.AddHttpClient<ITicketCopilotService, Services.Copilot.TicketCopilotService>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(30);
        });

        // Event Bus (RabbitMQ + MassTransit)
        services.AddEventBus(configuration);

        return services;
    }

    // Đủ 3 khoá Cloudinary → Cloudinary; trống cả 3 → ổ đĩa; thiếu một phần → dừng khởi động (SCRUM-268).
    public static IServiceCollection AddDisputeEvidenceStore(this IServiceCollection services, IConfiguration configuration)
    {
        var cloudinary = configuration.GetSection(Services.CloudinaryOptions.SectionName).Get<Services.CloudinaryOptions>()
            ?? new Services.CloudinaryOptions();
        var keys = new (string Name, string Value)[]
        {
            ("Cloudinary:CloudName", cloudinary.CloudName),
            ("Cloudinary:ApiKey", cloudinary.ApiKey),
            ("Cloudinary:ApiSecret", cloudinary.ApiSecret)
        };
        var missing = keys.Where(key => string.IsNullOrWhiteSpace(key.Value)).Select(key => key.Name).ToList();

        if (missing.Count == 0)
        {
            services.AddHttpClient(Services.CloudinaryEvidenceFileStore.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(10))
                .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
            services.AddSingleton<IDisputeEvidenceFileStore>(provider =>
            {
                var logger = provider.GetService<ILogger<Services.CloudinaryEvidenceFileStore>>()
                    ?? NullLogger<Services.CloudinaryEvidenceFileStore>.Instance;
                logger.LogInformation("Ảnh bằng chứng khiếu nại lưu trên Cloudinary, cloud {CloudName}.", cloudinary.CloudName);
                return new Services.CloudinaryEvidenceFileStore(cloudinary, provider.GetRequiredService<IHttpClientFactory>(), logger);
            });
            return services;
        }

        if (missing.Count < keys.Length)
        {
            throw new InvalidOperationException("Thiếu cấu hình Cloudinary: " + string.Join(", ", missing));
        }

        services.AddSingleton<IDisputeEvidenceFileStore>(provider =>
        {
            var path = configuration["DisputeEvidence:StoragePath"];
            if (string.IsNullOrWhiteSpace(path))
            {
                path = Path.Combine(AppContext.BaseDirectory, "dispute-evidence");
            }

            provider.GetService<ILogger<Services.DisputeEvidenceFileStore>>()
                ?.LogInformation("Ảnh bằng chứng khiếu nại lưu xuống ổ đĩa tại {Path}.", path);
            return new Services.DisputeEvidenceFileStore(path);
        });

        return services;
    }
}
