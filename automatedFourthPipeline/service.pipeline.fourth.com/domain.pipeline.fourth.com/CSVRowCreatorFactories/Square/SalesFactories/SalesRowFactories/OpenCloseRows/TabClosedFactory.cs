using domain.pipeline.fourth.com.SalesFactories.SalesRowFactories;
using com.fourth.pipeline.pos;
using com.fourth.pipeline.pos.Model;
using Square;
using System;
using System.Globalization;
using System.Linq;

namespace domain.pipeline.fourth.com.SalesFactories
{
    public static class TabClosedRowFactory
    {
        public static TransactionDatasetRow Create(TeamMember employuee, Order squareOrder,
          string unitId,
          string siteLocationCode,
          string newRecordActivityCode,
          string receiptCode,
          string checkCode,

        string terminalCode,
        string terminalDesc,
        decimal? grossTender = null,
        decimal? tips = null)
        {
            var tabClosedRow = BaseSquareRowFactory.Create(employuee, squareOrder, unitId, siteLocationCode, newRecordActivityCode.ToString());

            //now set props for this type and return
            tabClosedRow.TransactionTypeCode = TransactionTypeCodes.TAB_CLOSE;

            tabClosedRow.TerminalCode = terminalCode;
            tabClosedRow.TerminalDesc = terminalDesc;

            var charges = squareOrder.ServiceCharges?.Sum(x =>
                x.TotalMoney?.Amount ?? x.AppliedMoney?.Amount ?? 0) ?? 0;
            var chargeTax = squareOrder.ServiceCharges?.Sum(x => x.TotalTaxMoney?.Amount ?? 0) ?? 0;
            var itemTax = squareOrder.TotalTaxMoney?.Amount is long orderTax
                ? orderTax - chargeTax
                : squareOrder.LineItems?.Sum(x => x.TotalTaxMoney?.Amount ?? 0) ?? 0;

            // Fourth allows PricePaid as ListPrice for TAB_CLOSE.
            var gross = grossTender ?? (squareOrder.Tenders?.Sum(x => x.AmountMoney?.Amount ?? 0) ?? 0) / 100M;
            var tip = tips ?? (squareOrder.Tenders?.Sum(x => x.TipMoney?.Amount ?? 0) ?? 0) / 100M;
            var paid = Math.Max(0M, gross - tip - charges / 100M);
            tabClosedRow.ListPrice = tabClosedRow.ListPriceConv = paid;
            tabClosedRow.PricePaid = tabClosedRow.PricePaidConv = paid;
            tabClosedRow.TenderAmount = tabClosedRow.TenderAmountConv = paid;
            tabClosedRow.Tax = tabClosedRow.TaxConv = itemTax / 100M;
            tabClosedRow.Currency = (squareOrder.TotalMoney?.Currency ??
                squareOrder.LineItems?.FirstOrDefault()?.BasePriceMoney?.Currency)?.ToString() ?? "";
            tabClosedRow.Qty = (squareOrder.LineItems?.Sum(x =>
                decimal.Parse(x.Quantity, CultureInfo.InvariantCulture)) ?? 0M).ToString(CultureInfo.InvariantCulture);

            tabClosedRow.TransactionStartEnd = TransactionStartEndCodes.End; //1
            tabClosedRow.IsDeleted = "FALSE";

            return tabClosedRow;
        }
    }
}
