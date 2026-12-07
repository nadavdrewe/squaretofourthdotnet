using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;

namespace web.pipeline.fourth.com.Controllers
{
    [AllowAnonymous]
    [Route("square-webhooks/oauth")]
    public sealed class SquareOAuthWebhooksController(FourthPipelineContext db, IConfiguration config) : ControllerBase
    {
        private const int MaxBytes = 16 * 1024;

        [HttpPost("{subscription}")]
        [IgnoreAntiforgeryToken]
        [RequestSizeLimit(MaxBytes)]
        public async Task<IActionResult> Receive(string subscription, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(subscription) || subscription.Length > 64 ||
                !subscription.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) return NotFound();
            var settings = config.GetSection($"SquareOAuthWebhooks:{subscription}");
            var key = settings["SignatureKey"];
            var url = settings["NotificationUrl"];
            var applicationId = settings.GetValue<int>("OAuthApplicationId");
            var environment = settings["Environment"];
            if (!settings.GetValue<bool>("Enabled") || applicationId <= 0 ||
                environment is not (SquareOAuthEnvironment.Production or SquareOAuthEnvironment.Sandbox) ||
                string.IsNullOrWhiteSpace(key) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                uri.AbsolutePath != $"/square-webhooks/oauth/{subscription}")
                return NotFound();

            if (Request.ContentLength > MaxBytes) return StatusCode(413);
            var bytes = new byte[MaxBytes + 1];
            var count = await Request.Body.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: ct);
            if (count > MaxBytes) return StatusCode(413);
            var header = Request.Headers["x-square-hmacsha256-signature"];
            var supplied = new byte[32];
            if (header.Count != 1 || !Convert.TryFromBase64String(header[0] ?? "", supplied, out var length) || length != 32)
                return Unauthorized();
            using (var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(key)))
            {
                hmac.AppendData(Encoding.UTF8.GetBytes(url));
                hmac.AppendData(bytes, 0, count);
                if (!CryptographicOperations.FixedTimeEquals(hmac.GetHashAndReset(), supplied)) return Unauthorized();
            }

            string merchant;
            DateTimeOffset revoked;
            try
            {
                using var payload = JsonDocument.Parse(bytes.AsMemory(0, count));
                var root = payload.RootElement;
                if (Text(root, "type") != "oauth.authorization.revoked") return NoContent();
                merchant = Text(root, "merchant_id");
                if (merchant is not { Length: > 0 and <= 128 } || string.IsNullOrWhiteSpace(merchant) ||
                    Text(root, "event_id") is not { Length: > 0 and <= 128 } ||
                    !Child(root, "data", out var data) || Text(data, "type") != "revocation" ||
                    !Child(data, "object", out var wrapper) || !Child(wrapper, "revocation", out var content) ||
                    !DateTimeOffset.TryParse(Text(content, "revoked_at"), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out revoked) || revoked > DateTimeOffset.UtcNow.AddMinutes(5))
                    return BadRequest();
            }
            catch (JsonException) { return BadRequest(); }

            return await SquareOAuthRevocationPersistence.ApplyAsync(db, applicationId, environment, merchant, revoked.UtcDateTime, ct)
                ? NoContent() : NotFound();
        }

        private static bool Child(JsonElement element, string name, out JsonElement child)
        {
            child = default;
            return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out child) &&
                child.ValueKind == JsonValueKind.Object;
        }

        private static string Text(JsonElement element, string name) =>
            element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }
}
