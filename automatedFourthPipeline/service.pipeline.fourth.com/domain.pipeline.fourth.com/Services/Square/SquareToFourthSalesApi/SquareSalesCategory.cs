using System;
using System.Collections.Generic;
using System.Linq;
using Square;

namespace domain.pipeline.fourth.com.Services.Square
{
    public static class SquareSalesCategory
    {
        public const string Unclassified = "Unknown Category";

        internal static string CategoryId(CatalogItem item)
        {
            var id = item?.ReportingCategory?.Id;
            if (string.IsNullOrWhiteSpace(id)) id = item?.CategoryId;
            if (string.IsNullOrWhiteSpace(id))
            {
                var assigned = item?.Categories?.Select(x => x?.Id).Where(x => !string.IsNullOrWhiteSpace(x))
                    .Distinct(StringComparer.Ordinal).Take(2).ToArray();
                if (assigned?.Length != 1) return null;
                id = assigned[0];
            }
            return id;
        }

        public static string Resolve(CatalogItem item, IEnumerable<CatalogObjectCategory> catalog)
        {
            var id = CategoryId(item);
            if (id == null) return Unclassified;
            // Do not pick an unrelated fallback when Square supplied an explicit reporting ID.
            var matches = catalog?.Where(x => x != null && x.Id == id && x.IsDeleted != true).Take(2).ToArray();
            var name = matches?.Length == 1 ? matches[0].CategoryData?.Name : null;
            return string.IsNullOrWhiteSpace(name) ? Unclassified : name;
        }
    }
}
