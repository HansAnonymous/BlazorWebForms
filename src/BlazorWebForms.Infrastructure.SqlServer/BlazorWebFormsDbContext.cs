using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace BlazorWebForms.Infrastructure.SqlServer;

public sealed class BlazorWebFormsDbContext : DbContext
{
    public BlazorWebFormsDbContext(DbContextOptions<BlazorWebFormsDbContext> options) : base(options)
    {
    }

    public DbSet<FormEntity> Forms { get; set; } = null!;
    public DbSet<FormVersionEntity> FormVersions { get; set; } = null!;
    public DbSet<EntryEntity> Entries { get; set; } = null!;
    public DbSet<EntrySearchIndexEntity> EntrySearchIndex { get; set; } = null!;
    public DbSet<EntryFileMetadataEntity> EntryFiles { get; set; } = null!;
    public DbSet<EntryRevisionEntity> EntryRevisions { get; set; } = null!;
    public DbSet<ApprovalStepEntity> ApprovalSteps { get; set; } = null!;
    public DbSet<ApprovalAuditEventEntity> ApprovalAuditEvents { get; set; } = null!;
    public DbSet<WorkflowConversationMessageEntity> WorkflowConversationMessages { get; set; } = null!;
    public DbSet<FormPermissionEntity> FormPermissions { get; set; } = null!;
    public DbSet<FormNotificationEntity> FormNotifications { get; set; } = null!;
    public DbSet<FormInvitationEntity> FormInvitations { get; set; } = null!;
    public DbSet<FormWebhookEntity> FormWebhooks { get; set; } = null!;
    public DbSet<FormAnalyticsEntity> FormAnalytics { get; set; } = null!;

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        var jsonOptions = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

        var dictStringConverter = new ValueConverter<Dictionary<string, string>, string>(
            v => JsonSerializer.Serialize(v, jsonOptions),
            v => JsonSerializer.Deserialize<Dictionary<string, string>>(v, jsonOptions) ?? new());

        var dictNullableConverter = new ValueConverter<Dictionary<string, string?>, string>(
            v => JsonSerializer.Serialize(v, jsonOptions),
            v => JsonSerializer.Deserialize<Dictionary<string, string?>>(v, jsonOptions) ?? new());

        modelBuilder.Entity<FormEntity>(b =>
        {
            b.ToTable("Forms");
            b.HasKey(x => x.Id);
            b.Property(x => x.Key).IsRequired();
            b.Property(x => x.Name).IsRequired();
            b.Property(x => x.Description).HasMaxLength(2000);
            b.Property(x => x.ArchivedUtc).HasColumnType("datetimeoffset");
            b.Property(x => x.DraftDefinitionJson).HasColumnType("nvarchar(max)");
            b.Property(x => x.PublicationNotYetOpenMessage).HasMaxLength(2000);
            b.Property(x => x.PublicationClosedMessage).HasMaxLength(2000);
            b.Property(x => x.PublicationCapReachedMessage).HasMaxLength(2000);
            b.Property(x => x.PublicationConfirmationMessage).HasMaxLength(4000);
            b.Property(x => x.PublicationConfirmationRedirectUrl).HasMaxLength(2048);
            b.Property(x => x.PublicationAccessPasswordHash).HasMaxLength(256);
            b.Property(x => x.RowVersion).HasColumnType("rowversion").ValueGeneratedOnAddOrUpdate();
            b.HasIndex(x => x.Key).IsUnique();
            b.HasIndex(x => x.PublicationSlug).IsUnique();
            b.HasIndex(x => x.UpdatedUtc);
            b.HasIndex(x => x.ArchivedUtc);
            b.HasMany(x => x.Versions).WithOne(v => v.Form).HasForeignKey(v => v.FormId).OnDelete(DeleteBehavior.Cascade);
            b.HasMany(x => x.Permissions).WithOne(p => p.Form).HasForeignKey(p => p.FormId).OnDelete(DeleteBehavior.Cascade);
            b.HasMany(x => x.Notifications).WithOne(n => n.Form).HasForeignKey(n => n.FormId).OnDelete(DeleteBehavior.Cascade);
            b.HasMany(x => x.Webhooks).WithOne(w => w.Form).HasForeignKey(w => w.FormId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<FormVersionEntity>(b =>
        {
            b.ToTable("FormVersions");
            b.HasKey(x => x.Id);
            b.Property(x => x.DefinitionJson).HasColumnType("nvarchar(max)");
            b.HasIndex(x => new { x.FormId, x.VersionNumber }).IsUnique();
        });

        modelBuilder.Entity<EntryEntity>(b =>
        {
            b.ToTable("Entries");
            b.HasKey(x => x.Id);
            b.Property(x => x.SubmittedBy).HasMaxLength(256);
            b.Property(x => x.SubmittedByEmail).HasMaxLength(256);
            b.Property(x => x.Answers).HasConversion(dictNullableConverter).HasColumnType("nvarchar(max)");
            b.Property(x => x.SearchIndex).HasConversion(dictStringConverter).HasColumnType("nvarchar(max)");
            b.Property(x => x.Score).HasColumnType("decimal(18,2)");
            b.Property(x => x.RowVersion).IsRowVersion();
            b.HasIndex(x => x.FormId);
            b.HasIndex(x => new { x.FormId, x.SubmittedUtc });
            b.HasIndex(x => new { x.FormId, x.Status, x.SubmittedUtc });
            b.HasIndex(x => x.Status);
            b.HasIndex(x => x.SubmittedUtc);
            b.HasMany(x => x.Revisions).WithOne(r => r.Entry).HasForeignKey(r => r.EntryId).OnDelete(DeleteBehavior.Cascade);
            b.HasMany(x => x.ApprovalSteps).WithOne(a => a.Entry).HasForeignKey(a => a.EntryId).OnDelete(DeleteBehavior.Cascade);
            b.HasMany(x => x.ApprovalAuditTrail).WithOne(a => a.Entry).HasForeignKey(a => a.EntryId).OnDelete(DeleteBehavior.Cascade);
            b.HasMany(x => x.ConversationMessages).WithOne(m => m.Entry).HasForeignKey(m => m.EntryId).OnDelete(DeleteBehavior.Cascade);
            b.HasMany(x => x.SearchIndexEntries).WithOne(s => s.Entry).HasForeignKey(s => s.EntryId).OnDelete(DeleteBehavior.Cascade);
            b.HasMany(x => x.Files).WithOne(f => f.Entry).HasForeignKey(f => f.EntryId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkflowConversationMessageEntity>(b =>
        {
            b.ToTable("WorkflowConversationMessages");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.StageId).IsRequired();
            b.Property(x => x.AuthorEmail).IsRequired();
            b.Property(x => x.AuthorName).IsRequired();
            b.Property(x => x.Body).IsRequired();
            b.HasIndex(x => new { x.EntryId, x.CreatedUtc });
        });

        modelBuilder.Entity<EntryRevisionEntity>(b =>
        {
            b.ToTable("EntryRevisions");
            b.HasKey(x => x.Id);
            b.Property(x => x.Answers).HasConversion(dictNullableConverter).HasColumnType("nvarchar(max)");
            b.HasIndex(x => new { x.EntryId, x.RevisionNumber }).IsUnique();
        });

        modelBuilder.Entity<ApprovalStepEntity>(b =>
        {
            b.ToTable("ApprovalSteps");
            b.HasKey(x => x.Id);
            b.Property(x => x.RejectionReason).HasMaxLength(2000);
            b.Property(x => x.Instructions).HasMaxLength(4000);
            b.Property(x => x.DelegatedToEmail).HasMaxLength(256);
            b.Property(x => x.DelegatedToName).HasMaxLength(256);
            b.Property(x => x.AcceptorsJson).HasColumnType("nvarchar(max)");
            b.HasIndex(x => new { x.EntryId, x.Order }).IsUnique();
            b.HasIndex(x => x.Status);
        });

        modelBuilder.Entity<ApprovalAuditEventEntity>(b =>
        {
            b.ToTable("ApprovalAuditEvents");
            b.HasKey(x => x.Id);
            b.Property(x => x.ActorDisplayName).HasMaxLength(256).IsRequired();
            b.Property(x => x.Signature).HasMaxLength(1024);
            b.Property(x => x.Reason).HasMaxLength(2000);
            b.Property(x => x.CorrelationId).HasMaxLength(128);
            b.HasIndex(x => new { x.EntryId, x.OccurredUtc });
            b.HasIndex(x => new { x.EntryId, x.Action });
        });

        modelBuilder.Entity<FormPermissionEntity>(b =>
        {
            b.ToTable("FormPermissions");
            b.HasKey(x => x.Id);
            b.Property(x => x.ScopeType).HasMaxLength(32).IsRequired();
            b.Property(x => x.ScopeValue).HasMaxLength(128);
            b.HasIndex(x => new { x.FormId, x.UserId }).IsUnique();
            b.HasIndex(x => new { x.FormId, x.ScopeType, x.ScopeValue });
        });

        modelBuilder.Entity<FormNotificationEntity>(b =>
        {
            b.ToTable("FormNotifications");
            b.HasKey(x => x.Id);
            b.HasIndex(x => new { x.FormId, x.Email }).IsUnique();
        });

        modelBuilder.Entity<FormInvitationEntity>(b =>
        {
            b.ToTable("FormInvitations");
            b.HasKey(x => x.Id);
            b.Property(x => x.Email).HasMaxLength(256).IsRequired();
            b.Property(x => x.ScopeType).HasMaxLength(32).IsRequired();
            b.Property(x => x.ScopeValue).HasMaxLength(128);
            b.Property(x => x.Token).HasMaxLength(128).IsRequired();
            b.HasIndex(x => x.Token).IsUnique();
            b.HasIndex(x => new { x.FormId, x.Email, x.Status });
            b.HasOne(x => x.Form).WithMany().HasForeignKey(x => x.FormId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<FormWebhookEntity>(b =>
        {
            b.ToTable("FormWebhooks");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).ValueGeneratedNever();
            b.Property(x => x.Url).HasMaxLength(2048).IsRequired();
            b.Property(x => x.Secret).HasMaxLength(256);
            b.Property(x => x.TriggerEventsJson).HasColumnType("nvarchar(max)");
            b.Property(x => x.HeadersJson).HasColumnType("nvarchar(max)");
            b.HasIndex(x => new { x.FormId, x.IsEnabled });
            b.HasOne(x => x.Form).WithMany(f => f.Webhooks).HasForeignKey(x => x.FormId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<FormAnalyticsEntity>(b =>
        {
            b.ToTable("FormAnalytics");
            b.HasKey(x => x.FormId);
            b.Property(x => x.LastUpdatedUtc).HasColumnType("datetimeoffset");
            b.HasOne(x => x.Form).WithOne().HasForeignKey<FormAnalyticsEntity>(x => x.FormId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<EntrySearchIndexEntity>(b =>
        {
            b.ToTable("EntrySearchIndex");
            b.HasKey(x => x.Id);
            b.Property(x => x.Key).IsRequired();
            b.Property(x => x.Value).IsRequired();
            b.HasIndex(x => new { x.Key, x.Value });
            b.HasIndex(x => new { x.EntryId, x.Key });
            b.HasOne(x => x.Entry).WithMany(e => e.SearchIndexEntries).HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<EntryFileMetadataEntity>(b =>
        {
            b.ToTable("EntryFiles");
            b.HasKey(x => x.Id);
            b.Property(x => x.FieldId).HasMaxLength(128).IsRequired();
            b.Property(x => x.FileName).HasMaxLength(260).IsRequired();
            b.Property(x => x.ContentType).HasMaxLength(128).IsRequired();
            b.Property(x => x.RelativePath).HasMaxLength(512).IsRequired();
            b.Property(x => x.Sha256).HasMaxLength(64).IsRequired();
            b.Property(x => x.UploadedByEmail).HasMaxLength(256).IsRequired();
            b.HasIndex(x => x.EntryId);
            b.HasIndex(x => new { x.EntryId, x.FieldId });
            b.HasIndex(x => x.RelativePath).IsUnique();
            b.HasOne(x => x.Entry).WithMany(e => e.Files).HasForeignKey(x => x.EntryId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
