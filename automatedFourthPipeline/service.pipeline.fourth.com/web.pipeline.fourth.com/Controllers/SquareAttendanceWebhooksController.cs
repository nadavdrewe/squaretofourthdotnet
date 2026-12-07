using System;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using data.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Models;
using domain.pipeline.fourth.com.Services.Square.Oauth;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using shared.pipeline.fouth.com.Enums;

namespace web.pipeline.fourth.com.Controllers
{
    [AllowAnonymous]
    [Route("square-webhooks/attendance")]
    public class SquareAttendanceWebhooksController(FourthPipelineContext db, IConfiguration config) : ControllerBase
    {
        private const int MaxBytes = 64 * 1024;

        [HttpPost("{subscription}")]
        [IgnoreAntiforgeryToken]
        [RequestSizeLimit(MaxBytes)]
        public async Task<IActionResult> Receive(string subscription, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(subscription) || subscription.Length > 64 ||
                !subscription.All(c => char.IsAsciiLetterOrDigit(c) || c == '-')) return NotFound();
            var settings = config.GetSection($"SquareAttendanceWebhooks:{subscription}");
            var key = settings["SignatureKey"];
            var url = settings["NotificationUrl"];
            var brandId = settings.GetValue<int>("BrandId");
            var applicationId = settings.GetValue<int>("OAuthApplicationId");
            var merchant = settings["MerchantId"];
            if (!settings.GetValue<bool>("Enabled") || brandId <= 0 || applicationId <= 0 ||
                string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(merchant) ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
                return NotFound();
            if (Request.ContentLength > MaxBytes) return StatusCode(413);
            var bytes = new byte[MaxBytes + 1];
            var count = await Request.Body.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: ct);
            if (count > MaxBytes) return StatusCode(413);
            var supplied = new byte[32];
            var header = Request.Headers["x-square-hmacsha256-signature"];
            if (header.Count != 1 || !Convert.TryFromBase64String(header[0] ?? "", supplied, out var length) || length != 32)
                return Unauthorized();
            using (var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(key)))
            {
                hmac.AppendData(Encoding.UTF8.GetBytes(url));
                hmac.AppendData(bytes, 0, count);
                if (!CryptographicOperations.FixedTimeEquals(hmac.GetHashAndReset(), supplied)) return Unauthorized();
            }

            SquareAttendanceDeletion deletion = null;
            SquareAttendanceRefreshRequest refresh = null;
            try
            {
                using var body = JsonDocument.Parse(bytes.AsMemory(0, count));
                var root = body.RootElement;
                if (Text(root, "merchant_id") != merchant) return Forbid();
                var type = Text(root, "type");
                if (type is not ("labor.timecard.deleted" or "labor.timecard.created" or "labor.timecard.updated")) return NoContent();
                var eventId = Text(root, "event_id");
                if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object ||
                    Text(data, "id") is not { Length: > 0 and <= 128 } cardId ||
                    eventId is not { Length: > 0 and <= 128 } ||
                    !DateTimeOffset.TryParse(Text(root, "created_at"), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var occurred))
                    return BadRequest();
                if (type == "labor.timecard.deleted")
                {
                    if (!data.TryGetProperty("deleted", out var deleted) || deleted.ValueKind != JsonValueKind.True)
                        return BadRequest();
                    deletion = new SquareAttendanceDeletion
                    {
                        BrandId = brandId, OAuthApplicationId = applicationId, MerchantId = merchant, EventId = eventId,
                        TimecardId = cardId, OccurredAtUtc = occurred.UtcDateTime
                    };
                }
                else
                {
                    if (!data.TryGetProperty("object", out var wrapper) || wrapper.ValueKind != JsonValueKind.Object ||
                        !wrapper.TryGetProperty("timecard", out var card) || card.ValueKind != JsonValueKind.Object ||
                        Text(card, "id") != cardId || Text(card, "location_id") is not { Length: > 0 and <= 128 } location)
                        return BadRequest();
                    int? version = card.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.Number &&
                        v.TryGetInt32(out var numeric) && numeric >= 0 ? numeric : null;
                    DateTimeOffset? updated = DateTimeOffset.TryParse(Text(card, "updated_at"), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var timestamp) ? timestamp : null;
                    if (version == null && updated == null) return BadRequest();
                    refresh = new SquareAttendanceRefreshRequest
                    {
                        BrandId = brandId, OAuthApplicationId = applicationId, MerchantId = merchant, EventId = eventId,
                        EventType = type, TimecardId = cardId, SquareLocationId = location, OccurredAtUtc = occurred.UtcDateTime,
                        SourceVersion = version, SourceUpdatedAt = updated
                    };
                }
            }
            catch (JsonException) { return BadRequest(); }

            var credentials = await db.CredentialsPool.AsNoTracking().Where(x =>
                x.BrandId == brandId && x.Active && x.CredentialType == CredentialTypes.SquareApi)
                .Select(x => x.SupplimentalData2).ToListAsync(ct);
            if (!credentials.Select(SquareOAuthTokenMetadata.FromStoredValue).Any(x =>
                x?.SquareMerchantId == merchant && x.SquareOAuthApplicationId == applicationId))
                return Forbid();

            if (refresh != null) return await QueueRefreshAsync(refresh, ct);
            var duplicate = db.SquareAttendanceDeletions.AsNoTracking()
                .Where(x => x.BrandId == brandId && x.EventId == deletion.EventId);
            var prior = await duplicate.SingleOrDefaultAsync(ct);
            if (prior != null) return SameEvent(prior, deletion) ? NoContent() : Conflict();
            db.SquareAttendanceDeletions.Add(deletion);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException)
            {
                db.Entry(deletion).State = EntityState.Detached;
                prior = await duplicate.SingleOrDefaultAsync(ct);
                if (prior == null) throw;
                if (!SameEvent(prior, deletion)) return Conflict();
            }
            return NoContent();
        }

        private async Task<IActionResult> QueueRefreshAsync(SquareAttendanceRefreshRequest refresh, CancellationToken ct)
        {
            var query = db.SquareAttendanceRefreshRequests.AsNoTracking()
                .Where(x => x.BrandId == refresh.BrandId && x.EventId == refresh.EventId);
            var prior = await query.SingleOrDefaultAsync(ct);
            if (prior != null) return SameRefresh(prior, refresh) ? NoContent() : Conflict();
            db.SquareAttendanceRefreshRequests.Add(refresh);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException)
            {
                db.Entry(refresh).State = EntityState.Detached;
                prior = await query.SingleOrDefaultAsync(ct);
                if (prior == null) throw;
                if (!SameRefresh(prior, refresh)) return Conflict();
            }
            return NoContent();
        }

        private static bool SameRefresh(SquareAttendanceRefreshRequest a, SquareAttendanceRefreshRequest b) =>
            a.OAuthApplicationId == b.OAuthApplicationId && a.MerchantId == b.MerchantId &&
            a.TimecardId == b.TimecardId && a.SquareLocationId == b.SquareLocationId &&
            a.EventType == b.EventType && a.OccurredAtUtc == b.OccurredAtUtc &&
            a.SourceVersion == b.SourceVersion && a.SourceUpdatedAt == b.SourceUpdatedAt;

        private static bool SameEvent(SquareAttendanceDeletion a, SquareAttendanceDeletion b) =>
            a.OAuthApplicationId == b.OAuthApplicationId && a.MerchantId == b.MerchantId &&
            a.TimecardId == b.TimecardId && a.OccurredAtUtc == b.OccurredAtUtc;

        private static string Text(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString() : null;
    }
}
