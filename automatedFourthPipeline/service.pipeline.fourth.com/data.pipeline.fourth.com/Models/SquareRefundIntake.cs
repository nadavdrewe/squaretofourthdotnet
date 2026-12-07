using System;
using System.ComponentModel.DataAnnotations;

namespace data.pipeline.fourth.com.Models
{
    public sealed class SquareRefundCheckpoint
    {
        [Key] public int StoreIntegrationId { get; set; }
        public int BrandId { get; set; }
        public StoreIntegration StoreIntegration { get; set; }
        [Required, StringLength(128)] public string SquareMerchantId { get; set; }
        [Required, StringLength(128)] public string SquareLocationId { get; set; }
        public DateTime CompletedThroughUtc { get; set; }
        [ConcurrencyCheck] public Guid RevisionToken { get; set; }
    }

    public sealed class SquareRefundObservation
    {
        public long Id { get; set; }
        public int StoreIntegrationId { get; set; }
        [Required, StringLength(192)] public string RefundId { get; set; }
        [StringLength(192)] public string PaymentId { get; set; }
        [StringLength(192)] public string OrderId { get; set; }
        [Required, StringLength(16)] public string Status { get; set; }
        [Required, StringLength(8)] public string Currency { get; set; }
        public long MinorUnits { get; set; }
        public DateTime SquareCreatedAtUtc { get; set; }
        public DateTime SquareUpdatedAtUtc { get; set; }
        public DateTime LastCheckedAtUtc { get; set; }
        public DateTime? FirstCompletionObservedAtUtc { get; set; }
        public bool Conflict { get; set; }
    }
}
