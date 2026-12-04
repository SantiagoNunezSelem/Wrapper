using backend.Models;
using Microsoft.EntityFrameworkCore;

namespace backend.Data;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Subscription> Subscriptions => Set<Subscription>();
    public DbSet<SavedAnalysis> Analyses => Set<SavedAnalysis>();
    public DbSet<AiMetricResult> AiMetricResults => Set<AiMetricResult>();
    public DbSet<AiProfileResult> AiProfileResults => Set<AiProfileResult>();
    public DbSet<SubscriptionInvoice> SubscriptionInvoices => Set<SubscriptionInvoice>();
    public DbSet<SubscriptionEvent> SubscriptionEvents => Set<SubscriptionEvent>();
    public DbSet<TrialClaim> TrialClaims => Set<TrialClaim>();
    public DbSet<AppSetting> AppSettings => Set<AppSetting>();
    public DbSet<FreeMetricUnlock> FreeMetricUnlocks => Set<FreeMetricUnlock>();
    public DbSet<SharedStory> SharedStories => Set<SharedStory>();
    public DbSet<AiUsage> AiUsage => Set<AiUsage>();
    public DbSet<WebhookRejection> WebhookRejections => Set<WebhookRejection>();
    public DbSet<AdminNote> AdminNotes => Set<AdminNote>();
    public DbSet<AdminAuditEvent> AdminAuditEvents => Set<AdminAuditEvent>();
    public DbSet<SupportReport> SupportReports => Set<SupportReport>();
    public DbSet<Campaign> Campaigns => Set<Campaign>();
    public DbSet<CampaignVisit> CampaignVisits => Set<CampaignVisit>();

    /// <summary>
    /// Every date in this database is UTC, and SQLite keeps no trace of that: it hands
    /// them back as <see cref="DateTimeKind.Unspecified"/>, which goes out as JSON with no
    /// "Z", and a browser reads a timestamp with no offset as its own local time. Every
    /// date on screen came out three hours late in Argentina — at night, the next day:
    /// a payment made at 21:47 on the 22nd showed as the 23rd. Marked UTC on the way out,
    /// and a local time is converted on the way in, so what is stored never depends on the
    /// machine's clock either.
    /// </summary>
    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        configurationBuilder.Properties<DateTime?>().HaveConversion<NullableUtcDateTimeConverter>();
    }

    private sealed class UtcDateTimeConverter() : Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime, DateTime>(
        value => value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value,
        value => DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private sealed class NullableUtcDateTimeConverter() : Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<DateTime?, DateTime?>(
        value => value.HasValue && value.Value.Kind == DateTimeKind.Local ? value.Value.ToUniversalTime() : value,
        value => value.HasValue ? DateTime.SpecifyKind(value.Value, DateTimeKind.Utc) : value);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.HasIndex(item => item.Email).IsUnique();
            entity.HasIndex(item => item.GoogleSubject).IsUnique();
            entity.Property(item => item.Email).HasMaxLength(320);
            entity.Property(item => item.DisplayName).HasMaxLength(200);
            entity.Property(item => item.AvatarUrl).HasMaxLength(1000);
            entity.Property(item => item.PreferredLanguage).HasMaxLength(10);
            entity.Property(item => item.TermsVersion).HasMaxLength(20);
            entity.Property(item => item.MercadoPagoEmail).HasMaxLength(320);
            entity.HasIndex(item => item.CampaignId);
        });

        modelBuilder.Entity<Campaign>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Code).HasMaxLength(16);
            entity.Property(item => item.Title).HasMaxLength(120);
            // The code is what the QR carries: two campaigns answering to one would split
            // a flyer's visits between them at random.
            entity.HasIndex(item => item.Code).IsUnique();
        });

        modelBuilder.Entity<CampaignVisit>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.VisitorHash).HasMaxLength(64);
            entity.HasIndex(item => new { item.CampaignId, item.VisitorHash, item.CreatedAtUtc });
            // No relationship on purpose: deleting a campaign removes its visits explicitly
            // (CampaignService.DeleteAsync), and nothing else should cascade into them.
        });

        modelBuilder.Entity<Subscription>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Status).HasMaxLength(40);
            entity.Property(item => item.PaymentProvider).HasMaxLength(50);
            entity.Property(item => item.PlanType).HasMaxLength(50);
            entity.Property(item => item.ExternalSubscriptionId).HasMaxLength(200);
            entity.Property(item => item.ExternalPlanId).HasMaxLength(200);
            entity.Property(item => item.ExternalPayerId).HasMaxLength(100);
            entity.Property(item => item.PayerEmail).HasMaxLength(320);
            entity.Property(item => item.CurrencyId).HasMaxLength(10);
            entity.Property(item => item.PaymentMethodLabel).HasMaxLength(120);
            entity.Property(item => item.LastPaymentStatusDetail).HasMaxLength(60);
            entity.Property(item => item.LastPaymentStatus).HasMaxLength(30);
            entity.Property(item => item.ProviderStatus).HasMaxLength(30);
            // Mercado Pago's checkout URLs carry a signed preference id and run long.
            entity.Property(item => item.CheckoutUrl).HasMaxLength(1000);
            // SQLite has no decimal type; EF maps it to TEXT by default, which sorts and
            // compares as a string. Money is small and fixed-scale here, so REAL is the
            // pragmatic choice — but it is stated explicitly rather than left to warn.
            if (Database.IsSqlite())
            {
                entity.Property(item => item.Amount).HasColumnType("REAL");
            }
            // Webhooks arrive keyed by the provider's id and nothing else.
            entity.HasIndex(item => item.ExternalSubscriptionId);
            entity.HasOne(item => item.User)
                .WithMany(item => item.Subscriptions)
                .HasForeignKey(item => item.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SubscriptionInvoice>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.ExternalPaymentId).HasMaxLength(100);
            entity.Property(item => item.ExternalTransactionId).HasMaxLength(100);
            entity.Property(item => item.Status).HasMaxLength(30);
            entity.Property(item => item.RawStatus).HasMaxLength(60);
            entity.Property(item => item.StatusDetail).HasMaxLength(60);
            entity.Property(item => item.CurrencyId).HasMaxLength(10);
            entity.Property(item => item.PaymentMethodLabel).HasMaxLength(120);
            if (Database.IsSqlite())
            {
                entity.Property(item => item.Amount).HasColumnType("REAL");
            }
            // One row per provider charge: the constraint, not just the lookup, is what
            // keeps a redelivered notification from duplicating someone's billing history.
            entity.HasIndex(item => item.ExternalPaymentId).IsUnique();
            entity.HasIndex(item => item.UserId);
            entity.HasOne(item => item.Subscription)
                .WithMany(item => item.Invoices)
                .HasForeignKey(item => item.SubscriptionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SubscriptionEvent>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Topic).HasMaxLength(60);
            entity.Property(item => item.Action).HasMaxLength(60);
            entity.Property(item => item.ExternalSubscriptionId).HasMaxLength(200);
            entity.Property(item => item.ExternalEventId).HasMaxLength(200);
            entity.Property(item => item.ResultingStatus).HasMaxLength(40);
            entity.Property(item => item.Notes).HasMaxLength(500);
            entity.Property(item => item.PayloadJson).HasColumnType("TEXT");
            // Unique, so a redelivered webhook cannot be applied twice even if two
            // instances process it concurrently.
            entity.HasIndex(item => item.ExternalEventId).IsUnique();
            entity.HasIndex(item => item.UserId);
        });

        modelBuilder.Entity<TrialClaim>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.IpHash).HasMaxLength(64);
            entity.Property(item => item.SubnetHash).HasMaxLength(64);
            entity.Property(item => item.DeviceHash).HasMaxLength(64);
            entity.Property(item => item.CountryCode).HasMaxLength(2);
            entity.HasIndex(item => item.IpHash);
            entity.HasIndex(item => item.SubnetHash);
            entity.HasIndex(item => item.DeviceHash);
            entity.HasIndex(item => item.UserId);
            // No relationship to Users on purpose — see the note on the entity. A cascade
            // here would let "delete account, sign up again" reset the free week.
        });

        modelBuilder.Entity<AppSetting>(entity =>
        {
            entity.HasKey(item => item.Key);
            entity.Property(item => item.Key).HasMaxLength(120);
            entity.Property(item => item.Value).HasMaxLength(500);
        });

        modelBuilder.Entity<SavedAnalysis>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.ChatName).HasMaxLength(250);
            entity.Property(item => item.DateRangeLabel).HasMaxLength(120);
            entity.Property(item => item.ResultsJson).HasColumnType("TEXT");
            entity.Property(item => item.SourceHash).HasMaxLength(64);
            entity.HasIndex(item => new { item.UserId, item.SourceHash });
            entity.HasOne(item => item.User)
                .WithMany(item => item.Analyses)
                .HasForeignKey(item => item.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<FreeMetricUnlock>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.MetricId).HasMaxLength(60);
            entity.Property(item => item.SourceHash).HasMaxLength(64);
            entity.Property(item => item.DayKeyUtc).HasMaxLength(10);
            // Unique, not just indexed: this is what makes spending an unlock idempotent.
            // A double-tapped confirm button (or a retried request) hits the constraint
            // instead of charging the same metric twice against the daily allowance.
            // The chat is part of the key, so the same metric on two different exports is
            // two rows — two unlocks — by construction.
            entity.HasIndex(item => new { item.UserId, item.DayKeyUtc, item.SourceHash, item.MetricId }).IsUnique();
            entity.HasOne(item => item.User)
                .WithMany()
                .HasForeignKey(item => item.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SharedStory>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Slug).HasMaxLength(32);
            entity.Property(item => item.SourceHash).HasMaxLength(64);
            entity.Property(item => item.ChatName).HasMaxLength(250);
            entity.Property(item => item.DateRangeLabel).HasMaxLength(120);
            entity.Property(item => item.Language).HasMaxLength(10);
            entity.Property(item => item.PayloadJson).HasColumnType("TEXT");
            // Unique because the slug *is* the credential: every public read looks a row up
            // by it, and two rows answering to one link would make which snapshot a visitor
            // sees a matter of query order.
            entity.HasIndex(item => item.Slug).IsUnique();
            // One live share per chat per account — see the re-share path in ShareEndpoints.
            entity.HasIndex(item => new { item.UserId, item.SourceHash }).IsUnique();
            entity.HasOne(item => item.User)
                .WithMany()
                .HasForeignKey(item => item.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AiMetricResult>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.SourceHash).HasMaxLength(64);
            entity.Property(item => item.MetricId).HasMaxLength(60);
            entity.Property(item => item.InputHash).HasMaxLength(64);
            entity.Property(item => item.InputJson).HasColumnType("TEXT");
            entity.Property(item => item.ResultJson).HasColumnType("TEXT");
            entity.Property(item => item.Status).HasMaxLength(20);
            entity.Property(item => item.ErrorCode).HasMaxLength(30);
            // One verdict per user + chat + metric: the lookup that lets a second
            // upload of the same export cost zero tokens.
            entity.HasIndex(item => new { item.UserId, item.SourceHash, item.MetricId }).IsUnique();
            entity.HasOne(item => item.User)
                .WithMany(item => item.AiMetricResults)
                .HasForeignKey(item => item.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AiProfileResult>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.SourceHash).HasMaxLength(64);
            entity.Property(item => item.PersonId).HasMaxLength(4);
            entity.Property(item => item.Language).HasMaxLength(10);
            entity.Property(item => item.InputHash).HasMaxLength(64);
            entity.Property(item => item.Status).HasMaxLength(20);
            entity.Property(item => item.LabelId).HasMaxLength(30);
            entity.Property(item => item.SecondaryLabelId).HasMaxLength(30);
            entity.Property(item => item.Summary).HasMaxLength(1200);
            entity.Property(item => item.ErrorCode).HasMaxLength(30);
            // One profile per user + chat + language + person: the lookup that lets a second
            // upload of the same export cost zero tokens.
            entity.HasIndex(item => new { item.UserId, item.SourceHash, item.Language, item.PersonId }).IsUnique();
            entity.HasOne(item => item.User)
                .WithMany()
                .HasForeignKey(item => item.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // --- Admin panel ---------------------------------------------------------

        modelBuilder.Entity<AiUsage>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.MetricId).HasMaxLength(60);
            // Read by day ranges for spend, and per account for the profile.
            entity.HasIndex(item => item.CreatedAtUtc);
            entity.HasIndex(item => item.UserId);
        });

        modelBuilder.Entity<WebhookRejection>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.Topic).HasMaxLength(100);
            entity.Property(item => item.DataId).HasMaxLength(100);
            entity.Property(item => item.Reason).HasMaxLength(300);
            entity.HasIndex(item => item.ReceivedAtUtc);
        });

        modelBuilder.Entity<AdminNote>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.AuthorEmail).HasMaxLength(320);
            entity.Property(item => item.Text).HasMaxLength(2000);
            entity.HasIndex(item => item.UserId);
            entity.HasOne(item => item.User)
                .WithMany()
                .HasForeignKey(item => item.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AdminAuditEvent>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.AdminEmail).HasMaxLength(320);
            entity.Property(item => item.Action).HasMaxLength(60);
            entity.Property(item => item.Details).HasMaxLength(500);
            entity.HasIndex(item => item.CreatedAtUtc);
        });

        modelBuilder.Entity<SupportReport>(entity =>
        {
            entity.HasKey(item => item.Id);
            entity.Property(item => item.ContactEmail).HasMaxLength(320);
            entity.Property(item => item.Category).HasMaxLength(20);
            entity.Property(item => item.Description).HasMaxLength(4000);
            entity.Property(item => item.UserAgent).HasMaxLength(400);
            entity.Property(item => item.Viewport).HasMaxLength(20);
            entity.Property(item => item.Language).HasMaxLength(10);
            entity.Property(item => item.SubscriptionState).HasMaxLength(40);
            entity.Property(item => item.Status).HasMaxLength(20);
            entity.Property(item => item.ResolvedByEmail).HasMaxLength(320);
            // The panel lists them newest first, filtered by status.
            entity.HasIndex(item => item.CreatedAtUtc);
            // The two limits (per day, per week) count one account's recent reports.
            entity.HasIndex(item => new { item.UserId, item.CreatedAtUtc });
            entity.Property(item => item.TicketCode).HasMaxLength(12);
            // Two reports can never share a code, even if the generator repeats itself: the
            // constraint is what turns that into a retry instead of a duplicate.
            entity.HasIndex(item => item.TicketCode).IsUnique();
            entity.HasOne(item => item.User)
                .WithMany()
                .HasForeignKey(item => item.UserId)
                .OnDelete(DeleteBehavior.Cascade);
        });
    }
}
