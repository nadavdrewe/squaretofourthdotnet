using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using Microsoft.EntityFrameworkCore;
using shared.pipeline.fouth.com.Enums;
using shared.pipeline.fourth.com;
using Square;
using Square.Locations;
using Square.Orders;

namespace domain.pipeline.fourth.com.Services.Square.Oauth
{
    public sealed record SquareWorkerProbeRequest(int BrandId, int StoreIntegrationId, string Environment, bool Refresh,
        bool CheckSalesScopes = false, bool CheckSalesRead = false, bool GrantOnly = false)
    {
        public static bool TryParse(string[] args, out SquareWorkerProbeRequest request)
        {
            request = null;
            if (args.Length is 4 or 5 && args[0] == "--verify-square-oauth" &&
                args[2] == SquareOAuthEnvironment.Production && args[3] == "--grant-only" &&
                int.TryParse(args[1], out var grantBrand) && grantBrand > 0 && (args.Length == 4 || args[4] == "--refresh"))
            {
                request = new(grantBrand, 0, SquareOAuthEnvironment.Production, args.Length == 5, GrantOnly: true);
                return true;
            }
            if (args.Length is < 4 or > 7 || args[0] != "--verify-square-oauth" ||
                !int.TryParse(args[1], out var brand) || brand <= 0 ||
                !int.TryParse(args[2], out var store) || store <= 0 ||
                args[3] is not (SquareOAuthEnvironment.Production or SquareOAuthEnvironment.Sandbox))
                return false;
            var flags = args.Skip(4).ToArray();
            if (flags.Distinct(StringComparer.Ordinal).Count() != flags.Length ||
                flags.Any(x => x is not ("--refresh" or "--sales-scopes" or "--sales-read")) ||
                (flags.Any(x => x is "--sales-scopes" or "--sales-read") && args[3] != SquareOAuthEnvironment.Production))
                return false;
            var salesRead = flags.Contains("--sales-read");
            request = new(brand, store, args[3], flags.Contains("--refresh"), salesRead || flags.Contains("--sales-scopes"), salesRead);
            return true;
        }
    }

    public enum SquareWorkerProbeOutcome { ScopedReadPassed, RefreshAndScopedReadPassed, ScopedReadPassedWithoutOwnRefresh,
        GrantVerified, RefreshAndGrantVerified, GrantVerifiedWithoutOwnRefresh }
    public sealed class SquareWorkerProbeRejectedException(string message) : InvalidOperationException(message);

    public static class SquareWorkerOAuthProbe
    {
        internal sealed record ScopedRead(string Origin, string Token, Location Location, bool DidRefresh);
        private sealed record BoundGrant(string Origin, string Token, string ClientId, string SellerId, bool DidRefresh);
        private static readonly HttpClient ReadClient = new(new HttpClientHandler { AllowAutoRedirect = false });

        public static IQueryable<BaseCredential> BrandCredentials(FourthPipelineContext db, int brandId) =>
            db.CredentialsPool.Where(x => x.Active && x.BrandId == brandId && x.StoreId == null &&
                x.CredentialType == CredentialTypes.SquareApi).OrderByDescending(x => x.Id);

        public static async Task<SquareWorkerProbeOutcome> VerifyAsync(FourthPipelineContext db, SquareWorkerProbeRequest request,
            CancellationToken ct, Func<string, string, string, CancellationToken, Task<Location>> readLocation = null,
            Func<string, string, CancellationToken, Task<RetrieveTokenStatusResponse>> readStatus = null,
            SquareOAuthSecretStorage readStorage = null, HttpClient ordersHttpClient = null)
        {
            if (request.GrantOnly)
            {
                if (request.Environment != SquareOAuthEnvironment.Production || request.StoreIntegrationId != 0 ||
                    request.CheckSalesScopes || request.CheckSalesRead || request.BrandId <= 0)
                    throw new SquareWorkerProbeRejectedException("Grant-only verification requires a production brand and no store or sales flags.");
                var grant = await ResolveGrantAsync(db, request, ct, readStorage, readStatus);
                await ReadVerifiedStatusAsync(grant, readStatus, ct);
                return grant.DidRefresh ? SquareWorkerProbeOutcome.RefreshAndGrantVerified : request.Refresh
                    ? SquareWorkerProbeOutcome.GrantVerifiedWithoutOwnRefresh : SquareWorkerProbeOutcome.GrantVerified;
            }
            var result = await ResolveAsync(db, request, ct, readLocation, readStatus, readStorage);
            if (request.CheckSalesRead)
                await CheckRecentOrdersAsync(result, ordersHttpClient ?? ReadClient, ct);
            return result.DidRefresh ? SquareWorkerProbeOutcome.RefreshAndScopedReadPassed : request.Refresh
                ? SquareWorkerProbeOutcome.ScopedReadPassedWithoutOwnRefresh : SquareWorkerProbeOutcome.ScopedReadPassed;
        }

        internal static async Task<ScopedRead> ResolveAsync(FourthPipelineContext db, SquareWorkerProbeRequest request,
            CancellationToken ct, Func<string, string, string, CancellationToken, Task<Location>> readLocation = null,
            Func<string, string, CancellationToken, Task<RetrieveTokenStatusResponse>> readStatus = null,
            SquareOAuthSecretStorage readStorage = null)
        {
            if (request.Environment is not (SquareOAuthEnvironment.Production or SquareOAuthEnvironment.Sandbox))
                throw new SquareWorkerProbeRejectedException("Choose an explicit Square environment.");
            if ((request.CheckSalesScopes || request.CheckSalesRead) && request.Environment != SquareOAuthEnvironment.Production)
                throw new SquareWorkerProbeRejectedException("The sales scope check requires a production authorization.");
            var mappings = await db.StoreIntegrations.AsNoTracking()
                .Where(x => x.Id == request.StoreIntegrationId && x.Active &&
                    x.IntegrationType == IntegrationTypes.SquareToFourthPosSales && x.Store.Active &&
                    x.Store.BrandId == request.BrandId && x.Store.Brand.Active)
                .SelectMany(x => x.SquareStoreConfigs.Where(c => c.Active)).Select(x => x.LocationId).Take(2).ToArrayAsync(ct);
            if (mappings.Length != 1 || string.IsNullOrWhiteSpace(mappings[0]))
                throw new SquareWorkerProbeRejectedException("The selected brand and store need exactly one active Square location mapping.");

            var grant = await ResolveGrantAsync(db, request, ct, readStorage, readStatus);
            var location = await (readLocation ?? RetrieveLocationAsync)(grant.Origin, grant.Token, mappings[0], ct);
            if (!SquareStoreLocationVerifier.IsActiveSellerLocation(location, mappings[0], grant.SellerId))
                throw new SquareWorkerProbeRejectedException("Square did not confirm an active mapped location for the expected seller.");

            if (request.CheckSalesScopes || request.CheckSalesRead)
            {
                if (location.Country?.ToString() != "GB" || location.Currency?.ToString() != "GBP")
                    throw new SquareWorkerProbeRejectedException("UK sales scope verification requires a GB location using GBP.");
                var status = await ReadVerifiedStatusAsync(grant, readStatus, ct);
                var missing = SquareOAuthReadScopes.MissingSalesScopes(status.Scopes);
                if (missing.Length != 0)
                    throw new SquareWorkerProbeRejectedException("Missing UK Square sales scopes: " + string.Join(", ", missing) + ".");
            }

            return new ScopedRead(grant.Origin, grant.Token, location, grant.DidRefresh);
        }

        private static async Task<BoundGrant> ResolveGrantAsync(FourthPipelineContext db, SquareWorkerProbeRequest request,
            CancellationToken ct, SquareOAuthSecretStorage readStorage,
            Func<string, string, CancellationToken, Task<RetrieveTokenStatusResponse>> readStatus)
        {
            var credential = await BrandCredentials(db, request.BrandId).AsNoTracking()
                .Where(x => db.Brands.Any(b => b.Id == request.BrandId && b.Active)).FirstOrDefaultAsync(ct);
            var binding = SquareOAuthTokenMetadata.FromStoredValue(credential?.SupplimentalData2);
            if (binding?.SquareOAuthApplicationId is not > 0 || string.IsNullOrWhiteSpace(binding.SquareMerchantId) ||
                binding.SquareEnvironment != request.Environment || string.IsNullOrWhiteSpace(credential.RefreshToken))
                throw new SquareWorkerProbeRejectedException("No current OAuth seller connection matches the selected brand and environment.");

            var origin = SquareOAuthTokenService.GetCredentialBaseUrl(credential);
            var didRefresh = false;
            string accessToken;
            if (request.Refresh)
            {
                accessToken = await SquareOAuthCredentialRefresh.GetAccessTokenAsync(db, credential,
                    SquareOAuthTokenService.GetCredentialBaseUrl, async (current, apiOrigin, due) =>
                    {
                        var response = await SquareStoredOAuthApplication.ValidateAndRefreshAsync(db, current, apiOrigin, due, ct);
                        didRefresh = due;
                        return response;
                    }, cancellationToken: ct, forceRefresh: true, storage: readStorage, readStatus: readStatus);
            }
            else
            {
                await SquareStoredOAuthApplication.ValidateAndRefreshAsync(db, credential, origin, false, ct);
                accessToken = (readStorage ?? SquareOAuthSecretStorage.FromEnvironment()).ReadAccessToken(credential);
                if (string.IsNullOrWhiteSpace(accessToken))
                    throw new SquareWorkerProbeRejectedException("The connection has no stored access token to check.");
            }

            return new(origin, accessToken, credential.ClientId, binding.SquareMerchantId, didRefresh);
        }

        private static async Task<RetrieveTokenStatusResponse> ReadVerifiedStatusAsync(BoundGrant grant,
            Func<string, string, CancellationToken, Task<RetrieveTokenStatusResponse>> readStatus, CancellationToken ct)
        {
            var status = await (readStatus ?? SquareOAuthGrantValidator.RetrieveStatusAsync)(grant.Origin, grant.Token, ct);
            if (status == null || status.Errors?.Any() == true || status.MerchantId != grant.SellerId ||
                string.IsNullOrWhiteSpace(grant.ClientId) || status.ClientId != grant.ClientId)
                throw new SquareWorkerProbeRejectedException("Square token status did not confirm the selected application and seller.");
            return status;
        }

        private static async Task CheckRecentOrdersAsync(ScopedRead scope, HttpClient http, CancellationToken ct)
        {
            var end = DateTimeOffset.UtcNow;
            var client = new SquareClient(scope.Token, new ClientOptions { BaseUrl = scope.Origin, HttpClient = http });
            var response = await client.Orders.SearchAsync(new SearchOrdersRequest
            {
                LocationIds = [scope.Location.Id], Limit = 1, ReturnEntries = true,
                Query = new SearchOrdersQuery
                {
                    Filter = new SearchOrdersFilter
                    {
                        StateFilter = new SearchOrdersStateFilter { States = [OrderState.Completed] },
                        DateTimeFilter = new SearchOrdersDateTimeFilter
                        {
                            ClosedAt = new TimeRange { StartAt = end.AddHours(-24).ToString("O"), EndAt = end.ToString("O") }
                        }
                    },
                    Sort = new SearchOrdersSort { SortField = SearchOrdersSortField.ClosedAt, SortOrder = SortOrder.Desc }
                }
            }, cancellationToken: ct);
            if (response == null || response.Errors?.Any() == true || response.Orders?.Any() == true)
                throw new SquareWorkerProbeRejectedException("Square did not return a usable order summary response.");
            var entries = response.OrderEntries?.Take(2).ToArray() ?? [];
            if (entries.Length == 0)
                throw new SquareWorkerProbeRejectedException("No completed order was found at the mapped location in the last 24 hours. A requested refresh may already have been saved; rerun with recent sales evidence.");
            if (entries.Length != 1 || entries[0]?.LocationId != scope.Location.Id || string.IsNullOrWhiteSpace(entries[0].OrderId))
                throw new SquareWorkerProbeRejectedException("Square did not return one valid summary from the selected location.");
        }

        internal static async Task<Location> RetrieveLocationAsync(string origin, string accessToken, string locationId, CancellationToken ct)
        {
            var client = new SquareClient(accessToken, new ClientOptions { BaseUrl = origin, HttpClient = ReadClient });
            var response = await client.Locations.GetAsync(new GetLocationsRequest { LocationId = locationId }, cancellationToken: ct);
            return response?.Errors?.Any() == true ? null : response?.Location;
        }
    }
}
