using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using TicketShield.Domain.Entities;

namespace TicketShield.Application.Common.Interfaces;

public interface ITicketShieldDbContext
{
    DbSet<Organizer> Organizers { get; }
    DbSet<Event> Events { get; }
    DbSet<TicketTier> TicketTiers { get; }
    DbSet<Ticket> Tickets { get; }
    DbSet<ResaleListing> ResaleListings { get; }
    DbSet<EscrowTransaction> EscrowTransactions { get; }
    DbSet<EscrowTransactionListing> EscrowTransactionListings { get; }
    DbSet<PayoutTransaction> PayoutTransactions { get; }
    DbSet<OutboxMessage> OutboxMessages { get; }
    DbSet<Dispute> Disputes { get; }
    DbSet<DisputeEvidence> DisputeEvidences { get; }
    DbSet<DisputeMessage> DisputeMessages { get; }
    DbSet<SystemSetting> SystemSettings { get; }
    DbSet<Commission> Commissions { get; }
    DbSet<CoreResaleRow> CoreResaleRecords { get; }
    DbSet<ShadowUser> ShadowUsers { get; }
    DbSet<IncomingTransfer> IncomingTransfers { get; }
    DbSet<EmailDeliveryRecord> EmailDeliveryRecords { get; }
    DbSet<SupportRequest> SupportRequests { get; }
    DbSet<SupportRequestMessage> SupportRequestMessages { get; }

    DatabaseFacade Database { get; }

    /// <summary>Pending changes; cleared after a failed save so a rescue write does not repeat them (B6).</summary>
    Microsoft.EntityFrameworkCore.ChangeTracking.ChangeTracker ChangeTracker { get; }

    Task<IDbContextTransactionProxy?> BeginAdvisoryLockTransactionAsync(long lockKey, CancellationToken cancellationToken = default);

    // Leader lock for background workers. It lives on its own connection, so the caller's
    // SaveChanges commit normally and services may open their own transactions.
    // Returns null when another instance holds the lock; dispose to release it.
    Task<IAsyncDisposable?> TryAcquireWorkerLockAsync(long lockKey, CancellationToken cancellationToken = default);

    /// <summary>
    /// Waits for an exclusive Postgres advisory lock on <paramref name="resource"/> (for example one SePay
    /// payment code) and holds it until disposed. Like the worker lock it lives on its own connection, so the
    /// caller's saves commit normally while other callers for the same resource wait. No-op off Postgres.
    /// </summary>
    Task<IAsyncDisposable> AcquireResourceLockAsync(string resource, CancellationToken cancellationToken = default);

    Task<IAsyncDisposable?> TryAcquireResourceLockAsync(string resource, CancellationToken cancellationToken = default);

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}

public interface IDbContextTransactionProxy : IAsyncDisposable
{
    Task CommitAsync(CancellationToken cancellationToken = default);
    Task RollbackAsync(CancellationToken cancellationToken = default);
}

