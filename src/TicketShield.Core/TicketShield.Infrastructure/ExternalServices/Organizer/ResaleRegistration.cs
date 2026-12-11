using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Contracts.Organizer.V1;
using TicketShield.Infrastructure.ExternalServices.Organizer;
using TicketShield.Infrastructure.Services;

namespace TicketShield.Infrastructure.Resale;

public static class ResaleRegistration
{
    public static bool AddCoreResale(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        var options = configuration.GetSection("OrganizerGrpc").Get<OrganizerConnectionOptions>() ?? new();
        if (configuration.GetValue<int?>("Resale:AbandonedVerificationMinutes") is int abandonedMinutes && abandonedMinutes > 0)
        {
            options.AbandonedVerificationMinutes = abandonedMinutes;
        }
        if (!options.Enabled)
        {
            return false;
        }

        if (!Uri.TryCreate(options.Address, UriKind.Absolute, out var uri) ||
            !(uri.Scheme == "https" || ((environment.IsDevelopment() || options.AllowUnencryptedHttp2) && uri.Scheme == "http")) ||
            !string.IsNullOrEmpty(uri.UserInfo) || options.ApiKey.Length < 32 || options.HmacKey.Length < 32 ||
            !Guid.TryParseExact(options.OrganizerId, "D", out _) || options.DeadlineSeconds is < 1 or > 120)
        {
            throw new InvalidOperationException("OrganizerGrpc requires TLS (or an explicit private-network HTTP/2 opt-in), identity, keys (32+ characters) and a bounded deadline.");
        }

        AppContext.SetSwitch("System.Net.Http.SocketsHttpHandler.Http2UnencryptedSupport", true);
        services.AddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        services.AddGrpcClient<OrganizerResaleService.OrganizerResaleServiceClient>(c => c.Address = uri);

        // Đăng ký Dynamic Gateway Resolver & External Gateway
        services.AddScoped<IOrganizerGatewayResolver, OrganizerGatewayResolver>();
        services.AddScoped<IOrganizerGateway, OrganizerGateway>();
        services.AddScoped<OrganizerGateway>();

        // Đăng ký Application Service
        services.AddScoped<ITicketVerificationService, TicketVerificationService>();
        services.AddScoped<TicketVerificationService>();

        // Đăng ký Background Reconciliation Worker
        services.AddHostedService<ResaleRecoveryWorker>();

        // BR-E08: orders whose ticket transfer had no clear answer are settled by asking the organizer again.
        services.AddScoped<IOrganizerTransferReconciler, OrganizerTransferReconciler>();
        services.AddScoped<ITransferReviewService, TransferReviewService>();
        if (TransferReviewSettings.WorkerEnabled(configuration))
        {
            services.AddHostedService<Workers.TransferReviewWorker>();
        }
        return true;
    }
}

public sealed class ResaleRecoveryWorker(IServiceScopeFactory scopes) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            using var scope = scopes.CreateScope();
            try
            {
                var service = scope.ServiceProvider.GetRequiredService<ITicketVerificationService>();
                await service.RecoverPending(stoppingToken);
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                // Durable state retains the next retry. Never log secret-bearing payloads.
            }
        }
    }
}
