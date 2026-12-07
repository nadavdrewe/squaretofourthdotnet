"""Capture production Square pricing-rule and quote evidence without writing orders."""

import argparse
import datetime as dt
from dataclasses import replace
import json
import os
from pathlib import Path
import sys

import seed_sales as qa


TARGETS = {"QA Buy Everything, Get Plain", "QA Tasters 12%", "QA Morning Bakes 20%",
           "QA Shoreditch Bakes £1.25 Off", "QA Exactly 2 Cold Drinks", "QA 3+ Bakes", "QA Spend £20, Save 10%"}


def evidence(square):
    locations, variants, modifiers, customer, _, discounts, merchant = qa.load_catalog(square, "qa")
    if merchant != qa.PRODUCTION_QA_MERCHANT:
        raise ValueError("Wrong production test seller")
    rules = list(square.pages("catalog/list?types=PRICING_RULE,PRODUCT_SET,TIME_PERIOD", "objects"))
    selected_discounts = {row["id"]: name for name, rows in discounts.items() if name in TARGETS for row in rows}
    attached = {name: [] for name in TARGETS}
    dependencies = {o["id"]: o for o in rules if o.get("type") in {"PRODUCT_SET", "TIME_PERIOD"}}
    for row in rules:
        p = row.get("pricing_rule_data", {})
        name = selected_discounts.get(p.get("discount_id"))
        if row.get("type") != "PRICING_RULE" or not name:
            continue
        linked = [p.get("match_products_id"), p.get("apply_products_id"), p.get("exclude_products_id"), *p.get("time_period_ids", [])]
        attached[name].append({"id": row["id"], "version": row.get("version"), "rule": p,
                               "supporting_objects": [dependencies[i] for i in linked if i in dependencies]})
    fixtures = {case.name: case for _, case in qa.all_cases("qa")}
    checks = ("bogo-positive", "bogo-negative", "group-positive", "group-negative", "exact-two", "exact-three-ineligible",
              "minimum-three", "minimum-two-ineligible", "spend-under", "spend-eligible", "spend-capped", "morning-schedule", "shoreditch-dated")
    results = []
    for loc, site in locations.items():
        for label in (*checks, "multiple-automatic-attempt"):
            if label == "multiple-automatic-attempt":
                case = qa.Case(label, "coverage", (qa.EVERY, qa.PLAIN, qa.item("BGL-CC-SCAL-SIDE")),
                               customer=True, auto_discounts=True)
            else:
                case = replace(fixtures[label], discount=(), auto_discounts=True)
            request = qa.compile_order(case, site, variants, modifiers, customer, "FQA-rule-quote")
            response = square.call("orders/calculate", {"order": request})["order"]
            rows = [{k: d.get(k) for k in ("uid", "catalog_object_id", "pricing_rule_id", "name", "scope", "applied_money")}
                    for d in response.get("discounts", [])]
            results.append({"site": loc, "case": label, "automatic_attempted": True, "injected_manual_discount": False,
                            "customer_linked": case.customer, "discounts": rows,
                            "positive_count": sum(qa.gbp(d, "applied_money", True) > 0 for d in rows if d.get("applied_money") is not None)})
    return {"utc": dt.datetime.now(dt.timezone.utc).isoformat(), "rules": attached, "quotes": results}


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, required=True)
    args = parser.parse_args()
    if args.output.exists():
        raise ValueError("Output must not replace previous QA evidence")
    token = os.environ.get("SQUARE_ACCESS_TOKEN")
    if not token:
        raise ValueError("Missing temporary production QA credential")
    result = evidence(qa.Square("qa", token))
    with args.output.open("x", encoding="utf8") as handle:
        json.dump(result, handle, ensure_ascii=False, indent=2)
    print(f"{len(result['quotes'])} production quotes; matching Catalog PricingRules per discount:")
    for name, rows in sorted(result["rules"].items()):
        print(f"{name}: {len(rows)}")
    for result in result["quotes"]:
        if result["case"] in {"multiple-automatic-attempt", "morning-schedule", "shoreditch-dated"}:
            print(f"{result['site']} {result['case']}: {result['positive_count']} applied")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, RuntimeError, OSError) as error:
        print(f"Stopped: {error}", file=sys.stderr)
        sys.exit(1)
