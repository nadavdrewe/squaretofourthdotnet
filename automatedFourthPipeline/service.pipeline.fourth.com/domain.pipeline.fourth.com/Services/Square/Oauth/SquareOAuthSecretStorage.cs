using System;
using System.Security.Cryptography;
using System.Text.Json;
using data.pipeline.fourth.com.Models.Credentials;
using data.pipeline.fourth.com.Models;

namespace domain.pipeline.fourth.com.Services.Square.Oauth
{
    /// <summary>Versioned, authenticated encryption for Square OAuth secrets only.</summary>
    public sealed class SquareOAuthSecretStorage(string activeKey, Func<string, string> resolveKey)
    {
        private const string Prefix = "sqenc:v1:";
        private const string EnvelopeNamespace = "sqenc:";
        private const int NonceLength = 12;
        private const int TagLength = 16;

        public static SquareOAuthSecretStorage FromEnvironment() => new(
            Environment.GetEnvironmentVariable("SquareOAuthStorage__ActiveKey"),
            id => Environment.GetEnvironmentVariable("SquareOAuthStorage__Key_" + id));

        public string ReadAccessToken(BaseCredential credential) =>
            Read(credential.LatestAccessToken, TokenContext(credential, "access"));
        public string ReadRefreshToken(BaseCredential credential) =>
            Read(credential.RefreshToken, TokenContext(credential, "refresh"));
        public string ReadCredentialClientSecret(BaseCredential credential) =>
            Read(credential.ClientSecret, TokenContext(credential, "client-secret"));
        public string WriteCredentialClientSecret(BaseCredential credential, string secret) =>
            Write(secret, TokenContext(credential, "client-secret"));
        public string ReadAppSecret(SquareOAuthApplication app) =>
            Read(app.ClientSecret, AppContext(app));
        internal string OpenProtectedAppSecret(SquareOAuthApplication app) =>
            app.ClientSecret?.StartsWith(Prefix, StringComparison.Ordinal) == true ? ReadAppSecret(app) : throw Unreadable();
        public string WriteAppSecret(SquareOAuthApplication app, string secret) =>
            Write(secret, AppContext(app));

        public string ProtectPosGatewayPassword(int brandId, PosGatewayConnection connection, string value)
        {
            RequireActiveKey();
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException("A POS Gateway password must be provisioned.");
            return Write(value, PosGatewayContext(brandId, connection));
        }

        public string OpenPosGatewayPassword(int brandId, PosGatewayConnection connection)
        {
            if (connection.EncryptedPassword?.StartsWith(Prefix, StringComparison.Ordinal) != true)
                throw new InvalidOperationException("An encrypted POS Gateway password is required.");
            return Read(connection.EncryptedPassword, PosGatewayContext(brandId, connection));
        }

        public void RequireActiveKey()
        {
            if (string.IsNullOrWhiteSpace(activeKey))
                throw new InvalidOperationException("An active Square write key is required.");
            CryptographicOperations.ZeroMemory(GetKey(activeKey));
        }

        internal void WriteBackupTokens(BackupCredential backup, string accessToken, string refreshToken)
        {
            RequireActiveKey();
            if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(refreshToken))
                throw new InvalidOperationException("A Square credential backup requires both tokens.");
            backup.EncryptedAccessToken = Write(accessToken, BackupContext(backup, "access"));
            backup.EncryptedRefreshToken = Write(refreshToken, BackupContext(backup, "refresh"));
        }

        // For explicit recovery tooling only. Normal portal and worker reads never consult this table.
        public string ReadBackupRefreshToken(BackupCredential backup) =>
            ReadBackupToken(backup, backup.EncryptedRefreshToken, "refresh");

        public string ReadBackupAccessToken(BackupCredential backup) =>
            ReadBackupToken(backup, backup.EncryptedAccessToken, "access");

        private string ReadBackupToken(BackupCredential backup, string ciphertext, string field)
        {
            if (ciphertext?.StartsWith(Prefix, StringComparison.Ordinal) != true)
                throw Unreadable();
            return Read(ciphertext, BackupContext(backup, field));
        }

        public bool IsOnActiveKey(string value) =>
            string.IsNullOrEmpty(value) || value.StartsWith(Prefix + activeKey + ":", StringComparison.Ordinal);

        public void ProtectTokens(BaseCredential credential, BaseCredential prior = null)
        {
            if (prior != null) RequireWritable(prior.LatestAccessToken, prior.RefreshToken);
            credential.LatestAccessToken = Write(credential.LatestAccessToken, TokenContext(credential, "access"));
            credential.RefreshToken = Write(credential.RefreshToken, TokenContext(credential, "refresh"));
        }

        public void RequireWritable(params string[] existing)
        {
            if (string.IsNullOrWhiteSpace(activeKey))
            {
                if (Array.Exists(existing, x => x?.StartsWith(EnvelopeNamespace, StringComparison.Ordinal) == true))
                    throw new InvalidOperationException("Encrypted Square credentials require an active write key.");
                return;
            }
            CryptographicOperations.ZeroMemory(GetKey(activeKey));
        }

        private string Write(string value, byte[] context)
        {
            if (string.IsNullOrEmpty(value) || string.IsNullOrWhiteSpace(activeKey)) return value;
            if (value.StartsWith(EnvelopeNamespace, StringComparison.Ordinal))
                throw new InvalidOperationException("Square secret storage expected an unencrypted input.");
            var key = GetKey(activeKey);
            var bytes = System.Text.Encoding.UTF8.GetBytes(value);
            try
            {
                var output = new byte[NonceLength + TagLength + bytes.Length];
                var nonce = output.AsSpan(0, NonceLength);
                RandomNumberGenerator.Fill(nonce);
                using var cipher = new AesGcm(key, TagLength);
                cipher.Encrypt(nonce, bytes, output.AsSpan(NonceLength + TagLength),
                    output.AsSpan(NonceLength, TagLength), context);
                return Prefix + activeKey + ":" + Convert.ToBase64String(output);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                CryptographicOperations.ZeroMemory(bytes);
            }
        }

        private string Read(string value, byte[] context)
        {
            if (value?.StartsWith(EnvelopeNamespace, StringComparison.Ordinal) != true) return value;
            if (!value.StartsWith(Prefix, StringComparison.Ordinal)) throw Unreadable();
            var separator = value.IndexOf(':', Prefix.Length);
            if (separator <= Prefix.Length) throw Unreadable();
            var key = GetKey(value[Prefix.Length..separator]);
            byte[] plain = null;
            try
            {
                var encoded = Convert.FromBase64String(value[(separator + 1)..]);
                if (encoded.Length <= NonceLength + TagLength) throw Unreadable();
                plain = new byte[encoded.Length - NonceLength - TagLength];
                using var cipher = new AesGcm(key, TagLength);
                cipher.Decrypt(encoded.AsSpan(0, NonceLength), encoded.AsSpan(NonceLength + TagLength),
                    encoded.AsSpan(NonceLength, TagLength), plain, context);
                return System.Text.Encoding.UTF8.GetString(plain);
            }
            catch (Exception ex) when (ex is FormatException or CryptographicException) { throw Unreadable(); }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                if (plain != null) CryptographicOperations.ZeroMemory(plain);
            }
        }

        private byte[] GetKey(string id)
        {
            if (id is not { Length: > 0 and <= 32 }) throw Unreadable();
            foreach (var ch in id)
                if (!char.IsAsciiLetterOrDigit(ch) && ch != '_') throw Unreadable();
            try
            {
                var value = resolveKey(id);
                if (string.IsNullOrWhiteSpace(value)) throw Unreadable();
                var bytes = Convert.FromBase64String(value);
                if (bytes.Length == 32) return bytes;
                CryptographicOperations.ZeroMemory(bytes);
                throw Unreadable();
            }
            catch (FormatException) { throw Unreadable(); }
        }

        private static InvalidOperationException Unreadable() =>
            new("Square credential could not be protected or opened. Check the configured Square key ring.");

        private static byte[] TokenContext(BaseCredential credential, string field) =>
            JsonSerializer.SerializeToUtf8Bytes(new { Domain = "SquareToken", credential.Id, credential.BrandId, credential.StoreId, field });
        private static byte[] BackupContext(BackupCredential backup, string field) =>
            backup.IncludesInventory
                ? JsonSerializer.SerializeToUtf8Bytes(new { Domain = "SquareBackupTokenWithInventory", backup.CredentialId, backup.BrandId,
                    backup.SquareOAuthApplicationId, backup.Environment, backup.MerchantId, backup.SquareClientId,
                    backup.IncludesAttendance, backup.IncludesInventory, field })
            : backup.SquareClientId == null
                ? JsonSerializer.SerializeToUtf8Bytes(new { Domain = "SquareBackupToken", backup.CredentialId, backup.BrandId,
                    backup.SquareOAuthApplicationId, backup.Environment, backup.MerchantId, field })
                : JsonSerializer.SerializeToUtf8Bytes(new { Domain = "SquareBackupTokenBound", backup.CredentialId, backup.BrandId,
                    backup.SquareOAuthApplicationId, backup.Environment, backup.MerchantId, backup.SquareClientId,
                    backup.IncludesAttendance, field });
        private static byte[] AppContext(SquareOAuthApplication app) =>
            JsonSerializer.SerializeToUtf8Bytes(new { Domain = "SquareAppSecret", app.ApplicationId, app.Environment });
        private static byte[] PosGatewayContext(int brandId, PosGatewayConnection connection) =>
            JsonSerializer.SerializeToUtf8Bytes(new { Domain = "FourthPosGateway", BrandId = brandId, connection.StoreIntegrationId,
                connection.Environment, connection.TokenUrl, connection.FilesUrl, connection.SiteLocationCode, connection.Username });
    }
}
