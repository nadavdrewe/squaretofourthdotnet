using System;
using com.fourth.pipeline.pos.Model;
using data.pipeline.fourth.com.Models;
using data.pipeline.fourth.com.Models.Configs;
using data.pipeline.fourth.com.Models.Configs.Store;
using data.pipeline.fourth.com.Models.Credentials;
using data.pipeline.fourth.com.Models.CredentialTypes;
using data.pipeline.fourth.com.Models.Mappings;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace domain.pipeline.fourth.com.Models
{
    public class FourthPipelineContext : DbContext
    {
        public const string connectionString = "";

        public DbSet<Global> Globals { get; set; }
        public DbSet<Brand> Brands { get; set; }
        public DbSet<BlankSkuRecipient> BlankSkuRecipients { get; set; }
        //Integrations
        public DbSet<BrandIntegration> BrandIntegrations { get; set; }
        public DbSet<Store> Stores { get; set; }
        public DbSet<StoreIntegration> StoreIntegrations { get; set; }
        public DbSet<PipelineRunRecord> PipelineRunRecords { get; set; }
        public DbSet<PosSalesSubmission> PosSalesSubmissions { get; set; }
        public DbSet<PosSalesSubmissionTotal> PosSalesSubmissionTotals { get; set; }
        public DbSet<PosGatewayConnection> PosGatewayConnections { get; set; }
        public DbSet<PosSalesReview> PosSalesReviews { get; set; }
        public DbSet<SquareRefundCheckpoint> SquareRefundCheckpoints { get; set; }
        public DbSet<SquareRefundObservation> SquareRefundObservations { get; set; }
        public DbSet<SquareAttendanceCheckpoint> SquareAttendanceCheckpoints { get; set; }
        public DbSet<SquareAttendanceRevision> SquareAttendanceRevisions { get; set; }
        public DbSet<SquareAttendanceDeletion> SquareAttendanceDeletions { get; set; }
        public DbSet<SquareAttendanceRefreshRequest> SquareAttendanceRefreshRequests { get; set; }
        public DbSet<PipelineEventLog> PipelineEventLogs { get; set; }
        public DbSet<ClientAccess> ClientAccesses { get; set; }
        public DbSet<CustomerOnboardingInvite> CustomerOnboardingInvites { get; set; }

        /// <summary>
        /// Revel Store Config for Revel integrations
        /// </summary>
        public DbSet<RevelStoreConfig> RevelStoreConfigs { get; set; }
        /// <summary>
        /// LS Store config for LS Resto
        /// </summary>
        public DbSet<LightspeedRestoStoreConfig> LightspeedRestoStoreConfig { get; set; }
        /// <summary>
        /// Fourth Sales API configs
        /// </summary>
        public DbSet<FourthSalesApiStoreConfig> FourthSalesApiStoreConfig { get; set; }
        public DbSet<FourthWorkforceStoreConfig> FourthWorkforceStoreConfigs { get; set; }

        public DbSet<SquareStoreConfig> SquareStoreConfigs { get; set; }
        public DbSet<SquareEmployeeMapping> SquareEmployeeMappings { get; set; }

        public DbSet<RevenueCenterCategoryMapping> RevenueCenterCategoryMappings { get; set; }


        /// <summary>
        /// All creds are store here unless they need customer type. Query by store / brand and IntegrationCredentialTypes
        /// </summary>
        public DbSet<BaseCredential> CredentialsPool { get; set; }
        public DbSet<BackupCredential> BackupCredentials { get; set; }
        public DbSet<SquareOAuthApplication> SquareOAuthApplications { get; set; }
        public DbSet<SquareConnectionInvite> SquareConnectionInvites { get; set; }
        public DbSet<SquareSellerProfile> SquareSellerProfiles { get; set; }
        public DbSet<SquareOAuthRevocation> SquareOAuthRevocations { get; set; }

        public FourthPipelineContext()
        {

        }

        public FourthPipelineContext(DbContextOptions<FourthPipelineContext> options) : base(options) { }

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            if (!optionsBuilder.IsConfigured)
            {
                var configuredConnectionString = Environment.GetEnvironmentVariable("ConnectionStrings__FourthSalesPipelineContext");
                if (string.IsNullOrWhiteSpace(configuredConnectionString))
                {
                    throw new InvalidOperationException("Set ConnectionStrings__FourthSalesPipelineContext when creating FourthPipelineContext without configured options.");
                }

                optionsBuilder.UseSqlServer(configuredConnectionString);
            }
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            base.OnModelCreating(modelBuilder);
            modelBuilder.Entity<BlankSkuRecipient>(e =>
            {
                e.Property(x => x.Email).IsRequired().HasMaxLength(254);
                e.Property(x => x.Enabled).HasDefaultValue(false);
                e.HasIndex(x => new { x.BrandId, x.Email }).IsUnique();
                e.HasOne(x => x.Brand).WithMany().HasForeignKey(x => x.BrandId);
            });
            modelBuilder.Entity<PosSalesSubmissionTotal>().HasOne(x => x.Submission).WithOne()
                .HasForeignKey<PosSalesSubmissionTotal>(x => x.SubmissionId).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<BackupCredential>(e =>
            {
                e.HasKey(x => x.CredentialId);
                e.Property(x => x.CredentialId).ValueGeneratedNever();
                e.Property(x => x.Environment).HasMaxLength(16).IsRequired();
                e.Property(x => x.MerchantId).HasMaxLength(191).IsRequired();
                e.Property(x => x.AccessTokenExpiresAt).HasMaxLength(48);
                e.Property(x => x.EncryptedAccessToken).IsRequired();
                e.Property(x => x.EncryptedRefreshToken).IsRequired();
                e.HasIndex(x => x.BrandId);
                e.HasOne<Brand>().WithMany().HasForeignKey(x => x.BrandId).OnDelete(DeleteBehavior.Cascade);
                e.HasIndex(x => new { x.SquareOAuthApplicationId, x.Environment, x.MerchantId, x.ConsentStartedAtUtc });
            });
            modelBuilder.Entity<PosGatewayConnection>().HasIndex(x => new { x.StoreIntegrationId, x.Environment }).IsUnique();
            modelBuilder.Entity<PosGatewayConnection>().Property(x => x.Enabled).HasDefaultValue(false);

            modelBuilder.Entity<FourthWorkforceStoreConfig>()
                .HasOne(x => x.StoreIntegration)
                .WithOne(x => x.FourthWorkforceStoreConfig)
                .HasForeignKey<FourthWorkforceStoreConfig>(x => x.StoreIntegrationId);

            modelBuilder.Entity<SquareEmployeeMapping>()
                .HasIndex(x => new { x.StoreIntegrationId, x.SquareTeamMemberId })
                .HasDatabaseName("IX_SquareEmployeeMappings_StoreIntegrationId_SquareTeamMemberId_Active")
                .IsUnique()
                .HasFilter("[Active] = 1");

            modelBuilder.Entity<SquareOAuthRevocation>(e =>
            {
                e.HasKey(x => new { x.OAuthApplicationId, x.Environment, x.MerchantKey });
                e.Property(x => x.Environment).HasMaxLength(16);
                e.Property(x => x.MerchantKey).HasMaxLength(64);
            });
            modelBuilder.Entity<SquareOAuthApplication>()
                .HasIndex(x => new { x.Environment, x.ApplicationId })
                .IsUnique();
            modelBuilder.Entity<SquareConnectionInvite>(e =>
            {
                e.Property(x => x.CodeHash).HasMaxLength(64).IsRequired();
                e.Property(x => x.ApplicationClientId).HasMaxLength(191).IsRequired();
                e.Property(x => x.Environment).HasMaxLength(16).IsRequired();
                e.Property(x => x.RedirectUri).HasMaxLength(500).IsRequired();
                e.Property(x => x.ExpectedMerchantId).HasMaxLength(191);
                e.HasIndex(x => x.CodeHash).IsUnique();
                e.HasIndex(x => new { x.BrandId, x.Id });
                e.HasOne<Brand>().WithMany().HasForeignKey(x => x.BrandId).OnDelete(DeleteBehavior.Cascade);
                e.HasOne<SquareOAuthApplication>().WithMany().HasForeignKey(x => x.ApplicationId).OnDelete(DeleteBehavior.Restrict);
            });

            modelBuilder.Entity<PipelineRunRecord>()
                .HasIndex(x => new { x.StoreIntegrationId, x.DataType, x.TransactionDate });

            modelBuilder.Entity<SquareRefundCheckpoint>().HasOne(x => x.StoreIntegration).WithMany()
                .HasForeignKey(x => x.StoreIntegrationId);
            modelBuilder.Entity<SquareRefundObservation>().HasOne<SquareRefundCheckpoint>().WithMany()
                .HasForeignKey(x => x.StoreIntegrationId);
            modelBuilder.Entity<SquareRefundObservation>().HasIndex(x => new { x.StoreIntegrationId, x.RefundId }).IsUnique();
            modelBuilder.Entity<SquareRefundObservation>().HasIndex(x => new { x.StoreIntegrationId, x.Status, x.LastCheckedAtUtc });
            modelBuilder.Entity<PosSalesSubmission>().HasIndex(x => new { x.StoreIntegrationId, x.TradingDate }).IsUnique();
            modelBuilder.Entity<PosSalesSubmission>().HasIndex(x => new { x.BrandId, x.SquareLocationId, x.TradingDate }).IsUnique();
            modelBuilder.Entity<PosSalesSubmission>()
                .HasOne(x => x.StoreIntegration).WithMany().HasForeignKey(x => x.StoreIntegrationId)
                .OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<PosSalesReview>().HasIndex(x => new { x.SubmissionId, x.Revision }).IsUnique();
            modelBuilder.Entity<PosSalesReview>()
                .HasOne(x => x.Submission).WithMany().HasForeignKey(x => x.SubmissionId)
                .OnDelete(DeleteBehavior.Restrict);

            modelBuilder.Entity<SquareAttendanceCheckpoint>().HasIndex(x => x.StoreIntegrationId).IsUnique();
            modelBuilder.Entity<SquareAttendanceCheckpoint>().HasOne(x => x.StoreIntegration)
                .WithMany().HasForeignKey(x => x.StoreIntegrationId).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<SquareAttendanceRevision>()
                .HasIndex(x => new { x.CheckpointId, x.TimecardId, x.RevisionNumber }).IsUnique();
            modelBuilder.Entity<SquareAttendanceRevision>().HasOne(x => x.Checkpoint)
                .WithMany().HasForeignKey(x => x.CheckpointId).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<SquareAttendanceDeletion>().HasIndex(x => new { x.BrandId, x.EventId }).IsUnique();
            modelBuilder.Entity<SquareAttendanceDeletion>().HasIndex(x => new { x.BrandId, x.TimecardId });
            modelBuilder.Entity<SquareAttendanceRefreshRequest>().HasIndex(x => new { x.BrandId, x.EventId }).IsUnique();
            modelBuilder.Entity<SquareAttendanceRefreshRequest>().HasIndex(x =>
                new { x.BrandId, x.OAuthApplicationId, x.MerchantId, x.SquareLocationId, x.ProcessedAtUtc });

            modelBuilder.Entity<PipelineEventLog>()
                .HasIndex(x => new { x.StoreIntegrationId, x.DataType, x.TransactionDate, x.WhenCreatedUTC });

            modelBuilder.Entity<PipelineEventLog>()
                .HasIndex(x => new { x.CorrelationId, x.WhenCreatedUTC });

            modelBuilder.Entity<ClientAccess>()
                .HasIndex(x => new { x.BrandId, x.UserId })
                .IsUnique();
            modelBuilder.Entity<ClientAccess>()
                .HasIndex(x => new { x.BrandId, x.Email });

            modelBuilder.Entity<CustomerOnboardingInvite>()
                .HasIndex(x => x.KeyHash)
                .IsUnique();
        }

    }
}
