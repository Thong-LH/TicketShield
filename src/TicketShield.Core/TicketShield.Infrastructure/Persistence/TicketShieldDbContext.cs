using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using TicketShield.Application.Common.Interfaces;
using TicketShield.Domain.Entities;

namespace TicketShield.Infrastructure.Persistence;

public class TicketShieldDbContext : DbContext, ITicketShieldDbContext
{
    public TicketShieldDbContext(DbContextOptions<TicketShieldDbContext> options) : base(options)
    {
    }

    public DbSet<Organizer> Organizers => Set<Organizer>();
    public DbSet<Event> Events => Set<Event>();
    public DbSet<TicketTier> TicketTiers => Set<TicketTier>();
    public DbSet<Ticket> Tickets => Set<Ticket>();
    public DbSet<ResaleListing> ResaleListings => Set<ResaleListing>();
    public DbSet<EscrowTransaction> EscrowTransactions => Set<EscrowTransaction>();
    public DbSet<EscrowTransactionListing> EscrowTransactionListings => Set<EscrowTransactionListing>();
    public DbSet<PayoutTransaction> PayoutTransactions => Set<PayoutTransaction>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<Dispute> Disputes => Set<Dispute>();
    public DbSet<DisputeEvidence> DisputeEvidences => Set<DisputeEvidence>();
    public DbSet<DisputeMessage> DisputeMessages => Set<DisputeMessage>();
    public DbSet<SystemSetting> SystemSettings => Set<SystemSetting>();
    public DbSet<Commission> Commissions => Set<Commission>();
    public DbSet<CoreResaleRow> CoreResaleRecords => Set<CoreResaleRow>();
    public DbSet<ShadowUser> ShadowUsers => Set<ShadowUser>();
    public DbSet<IncomingTransfer> IncomingTransfers => Set<IncomingTransfer>();
    public DbSet<EmailDeliveryRecord> EmailDeliveryRecords => Set<EmailDeliveryRecord>();
    public DbSet<SupportRequest> SupportRequests => Set<SupportRequest>();
    public DbSet<SupportRequestMessage> SupportRequestMessages => Set<SupportRequestMessage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        // ShadowUser (Read-model for Trading Core synced from Identity Microservice)
        modelBuilder.Entity<ShadowUser>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.Email);
            entity.Property(e => e.Role).HasConversion<string>();
        });

        // Organizer
        modelBuilder.Entity<Organizer>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.OfficialEmail).IsUnique();
            entity.Property(e => e.Name).HasMaxLength(255).IsRequired();
            entity.Property(e => e.OfficialEmail).HasMaxLength(255).IsRequired();
            entity.Property(e => e.TaxCode).HasMaxLength(50);
            entity.Property(e => e.ContactPerson).HasMaxLength(255);
            entity.Property(e => e.ConnectionStatus).HasMaxLength(50);
            entity.Property(e => e.Status).HasMaxLength(50);
        });

        // Event
        modelBuilder.Entity<Event>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.MaxResaleMarkupPercentage).HasPrecision(5, 2);
            entity.Property(e => e.ExternalEventId).HasMaxLength(100);
            entity.HasIndex(e => new { e.OrganizerId, e.ExternalEventId })
                .IsUnique()
                .HasFilter("external_event_id IS NOT NULL");
            entity.HasOne(e => e.Organizer)
                .WithMany(o => o.Events)
                .HasForeignKey(e => e.OrganizerId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // TicketTier
        modelBuilder.Entity<TicketTier>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.OriginalPrice).HasPrecision(15, 2);
            entity.HasOne(e => e.Event)
                .WithMany(ev => ev.TicketTiers)
                .HasForeignKey(e => e.EventId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // Ticket (Decoupled Physical/Digital Asset - US-10.1)
        modelBuilder.Entity<Ticket>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.TicketCode).HasMaxLength(100).IsRequired();
            entity.Property(e => e.SeatZone).HasMaxLength(100);
            entity.Property(e => e.OriginalPrice).HasPrecision(15, 2);
            entity.Property(e => e.Status).HasConversion<string>();

            entity.HasIndex(e => new { e.EventId, e.TicketCode });
            entity.HasIndex(e => e.CurrentOwnerId);

            entity.HasOne(e => e.Event)
                .WithMany()
                .HasForeignKey(e => e.EventId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Tier)
                .WithMany()
                .HasForeignKey(e => e.TierId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.CurrentOwner)
                .WithMany()
                .HasForeignKey(e => e.CurrentOwnerId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.PreviousTicket)
                .WithMany()
                .HasForeignKey(e => e.PreviousTicketId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // ResaleListing (P2P Core)
        modelBuilder.Entity<ResaleListing>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.OriginalPrice).HasPrecision(15, 2);
            entity.Property(e => e.ResalePrice).HasPrecision(15, 2);
            entity.Property(e => e.AppliedMarkupPercentage).HasPrecision(5, 2);
            entity.Property(e => e.VerificationStatus).HasConversion<string>();
            entity.Property(e => e.ListingStatus).HasConversion<string>();
            entity.Property(e => e.OrganizerVerificationId).HasMaxLength(36);
            entity.Property(e => e.OrganizerLockId).HasMaxLength(36);

            entity.HasOne(e => e.Ticket)
                .WithMany(t => t.ResaleListings)
                .HasForeignKey(e => e.TicketId)
                .IsRequired()
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Event)
                .WithMany(ev => ev.ResaleListings)
                .HasForeignKey(e => e.EventId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Tier)
                .WithMany(t => t.ResaleListings)
                .HasForeignKey(e => e.TierId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Seller)
                .WithMany(u => u.ResaleListings)
                .HasForeignKey(e => e.SellerId)
                .OnDelete(DeleteBehavior.Restrict);

            // Partial Unique Index: Only 1 active listing per original ticket code
            entity.HasIndex(e => e.OriginalTicketCode)
                .IsUnique()
                .HasFilter("listing_status IN ('Verified', 'Transacting')");

            // Index for fast lookup by private access token
            entity.HasIndex(e => e.PrivateAccessToken);

            // Index for marketplace listing query and sorting
            entity.HasIndex(e => new { e.IsPrivate, e.ListingStatus, e.CreatedAt })
                .IsDescending(false, false, true);

            entity.Ignore(l => l.EscrowTransaction);

            // Partial index for bundle listings (SCRUM-166 / DB-5.2.1)
            entity.HasIndex(e => e.BundleId)
                .HasDatabaseName("idx_resale_records_bundle_id")
                .HasFilter("bundle_id IS NOT NULL");
        });

        // EscrowTransaction
        modelBuilder.Entity<EscrowTransaction>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.OriginalTicketPrice).HasPrecision(15, 2);
            entity.Property(e => e.BuyerFee).HasPrecision(15, 2);
            entity.Property(e => e.SellerFee).HasPrecision(15, 2);
            entity.Property(e => e.TotalBuyerPaid).HasPrecision(15, 2);
            entity.Property(e => e.NetSellerPayout).HasPrecision(15, 2);
            entity.Property(e => e.Status).HasConversion<string>();
            entity.Property(e => e.NewTicketCode).HasMaxLength(255);
            entity.Property(e => e.RecipientPhone).HasMaxLength(50);
            entity.Property(e => e.TransferReviewNote).HasMaxLength(1000);

            entity.HasOne(e => e.Listing)
                .WithMany(l => l.EscrowTransactions)
                .HasForeignKey(e => e.ListingId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Buyer)
                .WithMany()
                .HasForeignKey(e => e.BuyerId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Seller)
                .WithMany()
                .HasForeignKey(e => e.SellerId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasIndex(e => e.BankTransactionReference)
                .IsUnique()
                .HasFilter("bank_transaction_reference IS NOT NULL");

            // D14: one order per payment code, so a transfer can never pay the wrong order.
            entity.HasIndex(e => e.PaymentReference).IsUnique().HasFilter("payment_reference IS NOT NULL");
            entity.HasIndex(e => new { e.Status, e.UnlockAt });
            entity.HasIndex(e => new { e.Status, e.InSettlementBuffer, e.UnlockAt })
                .HasDatabaseName("idx_escrows_settlement_sweep")
                .HasFilter("status = 'Locked' AND in_settlement_buffer = true");

            // Partial index for bundle escrows (BE-CORE-5.2.3)
            entity.HasIndex(e => e.BundleId)
                .HasDatabaseName("idx_escrows_bundle_id")
                .HasFilter("bundle_id IS NOT NULL");
        });

        // EscrowTransactionListing (Join entity for bundle/flexible escrow listings)
        modelBuilder.Entity<EscrowTransactionListing>(entity =>
        {
            entity.ToTable("escrow_transaction_listings");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.BuyerFee).HasPrecision(15, 2);
            entity.Property(e => e.SellerFee).HasPrecision(15, 2);
            entity.HasIndex(e => new { e.EscrowId, e.ListingId }).IsUnique();

            entity.HasOne(e => e.Escrow)
                .WithMany(es => es.EscrowListings)
                .HasForeignKey(e => e.EscrowId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Listing)
                .WithMany(l => l.EscrowListings)
                .HasForeignKey(e => e.ListingId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // PayoutTransaction
        modelBuilder.Entity<PayoutTransaction>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.PayoutCode).IsUnique();
            entity.Property(e => e.Amount).HasPrecision(15, 2);
            entity.Property(e => e.Status).HasConversion<string>();

            entity.HasOne(e => e.Escrow)
                .WithOne(es => es.PayoutTransaction)
                .HasForeignKey<PayoutTransaction>(e => e.EscrowId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Seller)
                .WithMany()
                .HasForeignKey(e => e.SellerId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<OutboxMessage>(entity =>
        {
            entity.ToTable("outbox_messages");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.EventType).HasMaxLength(100).IsRequired();
            entity.Property(e => e.Payload).IsRequired();
        });

        // Dispute
        modelBuilder.Entity<Dispute>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.DisputeCode).IsUnique();
            entity.Property(e => e.RefundAmount).HasPrecision(15, 2);
            entity.Property(e => e.ReasonCode).HasConversion<string>();
            entity.Property(e => e.Status).HasConversion<string>();
            entity.Property(e => e.Resolution).HasConversion<string>();
            entity.Property(e => e.Recommendation).HasMaxLength(32);
            entity.Property(e => e.DisputedTicketCode).HasMaxLength(128);
            entity.Property(e => e.AutoResolveError).HasMaxLength(500);
            entity.Property(e => e.OrganizerReviewStatus).HasMaxLength(40);
            entity.Property(e => e.OrganizerForwardNote).HasMaxLength(1000);
            entity.Property(e => e.OrganizerResponseNote).HasMaxLength(1500);

            entity.HasOne(e => e.Escrow)
                .WithOne(es => es.Dispute)
                .HasForeignKey<Dispute>(e => e.EscrowId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Buyer)
                .WithMany()
                .HasForeignKey(e => e.BuyerId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.Resolver)
                .WithMany()
                .HasForeignKey(e => e.ResolvedBy)
                .OnDelete(DeleteBehavior.SetNull);
        });

        // DisputeEvidence
        modelBuilder.Entity<DisputeEvidence>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasOne(e => e.Dispute)
                .WithMany(d => d.Evidences)
                .HasForeignKey(e => e.DisputeId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Uploader)
                .WithMany()
                .HasForeignKey(e => e.UploaderId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // DisputeMessage
        modelBuilder.Entity<DisputeMessage>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasOne(e => e.Dispute)
                .WithMany(d => d.Messages)
                .HasForeignKey(e => e.DisputeId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Sender)
                .WithMany()
                .HasForeignKey(e => e.SenderId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // SystemSetting
        modelBuilder.Entity<SystemSetting>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.HasIndex(e => e.SettingKey).IsUnique();
            entity.Property(e => e.SettingKey).HasMaxLength(100).IsRequired();
            entity.Property(e => e.SettingValue).HasMaxLength(500).IsRequired();
            entity.Property(e => e.DataType).HasMaxLength(50).IsRequired();
            entity.Property(e => e.Description).HasMaxLength(500);
        });

        // CoreResaleRecords (Document store for Resale Verification Saga)
        modelBuilder.Entity<CoreResaleRow>(entity =>
        {
            entity.ToTable("core_resale_records");
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Id).HasColumnName("Id").HasColumnType("text");
            entity.Property(e => e.Json).HasColumnName("Json").HasColumnType("jsonb");
        });

        // Commission (Platform Fee per Event / Global Fallback)
        modelBuilder.Entity<Commission>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.BuyerFeeRate).HasPrecision(6, 4);
            entity.Property(e => e.SellerFeeRate).HasPrecision(6, 4);
            entity.Property(e => e.MinimumBuyerFee).HasPrecision(15, 2);
            entity.Property(e => e.MinimumSellerFee).HasPrecision(15, 2);

            entity.HasOne(e => e.Event)
                .WithMany(ev => ev.Commissions)
                .HasForeignKey(e => e.EventId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasIndex(e => new { e.EventId, e.IsActive, e.EffectiveFrom, e.EffectiveTo });
        });

        // BR-E07: incoming-money ledger, one row per bank transfer SePay reports.
        modelBuilder.Entity<IncomingTransfer>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.BankReference).HasMaxLength(100).IsRequired();
            entity.HasIndex(e => e.BankReference).IsUnique();
            entity.Property(e => e.Amount).HasPrecision(15, 2);
            entity.Property(e => e.RefundAmount).HasPrecision(15, 2);
            entity.Property(e => e.Content).HasMaxLength(1000);
            entity.Property(e => e.Gateway).HasMaxLength(100);
            entity.Property(e => e.AccountNumber).HasMaxLength(50);
            entity.Property(e => e.PaymentReference).HasMaxLength(32);
            entity.Property(e => e.Resolution).HasMaxLength(1000);
            entity.Property(e => e.LastVerificationError).HasMaxLength(1000);
            entity.Property(e => e.MatchStatus).HasConversion<string>().HasMaxLength(32);
            entity.Property(e => e.RefundStatus).HasConversion<string>().HasMaxLength(16);
            entity.HasIndex(e => new { e.MatchStatus, e.CreatedAt });
            entity.HasIndex(e => e.EscrowId);
            entity.HasOne(e => e.Escrow)
                .WithMany()
                .HasForeignKey(e => e.EscrowId)
                .OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<EmailDeliveryRecord>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.RecipientEmail).HasMaxLength(320).IsRequired();
            entity.Property(e => e.Subject).HasMaxLength(500).IsRequired();
            entity.Property(e => e.Category).HasMaxLength(100).IsRequired();
            entity.Property(e => e.LastError).HasMaxLength(2000);
            entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(32);
            entity.HasIndex(e => new { e.Status, e.NextRetryAt });
        });

        modelBuilder.Entity<SupportRequest>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.Code).HasMaxLength(32).IsRequired();
            entity.HasIndex(e => e.Code).IsUnique();
            entity.Property(e => e.Category).HasConversion<string>().HasMaxLength(64);
            entity.Property(e => e.Status).HasConversion<string>().HasMaxLength(32);
            entity.Property(e => e.ResolutionCode).HasConversion<string>().HasMaxLength(64);
            entity.Property(e => e.Subject).HasMaxLength(200).IsRequired();
            entity.Property(e => e.Description).HasMaxLength(4000).IsRequired();
            entity.Property(e => e.RelatedVerificationId).HasMaxLength(64);
            entity.Property(e => e.PaymentReference).HasMaxLength(64);
            entity.Property(e => e.AttachmentUrl).HasMaxLength(1000);
            entity.Property(e => e.ResolutionSummary).HasMaxLength(2000);
            entity.Property(e => e.ClosedReason).HasMaxLength(500);
            entity.Property(e => e.Version).IsConcurrencyToken();

            entity.HasOne(e => e.User)
                .WithMany()
                .HasForeignKey(e => e.UserId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(e => e.AssignedStaff)
                .WithMany()
                .HasForeignKey(e => e.AssignedStaffId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasIndex(e => new { e.UserId, e.CreatedAt });
            entity.HasIndex(e => new { e.Status, e.CreatedAt });
            entity.HasIndex(e => new { e.Status, e.ResolvedAt });
        });

        modelBuilder.Entity<SupportRequestMessage>(entity =>
        {
            entity.HasKey(e => e.Id);
            entity.Property(e => e.SenderRole).HasMaxLength(32).IsRequired();
            entity.Property(e => e.Content).HasMaxLength(4000).IsRequired();
            entity.Property(e => e.AttachmentUrl).HasMaxLength(1000);

            entity.HasOne(e => e.SupportRequest)
                .WithMany(r => r.Messages)
                .HasForeignKey(e => e.SupportRequestId)
                .OnDelete(DeleteBehavior.Cascade);

            entity.HasOne(e => e.Sender)
                .WithMany()
                .HasForeignKey(e => e.SenderId)
                .OnDelete(DeleteBehavior.SetNull);

            entity.HasIndex(e => new { e.SupportRequestId, e.CreatedAt });
        });

        // Automatic snake_case naming for PostgreSQL
        ApplySnakeCaseNaming(modelBuilder);
    }

    private static void ApplySnakeCaseNaming(ModelBuilder modelBuilder)
    {
        foreach (var entity in modelBuilder.Model.GetEntityTypes())
        {
            if (entity.ClrType == typeof(CoreResaleRow)) continue;

            entity.SetTableName(ToSnakeCase(entity.GetTableName() ?? entity.DisplayName()));

            foreach (var property in entity.GetProperties())
            {
                property.SetColumnName(ToSnakeCase(property.Name));
            }

            foreach (var key in entity.GetKeys())
            {
                key.SetName(ToSnakeCase(key.GetName() ?? "pk"));
            }

            foreach (var fk in entity.GetForeignKeys())
            {
                fk.SetConstraintName(ToSnakeCase(fk.GetConstraintName() ?? "fk"));
            }

            foreach (var index in entity.GetIndexes())
            {
                index.SetDatabaseName(ToSnakeCase(index.GetDatabaseName() ?? "ix"));
            }
        }
    }

    private static string ToSnakeCase(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;
        return Regex.Replace(input, @"([a-z0-9])([A-Z])", "$1_$2").ToLower();
    }

    public async Task<IDbContextTransactionProxy?> BeginAdvisoryLockTransactionAsync(long lockKey, CancellationToken cancellationToken = default)
    {
        if (Database.IsRelational() && Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true)
        {
            var tx = await Database.BeginTransactionAsync(cancellationToken);
            await Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({lockKey})", cancellationToken);
            return new DbContextTransactionProxy(tx);
        }
        return new DbContextTransactionProxy(null);
    }

    public async Task<IAsyncDisposable?> TryAcquireWorkerLockAsync(long lockKey, CancellationToken cancellationToken = default)
    {
        if (!Database.IsRelational() || Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) != true)
        {
            return new DbContextTransactionProxy(null);
        }

        // Session-level lock on a separate connection: no transaction is left open on this context.
        var connection = new NpgsqlConnection(Database.GetConnectionString());
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var cmd = new NpgsqlCommand("SELECT pg_try_advisory_lock(@lockKey)", connection);
            cmd.Parameters.AddWithValue("lockKey", lockKey);
            if (await cmd.ExecuteScalarAsync(cancellationToken) is true)
            {
                return new WorkerLock(connection, lockKey);
            }
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }

        await connection.DisposeAsync();
        return null;
    }

    public Task<IAsyncDisposable?> TryAcquireResourceLockAsync(string resource, CancellationToken cancellationToken = default)
        => TryAcquireWorkerLockAsync(ResourceLockKey(resource), cancellationToken);

    public async Task<IAsyncDisposable> AcquireResourceLockAsync(string resource, CancellationToken cancellationToken = default)
    {
        if (!Database.IsRelational() || Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) != true)
        {
            return new DbContextTransactionProxy(null);
        }

        var lockKey = ResourceLockKey(resource);
        var connection = new NpgsqlConnection(Database.GetConnectionString());
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var cmd = new NpgsqlCommand("SELECT pg_advisory_lock(@lockKey)", connection);
            cmd.Parameters.AddWithValue("lockKey", lockKey);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
            return new WorkerLock(connection, lockKey);
        }
        catch
        {
            NpgsqlConnection.ClearPool(connection);
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>Stable 64-bit advisory lock key for a resource name.</summary>
    public static long ResourceLockKey(string resource)
        => BitConverter.ToInt64(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("ts:resource:" + resource)), 0);

    public async Task<T?> ReadCoreResaleRecordAsync<T>(string id, CancellationToken ct = default) where T : class
    {
        var row = await CoreResaleRecords.FindAsync([id], ct);
        return row is null ? null : JsonSerializer.Deserialize<T>(row.Json);
    }

    public async Task PutCoreResaleRecordAsync<T>(string id, T value, CancellationToken ct = default)
    {
        var row = await CoreResaleRecords.FindAsync([id], ct);
        if (row is null)
        {
            row = new CoreResaleRow { Id = id };
            CoreResaleRecords.Add(row);
        }
        row.Json = JsonSerializer.Serialize(value);
        await SaveChangesAsync(ct);
    }

    private sealed class DbContextTransactionProxy(Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? tx) : IDbContextTransactionProxy
    {
        public Task CommitAsync(CancellationToken cancellationToken = default) => tx != null ? tx.CommitAsync(cancellationToken) : Task.CompletedTask;
        public Task RollbackAsync(CancellationToken cancellationToken = default) => tx != null ? tx.RollbackAsync(cancellationToken) : Task.CompletedTask;
        public ValueTask DisposeAsync() => tx != null ? tx.DisposeAsync() : ValueTask.CompletedTask;
    }

    private sealed class WorkerLock(NpgsqlConnection connection, long lockKey) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            try
            {
                await using var cmd = new NpgsqlCommand("SELECT pg_advisory_unlock(@lockKey)", connection);
                cmd.Parameters.AddWithValue("lockKey", lockKey);
                await cmd.ExecuteScalarAsync();
            }
            catch
            {
                // A session lock would survive inside the pool; drop the connection instead of reusing it.
                NpgsqlConnection.ClearPool(connection);
            }
            finally
            {
                await connection.DisposeAsync();
            }
        }
    }
}

