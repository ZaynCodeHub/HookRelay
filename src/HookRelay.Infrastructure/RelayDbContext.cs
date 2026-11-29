using HookRelay.Domain;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace HookRelay.Infrastructure;

public sealed class RelayDbContext(DbContextOptions<RelayDbContext> options)
    : IdentityDbContext<IdentityUser<Guid>, IdentityRole<Guid>, Guid>(options)
{
    public DbSet<Organization> Organizations => Set<Organization>();
    public DbSet<OrganizationMembership> Memberships => Set<OrganizationMembership>();
    public DbSet<OrganizationInvitation> Invitations => Set<OrganizationInvitation>();
    public DbSet<RelayApplication> Applications => Set<RelayApplication>();
    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();
    public DbSet<WebhookEndpoint> Endpoints => Set<WebhookEndpoint>();
    public DbSet<RelayEvent> Events => Set<RelayEvent>();
    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();
    public DbSet<Delivery> Deliveries => Set<Delivery>();
    public DbSet<DeliveryAttempt> Attempts => Set<DeliveryAttempt>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<Notification> Notifications => Set<Notification>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        base.OnModelCreating(model);

        model.Entity<Organization>(organization =>
        {
            organization.Property(x => x.Name).HasMaxLength(100);
            organization.Property(x => x.Slug).HasMaxLength(100);
            organization.HasIndex(x => x.Slug).IsUnique();
            organization.HasIndex(x => x.CreatedAt).HasFilter("\"IsDemo\"");
        });

        model.Entity<OrganizationMembership>(membership =>
        {
            membership.HasKey(x => new { x.OrganizationId, x.UserId });
            membership.Property(x => x.Role).HasConversion<string>().HasMaxLength(20);
            membership.HasIndex(x => x.UserId);
            membership.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId);
            membership.HasOne<IdentityUser<Guid>>().WithMany().HasForeignKey(x => x.UserId);
        });

        model.Entity<OrganizationInvitation>(invitation =>
        {
            invitation.Property(x => x.Email).HasMaxLength(254);
            invitation.Property(x => x.TokenHash).HasMaxLength(64);
            invitation.Property(x => x.Role).HasConversion<string>().HasMaxLength(20);
            invitation.HasIndex(x => x.TokenHash).IsUnique();
            invitation.HasIndex(x => new { x.OrganizationId, x.Email, x.ExpiresAt });
            invitation.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId);
        });

        model.Entity<RelayApplication>(application =>
        {
            application.Property(x => x.Name).HasMaxLength(100);
            application.Property(x => x.Description).HasMaxLength(500);
            application.Property(x => x.Environment).HasMaxLength(20);
            application.HasAlternateKey(x => new { x.OrganizationId, x.Id });
            application.HasIndex(x => new { x.OrganizationId, x.Environment, x.Name });
            application.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId);
            application.ToTable(t => t.HasCheckConstraint("CK_Application_Environment",
                "lower(\"Environment\") IN ('development', 'staging', 'production')"));
        });

        model.Entity<ApiKey>(key =>
        {
            key.Property(x => x.Name).HasMaxLength(100);
            key.Property(x => x.Prefix).HasMaxLength(64);
            key.Property(x => x.SecretHash).HasMaxLength(128);
            key.Property(x => x.Scope).HasMaxLength(100);
            key.HasIndex(x => x.Prefix).IsUnique();
            key.HasOne<RelayApplication>().WithMany().HasForeignKey(x => new { x.OrganizationId, x.ApplicationId })
                .HasPrincipalKey(x => new { x.OrganizationId, x.Id });
        });

        model.Entity<WebhookEndpoint>(endpoint =>
        {
            endpoint.Property(x => x.Name).HasMaxLength(100);
            endpoint.Property(x => x.Url).HasMaxLength(2048);
            endpoint.Property(x => x.Description).HasMaxLength(500);
            endpoint.Property(x => x.EventTypes).HasColumnType("text[]");
            endpoint.HasAlternateKey(x => new { x.OrganizationId, x.ApplicationId, x.Id });
            endpoint.HasAlternateKey(x => new { x.OrganizationId, x.Id });
            endpoint.HasIndex(x => new { x.OrganizationId, x.ApplicationId }).HasFilter("\"Enabled\" AND \"DeletedAt\" IS NULL");
            endpoint.HasOne<RelayApplication>().WithMany().HasForeignKey(x => new { x.OrganizationId, x.ApplicationId })
                .HasPrincipalKey(x => new { x.OrganizationId, x.Id });
            endpoint.ToTable(t => t.HasCheckConstraint("CK_Endpoint_Limits", """
                "TimeoutSeconds" BETWEEN 1 AND 60 AND "MaxAttempts" BETWEEN 1 AND 30
                 AND "MaxRetryAgeSeconds" BETWEEN 1 AND 604800 AND "RetryBaseSeconds" BETWEEN 1 AND 86400
                 AND "ConcurrencyLimit" BETWEEN 1 AND 100 AND "RateLimitPerMinute" BETWEEN 1 AND 60000
                """));
        });

        model.Entity<RelayEvent>(accepted =>
        {
            accepted.Property(x => x.Type).HasMaxLength(100);
            accepted.Property(x => x.Payload).HasColumnType("jsonb");
            accepted.Property(x => x.TraceParent).HasMaxLength(128);
            accepted.HasAlternateKey(x => new { x.OrganizationId, x.ApplicationId, x.Id });
            accepted.HasIndex(x => x.CreatedAt);
            accepted.HasIndex(x => new { x.OrganizationId, x.CreatedAt });
            accepted.HasIndex(x => new { x.OrganizationId, x.ApplicationId, x.CreatedAt });
            accepted.HasOne<RelayApplication>().WithMany().HasForeignKey(x => new { x.OrganizationId, x.ApplicationId })
                .HasPrincipalKey(x => new { x.OrganizationId, x.Id });
            accepted.ToTable(t => t.HasCheckConstraint("CK_Event_DeliveryCount", "\"DeliveryCount\" >= 0"));
        });

        model.Entity<IdempotencyRecord>(record =>
        {
            record.HasKey(x => new { x.OrganizationId, x.ApplicationId, x.Key });
            record.Property(x => x.Key).HasMaxLength(200);
            record.Property(x => x.Fingerprint).HasMaxLength(64);
            record.HasOne<RelayEvent>().WithMany().HasForeignKey(x => new { x.OrganizationId, x.ApplicationId, x.EventId })
                .HasPrincipalKey(x => new { x.OrganizationId, x.ApplicationId, x.Id });
        });

        model.Entity<Delivery>(delivery =>
        {
            delivery.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            delivery.Property(x => x.WorkerId).HasMaxLength(128);
            delivery.Property(x => x.LastFailure).HasMaxLength(100);
            delivery.Property(x => x.InvestigationNote).HasMaxLength(2000);
            delivery.HasAlternateKey(x => new { x.OrganizationId, x.EndpointId, x.Id });
            delivery.HasIndex(x => new { x.EventId, x.EndpointId }).IsUnique();
            delivery.HasIndex(x => new { x.OrganizationId, x.CreatedAt });
            delivery.HasIndex(x => new { x.OrganizationId, x.Status, x.CreatedAt });
            delivery.HasIndex(x => new { x.EndpointId, x.NextAttemptAt }).HasFilter("\"Status\" IN ('Pending', 'RetryScheduled')");
            delivery.HasIndex(x => new { x.EndpointId, x.LeaseExpiresAt }).HasFilter("\"Status\" = 'Processing'");
            delivery.HasIndex(x => x.NextAttemptAt).HasFilter("\"Status\" IN ('Pending', 'RetryScheduled')");
            delivery.HasIndex(x => x.LeaseExpiresAt).HasFilter("\"Status\" = 'Processing'");
            delivery.HasOne<RelayEvent>().WithMany().HasForeignKey(x => new { x.OrganizationId, x.ApplicationId, x.EventId })
                .HasPrincipalKey(x => new { x.OrganizationId, x.ApplicationId, x.Id });
            delivery.HasOne<WebhookEndpoint>().WithMany().HasForeignKey(x => new { x.OrganizationId, x.ApplicationId, x.EndpointId })
                .HasPrincipalKey(x => new { x.OrganizationId, x.ApplicationId, x.Id });
            delivery.ToTable(t =>
            {
                t.HasCheckConstraint("CK_Delivery_Status", "\"Status\" IN ('Pending', 'Processing', 'Delivered', 'RetryScheduled', 'DeadLettered', 'Cancelled')");
                t.HasCheckConstraint("CK_Delivery_Lease", """
                    ("Status" = 'Processing' AND "LeaseToken" IS NOT NULL AND "LeaseExpiresAt" IS NOT NULL AND "WorkerId" IS NOT NULL)
                    OR ("Status" <> 'Processing' AND "LeaseToken" IS NULL AND "LeaseExpiresAt" IS NULL AND "WorkerId" IS NULL)
                    """);
                t.HasCheckConstraint("CK_Delivery_Attempts", "\"AttemptCount\" >= \"RunAttemptCount\" AND \"RunAttemptCount\" >= 0 AND \"ReplayCount\" >= 0");
            });
        });

        model.Entity<DeliveryAttempt>(attempt =>
        {
            attempt.ToTable("DeliveryAttempts", t =>
            {
                t.HasCheckConstraint("CK_DeliveryAttempt_Number", "\"AttemptNumber\" > 0");
                t.HasCheckConstraint("CK_DeliveryAttempt_Status", "\"Status\" IN ('Processing', 'Delivered', 'RetryScheduled', 'DeadLettered', 'Cancelled')");
                t.HasCheckConstraint("CK_DeliveryAttempt_Finished", "(\"Status\" = 'Processing') = (\"FinishedAt\" IS NULL)");
            });
            attempt.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            attempt.Property(x => x.WorkerId).HasMaxLength(128);
            attempt.Property(x => x.Classification).HasMaxLength(100);
            attempt.Property(x => x.Detail).HasMaxLength(240);
            attempt.HasIndex(x => new { x.DeliveryId, x.AttemptNumber }).IsUnique();
            attempt.HasIndex(x => new { x.EndpointId, x.StartedAt });
            attempt.HasIndex(x => new { x.OrganizationId, x.FinishedAt });
            attempt.HasOne<Delivery>().WithMany().HasForeignKey(x => new { x.OrganizationId, x.EndpointId, x.DeliveryId })
                .HasPrincipalKey(x => new { x.OrganizationId, x.EndpointId, x.Id });
        });

        model.Entity<AuditLog>(audit =>
        {
            audit.Property(x => x.Action).HasMaxLength(100);
            audit.Property(x => x.ResourceType).HasMaxLength(100);
            audit.Property(x => x.ResourceId).HasMaxLength(100);
            audit.Property(x => x.Context).HasMaxLength(1000);
            audit.HasIndex(x => new { x.OrganizationId, x.CreatedAt });
            audit.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId);
        });

        model.Entity<Notification>(notification =>
        {
            notification.Property(x => x.Message).HasMaxLength(1000);
            notification.HasIndex(x => new { x.OrganizationId, x.UserId, x.CreatedAt });
            notification.HasOne<OrganizationMembership>().WithMany().HasForeignKey(x => new { x.OrganizationId, x.UserId });
        });
    }
}
