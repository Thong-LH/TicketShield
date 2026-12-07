using MediatR;
using Microsoft.EntityFrameworkCore;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Application.Common.Models;
using TicketShield.Application.Features.Admin.Organizers.Models;
using TicketShield.Domain.Exceptions;

namespace TicketShield.Application.Features.Admin.Organizers.Commands.UpdateOrganizerConnection;

public class UpdateOrganizerConnectionCommandHandler(
    ITicketShieldDbContext dbContext,
    IOrganizerGatewayResolver gatewayResolver)
    : IRequestHandler<UpdateOrganizerConnectionCommand, ApiResponse<AdminOrganizerDto>>
{
    public async Task<ApiResponse<AdminOrganizerDto>> Handle(
        UpdateOrganizerConnectionCommand request,
        CancellationToken ct)
    {
        var organizer = await dbContext.Organizers
            .Include(o => o.Events)
            .FirstOrDefaultAsync(o => o.Id == request.Id, ct);

        if (organizer == null)
        {
            throw new NotFoundException($"Organizer not found with ID '{request.Id}'.");
        }

        var requestedApiBaseUrl = request.ApiBaseUrl?.Trim();
        var requestedGrpcEndpoint = request.GrpcEndpoint?.Trim();
        var endpointChanged =
            !string.Equals(organizer.ApiBaseUrl, requestedApiBaseUrl, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(organizer.GrpcEndpoint, requestedGrpcEndpoint, StringComparison.OrdinalIgnoreCase);

        // If endpoint changed, invalidate old channel in resolver cache.
        if (!string.IsNullOrWhiteSpace(organizer.GrpcEndpoint) && endpointChanged)
        {
            gatewayResolver.InvalidateChannel(organizer.GrpcEndpoint);
        }

        organizer.Name = request.Name.Trim();
        organizer.ContactPhone = request.ContactPhone?.Trim();
        organizer.TaxCode = request.TaxCode?.Trim();
        organizer.ContactPerson = request.ContactPerson?.Trim();
        organizer.ApiBaseUrl = requestedApiBaseUrl;
        organizer.GrpcEndpoint = requestedGrpcEndpoint;
        organizer.WebhookUrl = request.WebhookUrl?.Trim();
        organizer.Status = request.Status;
        // Connection state is server-owned. Changing an endpoint requires a fresh Ping/Sync;
        // otherwise retain the last verified state instead of trusting a client-supplied value.
        if (endpointChanged)
        {
            organizer.ConnectionStatus = "PENDING";
            organizer.LastPingAt = null;
            organizer.LastPingLatencyMs = null;
        }
        organizer.UpdatedAt = DateTimeOffset.UtcNow;

        if (!string.IsNullOrWhiteSpace(request.WebhookSecretKey))
        {
            organizer.WebhookSecretKey = request.WebhookSecretKey.Trim();
        }

        await dbContext.SaveChangesAsync(ct);

        var dto = new AdminOrganizerDto(
            organizer.Id,
            organizer.Name,
            organizer.OfficialEmail,
            organizer.ContactPhone,
            organizer.TaxCode,
            organizer.ContactPerson,
            organizer.Status,
            organizer.ApiBaseUrl,
            organizer.GrpcEndpoint,
            organizer.WebhookUrl,
            organizer.WebhookSecretKey,
            organizer.ConnectionStatus,
            organizer.Events.Count,
            organizer.LastPingAt,
            organizer.LastPingLatencyMs,
            organizer.LastCatalogSyncedAt,
            organizer.CreatedAt,
            organizer.UpdatedAt
        );

        return ApiResponse<AdminOrganizerDto>.SuccessResponse(dto, "Organizer connection updated successfully.");
    }
}
