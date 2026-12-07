// Independent, read-only audit of the exact Camden test CSV; never re-export it.
import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import { readFile } from "node:fs/promises";
import { Workbook } from "@oai/artifact-tool";

const [baselinePath, payloadPath, manifestPath, variant, revision] = process.argv.slice(2);
assert.ok(baselinePath && payloadPath && manifestPath, "Supply the accepted CSV, the refund CSV, and its JSON manifest");
assert.ok(variant === undefined || variant === "--expanded-200");
const expanded = variant === "--expanded-200";
assert.ok(revision === undefined || (expanded && revision === "--refund-tenders"));
const refundTenders = revision === "--refund-tenders";
const hash = bytes => createHash("sha256").update(bytes).digest("hex").toUpperCase();
const source = await readFile(baselinePath);
const payload = await readFile(payloadPath);
const manifest = JSON.parse(await readFile(manifestPath, "utf8"));
assert.equal(hash(source), "656FC941B170C917AFBEB534133779073FADB79DDA40BDE6B0C647E5BF546DA9");
assert.equal(hash(payload), manifest.sha256);
assert.ok(!payload.subarray(0, 3).equals(Buffer.from([0xef, 0xbb, 0xbf])));
assert.equal(manifest.status, "HOLD_DO_NOT_UPLOAD");

async function cells(bytes) {
  const raw = new TextDecoder("utf-8", { fatal: true }).decode(bytes);
  const workbook = await Workbook.fromCSV(raw, { sheetName: "Evidence" });
  const [headers, ...data] = workbook.worksheets.getItem("Evidence").getUsedRange().values;
  assert.equal(new Set(headers).size, headers.length);
  const rows = data.filter(row => row.some(value => value !== null && value !== ""));
  return { headers, rows: rows.map(row => Object.fromEntries(headers.map((key, i) => [key, String(row[i] ?? "")]))) };
}

const pence = value => {
  assert.match(value, /^-?\d+(\.\d{1,2})?$/);
  const [whole, decimal = ""] = value.replace(/^-/, "").split(".");
  return (value.startsWith("-") ? -1 : 1) * (100 * Number(whole) + Number(decimal.padEnd(2, "0")));
};
const sum = (rows, key) => rows.reduce((total, row) => total + pence(row[key]), 0);
const byType = (rows, type) => rows.filter(row => row.TransactionTypeCode === type);
const check = (rows, code) => rows.filter(row => row.CheckCode === code);
const original = await cells(source);
const current = await cells(payload);
assert.deepEqual(current.headers, original.headers);
assert.equal(original.rows.length, 3465);
assert.equal(current.rows.length, refundTenders ? 87 : expanded ? 79 : 31);
const originalIds = new Set(original.rows.map(row => row.TransactionId));
const newIds = new Set();
for (const row of current.rows) {
  assert.equal(row.SiteLocationCode, "CAMDEN");
  assert.equal(row.RevenueCentreCode, "CAMDEN");
  assert.equal(row.UnitId, "");
  assert.equal(row.TradingDate, "2026-12-02");
  assert.match(row.Time, /^([01]\d|2[0-3]):[0-5]\d:[0-5]\d$/);
  assert.equal(row.CheckCode, row.ReceiptCode);
  assert.equal(row.PrevTransactionCode, "");
  assert.ok(row.TransactionId && !originalIds.has(row.TransactionId) && !newIds.has(row.TransactionId));
  newIds.add(row.TransactionId);
  for (const field of ["ListPrice", "PricePaid", "Tax", "TenderAmount", "Deduction"]) {
    assert.equal(pence(row[field]), pence(row[field + "Conv"]));
  }
}
for (const code of new Set(current.rows.map(row => row.CheckCode))) {
  const rows = check(current.rows, code);
  assert.deepEqual(rows.map(row => Number(row.RecordActivityCode)), rows.map((_, i) => i + 1));
  assert.equal(rows[0].TransactionTypeCode, "TAB_OPEN");
  assert.equal(rows.at(-1).TransactionTypeCode, "TAB_CLOSE");
  assert.deepEqual(rows.map(row => row.TransactionStartEnd), ["1", ...Array(rows.length - 2).fill("0"), "2"]);
}

const expectedCases = [
  ["full-mixed-restock", 1095, [-1, 0], [695, 400]],
  ["partial-item-no-restock", 450, [0], [450]],
  ["amount-only", 501, [0, 0, 0], [206, 105, 190]],
  ["later-day-item", 390, [0], [390]],
];
if (expanded) expectedCases.push(
  ["full-mixed-restock", 4730, [-2, 0, 0], [1690, 400, 2640]],
  ["full-mixed-restock", 4615, [-1, 0, 0, 0], [795, 360, 820, 2640]],
  ["full-mixed-restock", 4430, [-1, 0, 0, 0], [755, 340, 695, 2640]],
  ["amount-only", 3789, [0, 0, 0], [605, 726, 2458]],
);
assert.deepEqual(manifest.cases.map(c => c.scenario), expectedCases.map(c => c[0]));
const report = [];
for (const [index, entry] of manifest.cases.entries()) {
  const { scenario, refund_check, original_check, original_date } = entry;
  const first = check(original_date === "2026-12-01" ? original.rows : current.rows, original_check);
  const firstItems = byType(first, "SALES_ITEM");
  const refund = check(current.rows, refund_check);
  const details = refund.slice(1, refundTenders ? -2 : -1);
  const close = refund.at(-1);
  const [, expectedPence, quantities, splits] = expectedCases[index];
  assert.equal(original_date, scenario === "later-day-item" ? "2026-12-01" : "2026-12-02");
  assert.equal(entry.refund_date, "2026-12-02");
  assert.equal(entry.refund_pence, expectedPence);
  assert.ok(first.at(-1).TradingDate < refund[0].TradingDate ||
    (first.at(-1).TradingDate === refund[0].TradingDate && first.at(-1).Time < refund[0].Time));
  const returnTender = byType(refund, "TENDER");
  assert.equal(returnTender.length, refundTenders ? 1 : 0);
  if (refundTenders) {
    const [tender] = returnTender;
    const [paidTender] = byType(first, "TENDER");
    assert.equal(tender, refund.at(-2));
    assert.equal(tender.TenderTypeCode, paidTender.TenderTypeCode);
    assert.equal(tender.TenderTypeDesc, paidTender.TenderTypeDesc);
    assert.equal(tender.TransactionId, entry.refund_tender.transaction_id);
    assert.equal(tender.Currency, "GBP");
    assert.equal(pence(tender.TenderAmount), -expectedPence);
    for (const field of ["Qty", "PricePaid", "Tax", "ListPrice"]) assert.equal(pence(tender[field]), 0);
  }
  assert.deepEqual(details.map(row => Number(row.Qty)), quantities);
  assert.deepEqual(details.map(row => row.TransactionTypeCode), quantities.map(qty => qty < 0 ? "VOID_ITEM" : "VOID_ERROR"));
  assert.deepEqual(details.map(row => -pence(row.PricePaid)), splits);
  assert.equal(sum(details, "PricePaid"), -expectedPence);
  assert.equal(pence(close.PricePaid), -expectedPence);
  assert.equal(pence(close.TenderAmount), -expectedPence);
  assert.equal(pence(close.Tax), sum(details, "Tax"));
  assert.equal(Number(close.Qty), quantities.reduce((total, qty) => total + qty, 0));
  const firstPaid = sum(byType(first, "TENDER"), "TenderAmount");
  assert.equal(sum(firstItems, "PricePaid"), firstPaid);
  if (scenario === "full-mixed-restock") assert.equal(expectedPence, firstPaid);
  else assert.ok(expectedPence < firstPaid);
  for (const row of details) {
    const item = firstItems.find(r => r.SalesItemGUID === row.SalesItemGUID);
    assert.ok(item, "Refund must point to an original sale item");
    for (const field of ["SalesItemPLU", "SalesItemDesc", "MajorGroupDesc", "FamilyGroupDesc"]) {
      assert.ok(item[field]);
      assert.equal(row[field], item[field]);
    }
    assert.ok(pence(row.PricePaid) < 0 && -pence(row.PricePaid) <= pence(item.PricePaid));
    assert.ok(pence(row.Tax) <= 0 && pence(row.Tax) >= -pence(item.Tax));
    if (refundTenders) assert.equal(pence(row.ListPrice), -pence(item.ListPrice));
    assert.equal(pence(row.Deduction), 0);
  }
  if (scenario === "amount-only") {
    assert.equal(details.length, firstItems.length);
    assert.equal(new Set(details.map(row => row.SalesItemGUID)).size, firstItems.length);
    assert.equal(sum(details, "Tax"), 0, "Fixture only: Fourth has not confirmed the VAT split");
  }
  report.push({ scenario, refundPence: expectedPence, voidRows: details.length });
}
const tenders = byType(current.rows, "TENDER");
const paid = tenders.filter(row => pence(row.TenderAmount) > 0);
const returned = tenders.filter(row => pence(row.TenderAmount) < 0);
const gross = sum(paid, "TenderAmount");
const refunds = -sum(byType(current.rows, "VOID_ITEM"), "PricePaid") - sum(byType(current.rows, "VOID_ERROR"), "PricePaid");
assert.deepEqual([gross, refunds, gross - refunds], expanded ? [22035, 20000, 2035] : [4190, 2436, 1754]);
const tenderByMethod = {};
if (refundTenders) {
  assert.equal(paid.length, 7);
  assert.equal(returned.length, 8);
  assert.equal(sum(returned, "TenderAmount"), -refunds);
  assert.equal(sum(tenders, "TenderAmount"), 2035);
  for (const [method, expectedPay, expectedRefund] of [["CARD", 16045, 14820], ["CASH", 5990, 5180]]) {
    const salePence = sum(paid.filter(row => row.TenderTypeCode === method), "TenderAmount");
    const refundPence = -sum(returned.filter(row => row.TenderTypeCode === method), "TenderAmount");
    assert.deepEqual([salePence, refundPence], [expectedPay, expectedRefund]);
    tenderByMethod[method] = { salePence, refundPence, netPence: salePence - refundPence };
  }
}
console.log(JSON.stringify({ sha256: hash(payload), dataRows: current.rows.length, grossPence: gross,
  refundPence: refunds, netCollectedPence: gross - refunds, originalTransactionsReissued: 0, tenderByMethod, cases: report }));
