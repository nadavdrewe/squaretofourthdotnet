using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using com.fourth.pipeline.pos.Services.SalesApi;
using CsvHelper;
using CsvHelper.Configuration;
using data.pipeline.fourth.com.Models;

namespace domain.pipeline.fourth.com.Services.Fourth;

public sealed class SalesBreakdown
{
    public int Nights, Delivered, NoSales;
    public int Uncovered => Nights - Delivered - NoSales;
    public int Files, Missing, Orders, Payments, Refunds;
    public decimal Items, ItemPaid, ItemTax, Discounts, VoidTax, Tips, Charges, Collected, Returned;
    public decimal Net => Collected - Returned;
    public Dictionary<string,decimal> Methods { get; } = new(StringComparer.Ordinal);
    public void Add(SalesBreakdown other)
    {
        Files++;
        Orders += other.Orders; Payments += other.Payments; Refunds += other.Refunds;
        Items += other.Items; ItemPaid += other.ItemPaid; ItemTax += other.ItemTax;
        Discounts += other.Discounts; VoidTax += other.VoidTax; Tips += other.Tips;
        Charges += other.Charges; Collected += other.Collected; Returned += other.Returned;
        foreach (var (method, amount) in other.Methods)
            Methods[method] = Methods.GetValueOrDefault(method) + amount;
    }
}
public sealed record NightRow(int Number, string Check, string Transaction, string Time, string Type, string Description,
    string Plu, string Qty, string ListPrice, string Paid, string Tax, string Deduction, string Tender, string Method, string Major, string Family, string Receipt);
public sealed record CheckSummary(string Code, int Rows, decimal Tenders, decimal Payments, decimal Refunds,
    decimal Discounts, decimal Vat, decimal Items);
public sealed record CheckedFile(int Rows, int Checks, decimal Tenders, decimal RefundTenders, decimal Vat,
    int Matches, int Page, List<NightRow> Items, List<CheckSummary> CheckList, int CheckMatches, SalesBreakdown Breakdown,
    CheckSummary SelectedCheck);

public static class NightlyPayloadReader
{
    public const int PageSize = 40;
    public static CheckedFile Read(string payload, PosSalesSubmission receipt, string check, string search, int page, int checkPage)
    {
        if (payload == null || receipt.PayloadBytes <= 0 || receipt.PayloadBytes >= FourthPosGatewayClient.MaxCsvBytesExclusive ||
            payload.Length > receipt.PayloadBytes || Encoding.UTF8.GetByteCount(payload) != receipt.PayloadBytes ||
            !string.Equals(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))), receipt.PayloadSha256, StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            using var csv = new CsvReader(new StringReader(payload), new CsvConfiguration(CultureInfo.InvariantCulture)
                { DetectColumnCountChanges = true, ExceptionMessagesContainRawData = false });
            if (!csv.Read()) return null;
            csv.ReadHeader();
            string[] fields = ["CheckCode","ReceiptCode","TransactionId","Time","TransactionTypeCode","SalesItemDesc","SalesItemPLU","Qty",
                "ListPrice","PricePaid","Tax","Deduction","TenderAmount","TenderTypeCode","MajorGroupDesc","FamilyGroupDesc","SiteLocationCode","TradingDate","Currency"];
            if (csv.HeaderRecord.Distinct(StringComparer.Ordinal).Count() != csv.HeaderRecord.Length || fields.Except(csv.HeaderRecord).Any()) return null;
            var day = receipt.TradingDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            var groups = new Dictionary<string,(int Rows, decimal Paid, decimal Returned, decimal Discounts, decimal Vat, decimal Items)>(StringComparer.Ordinal);
            CheckSummary Summary(string key)
            {
                var c = groups[key];
                return new(key,c.Rows,c.Paid-c.Returned,c.Paid,c.Returned,c.Discounts,c.Vat,c.Items);
            }
            var list = new List<NightRow>();
            var sales = new SalesBreakdown { Files = 1 };
            var orders = new HashSet<string>(StringComparer.Ordinal);
            int rows = 0, matches = 0;
            decimal tender = 0, refunds = 0, tax = 0;
            string F(string key) => csv.GetField(key);
            while (csv.Read())
            {
                rows++;
                if (F("SiteLocationCode") != receipt.FourthSiteCode || F("TradingDate") != day || F("Currency") is not ("" or "GBP")) return null;
                var type = F("TransactionTypeCode");
                var code = F("CheckCode");
                if (string.IsNullOrWhiteSpace(code)) return null;
                var g = groups.GetValueOrDefault(code);
                decimal amount = type == "TENDER" ? csv.GetField<decimal>("TenderAmount") : 0;
                tender += amount;
                if (amount < 0) refunds += amount;
                switch (type)
                {
                    case "SALES_ITEM":
                        var qty = csv.GetField<decimal>("Qty");
                        sales.Items += qty;
                        g.Items += qty;
                        goto case "MODIFIER_ITEM";
                    case "MODIFIER_ITEM":
                        orders.Add(code);
                        sales.ItemPaid += csv.GetField<decimal>("PricePaid");
                        sales.ItemTax += csv.GetField<decimal>("Tax");
                        break;
                    case "VOID_ITEM": case "VOID_ERROR":
                        sales.VoidTax += csv.GetField<decimal>("Tax");
                        break;
                    case "DISC_ITEM":
                        var deduction = csv.GetField<decimal>("Deduction");
                        sales.Discounts += deduction;
                        g.Discounts += deduction;
                        break;
                    case "SERVICE_CHARGE":
                        if (F("SalesItemPLU") == "TIP") sales.Tips += csv.GetField<decimal>("TenderAmount");
                        else sales.Charges += csv.GetField<decimal>("TenderAmount");
                        break;
                    case "TENDER":
                        var method = F("TenderTypeCode").Trim().ToUpperInvariant();
                        if (method.EndsWith("_REFUND", StringComparison.Ordinal)) method = method[..^7];
                        if (method.Length == 0) method = "OTHER";
                        sales.Methods[method] = sales.Methods.GetValueOrDefault(method) + amount;
                        if (amount < 0) { sales.Refunds++; sales.Returned -= amount; }
                        else if (amount > 0) { sales.Payments++; sales.Collected += amount; orders.Add(code); }
                        break;
                }
                if (type is "SALES_ITEM" or "MODIFIER_ITEM" or "VOID_ITEM" or "VOID_ERROR")
                {
                    var vat = csv.GetField<decimal>("Tax");
                    tax += vat;
                    g.Vat += vat;
                }
                g.Rows++;
                if (amount < 0) g.Returned -= amount;
                else g.Paid += amount;
                groups[code] = g;
                if (check != null && code != check) continue;
                if (search != null && !new[] { code, F("ReceiptCode"), F("TransactionId"), F("SalesItemDesc"), F("SalesItemPLU"), type, F("TenderTypeCode") }
                    .Any(v => v.Contains(search, StringComparison.OrdinalIgnoreCase))) continue;
                if (matches++ / PageSize != page - 1) continue;
                list.Add(new(rows, code, F("TransactionId"), F("Time"), type, F("SalesItemDesc"), F("SalesItemPLU"), F("Qty"),
                    F("ListPrice"), F("PricePaid"), F("Tax"), F("Deduction"), F("TenderAmount"), F("TenderTypeCode"), F("MajorGroupDesc"), F("FamilyGroupDesc"), F("ReceiptCode")));
            }
            if (rows != receipt.RowCount || rows == 0) return null;
            sales.Orders = orders.Count;
            return new(rows, groups.Count, tender, refunds, tax, matches, page, list,
                groups.Keys.Skip((checkPage - 1) * PageSize).Take(PageSize).Select(Summary).ToList(), groups.Count, sales,
                check != null && groups.ContainsKey(check) ? Summary(check) : null);
        }
        catch (Exception e) when (e is CsvHelperException or FormatException or OverflowException) { return null; }
    }
}
