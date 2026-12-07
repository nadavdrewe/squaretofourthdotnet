using System;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using Microsoft.EntityFrameworkCore;
using Square;

namespace domain.pipeline.fourth.com.Services.Square.Oauth
{
    public static class SquareStoredOAuthApplication
    {
        public static async Task<ObtainTokenResponse> ValidateAndRefreshAsync(
            FourthPipelineContext db, BaseCredential credential, string origin, bool due, CancellationToken cancellationToken = default)
        {
            var metadata = SquareOAuthTokenMetadata.FromStoredValue(credential.SupplimentalData2);
            SquareOAuthApplication application = null;
            if (metadata?.SquareOAuthApplicationId is int applicationId)
                application = await db.SquareOAuthApplications.AsNoTracking()
                    .FirstOrDefaultAsync(x => x.Id == applicationId, cancellationToken);
            else if (!string.IsNullOrWhiteSpace(credential.ClientId))
            {
                var environment = SquareOAuthEnvironment.GetEnvironmentFromBaseUrl(origin);
                application = await db.SquareOAuthApplications.AsNoTracking().FirstOrDefaultAsync(x =>
                    x.ApplicationId == credential.ClientId && x.Environment == environment, cancellationToken);
            }
            SquareOAuthTokenService.ValidateApplicationBinding(credential, application, origin);
            if (!due) return null;

            var clientId = application?.ApplicationId ?? credential.ClientId;
            var storage = SquareOAuthSecretStorage.FromEnvironment();
            var clientSecret = application != null ? storage.ReadAppSecret(application) : storage.ReadCredentialClientSecret(credential);
            if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(clientSecret))
                throw new InvalidOperationException("The Square OAuth application used for this credential is missing or incomplete.");

            return await new SquareOAuthTokenService().RefreshSquareToken(
                clientId, clientSecret, storage.ReadRefreshToken(credential), baseUrl: origin, cancellationToken: cancellationToken);
        }
    }
}
