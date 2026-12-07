"""Replenish only the known synthetic mug variation in two production QA locations."""

import argparse
from decimal import Decimal, InvalidOperation
import datetime as dt
import os
from pathlib import Path
import sys
import urllib.parse

import seed_sales as qa


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--apply", action="store_true")
    parser.add_argument("--journal", type=Path, required=True)
    args = parser.parse_args()
    token = os.environ.get("SQUARE_ACCESS_TOKEN")
    if not token:
        raise ValueError("Missing temporary QA seeder credential")
    square = qa.Square("qa", token, allow_fixture_inventory=True)
    locations, merchant = qa.load_locations(square, "qa")
    square.enable_production_test_writes(merchant, qa.PRODUCTION_QA_SEEDER_APP)
    vid, sku = next(iter(qa.QA_MATRIX_STOCK.items()))
    item = square.call(f"catalog/object/{vid}")["object"]
    data = item.get("item_variation_data", {})
    if item.get("id") != vid or item.get("type") != "ITEM_VARIATION" or data.get("sku") != sku or item.get("is_deleted"):
        raise ValueError("Synthetic inventory fixture no longer matches the expected variation and SKU")
    changes = []
    now = dt.datetime.now(dt.timezone.utc).isoformat(timespec="milliseconds")
    with qa.journal_lock(args.journal):
        if args.journal.exists():
            if not qa.load_journal(args.journal).get("verified"):
                raise ValueError("A prior stock adjustment is not confirmed; reconcile it in Square before retrying")
            print("Stock adjustments already acknowledged; no restock was sent")
            return
        before = {}
        for loc, location_id in locations.items():
            if not (qa.available(item, location_id) and qa.site_override(data, location_id).get("track_inventory", data.get("track_inventory"))):
                print(f"{loc}: not tracking this synthetic SKU; no adjustment")
                continue
            query = urllib.parse.urlencode({"location_ids": location_id})
            counts = [row for row in square.pages(f"inventory/{vid}?{query}", "counts") if row.get("state") == "IN_STOCK"]
            if len(counts) != 1 or counts[0].get("catalog_object_id") != vid or counts[0].get("location_id") != location_id:
                raise ValueError(f"{loc}: could not confirm the fixture's current in-stock quantity")
            present = Decimal(counts[0]["quantity"])
            if not present.is_finite() or present != present.to_integral_value():
                raise ValueError(f"{loc}: expected a whole synthetic unit count")
            before[location_id] = str(present)
            add = max(0, 36 - int(present))
            print(f"{loc}: {sku} in stock {present}, add {add} synthetic units", flush=True)
            if add:
                changes.append({"type": "ADJUSTMENT", "adjustment": {"catalog_object_id": vid,
                    "from_state": "NONE", "to_state": "IN_STOCK", "from_location_id": location_id,
                    "to_location_id": location_id, "quantity": str(add), "occurred_at": now,
                    "reference_id": f"FQA-MATRIX-STOCK-{loc}-{args.journal.stem[-16:]}"}})
        if not changes or not args.apply:
            return
        body = {"idempotency_key": qa.digest([args.journal.stem, changes])[:40], "changes": changes}
        qa.validate_production_mutation("inventory/changes/batch-create", body, "POST", allow_fixture_inventory=True)
        qa.save_journal(args.journal, {"before": before, "plan": body, "verified": False})
        result = square.call("inventory/changes/batch-create", body)
        counts = {c["location_id"]: c["quantity"] for c in result.get("counts", [])
                  if c.get("catalog_object_id") == vid and c.get("state") == "IN_STOCK"}
        expected = {c["adjustment"]["to_location_id"] for c in changes}
        verified = counts.keys() == expected and all(Decimal(q) >= 36 for q in counts.values())
        qa.save_journal(args.journal, {"before": before, "plan": body, "counts": counts, "verified": verified})
        if not verified:
            raise ValueError("Square did not confirm the expected synthetic stock levels; no retry was sent")
        print(f"Square acknowledged {len(changes)} synthetic fixture stock adjustments")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, RuntimeError, OSError, InvalidOperation) as error:
        print(f"Stopped: {error}", file=sys.stderr)
        sys.exit(1)
