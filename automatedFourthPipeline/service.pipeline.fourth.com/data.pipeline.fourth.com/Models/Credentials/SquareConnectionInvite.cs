using System;

namespace data.pipeline.fourth.com.Models.Credentials
{
    public sealed class SquareConnectionInvite
    {
        public int Id { get; set; }
        public int BrandId { get; set; }
        public int ApplicationId { get; set; }
        public string ApplicationClientId { get; set; }
        public string Environment { get; set; }
        public string RedirectUri { get; set; }
        public string CodeHash { get; set; }
        public string ExpectedMerchantId { get; set; }
        public bool IncludeAttendance { get; set; }
        public bool IncludeInventory { get; set; }
        public int? ReplacesCredentialId { get; set; }
        public DateTime? CompletedAtUtc { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public DateTime ExpiresAtUtc { get; set; }
        public DateTime? RedeemedAtUtc { get; set; }
        public DateTime? RevokedAtUtc { get; set; }
    }
}
