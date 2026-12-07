using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using square.pipeline.fourth.com.Extensions;
using Square;
using Square.Orders;

namespace square.pipeline.fourth.com.Services
{
    /// <summary>
    /// Wraps square orders service
    /// </summary>
    public class OrdersService : BaseService
    {
        public OrdersService(string apiToken, string baseUrl = null, HttpClient httpClient = null) : base(apiToken, baseUrl, httpClient)
        {
        }

        /// <summary>
        /// Takes Location.Id, and range for time period to query
        /// </summary>
        /// <param name="locationId"></param>
        /// <param name="startTimeUTC"></param>
        /// <param name="endTimeUTC"></param>
        public async Task<IEnumerable<Order>> GetOrdersForLocationByDateTimeUTC(string locationId, DateTime startTimeUTC, DateTime endTimeUTC)
        {
            try
            {
                //convert the time to squareTimes
                var startTimeUTCstring = startTimeUTC.ToSquareDateTime();
                var endTimeUTCstring = endTimeUTC.ToSquareDateTime();

                //orders
                var query = new SearchOrdersQuery
                {
                    Filter = new SearchOrdersFilter
                    {
                        StateFilter = new SearchOrdersStateFilter
                        {
                            States = new List<OrderState> { OrderState.Completed }
                        },
                        DateTimeFilter = new SearchOrdersDateTimeFilter
                        {
                            ClosedAt = new TimeRange
                            {
                                StartAt = startTimeUTCstring,
                                EndAt = endTimeUTCstring
                            }
                        }
                    },
                    Sort = new SearchOrdersSort
                    {
                        SortField = SearchOrdersSortField.ClosedAt,
                        SortOrder = SortOrder.Asc
                    }
                };

                List<Order> ordersToReturn = new List<Order>();

                var seenCursors = new HashSet<string>(StringComparer.Ordinal);
                string cursor = null;
                do
                {
                    var page = await _client.Orders.SearchAsync(new SearchOrdersRequest
                    {
                        LocationIds = new List<string> { locationId },
                        Query = query,
                        Cursor = cursor,
                        Limit = 100
                    });
                    if (page == null || page.Errors?.Any() == true)
                        throw new InvalidOperationException("Square returned an unsuccessful order search page.");
                    if (page.Orders != null)
                        ordersToReturn.AddRange(page.Orders);
                    if (!string.IsNullOrWhiteSpace(page.Cursor) && !seenCursors.Add(page.Cursor))
                        throw new InvalidOperationException("Square repeated an order search cursor.");
                    cursor = page.Cursor;
                } while (!string.IsNullOrWhiteSpace(cursor));

                return ordersToReturn;
            }
            catch (Exception ex)
            {
                throw new Exception("Couldn't get orders from Square", ex);
            }
        }
    }
}
