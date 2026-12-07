using System;
using System.Threading;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Models;
using Microsoft.EntityFrameworkCore;

namespace domain.pipeline.fourth.com.Services.Square.Oauth
{
    public sealed record SquareOAuthAppPreflightRequest(int AppRowId, string Environment, string ExpectedCallback)
    {
        public const string Command = "--check-square-oauth-app";

        public static bool TryParse(string[] args, out SquareOAuthAppPreflightRequest request)
        {
            request = null;
            if (args.Length != 4 || args[0] != Command || !int.TryParse(args[1], out var id) || id <= 0 ||
                args[2] is not (SquareOAuthEnvironment.Production or SquareOAuthEnvironment.Sandbox) ||
                !SquareOAuthAppPreflight.IsSafeCallback(args[3])) return false;
            request = new(id, args[2], args[3]);
            return true;
        }
    }

    public static class SquareOAuthAppPreflight
    {
        public static bool IsSafeCallback(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            uri.IsWellFormedOriginalString() && uri.Scheme == Uri.UriSchemeHttps && !string.IsNullOrWhiteSpace(uri.Host) &&
            uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
            string.Equals(uri.AbsolutePath.TrimEnd('/'), "/oauthredirect/accept", StringComparison.OrdinalIgnoreCase);

        public static async Task CheckAsync(FourthPipelineContext db, SquareOAuthAppPreflightRequest request,
            SquareOAuthSecretStorage storage, CancellationToken ct = default)
        {
            if (request.AppRowId <= 0 || request.Environment is not (SquareOAuthEnvironment.Production or SquareOAuthEnvironment.Sandbox) ||
                !IsSafeCallback(request.ExpectedCallback))
                throw new SquareWorkerProbeRejectedException("Supply a positive application row ID, explicit environment and valid HTTPS portal callback.");
            var app = await db.SquareOAuthApplications.AsNoTracking().SingleOrDefaultAsync(x => x.Id == request.AppRowId && x.Active, ct);
            if (app == null || app.Environment != request.Environment || string.IsNullOrWhiteSpace(app.ApplicationId))
                throw new SquareWorkerProbeRejectedException("The selected OAuth application is inactive, incomplete or belongs to another environment.");
            if (!string.Equals(app.RedirectUri, request.ExpectedCallback, StringComparison.Ordinal))
                throw new SquareWorkerProbeRejectedException("The stored callback does not exactly match the expected callback.");
            try
            {
                storage.RequireActiveKey();
                if (string.IsNullOrWhiteSpace(storage.OpenProtectedAppSecret(app)))
                    throw new InvalidOperationException();
            }
            catch (InvalidOperationException)
            {
                throw new SquareWorkerProbeRejectedException("This host cannot use the active encryption key and stored protected application secret. Check the key ring and app configuration.");
            }
        }
    }
}
