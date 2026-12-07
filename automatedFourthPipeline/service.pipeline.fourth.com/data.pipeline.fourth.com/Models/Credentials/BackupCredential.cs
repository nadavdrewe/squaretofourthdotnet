using System;

namespace data.pipeline.fourth.com.Models.Credentials
{
    // No FK to CredentialsPool: this row must survive accidental loss of the primary credential.
    public sealed class BackupCredential
    {
        public int CredentialId { get; set; }
        public int BrandId { get; set; }
        public int SquareOAuthApplicationId { get; set; }
        [System.ComponentModel.DataAnnotations.StringLength(191)]
        public string SquareClientId { get; set; }
        public bool? IncludesAttendance { get; set; }
        public bool IncludesInventory { get; set; }
        public string Environment { get; set; }
        public string MerchantId { get; set; }
        public string EncryptedAccessToken { get; set; }
        public string EncryptedRefreshToken { get; set; }
        public string AccessTokenExpiresAt { get; set; }
        public DateTime ConsentStartedAtUtc { get; set; }
        public DateTime BackedUpAtUtc { get; set; }
    }
}
