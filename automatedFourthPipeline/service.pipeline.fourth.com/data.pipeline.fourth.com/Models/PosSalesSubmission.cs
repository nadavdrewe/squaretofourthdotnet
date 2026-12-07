using System;
using System.ComponentModel.DataAnnotations;

namespace data.pipeline.fourth.com.Models
{
    public class PosSalesSubmission
    {
        public int Id { get; set; }
        public int BrandId { get; set; }
        public int StoreIntegrationId { get; set; }
        public StoreIntegration StoreIntegration { get; set; }
        [Required, StringLength(128)]
        public string SquareLocationId { get; set; }
        [Required, StringLength(255)]
        public string FourthSiteCode { get; set; }
        [Required, StringLength(255)]
        public string GatewayOrigin { get; set; }
        public DateOnly TradingDate { get; set; }
        public DateTime PeriodStartUtc { get; set; }
        public DateTime PeriodEndUtc { get; set; }
        [Required, StringLength(64)]
        public string PayloadSha256 { get; set; }
        [Required, StringLength(512)]
        public string FileName { get; set; }
        public int RowCount { get; set; }
        public long PayloadBytes { get; set; }
        [Required, StringLength(32)]
        public string Status { get; set; }
        public int? HttpStatusCode { get; set; }
        public DateTime ClaimedAtUtc { get; set; }
        public DateTime? OutcomeAtUtc { get; set; }
    }
}
