using System;
using System.Linq;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Services.Square.Oauth;

namespace web.pipeline.fourth.com.Services
{
    public static class SquareMerchantStatusPolicy
    {
        public static string[] MissingScopes(string[] granted, bool attendanceRequired, bool inventoryRequired = false) =>
            SquareOAuthReadScopes.ForConsent(attendanceRequired, inventoryRequired)
                .Except(granted ?? [], StringComparer.Ordinal).ToArray();

        public static bool IsBound(BaseCredential credential, SquareOAuthTokenMetadata binding, SquareOAuthApplication app) =>
            credential is { Active: true, StoreId: null } && app is { Active: true } &&
            binding?.SquareOAuthApplicationId == app.Id && !string.IsNullOrWhiteSpace(binding.SquareMerchantId) &&
            binding.SquareEnvironment == app.Environment &&
            app.Environment is SquareOAuthEnvironment.Production or SquareOAuthEnvironment.Sandbox &&
            credential.ClientId == app.ApplicationId && credential.BaseEndpoint == SquareOAuthEnvironment.GetBaseUrl(app.Environment);

        public static string Stage(bool active, bool bound, int credentialCount, BaseCredential last,
            SquareConnectionInvite invite, DateTime now)
        {
            if (!active) return "Integration inactive";
            if (credentialCount > 1) return "Multiple active grants — review";
            if (bound) return "OAuth complete";
            if (credentialCount == 1) return "Active credential — binding not verified";
            if (last?.SupplimentalData1 == SquareOAuthRevocationPersistence.RevokedState) return "Revoked at Square";
            if (last?.SupplimentalData1 == SquareOAuthAuthorizationPersistence.DisconnectedState) return "Disconnected locally";
            if (invite?.RevokedAtUtc != null) return "Invite cancelled";
            if (invite?.RedeemedAtUtc is DateTime redeemed)
                return redeemed >= now.AddMinutes(-10) ? "Code used — awaiting Square" : "OAuth not completed — issue a new code";
            if (invite != null) return invite.ExpiresAtUtc > now ? "Code ready — not used" : "Code expired";
            var pending = SquareOAuthPendingAuthorization.FromStoredValue(last?.SupplimentalData1);
            return pending?.CreatedAtUtc >= now.AddMinutes(-10) ? "Awaiting Square" : "Not started";
        }

        public static (string Access, string Refresh, string Backup) Inspect(BaseCredential credential, BackupCredential backup,
            SquareOAuthTokenMetadata binding, SquareOAuthSecretStorage storage)
        {
            if (credential == null) return ("Not stored", "Not stored", InspectOrphanBackup(backup, storage));
            var access = InspectToken(credential.LatestAccessToken, () => storage.ReadAccessToken(credential), out var accessValue);
            var refresh = InspectToken(credential.RefreshToken, () => storage.ReadRefreshToken(credential), out var refreshValue);
            if (backup == null) return (access, refresh, "Not stored");
            if (backup.CredentialId != credential.Id || backup.BrandId != credential.BrandId || binding == null ||
                binding.SquareMerchantId != backup.MerchantId || binding.SquareEnvironment != backup.Environment ||
                binding.SquareOAuthApplicationId != backup.SquareOAuthApplicationId || backup.SquareClientId != credential.ClientId ||
                backup.IncludesInventory != SquareOAuthReadScopes.HasInventory(binding.SquareScopes))
                return (access, refresh, "Binding mismatch");
            try
            {
                var backupAccess = storage.ReadBackupAccessToken(backup);
                var backupRefresh = storage.ReadBackupRefreshToken(backup);
                if (string.IsNullOrEmpty(backupAccess) || string.IsNullOrEmpty(backupRefresh))
                    return (access, refresh, "Backup incomplete");
                return (access, refresh, accessValue == backupAccess && refreshValue == backupRefresh
                    ? "Encrypted · matches current pair" : "Encrypted · does not match current pair");
            }
            catch (InvalidOperationException) { return (access, refresh, "Unreadable"); }
        }

        private static string InspectOrphanBackup(BackupCredential backup, SquareOAuthSecretStorage storage)
        {
            if (backup == null) return "Not stored";
            try
            {
                return string.IsNullOrWhiteSpace(storage.ReadBackupAccessToken(backup)) ||
                    string.IsNullOrWhiteSpace(storage.ReadBackupRefreshToken(backup))
                    ? "Backup incomplete" : "Encrypted backup present · primary missing";
            }
            catch (InvalidOperationException) { return "Unreadable"; }
        }

        private static string InspectToken(string value, Func<string> read, out string clear)
        {
            clear = null;
            if (string.IsNullOrWhiteSpace(value)) return "Not stored";
            if (!value.StartsWith("sqenc:v1:", StringComparison.Ordinal)) return "Not encrypted";
            try
            {
                clear = read();
                return string.IsNullOrWhiteSpace(clear) ? "Unreadable" : "Encrypted · readable";
            }
            catch (InvalidOperationException) { return "Unreadable"; }
        }
    }
}
