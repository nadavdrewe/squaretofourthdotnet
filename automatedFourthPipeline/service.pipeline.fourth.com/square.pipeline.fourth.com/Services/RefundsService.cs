using square.pipeline.fourth.com.Extensions;
using Square;
using Square.Refunds;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;

namespace square.pipeline.fourth.com.Services
{
    public interface ISquareRefundSource
    {
        Task<IReadOnlyList<PaymentRefund>> ListUpdatedAsync(string locationId, DateTime startUtc, DateTime endUtc, CancellationToken ct);
        Task<PaymentRefund> RetrieveAsync(string id, CancellationToken ct);
    }

    public class RefundsService : BaseService, ISquareRefundSource
    {
        public RefundsService(string accessToken, string baseUrl = null, HttpClient httpClient = null) : base(accessToken, baseUrl, httpClient)
        {
        }

        public async Task<IEnumerable<PaymentRefund>> GetRefundsForLocationByDateTimeUTC(
            string locationId,
            DateTime startTimeUTC,
            DateTime endTimeUTC) =>
            await ListWindowAsync(locationId, startTimeUTC, endTimeUTC, "COMPLETED", CancellationToken.None);

        public Task<IReadOnlyList<PaymentRefund>> ListUpdatedAsync(string locationId, DateTime startUtc, DateTime endUtc, CancellationToken ct) =>
            ListWindowAsync(locationId, startUtc, endUtc, null, ct);

        public async Task<PaymentRefund> RetrieveAsync(string id, CancellationToken ct)
        {
            var result = await _client.Refunds.GetAsync(new GetRefundsRequest { RefundId = id }, cancellationToken: ct);
            return result?.Refund;
        }

        private async Task<IReadOnlyList<PaymentRefund>> ListWindowAsync(string locationId, DateTime startTimeUTC,
            DateTime endTimeUTC, string status, CancellationToken ct)
        {
            try
            {
                var refundsToReturn = new List<PaymentRefund>();
                var refundsResponse = await _client.Refunds.ListAsync(new ListRefundsRequest
                {
                    UpdatedAtBeginTime = startTimeUTC.ToSquareDateTime(),
                    UpdatedAtEndTime = endTimeUTC.ToSquareDateTime(),
                    Status = status,
                    LocationId = locationId,
                    Limit = 100,
                    SortOrder = "ASC"
                }, cancellationToken: ct);

                if (refundsResponse == null)
                    throw new InvalidOperationException("Square did not return the refund list.");
                await foreach (var refund in refundsResponse)
                {
                    ct.ThrowIfCancellationRequested();
                    if (status != null && refund.Status != status)
                        continue;
                    if (!DateTimeOffset.TryParse(refund.UpdatedAt, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var updatedAt))
                        throw new InvalidOperationException("Square returned a refund without a usable update timestamp.");
                    // Apply a half-open window even if Square includes the upper boundary.
                    if (updatedAt.UtcDateTime >= startTimeUTC && updatedAt.UtcDateTime < endTimeUTC)
                        refundsToReturn.Add(refund);
                }

                return refundsToReturn;
            }
            catch (Exception ex)
            {
                throw new Exception("Couldn't get refunds from Square", ex);
            }
        }
    }
}
