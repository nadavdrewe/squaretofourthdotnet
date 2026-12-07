using System;
using System.ComponentModel.DataAnnotations;

namespace data.pipeline.fourth.com.Models
{
    public sealed class PosGatewayConnection
    {
        public int Id { get; set; }
        public int StoreIntegrationId { get; set; }
        public StoreIntegration StoreIntegration { get; set; }
        [Required, StringLength(16)] public string Environment { get; set; }
        [Required, StringLength(512)] public string TokenUrl { get; set; }
        [Required, StringLength(512)] public string FilesUrl { get; set; }
        [Required, StringLength(255)] public string SiteLocationCode { get; set; }
        [Required, StringLength(255)] public string Username { get; set; }
        [Required, StringLength(2048)] public string EncryptedPassword { get; set; }
        public bool Enabled { get; set; }
        [ConcurrencyCheck] public DateTime StagedAtUtc { get; set; }
        [StringLength(255)] public string ApprovalReference { get; set; }
        public DateTime? ApprovedAtUtc { get; set; }
        [StringLength(64)] public string ApprovedMappingSha256 { get; set; }
    }
}
