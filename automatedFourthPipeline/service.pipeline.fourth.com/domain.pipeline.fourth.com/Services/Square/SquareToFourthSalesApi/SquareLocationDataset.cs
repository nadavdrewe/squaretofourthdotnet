using Square;
using System;
using System.Collections.Generic;
using System.Text;

namespace domain.pipeline.fourth.com.Services.Square
{
    /// <summary>
    /// Holds 'per location' data for Fourth sales transactions
    /// </summary>
    public class SquareLocationSalesDataset
    {
        public Location Location { get; set; }
        public SquareSalesTradingClock TradingClock { get; set; }
        public IEnumerable<Order> orders { get; set; }
        public IEnumerable<Payment> paymentsForOrders { get; set; }
        public IEnumerable<PaymentRefund> refundsForOrders { get; set; }
        public int SeparateAmountRefundOrders { get; set; }
        public List<string> AmountRefundOrderIds { get; } = new();
        internal Dictionary<(string Id, long Version), SquareSaleProduct> SaleProducts { get; } = new();
    }

    public sealed record SquareHistoricalCategoryCorrection(string MerchantId, string LocationId, string ItemId,
        string VariationId, long Version, string Sku, string Group);

    public class SquareBrandSalesDataset
    {
        public bool HistoricalLookupOnly { get; internal set; }
        public SquareHistoricalCategoryCorrection CategoryCorrection { get; set; }
        public IEnumerable<CatalogObject> entireCatalog { get; set; }
        public IEnumerable<CatalogObjectItemVariation> allProductVariations { get; set; }
        public IEnumerable<CatalogObjectItem> allItems { get; set; }
        public IEnumerable<CatalogObjectCategory> allCategories { get; set; }
        public IEnumerable<CatalogModifierList> allModifiers { get; set; }
        public IEnumerable<TeamMember> allEmployees { get; set; }
    }
}
