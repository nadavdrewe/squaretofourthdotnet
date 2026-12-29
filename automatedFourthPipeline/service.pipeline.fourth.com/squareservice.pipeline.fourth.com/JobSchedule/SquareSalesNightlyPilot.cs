using System;
using System.Globalization;
using System.Linq;
using data.pipeline.fourth.com.Models;
using Microsoft.Extensions.Configuration;

namespace squareservice.pipeline.fourth.com;

public sealed record SquareSalesNightlyPilot(int BrandId, int StoreIntegrationId, string SquareLocationId, DateOnly FirstTradingDate)
{
    public static SquareSalesNightlyPilot FromConfiguration(IConfiguration config)
    {
        var section = config.GetSection("SquareToFourthSales:NightlyPilot");
        if (!section.Exists()) return null;

        var location = section["SquareLocationId"];
        if (!int.TryParse(section["BrandId"], NumberStyles.None, CultureInfo.InvariantCulture, out var brand) || brand <= 0 ||
            !int.TryParse(section["StoreIntegrationId"], NumberStyles.None, CultureInfo.InvariantCulture, out var store) || store <= 0 ||
            string.IsNullOrWhiteSpace(location) || location.Length > 128 || location.Any(char.IsWhiteSpace) ||
            !DateOnly.TryParseExact(section["FirstTradingDate"], "yyyy-MM-dd", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var firstDay) || firstDay == DateOnly.MinValue)
            throw new InvalidOperationException("NightlyPilot requires a brand ID, store integration ID, Square location ID and first trading date (yyyy-MM-dd).");

        return new(brand, store, location, firstDay);
    }

    public IQueryable<Brand> ScopeBrands(IQueryable<Brand> brands) => brands.Where(brand => brand.Id == BrandId);

    public IQueryable<StoreIntegration> ScopeStores(IQueryable<StoreIntegration> stores) => stores.Where(store =>
        store.Id == StoreIntegrationId && store.Store.BrandId == BrandId &&
        store.SquareStoreConfigs.Count(mapping => mapping.Active) == 1 &&
        store.SquareStoreConfigs.Any(mapping => mapping.Active && mapping.LocationId == SquareLocationId));

    public bool Includes(DateOnly tradingDate) => tradingDate >= FirstTradingDate;
}
