using System;
using System.ComponentModel.DataAnnotations;

namespace data.pipeline.fourth.com.Models
{
    public class SquareAttendanceCheckpoint
    {
        public int Id { get; set; }
        public int StoreIntegrationId { get; set; }
        public StoreIntegration StoreIntegration { get; set; }
        [Required, StringLength(128)] public string SquareLocationId { get; set; }
        [Required, StringLength(128)] public string LocationTimezone { get; set; }
        [StringLength(128)] public string SquareMerchantId { get; set; }
        public int? SquareOAuthApplicationId { get; set; }
        [StringLength(16)] public string SquareEnvironment { get; set; }
        public DateTime CompletedThroughUtc { get; set; }
        [ConcurrencyCheck] public Guid RevisionToken { get; set; }
    }

    public class SquareAttendanceRevision
    {
        public long Id { get; set; }
        public int CheckpointId { get; set; }
        public SquareAttendanceCheckpoint Checkpoint { get; set; }
        [Required, StringLength(128)] public string TimecardId { get; set; }
        public int RevisionNumber { get; set; }
        public int? SourceVersion { get; set; }
        public DateTimeOffset? SourceUpdatedAt { get; set; }
        [StringLength(64)] public string SourceHash { get; set; }
        public bool RevisionConflict { get; set; }
        [Required, StringLength(32)] public string Readiness { get; set; }
        [Required, StringLength(64)] public string PayloadSha256 { get; set; }
        [Required] public string ObservationJson { get; set; }
        public DateTime ObservedAtUtc { get; set; }
    }

    public class SquareAttendanceDeletion
    {
        public long Id { get; set; }
        public int BrandId { get; set; }
        public int OAuthApplicationId { get; set; }
        [Required, StringLength(128)] public string EventId { get; set; }
        [Required, StringLength(128)] public string MerchantId { get; set; }
        [Required, StringLength(128)] public string TimecardId { get; set; }
        public DateTime OccurredAtUtc { get; set; }
    }

    public class SquareAttendanceRefreshRequest
    {
        public long Id { get; set; }
        public int BrandId { get; set; }
        public int OAuthApplicationId { get; set; }
        [Required, StringLength(128)] public string MerchantId { get; set; }
        [Required, StringLength(128)] public string EventId { get; set; }
        [Required, StringLength(32)] public string EventType { get; set; }
        [Required, StringLength(128)] public string TimecardId { get; set; }
        [Required, StringLength(128)] public string SquareLocationId { get; set; }
        public int? SourceVersion { get; set; }
        public DateTimeOffset? SourceUpdatedAt { get; set; }
        public DateTime OccurredAtUtc { get; set; }
        public DateTime? ProcessedAtUtc { get; set; }
        public int AttemptCount { get; set; }
        public DateTime? NextAttemptAtUtc { get; set; }
    }
}
