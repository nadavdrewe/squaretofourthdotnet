"""Offline Camden refund QA only. No vendor calls and no dispatch integration."""
import argparse
import csv
import hashlib
import io
import json
from collections import Counter, defaultdict
from decimal import Decimal
from pathlib import Path


SOURCE_HASH = "656FC941B170C917AFBEB534133779073FADB79DDA40BDE6B0C647E5BF546DA9"
ORIGINAL_DAY = "2026-12-01"
REFUND_DAY = "2026-12-02"
ROUTE = ("CAMDEN", "CAMDEN")
ZERO = Decimal("0")


def require(condition, message):
    if not condition:
        raise ValueError(message)


def pence(amount):
    scaled = Decimal(amount) * 100
    require(scaled == scaled.to_integral_value(), "Not a whole-penny amount")
    return int(scaled)


def pounds(amount):
    return f"{Decimal(amount) / 100:.2f}"


def allocate_pence(target, weights):
    """Split by amount originally paid incl. VAT; stable largest-remainder pennies."""
    total = sum(weights)
    require(all(isinstance(x, int) and x >= 0 for x in weights) and 0 < target <= total,
            "Invalid refund allocation inputs")
    shares, remainders = zip(*(divmod(target * paid, total) for paid in weights))
    result = list(shares)
    for i in sorted(range(len(weights)), key=lambda i: (-remainders[i], i))[:target - sum(result)]:
        result[i] += 1
    require(sum(result) == target and all(0 <= x <= w for x, w in zip(result, weights)), "Allocation did not balance")
    require(all(x > 0 for x, w in zip(result, weights) if w > 0), "Some positive lines would have a zero allocation")
    return result


def void_type(refund_id, location, variant_id, quantity, same_variant_line_count, adjustments, explicit_no_restock=False):
    """A candidate matcher, tested on synthetic records, not confirmed in live Square.

    An exact, singular adjustment to IN_STOCK is needed. A return or missing
    inventory record is not proof of the stock outcome, nor does a similar time match prove identity.
    """
    linked = [a for a in adjustments if (a.get("refund_id"), a.get("catalog_object_id")) == (refund_id, variant_id)]
    if (
        not explicit_no_restock and refund_id and variant_id and location and quantity > 0
        and same_variant_line_count == 1 and len(linked) == 1
        and linked[0].get("to_location_id") == location
        and linked[0].get("to_state") == "IN_STOCK"
        and linked[0].get("from_state") in {"SOLD", "RETURNED_BY_CUSTOMER"}
        and Decimal(linked[0].get("quantity", "0")) == quantity
    ):
        return "VOID_ITEM", -quantity
    if explicit_no_restock and not any(a.get("to_state") == "IN_STOCK" for a in linked):
        return "VOID_ERROR", ZERO
    raise ValueError("Unknown or conflicting inventory disposition")


def stable_id(key):
    return "CR-" + hashlib.sha256(key.encode("utf-8")).hexdigest().upper()[:42]


def typed(rows, type_code):
    return [r for r in rows if r["TransactionTypeCode"] == type_code]


def priced(row, list_pence=0, tax_pence=0, paid_pence=0, tender_pence=0):
    for field, value in (("ListPrice", list_pence), ("Tax", tax_pence), ("PricePaid", paid_pence),
                         ("TenderAmount", tender_pence), ("Deduction", 0)):
        row[field] = row[field + "Conv"] = pounds(value)
    return row


def read_baseline(path):
    payload = path.read_bytes()
    require(hashlib.sha256(payload).hexdigest().upper() == SOURCE_HASH, "Expected the exact previously received sales-only file")
    reader = csv.DictReader(io.StringIO(payload.decode("utf-8"), newline=""))
    rows = list(reader)
    require(len(rows) == 3465 and len(reader.fieldnames) == len(set(reader.fieldnames)), "Unexpected baseline shape")
    require(all((r["SiteLocationCode"], r["RevenueCentreCode"], r["TradingDate"], r["UnitId"]) ==
                (*ROUTE, ORIGINAL_DAY, "") for r in rows), "Unexpected baseline routing")
    checks = defaultdict(list)
    for row in rows:
        checks[row["CheckCode"]].append(row)
    return reader.fieldnames, checks


def make_preview(path, *, expanded_200=False, refund_tenders=False):
    require(not refund_tenders or expanded_200, "The signed-tender variant is scoped to the £200 test")
    fields, baseline = read_baseline(path)
    requirements = (
        # Scenario, baseline check, item index/quantity/restock selections or amount-only pence.
        ("full-mixed-restock", 2, [(0, 1, True), (1, 1, False)], None),
        ("partial-item-no-restock", 6, [(0, 1, False)], None),
        ("amount-only", 5, None, 501),
        ("later-day-item", 4, [(1, 1, False)], None),
    )
    if expanded_200:
        # Re-use real basket shapes (in the synthetic source), without scaling VAT or
        # changing any previously sent rows. £24.36 + £47.30 + £46.15 + £44.30 + £37.89.
        requirements += (
            ("full-mixed-restock", 411, [(0, 2, True), (1, 1, False), (2, 2, False)], None),
            ("full-mixed-restock", 493, [(0, 1, True), (1, 1, False), (2, 1, False), (3, 2, False)], None),
            ("full-mixed-restock", 165, [(0, 1, True), (1, 1, False), (2, 1, False), (3, 2, False)], None),
            ("amount-only", 452, None, 3789),
        )
    prefix = "CAMDEN-RF200" if expanded_200 else "CAMDEN-RF"
    output, cases = [], []
    for n, (scenario, seq, picks, amount) in enumerate(requirements, 1):
        prior = f"CAMDEN-EXPANDED-20261201-{seq:03d}"
        check = baseline[prior]
        require(all(r["TransactionTypeCode"] in {"TAB_OPEN", "SALES_ITEM", "TENDER", "TAB_CLOSE"} for r in check),
                "These fixtures deliberately exclude modifiers, discounts, and charges on the original basket")
        require(len(typed(check, "TENDER")) == 1 and len(typed(check, "TAB_CLOSE")) == 1, "Expected a single original tender")
        original_tender = typed(check, "TENDER")[0]
        sale = prior if scenario == "later-day-item" else f"{prefix}-SALE-{n:02d}"
        items = typed(check, "SALES_ITEM")
        require(items and all(pence(r["Deduction"]) == 0 for r in items), "Unexpected missing or discounted item")
        if sale != prior:
            for r in check:
                row = dict(r, TradingDate=REFUND_DAY, CheckCode=sale, ReceiptCode=sale,
                           TransactionId=stable_id(sale + ":" + r["RecordActivityCode"]))
                if row["SalesItemGUID"]:
                    row["SalesItemGUID"] = stable_id(sale + ":" + row["SalesItemGUID"])
                output.append(row)

        rid = f"{prefix}-CASE-{n:02d}"
        stamp = f"{12 if n <= 4 else 17}:{n:02d}:00"
        require(sale == prior or check[-1]["Time"] < stamp, "Refund precedes its same-day sale")

        def refund_row(template, code, marker, qty, seq_num):
            return dict(template, TradingDate=REFUND_DAY, Time=stamp, CheckCode=rid, ReceiptCode=rid,
                        TransactionId=stable_id(rid + ":" + str(seq_num)), TransactionTypeCode=code,
                        RecordActivityCode=str(seq_num), TransactionStartEnd=str(marker), Qty=str(qty), Covers="0",
                        Currency="GBP" if marker != 1 else template["Currency"], DeductionCode="", DeductionDesc="",
                        TenderTypeCode="", TenderTypeDesc="", PrevTransactionCode="")

        output.append(priced(refund_row(check[0], "TAB_OPEN", 1, 0, 1)))
        splits = []
        if picks is None:
            amounts = allocate_pence(amount, [pence(r["PricePaid"]) for r in items])
            # Rob confirmed the zero-qty item split. These amount-only fixtures have
            # no Square-reported VAT allocation; don't infer VAT from the menu price.
            for idx, value in enumerate(amounts):
                unit_price = pence(items[idx]["ListPrice"]) if refund_tenders else 0
                splits.append((idx, "VOID_ERROR", ZERO, unit_price, 0, value, "amount_only_no_stock_movement"))
        else:
            for idx, units, restock in picks:
                r = items[idx]
                source_units = Decimal(r["Qty"])
                require(0 < units <= source_units and source_units == source_units.to_integral_value(), "Bad fixture quantity")
                sku = r["SalesItemPLU"]
                simulated = [{"refund_id": rid, "catalog_object_id": sku, "to_location_id": ROUTE[0],
                              "from_state": "SOLD", "to_state": "IN_STOCK", "quantity": str(units)}] if restock else []
                code, qty = void_type(rid, ROUTE[0], sku, Decimal(units),
                                      sum(x["SalesItemPLU"] == sku for x in items), simulated,
                                      explicit_no_restock=not restock)
                weight = Decimal(units) / source_units
                splits.append((idx, code, qty, pence(r["ListPrice"]), pence(Decimal(r["Tax"]) * weight),
                               pence(Decimal(r["PricePaid"]) * weight), "synthetic_" + ("restock" if restock else "no_restock")))
        detail = []
        seq_num = 2
        for idx, code, qty, list_pence, tax_pence, value, evidence in splits:
            r = items[idx]
            row = refund_row(r, code, 0, qty, seq_num)
            row["SalesItemGUID"] = r["SalesItemGUID"] if sale == prior else stable_id(sale + ":" + r["SalesItemGUID"])
            output.append(priced(row, -list_pence, -tax_pence, -value))
            detail.append({"transaction_id": row["TransactionId"], "original_sale_item_guid": row["SalesItemGUID"],
                           "sku": r["SalesItemPLU"], "refund_pence": value, "vat_pence": tax_pence if picks else None,
                           "stock_evidence": evidence, "quantity_sent": str(qty)})
            if refund_tenders:
                detail[-1]["original_unit_list_price_pence"] = list_pence
            seq_num += 1
        refunded = sum(x[5] for x in splits)
        tax = sum(x[4] for x in splits)
        total_orig = pence(original_tender["TenderAmount"])
        require(0 < refunded <= total_orig, "Refund exceeds collected amount")
        require((refunded == total_orig) == (scenario == "full-mixed-restock"), "Fixture refund size does not match its scenario")
        close = priced(refund_row(check[-1], "TAB_CLOSE", 2, sum(x[2] for x in splits), seq_num),
                       -refunded, -tax, -refunded, -refunded)
        case = {"scenario": scenario, "refund_check": rid, "refund_date": REFUND_DAY,
                "original_check": sale, "original_date": ORIGINAL_DAY if sale == prior else REFUND_DAY,
                "original_payment_method": original_tender["TenderTypeCode"],
                "refund_pence": refunded, "lines": detail}
        if refund_tenders:
            # This is a same-method test fixture, not a live payout-method inference.
            method = original_tender["TenderTypeCode"]
            require(method in {"CASH", "CARD"}, "£200 fixture supports only the two reviewed tender codes")
            tender = refund_row(original_tender, "TENDER", 0, 0, seq_num)
            tender.update(TransactionId=stable_id(rid + ":refund-tender"), TenderTypeCode=method,
                          TenderTypeDesc=original_tender["TenderTypeDesc"])
            output.append(priced(tender, tender_pence=-refunded))
            # Preserve the prior stable close ID when inserting a new activity.
            close["RecordActivityCode"] = str(seq_num + 1)
            case["refund_tender"] = {"transaction_id": tender["TransactionId"], "method": method, "signed_pence": -refunded}
        output.append(close)
        cases.append(case)
    stream = io.StringIO(newline="")
    writer = csv.DictWriter(stream, fieldnames=fields, quoting=csv.QUOTE_ALL, lineterminator="\r\n")
    writer.writeheader()
    writer.writerows(output)
    payload = stream.getvalue().encode("utf-8")
    totals = verify(payload, fields, cases)
    if expanded_200:
        require(totals["refund_pence"] == 20000, "Expanded test must refund exactly £200")
    manifest = {"status": "HOLD_DO_NOT_UPLOAD", "source": "synthetic refunds from previously accepted synthetic Camden sales shapes",
                "not_live_restock_evidence": True, "sha256": hashlib.sha256(payload).hexdigest().upper(),
                "site_location_code": ROUTE[0], "revenue_centre_code": ROUTE[1], "trading_date": REFUND_DAY,
                **totals, "cases": cases,
                "pending": ["Native Square inventory read with a restocked and a non-restocked return.",
                            ("Fourth Test import and reconciliation of these refund checks, tenders and stock." if refund_tenders else
                             "Fourth confirmation of refund wrappers, original-check linkage and separate negative tender treatment."),
                            "Fourth confirmation of VAT treatment for amount-only refunds; row tax is zero in this held fixture, not a claimed VAT result."],
                "notes": ["Original check links are in this manifest; reserved CSV fields are left empty.",
                          ("One negative TENDER per refund uses the same payment method as its fixture sale. "
                           "TAB_CLOSE is a check total, not another payment. This variant supersedes the prior £200 preview."
                           if refund_tenders else
                           "No negative TENDER row is assumed. Refund values are represented on void lines and refund check closes."),
                          "The accepted 1 December file was not updated or reissued."]}
    return payload, manifest


def verify(payload, fields, cases):
    require(not payload.startswith(b"\xef\xbb\xbf"), "Unexpected BOM")
    reader = csv.DictReader(io.StringIO(payload.decode("utf-8"), newline=""))
    require(reader.fieldnames == fields, "Header does not match the accepted file")
    grouped = defaultdict(list)
    ids = set()
    for row in reader:
        require(None not in row and all(v is not None and len(v) <= 255 for v in row.values()), "Invalid CSV row shape")
        require((row["SiteLocationCode"], row["RevenueCentreCode"], row["TradingDate"], row["UnitId"]) ==
                (*ROUTE, REFUND_DAY, ""), "Unexpected refund route or trading date")
        require(row["TransactionId"] not in ids and row["TransactionId"], "Duplicate or blank row ID")
        ids.add(row["TransactionId"])
        grouped[row["CheckCode"]].append(row)
    totals = Counter()
    observed_cases = set()
    case_map = {x["refund_check"]: x for x in cases}
    for key, rows in grouped.items():
        require([int(r["RecordActivityCode"]) for r in rows] == list(range(1, len(rows) + 1)), "Broken check sequence")
        require([r["TransactionStartEnd"] for r in rows] == ["1", *["0"] * (len(rows) - 2), "2"] and
                rows[0]["TransactionTypeCode"] == "TAB_OPEN" and rows[-1]["TransactionTypeCode"] == "TAB_CLOSE",
                "Bad check wrapper")
        close = rows[-1]
        if key not in case_map:
            sale = sum(pence(x["PricePaid"]) for x in typed(rows, "SALES_ITEM"))
            require(sale == pence(close["PricePaid"]) == sum(pence(x["TenderAmount"]) for x in typed(rows, "TENDER")),
                    "Sale check does not balance")
            totals["gross_collected_pence"] += sale
            totals["sales_checks"] += 1
            continue
        case = case_map[key]
        observed_cases.add(key)
        detail = {x["transaction_id"]: x for x in case["lines"]}
        tender = case.get("refund_tender")
        tenders = typed(rows, "TENDER")
        if tender:
            require(len(tenders) == 1 and tenders[0] is rows[-2], "Refund must have exactly one tender before the close")
            actual = tenders[0]
            require(actual["TransactionId"] == tender["transaction_id"] and
                    actual["TenderTypeCode"] == tender["method"] == case["original_payment_method"] and
                    pence(actual["TenderAmount"]) == tender["signed_pence"] == -case["refund_pence"] and
                    pence(actual["TenderAmountConv"]) == tender["signed_pence"] and
                    Decimal(actual["Qty"]) == 0 and all(pence(actual[field]) == 0 for field in ("PricePaid", "ListPrice", "Tax")),
                    "Refund tender does not match the signed refund or payment method")
            totals["negative_tender_rows"] += 1
            totals["negative_tender_pence"] += pence(actual["TenderAmount"])
        else:
            require(not tenders, "Unexpected tender on refund check")
        voids = rows[1:-2] if tender else rows[1:-1]
        require(len(detail) == len(voids), "Refund has wrong line count")
        for r in voids:
            expected = detail[r["TransactionId"]]
            require(r["SalesItemGUID"] == expected["original_sale_item_guid"] and r["SalesItemPLU"] == expected["sku"],
                    "Refunded item identity changed")
            require(r["Currency"] == "GBP" and pence(r["PricePaid"]) == -expected["refund_pence"] and
                    pence(r["Tax"]) == -(expected["vat_pence"] or 0) and pence(r["Deduction"]) == 0,
                    "Refund money does not match input evidence")
            if tender:
                require(pence(r["ListPrice"]) == pence(r["ListPriceConv"]) == -expected["original_unit_list_price_pence"],
                        "Void must use the negative original unit menu price")
            qty = Decimal(r["Qty"])
            if expected["stock_evidence"] == "synthetic_restock":
                require(r["TransactionTypeCode"] == "VOID_ITEM" and qty < 0, "Restock must reverse stock quantity")
            else:
                require(r["TransactionTypeCode"] == "VOID_ERROR" and qty == 0, "Non-restock must not move quantity")
            require(qty == Decimal(expected["quantity_sent"]), "Refund quantity differs")
            totals[r["TransactionTypeCode"]] += 1
        require(-case["refund_pence"] == sum(pence(r["PricePaid"]) for r in voids) ==
                pence(close["PricePaid"]) == pence(close["TenderAmount"]), "Refund check does not reconcile")
        require(pence(close["Tax"]) == sum(pence(r["Tax"]) for r in voids), "Refund VAT does not reconcile")
        require(case["original_check"] != key and case["original_date"] <= REFUND_DAY and
                (case["original_date"] == ORIGINAL_DAY) == (case["scenario"] == "later-day-item"), "Invalid original linkage")
        totals["refund_pence"] += case["refund_pence"]
    require(observed_cases == set(case_map), "Missing refund checks")
    if any("refund_tender" in case for case in cases):
        require(totals["negative_tender_rows"] == len(cases) and totals["negative_tender_pence"] == -totals["refund_pence"],
                "Refund tenders must reconcile to the refund total")
    return {"data_rows": len(ids), "refund_checks": len(cases), **dict(totals),
            "net_after_refunds_pence": totals["gross_collected_pence"] - totals["refund_pence"]}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("accepted_sales_file", type=Path)
    parser.add_argument("output_directory", type=Path)
    parser.add_argument("--expanded-200", action="store_true", help="Build the held £200 regression test variant")
    parser.add_argument("--refund-tenders", action="store_true", help="Add signed same-method tenders and unit list prices to the £200 fixture")
    args = parser.parse_args()
    payload, manifest = make_preview(args.accepted_sales_file, expanded_200=args.expanded_200, refund_tenders=args.refund_tenders)
    args.output_directory.mkdir(parents=True, exist_ok=True)
    amount_tag = ("-200GBP-TENDERS" if args.refund_tenders else "-200GBP") if args.expanded_200 else ""
    name = args.output_directory / f"CAMDEN-{REFUND_DAY}-REFUND-TEST{amount_tag}-HOLD"
    with name.with_suffix(".csv").open("xb") as f:
        f.write(payload)
    with name.with_suffix(".json").open("x", encoding="utf-8") as f:
        json.dump(manifest, f, indent=2)
        f.write("\n")
    print(json.dumps({k: v for k, v in manifest.items() if k not in {"cases", "pending", "notes"}}))


if __name__ == "__main__":
    main()
