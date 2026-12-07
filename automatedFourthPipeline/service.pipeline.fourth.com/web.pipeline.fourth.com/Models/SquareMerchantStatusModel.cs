using System;

namespace web.pipeline.fourth.com.Models
{
    public sealed record SquareMerchantStatusRow(int BrandId, string Name, string OwnerContact, bool Active,
        string Stage, string MerchantId, string Environment, string Application, string AccessToken, string RefreshToken,
        string Backup, string[] MissingScopes, bool AttendanceRequired, bool ScopeEvidence, DateTimeOffset? Expires,
        DateTime? RefreshedAt, DateTime? BackupAt, int MappedLocations, int ConfirmedSalesMappings,
        int WorkforceMappings, bool CanVerify, SquareMerchantLiveCheck Live, DateTime? ConsentStartedUtc = null,
        bool InventoryRequired = false);

    public sealed record SquareMerchantLiveCheck(DateTime CheckedAtUtc, string Result, string[] Scopes, string[] MissingScopes);
}
