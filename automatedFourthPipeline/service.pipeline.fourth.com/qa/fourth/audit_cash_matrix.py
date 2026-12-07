"""Count completed cash matrix cells by applied pricing and settled refund outcomes."""

import argparse
from collections import Counter
from pathlib import Path
import sys

import seed_sales as qa


CORE = {"none", "manual", "automatic", "two-manual"}


def cell(case_key, row):
    if not row.get("done") or row.get("final_order_state") != "COMPLETED":
        return None
    tenders = row.get("payments", [])
    if len(tenders) not in {1, 2} or any(p.get("status") != "COMPLETED" or p.get("source") != "CASH" for p in tenders):
        return None
    paid = sum(p["pence"] for p in tenders)
    if paid <= 0:
        return None
    snapshot = row.get("final_order") or row["preview"]
    applied = [d for d in snapshot.get("discounts", []) if qa.gbp(d, "applied_money", True) > 0]
    n_auto = sum(bool(d.get("pricing_rule_id")) for d in applied)
    n_manual = len(applied) - n_auto
    if n_auto and n_manual:
        price = "mixed-stack"
    elif n_auto > 1:
        price = "multiple-automatic"
    elif n_auto:
        price = "automatic"
    elif n_manual > 1:
        price = "two-manual"
    elif n_manual:
        price = "manual"
    else:
        price = "none"
    refunds = [r for r in row.get("refunds", []) if r.get("status") == "COMPLETED"]
    total = sum(r["pence"] for r in refunds)
    outcome = ("none" if not total else "full" if total == paid else
               "successive" if len(refunds) > 1 else "partial")
    return case_key.split(":", 1)[0], "single" if len(tenders) == 1 else "split", price, outcome


def cover(records):
    cells = Counter()
    qa.assert_unique_ids({f"run-{n}/{name}": row for n, data in enumerate(records)
                          for name, row in data.items() if name != "_run"})
    for records_for_run in records:
        qa.validate_report_records(records_for_run)
        cells.update(k for name, row in records_for_run.items() if name != "_run" and (k := cell(name, row)))
    return cells


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("journals", type=Path, nargs="+")
    parser.add_argument("--require-complete", action="store_true")
    args = parser.parse_args()
    results = cover([qa.load_journal(p) for p in args.journals])
    missing = 0
    for site in qa.LOCATIONS:
        needed = {(site, shape, p, outcome) for shape in ("single", "split") for p in CORE
                  for outcome in ("none", "partial", "full", "successive")}
        extra = sorted(k for k in results if k[0] == site and k[2] not in CORE)
        missing += len(needed - results.keys())
        print(f"{site}: {len(needed & results.keys())}/32 core cells; {len(extra)} separate stack cells")
        for _, shape, price, outcome in sorted(needed - results.keys()):
            print(f"  Missing: {shape} {price} {outcome}")
        for _, shape, price, outcome in extra:
            print(f"  Extra: {shape} {price} {outcome}")
    if missing and args.require_complete:
        raise ValueError(f"{missing} required core cells have no verified completed evidence")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, RuntimeError, OSError) as error:
        print(f"Stopped: {error}", file=sys.stderr)
        sys.exit(1)
