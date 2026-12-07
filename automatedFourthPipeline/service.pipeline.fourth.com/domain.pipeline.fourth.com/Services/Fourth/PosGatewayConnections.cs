using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using com.fourth.pipeline.pos.Services.SalesApi;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.EntityFrameworkCore;
using shared.pipeline.fourth.com;

namespace domain.pipeline.fourth.com.Services.Fourth
{
    public sealed record PosGatewayMapping(FourthSalesExportContext Destination, string Sha256)
    {
        public bool Matches(FourthSalesExportContext candidate) => candidate != null &&
            candidate.SquareLocationId == Destination.SquareLocationId &&
            candidate.SiteLocationCode == Destination.SiteLocationCode &&
            candidate.RevenueCentreCode == Destination.RevenueCentreCode &&
            candidate.RevenueCentreDescription == Destination.RevenueCentreDescription &&
            candidate.UnitId == Destination.UnitId;
    }

    public static class PosGatewayConnections
    {
        public const string Test = "Test";
        public const string Production = "Production";

        public static IQueryable<StoreIntegration> ScopedStores(FourthPipelineContext db) =>
            db.StoreIntegrations.Where(x => x.IntegrationType == IntegrationTypes.SquareToFourthPosSales);

        public static async Task<PosGatewayConnection> FindScheduledAsync(FourthPipelineContext db, int brandId, int storeId,
            string squareEnvironment, FourthSalesExportContext destination, CancellationToken ct = default)
        {
            if (squareEnvironment != SquareOAuthEnvironment.Production)
                return null;
            var mapping = await ReadMappingAsync(db, brandId, storeId, ct);
            if (mapping == null || !mapping.Matches(destination))
                return null;
            var scoped = ScopedStores(db).Where(x => x.Active && x.Store.Active && x.Store.Brand.Active &&
                x.Id == storeId && x.Store.BrandId == brandId);
            return await db.PosGatewayConnections.AsNoTracking().SingleOrDefaultAsync(x => x.Enabled &&
                x.ApprovedAtUtc != null && x.ApprovalReference != null && x.ApprovalReference != "" &&
                x.SiteLocationCode == mapping.Destination.SiteLocationCode && x.ApprovedMappingSha256 == mapping.Sha256 &&
                x.Environment == Production && scoped.Any(s => s.Id == x.StoreIntegrationId), ct);
        }

        public static async Task<PosGatewayMapping> ReadMappingAsync(FourthPipelineContext db, int brandId, int storeId,
            CancellationToken ct = default)
        {
            var scoped = ScopedStores(db).Where(x => x.Id == storeId && x.Store.BrandId == brandId);
            var locations = await scoped.SelectMany(x => x.SquareStoreConfigs.Where(c => c.Active))
                .AsNoTracking().Take(2).ToArrayAsync(ct);
            var destinations = await scoped.SelectMany(x => x.FourthSalesApiStoreConfigs.Where(c => c.Active))
                .AsNoTracking().Take(2).ToArrayAsync(ct);
            if (locations.Length != 1 || destinations.Length != 1) return null;
            try
            {
                var location = locations[0];
                var fourth = destinations[0];
                var destination = new FourthSalesExportContext(location.LocationId, fourth);
                var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    Version = 1, brandId, storeId, SquareMappingId = location.Id, FourthMappingId = fourth.Id,
                    SquareUpdated = location.WhenUpdatedUTC.Ticks, FourthUpdated = fourth.WhenUpdatedUTC.Ticks,
                    fourth.RevenueCenterMappingType, destination.SquareLocationId, destination.UnitId,
                    destination.SiteLocationCode, destination.RevenueCentreCode, destination.RevenueCentreDescription
                })));
                return new PosGatewayMapping(destination, hash);
            }
            catch (InvalidOperationException) { return null; }
        }

        public static FourthPosGatewayClient CreateClient(PosGatewayConnection row) =>
            FourthPosGatewayClient.ForEndpoints(row.TokenUrl, row.FilesUrl);

        public static void PersistApprovalReset(FourthPipelineContext db, PosGatewayConnection row)
        {
            // Explicitly write the disabled state even when this context loaded an already
            // disabled row. Another request may have approved it since it was loaded.
            // EF's existing StagedAtUtc concurrency check still guards against restaging races.
            var entry = db.Entry(row);
            if (entry.State is EntityState.Detached or EntityState.Added or EntityState.Deleted || row.Enabled ||
                row.ApprovalReference != null || row.ApprovedAtUtc != null || row.ApprovedMappingSha256 != null)
                throw new InvalidOperationException("Only a tracked, disabled POS connection without approval can be reset.");
            entry.Property(x => x.Enabled).IsModified = true;
            entry.Property(x => x.ApprovalReference).IsModified = true;
            entry.Property(x => x.ApprovedAtUtc).IsModified = true;
            entry.Property(x => x.ApprovedMappingSha256).IsModified = true;
        }

        public static async Task<bool> IsSameScheduledConnectionAsync(FourthPipelineContext db, int brandId, int storeId,
            FourthSalesExportContext destination, PosGatewayConnection selected, CancellationToken ct = default)
        {
            if (selected == null) return false;
            var current = await FindScheduledAsync(db, brandId, storeId, SquareOAuthEnvironment.Production, destination, ct);
            return current != null && current.Id == selected.Id && current.StagedAtUtc == selected.StagedAtUtc &&
                current.ApprovedAtUtc == selected.ApprovedAtUtc && current.ApprovalReference == selected.ApprovalReference &&
                current.ApprovedMappingSha256 == selected.ApprovedMappingSha256 && current.TokenUrl == selected.TokenUrl &&
                current.FilesUrl == selected.FilesUrl && current.Username == selected.Username &&
                current.EncryptedPassword == selected.EncryptedPassword;
        }

        public static void Stage(PosGatewayConnection row, int brandId, string siteCode, string tokenUrl,
            string filesUrl, string username, string password, SquareOAuthSecretStorage secrets)
        {
            if (row.StoreIntegrationId <= 0 || row.Environment is not (Test or Production) ||
                string.IsNullOrWhiteSpace(siteCode) || siteCode.Length > 255 ||
                string.IsNullOrWhiteSpace(username) || username.Length > 255 ||
                string.IsNullOrWhiteSpace(password) || System.Text.Encoding.UTF8.GetByteCount(password) > 1024 ||
                string.IsNullOrWhiteSpace(tokenUrl) || tokenUrl.Length > 512 ||
                string.IsNullOrWhiteSpace(filesUrl) || filesUrl.Length > 512)
                throw new ArgumentException("A scoped site, endpoint pair, username and password are required.");
            _ = FourthPosGatewayClient.ForEndpoints(tokenUrl, filesUrl);
            row.TokenUrl = tokenUrl;
            row.FilesUrl = filesUrl;
            row.SiteLocationCode = siteCode;
            row.Username = username;
            row.EncryptedPassword = secrets.ProtectPosGatewayPassword(brandId, row, password);
            row.Enabled = false;
            row.ApprovalReference = null;
            row.ApprovedAtUtc = null;
            row.ApprovedMappingSha256 = null;
            row.StagedAtUtc = DateTime.UtcNow;
        }
    }
}
