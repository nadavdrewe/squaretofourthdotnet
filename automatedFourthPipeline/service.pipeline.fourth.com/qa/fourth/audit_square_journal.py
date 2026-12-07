"""Read existing production QA orders and historical catalog as separate evidence. Never writes to Square or Fourth."""

import argparse
from collections import defaultdict
import datetime as dt
import json
import os
from pathlib import Path
import sys
import urllib.parse

import seed_sales as qa


def historical_crosswalk(square, orders):
    requested = defaultdict(set)
    for order in orders.values():
        for line in order.get("line_items", []):
            if line.get("catalog_object_id") and type(line.get("catalog_version")) is int:
                requested[line["catalog_version"]].add(line["catalog_object_id"])
    observed = {}
    for version, ids in sorted(requested.items()):
        response = square.call("catalog/batch-retrieve", {"catalog_version": version, "object_ids": sorted(ids)})
        for obj in response.get("objects", []):
            oid = obj.get("id")
            if oid not in ids or (oid, version) in observed:
                raise ValueError("Historical catalog response returned an unexpected or duplicate variation")
            if (obj.get("type") == "ITEM_VARIATION" and type(obj.get("version")) is int
                    and 0 < obj["version"] <= version):
                sku = obj.get("item_variation_data", {}).get("sku")
                if sku:
                    observed[oid, version] = (sku, obj["version"])
    return observed


def reconcile_lines(order):
    """Use captured net line prices and allocations. Gross is diagnostic, never discounted a second time."""
    lines = order.get("line_items", [])
    if not lines:
        return {"line_total_pence": 0, "discount_pence": 0, "tax_pence": 0, "gross_basis": {}}
    discount_defs = {row["uid"] for row in order.get("discounts", [])}
    tax_defs = {row["uid"] for row in order.get("taxes", [])}
    seen, gross_basis = set(), defaultdict(int)
    sum_discount = sum_tax = 0
    for line in lines:
        uid = line.get("uid")
        if not uid or uid in seen:
            raise ValueError("Missing or duplicate order-scoped Square line ID")
        seen.add(uid)
        discount = qa.gbp(line, "total_discount_money", True)
        tax = qa.gbp(line, "total_tax_money", True)
        for key, field, definitions, expected in (("discount_uid", "applied_discounts", discount_defs, discount),
                                                  ("tax_uid", "applied_taxes", tax_defs, tax)):
            rows = line.get(field, [])
            if any(r.get(key) not in definitions for r in rows) or sum(qa.gbp(r, "applied_money") for r in rows) != expected:
                raise ValueError(f"{field} do not balance to their order-scoped line totals")
        sum_discount += discount
        sum_tax += tax
        if "variation_total_price_money" in line and "gross_sales_money" in line:
            extended = qa.gbp(line, "variation_total_price_money") + sum(qa.gbp(m, "total_price_money") for m in line.get("modifiers", []))
            gross = qa.gbp(line, "gross_sales_money")
            mode = ("extended_less_discount" if discount and gross == extended - discount else
                    "extended" if gross == extended else "other")
            gross_basis[mode] += 1
    if sum_discount != qa.gbp(order, "total_discount_money", True):
        raise ValueError("Line discount totals do not match the order total")
    return {"line_total_pence": sum(qa.gbp(line, "total_money") for line in lines), "discount_pence": sum_discount,
            "tax_pence": sum_tax, "gross_basis": dict(gross_basis)}


def fetch_orders(square, records, sites):
    orders = {}
    for loc, site_id in sites.items():
        expected = {row["order_id"]: (name, row) for name, row in records.items()
                    if name.startswith(f"{loc}:") and row.get("order_id")}
        all_ids = list(expected)
        returned = set()
        for start in range(0, len(all_ids), 50):
            ids = all_ids[start:start+50]
            response = square.call("orders/batch-retrieve", {"location_id": site_id, "order_ids": ids})
            for order in response.get("orders", []):
                oid = order.get("id")
                if oid not in ids or oid in returned or order.get("location_id") != site_id:
                    raise ValueError("Unexpected ID or location in Square order batch")
                name, row = expected[oid]
                if order.get("reference_id") != row.get("reference"):
                    raise ValueError(f"{name}: Square order reference mismatch")
                orders[name] = order
                returned.add(oid)
        if returned != set(all_ids):
            raise ValueError(f"{loc}: Square did not return all requested orders")
    return orders


def fetch_payments(square, records, orders, sites):
    found = {}
    for loc, site in sites.items():
        expected = {p["id"]: (name, p) for name in orders if name.startswith(f"{loc}:")
                    for p in records[name].get("payments", [])}
        if not expected:
            continue
        relevant = [o for name, o in orders.items() if name.startswith(f"{loc}:")]
        start = min(qa.parse_timestamp(o["created_at"]) for o in relevant) - dt.timedelta(seconds=1)
        finish = max(qa.parse_timestamp(o.get("closed_at") or o["created_at"]) for o in relevant) + dt.timedelta(minutes=5)
        query = urllib.parse.urlencode({"location_id": site, "begin_time": start.isoformat(), "end_time": finish.isoformat()})

        def mismatches(payment, pid, name, prior):
            wanted = {"id": pid, "location_id": site, "order_id": orders[name]["id"], "reference_id": records[name]["reference"],
                      "status": prior["status"], "source_type": prior["source"], "total_money": qa.money(prior["pence"])}
            return [k for k, v in wanted.items() if payment.get(k) != v]

        def confirm_direct(pid, name, prior):
            exact = square.call(f"payments/{pid}")["payment"]
            bad = mismatches(exact, pid, name, prior)
            if bad:
                raise ValueError(f"{name}: provider payment differs from the journal in {', '.join(bad)}")
            return exact

        for payment in square.pages(f"payments?{query}", "payments"):
            pid = payment.get("id")
            if pid not in expected:
                continue
            name, prior = expected[pid]
            # A freshly settled payment can be stale or appear twice in the list index.
            # Authenticate the single exact payment resource before using its evidence.
            if pid in found or mismatches(payment, pid, name, prior):
                payment = confirm_direct(pid, name, prior)
            found[pid] = qa.normalized_payment(payment)
        for pid in expected.keys() - found.keys():
            name, prior = expected[pid]
            found[pid] = qa.normalized_payment(confirm_direct(pid, name, prior))
    return found


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--journal", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    if args.journal.resolve() == args.output.resolve() or args.output.exists():
        raise ValueError("Output must be a new file separate from the original journal")
    records = qa.load_journal(args.journal)
    qa.assert_unique_ids(records)
    qa.validate_report_records(records)
    token = os.environ.get("SQUARE_ACCESS_TOKEN")
    if not token:
        raise ValueError("Missing temporary test seller credential")
    square = qa.Square("qa", token)
    locations, merchant = qa.load_locations(square, "qa")
    if merchant != qa.PRODUCTION_QA_MERCHANT:
        raise ValueError("Wrong Square seller")
    orders = fetch_orders(square, records, locations)
    payments = fetch_payments(square, records, orders, locations)
    crosswalk = historical_crosswalk(square, orders)
    rows, mapped, unresolved, custom, refund_links = {}, 0, 0, 0, 0
    for name, order in orders.items():
        row = qa.final_order_evidence(order)
        row["reconciliation"] = reconcile_lines(order)
        row["original_recorded_order_state"] = records[name].get("final_order_state")
        row["payment_evidence"] = [payments[p["id"]] for p in records[name].get("payments", [])]
        for line in row["line_items"]:
            key = line.get("catalog_object_id"), line.get("catalog_version")
            sku, resolved_version = crosswalk.get(key, (None, None))
            line["sku"] = sku
            line["sku_object_version"] = resolved_version
            kind = "historical_as_of_version" if sku else "custom_unmapped" if not key[0] else "historical_version_unresolved"
            line["sku_evidence"] = kind
            mapped += bool(sku)
            custom += not key[0]
            unresolved += bool(key[0]) and not sku
        row["refund_links"] = []
        tenders = {p["id"] for p in records[name].get("payments", []) if p.get("status") == "COMPLETED"}
        for saved in records[name].get("refunds", []):
            rid = saved["id"]
            refund = square.call(f"refunds/{rid}")["refund"]
            if (refund.get("id") != rid or refund.get("payment_id") not in tenders
                    or (saved.get("payment_id") and refund.get("payment_id") != saved["payment_id"])
                    or refund.get("location_id") != order["location_id"] or qa.gbp(refund, "amount_money") != saved["pence"]):
                raise ValueError(f"{name}: provider refund identity or same-order linkage mismatch")
            row["refund_links"].append({k: refund.get(k) for k in ("id", "payment_id", "status", "amount_money", "created_at")})
            refund_links += 1
        rows[name] = row
    evidence = {"created_utc": dt.datetime.now(dt.timezone.utc).isoformat(), "source_journal_sha256": qa.hashlib.sha256(args.journal.read_bytes()).hexdigest(),
                "seller": merchant, "locations": locations, "orders": rows}
    with args.output.open("x", encoding="utf8") as handle:
        json.dump(evidence, handle, ensure_ascii=False, indent=2)
    print(f"{len(rows)} final orders, {len(payments)} verified payments, {mapped} version-verified SKU lines, {unresolved} unresolved catalog lines, "
          f"{custom} unmapped custom lines, {refund_links} provider-verified refund links")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, RuntimeError, OSError) as error:
        print(f"Stopped: {error}", file=sys.stderr)
        sys.exit(1)
