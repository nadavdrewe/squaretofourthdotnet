using CsvHelper;
using domain.pipeline.fourth.com.Helper;
using domain.pipeline.fourth.com.SalesFactories;
using domain.pipeline.fourth.com.SalesFactories.Helper;
using domain.pipeline.fourth.com.SalesFactories.SalesRowFactories;
using domain.pipeline.fourth.com.Square.SalesFactories.Helper;
using domain.pipeline.fourth.com.Square.SalesFactories.SalesRowFactories.DiscountAndModifierRows;
using domain.pipeline.fourth.com.Square.SalesFactories.SalesRowFactories.ServiceChargeRow;
using domain.pipeline.fourth.com.Square.SalesFactories.SalesRowFactories.TenderRow;
using square.pipeline.fourth.com.Extensions;
using square.pipeline.fourth.com.Model;
using square.pipeline.fourth.com.Services;
using Square;
// Square v43 - models in root namespace
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using com.fourth.pipeline.pos.Model;
using domain.pipeline.fourth.com.Enums;

namespace domain.pipeline.fourth.com.Services.Square
{
    public class SquareToFourthCSVGenerator
    {
        //services
        OrdersService v2ordersService;
        PaymentsService paymentsService;
        RefundsService refundsService;
        EmployeesService employeesService;
        CatalogService catalogService;
        private readonly SquareHistoricalSalesCatalog _historicalCatalog;

        //for api access
        string _squareToken;

        /// Location Datasets - all orders, payments for that location
        /// </summary>
        public IList<SquareLocationSalesDataset> _squareLocationDatasets { get; private set; } = new List<SquareLocationSalesDataset>();
        public SquareBrandSalesDataset _squareBrandSalesDataset { get; set; }

        public SquareToFourthCSVGenerator(string squareToken, string squareBaseUrl = null, HttpClient salesHttpClient = null)
        {
            _squareToken = squareToken;

            //move to DI
            v2ordersService = new OrdersService(_squareToken, squareBaseUrl, salesHttpClient);
            paymentsService = new PaymentsService(_squareToken, squareBaseUrl, salesHttpClient);
            refundsService = new RefundsService(_squareToken, squareBaseUrl, salesHttpClient);
            employeesService = new EmployeesService(_squareToken, squareBaseUrl, salesHttpClient);
            catalogService = new CatalogService(_squareToken, squareBaseUrl, salesHttpClient);
            _historicalCatalog = new SquareHistoricalSalesCatalog(squareToken,
                squareBaseUrl ?? Oauth.SquareOAuthEnvironment.ProductionBaseUrl, salesHttpClient);
        }


        /// <summary>
        /// Takes UTC times to pull data from Square for  brand
        /// </summary>
        /// <param name="startUTC"></param>
        /// <param name="endUTC"></param>
        public Task GatherDataForBrand() => GatherDataForBrand(allowHistoricalFallback: false);

        public async Task GatherDataForBrand(bool allowHistoricalFallback)
        {
            var dataSet = new SquareBrandSalesDataset();
            //emps

            dataSet.allEmployees = await employeesService.GetEmployees();

            //get all prods
            //list products
            IEnumerable<CatalogObject> catalog;
            try { catalog = await catalogService.GetCatalog(); }
            catch (Exception ex) when (allowHistoricalFallback && SquareHistoricalSalesCatalog.Transient(ex))
            {
                // Discard any partial list. Sales and refunds will have to prove each
                // product from the sold version; no version means no classification.
                catalog = [];
                dataSet.HistoricalLookupOnly = true;
            }
            dataSet.entireCatalog = catalog;

            var allItems = catalog.Where(x => x.IsItem).Select(x => x.AsItem()).ToList();
            dataSet.allItems = allItems;
            dataSet.allProductVariations = allItems.SelectMany(x => x.ItemData?.Variations ?? [])
                .Where(x => x.IsItemVariation).Select(x => x.AsItemVariation()).ToList();
            dataSet.allCategories = catalog.Where(x => x.IsCategory).Select(x => x.AsCategory()).ToList();
            dataSet.allModifiers = catalog.Where(x => x.IsModifierList).Select(x => x.AsModifierList().ModifierListData).ToList();

            _squareBrandSalesDataset = dataSet;
        }


        /// <summary>
        /// Takes UTC times to pull data from Square for single location brand + stores
        /// </summary>
        /// <param name="startUTC"></param>
        /// <param name="endUTC"></param>
        public Task<DataGatherResultAndException> GatherDataForLocation(DateTime startUTC, DateTime endUTC, Location location,
            SquareSalesTradingClock tradingClock = null, bool keepEmptyForAudit = false) =>
            GatherDataForLocation(startUTC, endUTC, location, tradingClock, keepEmptyForAudit, CancellationToken.None);

        public async Task<DataGatherResultAndException> GatherDataForLocation(DateTime startUTC, DateTime endUTC, Location location,
            SquareSalesTradingClock tradingClock, bool keepEmptyForAudit, CancellationToken cancellationToken)
        {

            //Now create dataset from Square
            var dataSet = new SquareLocationSalesDataset();
            try
            {
                dataSet.Location = location;
                dataSet.TradingClock = tradingClock ?? new SquareSalesTradingClock(location.Timezone);
                // Legacy manual callers supplied UTC clock values with Kind.Unspecified.
                startUTC = startUTC.Kind == DateTimeKind.Local ? startUTC.ToUniversalTime() : DateTime.SpecifyKind(startUTC, DateTimeKind.Utc);
                endUTC = endUTC.Kind == DateTimeKind.Local ? endUTC.ToUniversalTime() : DateTime.SpecifyKind(endUTC, DateTimeKind.Utc);
                if (startUTC >= endUTC)
                    throw new ArgumentException("The sales window must start before it ends.");
                //get all the data and fill the dataset
                dataSet.orders = await v2ordersService.GetOrdersForLocationByDateTimeUTC(location.Id, startUTC, endUTC)
                    ?? Array.Empty<Order>();
                dataSet.orders = dataSet.orders.Where(order =>
                {
                    if (order.LocationId != location.Id || order.State != OrderState.Completed)
                        throw new InvalidOperationException("Square returned an order outside the selected location or completed state.");
                    var closedUtc = SquareSalesTradingClock.ParseInstant(order.ClosedAt).UtcDateTime;
                    return closedUtc >= startUTC && closedUtc < endUTC;
                }).ToList();

                //get V2 payments for the location
                var payments = (await paymentsService.GetPaymentsForLocationByDateTimeUTC(location.Id, startUTC, endUTC)).ToList();
                var refundsResults = (await refundsService.GetRefundsForLocationByDateTimeUTC(location.Id, startUTC, endUTC)).ToList();
                var knownPayments = payments.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
                var linkedPaymentIds = dataSet.orders.Where(x => x.State == OrderState.Completed)
                    .SelectMany(x => x.Tenders ?? Array.Empty<Tender>()).Select(x => x.PaymentId)
                    .Concat(refundsResults.Where(x => x.Status == "COMPLETED" && x.AmountMoney?.Amount > 0).Select(x => x.PaymentId));
                foreach (var paymentId in linkedPaymentIds.Where(x => !string.IsNullOrWhiteSpace(x)))
                    if (knownPayments.Add(paymentId))
                        payments.Add(await paymentsService.GetPaymentByIdAsync(paymentId));
                var refundsByOrder = refundsResults.Where(x => !string.IsNullOrWhiteSpace(x.OrderId))
                    .ToLookup(x => x.OrderId, StringComparer.Ordinal);
                var paymentsById = payments.ToLookup(x => x.Id, StringComparer.Ordinal);
                dataSet.orders = dataSet.orders.Where(order =>
                {
                    if (!SquareRefundOrderSelection.IsSeparateAmountRefund(order, refundsByOrder, paymentsById)) return true;
                    dataSet.AmountRefundOrderIds.Add(order.Id);
                    dataSet.SeparateAmountRefundOrders++;
                    return false;
                }).ToList();
                dataSet.paymentsForOrders = payments;
                dataSet.refundsForOrders = refundsResults;
                await _historicalCatalog.PrepareAsync(dataSet, _squareBrandSalesDataset, cancellationToken);

            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                //LOG
                return new DataGatherResultAndException
                {
                    DataGatherResult = DataGatherResult.Error,
                    Exception = new Exception("There was a problem filling dataset for: " + location.Name + " in brand " + location.BusinessName, ex)
                };
            }

            if (!dataSet.orders.Any() && !dataSet.refundsForOrders.Any())
            {
                if (keepEmptyForAudit) _squareLocationDatasets.Add(dataSet);
                return new DataGatherResultAndException
                {
                    DataGatherResult = DataGatherResult.OrderEmpty,
                    CompletedPaymentsWithoutSalesRows = dataSet.paymentsForOrders.Count(p => p.Status == "COMPLETED" &&
                        (!SquareDailySalesAudit.TrySquareInstant(p.CreatedAt, out var at) ||
                         (at.UtcDateTime >= startUTC && at.UtcDateTime < endUTC)))
                };
            }
            _squareLocationDatasets.Add(dataSet);
            return new DataGatherResultAndException
            {
                DataGatherResult = DataGatherResult.Complete
            };
        }

        public IEnumerable<TransactionDatasetRow> CreateSalesRows(FourthSalesExportContext destination)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            if (_squareLocationDatasets.Any(x => x.Location?.Id != destination.SquareLocationId))
                throw new InvalidOperationException("Generate each Square location with its own confirmed Fourth destination mapping.");
            var unitId = destination.UnitId;
            RecordActivityCodeService recordActivityCodeService = new RecordActivityCodeService();
            List<TransactionDatasetRow> data = new List<TransactionDatasetRow>();

            //loop sites
            foreach (var locationDataset in _squareLocationDatasets)
            {
                try
                {
                    //get all products / variations for the location
                    ///loop orders
                    var completed = locationDataset.orders.Where(x => x.State == OrderState.Completed).ToList();
                    var notCompleted = locationDataset.orders.Except(completed).ToList();

                    foreach (var order in completed)
                    {
                        try
                        {
                            var firstRow = data.Count;
                            var eventTimes = new Dictionary<TransactionDatasetRow, DateTimeOffset>();
                            //GET ALL DATA WE NEED TO POPULATE ROW
                            var deviceName = "";
                            var deviceId = "";
                            var receiptCode = "";
                            var checkCode = "";

                            List<TenderSet> tenderSet = new List<TenderSet>();
                            TeamMember employee = NullObjectHelper.CreateNullEmployee();
                            recordActivityCodeService.ResetToZero();
                            var discountAllocations = SquareSalesDiscountAllocations.Read(order);

                            //can only get the device if there is a v2 payment
                            foreach (var tender in order.Tenders ?? new List<Tender>())
                            {
                                var payment = locationDataset.paymentsForOrders.FirstOrDefault(x => x.Id == tender.PaymentId);
                                tenderSet.Add(new TenderSet { Tender = tender, Payment = payment });
                                if (payment != null)
                                {
                                    //try get a team member
                                    try
                                    {
                                        if (!string.IsNullOrWhiteSpace(payment.TeamMemberId))
                                        {
                                            employee = _squareBrandSalesDataset.allEmployees.FirstOrDefault(x => x.Id == payment.TeamMemberId) ?? employee;
                                        }
                                    }
                                    catch (Exception)
                                    {
                                        Console.WriteLine("There was a problem getting employee for this tran");
                                    }

                                    //get 'default device' details from the first payment
                                    var latestPayment = tenderSet.First().Payment;
                                    deviceId = latestPayment?.DeviceDetails?.DeviceId ?? "";
                                    deviceName = latestPayment?.DeviceDetails?.DeviceName ?? deviceId;
                                }
                            }

                            //DATA GATHER COMPLETED
                            //now we've got everything, create the sales row, discount row or whatever
                            recordActivityCodeService.Increment(); //for open row
                            var tabOpenRow = TabOpenRowFactory.Create(employee, order, unitId, locationDataset.Location.Id, recordActivityCodeService.GetCurrentActivityCode().ToString(), deviceId, deviceName);
                            data.Add(tabOpenRow);

                            ////Each item is either - salesitem, discountItem, Modifier Item (are these just seperate)?
                            foreach (var item in order.LineItems ?? new List<OrderLineItem>())
                            {
                                recordActivityCodeService.Increment(); //for open row

                                var saleProduct = SquareHistoricalSalesCatalog.FromPrepared(item, locationDataset, _squareBrandSalesDataset);
                                var prodVariationForItem = saleProduct.Variation;
                                var itemCateogoryName = saleProduct.Group;

                                var lineItemRow = SalesItemFactory.Create(employee, order, item, prodVariationForItem, unitId, locationDataset.Location.Id, recordActivityCodeService.GetCurrentActivityCode().ToString(), receiptCode, checkCode, deviceId, deviceName, itemCateogoryName);
                                var modifierAmounts = SquareSalesModifierAmounts.Project(item, order.Taxes);
                                if (modifierAmounts.Verified)
                                {
                                    lineItemRow.PricePaid -= modifierAmounts.Paid;
                                    lineItemRow.PricePaidConv -= modifierAmounts.Paid;
                                    lineItemRow.Tax = lineItemRow.TaxConv = lineItemRow.Tax - modifierAmounts.Modifiers.Sum(x => x.Tax);
                                    if (modifierAmounts.FullComp)
                                    {
                                        lineItemRow.Deduction = lineItemRow.DeductionConv = modifierAmounts.ParentDiscount;
                                    }
                                }
                                data.Add(lineItemRow);

                                // Unverified allocations retain the original preview shape; the reconciliation gate holds them.
                                var modifiers = modifierAmounts.Verified
                                    ? modifierAmounts.Modifiers.Select(x => (Modifier: x.Source, Amounts: x))
                                    : (item.Modifiers ?? Array.Empty<OrderLineItemModifier>())
                                        .Select(x => (Modifier: x, Amounts: (SquareModifierAmount)null));
                                foreach (var (modifier, amounts) in modifiers)
                                {
                                    try
                                    {
                                        recordActivityCodeService.Increment();
                                        var modifierRow = ModifierRowFactory.Create(employee, order, item, modifier, unitId, locationDataset.Location.Id, recordActivityCodeService.GetCurrentActivityCode().ToString(), receiptCode, checkCode, deviceId, deviceName, itemCateogoryName);
                                        if (amounts != null)
                                        {
                                            modifierRow.Qty = amounts.Quantity.ToString(CultureInfo.InvariantCulture);
                                            modifierRow.SalesItemPLU = amounts.Plu;
                                            modifierRow.Currency = amounts.Currency;
                                            modifierRow.PricePaid = modifierRow.PricePaidConv = amounts.Paid;
                                            modifierRow.ListPrice = modifierRow.ListPriceConv = amounts.UnitPrice;
                                            modifierRow.Tax = modifierRow.TaxConv = amounts.Tax;
                                        }
                                        data.Add(modifierRow);
                                    }
                                    catch (Exception ex)
                                    {
                                        throw new Exception("There was a problem creating a modifier for the order.", ex);
                                    }
                                }

                                //generate discount rows - in v43, discounts are at order level, line items reference via AppliedDiscounts
                                var discountsForItem = discountAllocations[item];
                                if (discountsForItem.Count > 0)
                                    foreach (var (discount, amount) in discountsForItem)
                                    {
                                        try
                                        {
                                            if (!modifierAmounts.FullComp || modifierAmounts.ParentDiscount > 0)
                                            {
                                                recordActivityCodeService.Increment();
                                                var discountRow = DiscountRowFactory.Create(employee, order, item, prodVariationForItem, discount, unitId, locationDataset.Location.Id, recordActivityCodeService.GetCurrentActivityCode().ToString(), receiptCode, checkCode, deviceId, deviceName, itemCateogoryName, amount);
                                                if (modifierAmounts.FullComp)
                                                {
                                                    discountRow.Deduction = modifierAmounts.ParentDiscount;
                                                    discountRow.Qty = "1";
                                                }
                                                data.Add(discountRow);
                                            }
                                            if (modifierAmounts.FullComp)
                                            {
                                                foreach (var mod in modifierAmounts.Modifiers.Where(x => x.Discount > 0))
                                                {
                                                    recordActivityCodeService.Increment();
                                                    var modifierDiscount = DiscountRowFactory.Create(employee, order, item, prodVariationForItem,
                                                        discount, unitId, locationDataset.Location.Id, recordActivityCodeService.GetCurrentActivityCode().ToString(),
                                                        receiptCode, checkCode, deviceId, deviceName, itemCateogoryName, amount);
                                                    modifierDiscount.SalesItemPLU = mod.Plu;
                                                    modifierDiscount.SalesItemDesc = mod.Source.Name;
                                                    modifierDiscount.Deduction = mod.Discount;
                                                    modifierDiscount.Qty = "1";
                                                    data.Add(modifierDiscount);
                                                }
                                            }
                                        }
                                        catch (Exception ex)
                                        {
                                            throw new Exception("There was a problem creatng discount for order:", ex);
                                        }

                                    }

                            }

                            foreach (var serviceCharge in order.ServiceCharges ?? new List<OrderServiceCharge>())
                            {
                                var serviceChargeAmount = serviceCharge.TotalMoney?.Amount ??
                                    serviceCharge.AppliedMoney?.Amount ??
                                    0;
                                if (serviceChargeAmount <= 0)
                                {
                                    continue;
                                }

                                recordActivityCodeService.Increment();
                                var serviceChargeRow = ServiceChargeRowFactory.CreateForOrderServiceCharge(
                                    employee,
                                    order,
                                    serviceCharge,
                                    unitId,
                                    locationDataset.Location.Id,
                                    recordActivityCodeService.GetCurrentActivityCode().ToString(),
                                    deviceId,
                                    deviceName);
                                data.Add(serviceChargeRow);
                            }

                            // Track gross tenders and tips before adding refund rows.
                            var grossTender = 0M;
                            var tips = 0M;
                            foreach (var tenderAndPayment in tenderSet)
                            {
                                var paymentTimestamp = tenderAndPayment.Tender.CreatedAt ?? tenderAndPayment.Payment?.CreatedAt;
                                var eventTime = locationDataset.TradingClock != null && !string.IsNullOrWhiteSpace(paymentTimestamp)
                                    ? SquareSalesTradingClock.ParseInstant(paymentTimestamp) : (DateTimeOffset?)null;
                                var tipAmount = tenderAndPayment.Tender.TipMoney?.Amount ??
                                    tenderAndPayment.Payment?.TipMoney?.Amount ??
                                    0;
                                if (tipAmount > 0)
                                {
                                    recordActivityCodeService.Increment();
                                    var tipRow = ServiceChargeRowFactory.CreateForTenderTip(
                                        employee,
                                        order,
                                        tenderAndPayment.Tender,
                                        tenderAndPayment.Payment,
                                        unitId,
                                        locationDataset.Location.Id,
                                        recordActivityCodeService.GetCurrentActivityCode().ToString(),
                                        deviceId,
                                        deviceName);
                                    data.Add(tipRow);
                                    if (eventTime.HasValue) eventTimes[tipRow] = eventTime.Value;
                                    tips += tipRow.TenderAmount;
                                }

                                recordActivityCodeService.Increment();
                                var tenderRow = TenderSquareRowFactory.Create(employee, order, tenderAndPayment.Payment, tenderAndPayment.Tender, unitId, locationDataset.Location.Id, recordActivityCodeService.GetCurrentActivityCode().ToString(), deviceId, deviceName);
                                data.Add(tenderRow);
                                if (eventTime.HasValue) eventTimes[tenderRow] = eventTime.Value;
                                grossTender += tenderRow.TenderAmount;
                            }

                            //closed row
                            recordActivityCodeService.Increment();
                            var tabClosedRow = TabClosedRowFactory.Create(employee, order, unitId, locationDataset.Location.Id, recordActivityCodeService.GetCurrentActivityCode().ToString(), receiptCode, checkCode, deviceId, deviceName, grossTender, tips);
                            data.Add(tabClosedRow);
                            if (locationDataset.TradingClock is { } clock)
                            {
                                var closed = SquareSalesTradingClock.ParseInstant(order.ClosedAt);
                                var opened = string.IsNullOrEmpty(order.CreatedAt)
                                    ? closed : SquareSalesTradingClock.ParseInstant(order.CreatedAt);
                                for (var i = firstRow; i < data.Count; i++)
                                    clock.Stamp(data[i], closed, ReferenceEquals(data[i], tabOpenRow) ? opened :
                                        eventTimes.GetValueOrDefault(data[i], closed));
                            }
                        }
                        catch (Exception ex)
                        {

                            throw new Exception("There was an error in square processing order item for sales to fourth  integration - item ID:" + order.Id, ex);
                        }
                    }
                    AddRefundRows(data, locationDataset, unitId);
                }
                catch (Exception ex)
                {
                    throw new Exception("There was a problem generating the dataset for: " + locationDataset.Location.Name, ex);
                }
            }

            // Apply the same validated destination to every type, including tenders/refunds/close rows.
            foreach (var row in data)
                destination.ApplyDestination(row);
            return data;
        }

        private void AddRefundRows(List<TransactionDatasetRow> rows, SquareLocationSalesDataset dataset, string unitId)
        {
            var refunds = (dataset.refundsForOrders ?? Array.Empty<PaymentRefund>())
                .GroupBy(x => x.Id, StringComparer.Ordinal)
                .Where(x => x.Any(refund => refund.Status == "COMPLETED"))
                .OrderBy(x => x.Key, StringComparer.Ordinal);
            var payments = (dataset.paymentsForOrders ?? Array.Empty<Payment>())
                .Where(x => !string.IsNullOrWhiteSpace(x.Id))
                .ToLookup(x => x.Id, StringComparer.Ordinal);
            var tenders = dataset.orders.SelectMany(order => (order.Tenders ?? Array.Empty<Tender>())
                .Select(tender => (OrderId: order.Id, Tender: tender)))
                .Where(x => !string.IsNullOrWhiteSpace(x.Tender.PaymentId))
                .ToLookup(x => x.Tender.PaymentId, StringComparer.Ordinal);

            foreach (var versions in refunds)
            {
                var refund = versions.First(x => x.Status == "COMPLETED");
                if (string.IsNullOrWhiteSpace(refund.Id) ||
                    !DateTimeOffset.TryParse(refund.UpdatedAt, CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var refundTime))
                    throw new InvalidOperationException("Completed Square refund is missing an ID or update timestamp.");
                if (versions.Any(x => x.Status != refund.Status || x.LocationId != refund.LocationId ||
                    x.PaymentId != refund.PaymentId || x.OrderId != refund.OrderId ||
                    x.AmountMoney?.Amount != refund.AmountMoney?.Amount || x.AmountMoney?.Currency != refund.AmountMoney?.Currency ||
                    x.Unlinked != refund.Unlinked || x.DestinationType != refund.DestinationType ||
                    !DateTimeOffset.TryParse(x.UpdatedAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var updated) ||
                    updated != refundTime))
                    throw new InvalidOperationException("Square returned conflicting copies of a completed refund.");
                if (refund.AmountMoney?.Amount is not > 0 || refund.AmountMoney.Currency == null)
                    throw new InvalidOperationException("Completed Square refund is missing a positive amount or currency.");

                if (refund.Unlinked == true || string.IsNullOrWhiteSpace(refund.PaymentId))
                    throw new InvalidOperationException("Unlinked Square refunds require review; the refund order is not the original sale.");
                var linked = payments[refund.PaymentId].Take(2).ToArray();
                if (linked.Length != 1 || linked[0].Status != "COMPLETED" || string.IsNullOrWhiteSpace(linked[0].OrderId) ||
                    string.IsNullOrWhiteSpace(linked[0].SourceType))
                    throw new InvalidOperationException("Completed Square refund has no uniquely verified original payment and order.");
                var payment = linked[0];
                if ((!string.IsNullOrEmpty(refund.LocationId) && refund.LocationId != dataset.Location.Id) ||
                    payment.LocationId != dataset.Location.Id)
                    throw new InvalidOperationException("Refund or linked payment belongs to another Square location.");
                if (!string.IsNullOrWhiteSpace(refund.DestinationType) && refund.DestinationType != payment.SourceType)
                    throw new InvalidOperationException("Cross-method Square refunds require review.");
                var sourceTenders = tenders[refund.PaymentId].Take(2).ToArray();
                if (sourceTenders.Length > 1 || (sourceTenders.Length == 1 && sourceTenders[0].OrderId != payment.OrderId))
                    throw new InvalidOperationException("Square refund payment and order tender links disagree.");
                var original = sourceTenders.SingleOrDefault();
                var originalOrderId = payment.OrderId;

                var employee = _squareBrandSalesDataset?.allEmployees?
                    .FirstOrDefault(x => x.Id == payment?.TeamMemberId);
                // Keep the original check reference, but date the standalone row from the refund.
                var row = TenderSquareRowFactory.CreateForPaymentRefund(employee,
                    new Order { Id = originalOrderId, LocationId = dataset.Location.Id, ClosedAt = refundTime.UtcDateTime.ToString("O") },
                    refund, payment, original.Tender, unitId, dataset.Location.Id, "1",
                    payment?.DeviceDetails?.DeviceId ?? "", payment?.DeviceDetails?.DeviceName ?? "");
                dataset.TradingClock?.Stamp(row, refundTime, refundTime);
                rows.Add(row);
            }
        }
    }
}
