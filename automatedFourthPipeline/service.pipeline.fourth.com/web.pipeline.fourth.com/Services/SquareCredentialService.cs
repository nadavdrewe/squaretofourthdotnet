using System;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models.Credentials;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Square;

namespace web.pipeline.fourth.com.Services
{
    public class SquareCredentialService
    {
        private readonly FourthPipelineContext _context;
        private readonly SquareOAuthTokenService _squareOAuthTokenService;
        private readonly SquareOAuthConfigurationService _squareOAuthConfigurationService;

        public SquareCredentialService(
            FourthPipelineContext context,
            SquareOAuthTokenService squareOAuthTokenService,
            SquareOAuthConfigurationService squareOAuthConfigurationService)
        {
            _context = context;
            _squareOAuthTokenService = squareOAuthTokenService;
            _squareOAuthConfigurationService = squareOAuthConfigurationService;
        }

        public Task<string> GetAccessTokenAsync(BaseCredential credential) =>
            SquareOAuthCredentialRefresh.GetAccessTokenAsync(_context, credential, GetApiBaseUrl, ValidateAndRefreshAsync);

        private async Task<ObtainTokenResponse> ValidateAndRefreshAsync(BaseCredential credential, string origin, bool due)
        {
            var application = await _squareOAuthConfigurationService.GetApplicationForCredentialAsync(credential);
            SquareOAuthTokenService.ValidateApplicationBinding(credential, application, origin);

            if (!due) return null;

            var environment = SquareOAuthEnvironment.GetEnvironmentFromBaseUrl(origin);
            var isValid = application != null
                ? _squareOAuthConfigurationService.TryValidate(application, out var settings, out var configurationError)
                : _squareOAuthConfigurationService.TryValidate(environment, out settings, out configurationError);
            if (!isValid)
                throw new InvalidOperationException(configurationError);
            if (!string.IsNullOrWhiteSpace(credential.ClientId) && credential.ClientId != settings.ClientId)
                throw new InvalidOperationException("Square OAuth configuration does not match the seller connection.");

            return await _squareOAuthTokenService.RefreshSquareToken(
                settings.ClientId, settings.ClientSecret, SquareOAuthSecretStorage.FromEnvironment().ReadRefreshToken(credential), baseUrl: origin);
        }

        public async Task<SquareClient> CreateClientAsync(BaseCredential credential)
        {
            var accessToken = await GetAccessTokenAsync(credential);
            return new SquareClient(accessToken, new ClientOptions { BaseUrl = GetApiBaseUrl(credential) });
        }

        public string GetApiBaseUrl(BaseCredential credential)
        {
            return SquareOAuthTokenService.GetCredentialBaseUrl(credential);
        }
    }
}
