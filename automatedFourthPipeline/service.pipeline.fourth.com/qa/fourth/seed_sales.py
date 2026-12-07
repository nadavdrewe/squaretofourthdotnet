#!/usr/bin/env python3
"""Build and reconcile a day of synthetic Square sales for Fourth."""

import argparse
import datetime as dt
import email.utils
import hashlib
import json
import os
from pathlib import Path
import re
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from contextlib import contextmanager
from dataclasses import dataclass, replace
from zoneinfo import ZoneInfo, ZoneInfoNotFoundError


CURRENCY = "GBP"
API_VERSION = "2026-09-16"
LOCATIONS = {
    "PL": ("Pipeline.London", "LCHAV2HR43WPG"),
    "SH": ("Bagel QA - Shoreditch", "LDGBZJHYEGD1J"),
}
HOSTS = {
    "qa": "https://connect.squareup.com",
    "sandbox": "https://connect.squareupsandbox.com",
}
PRODUCTION_QA_MERCHANT = "MLQEAGBFY878C"
PRODUCTION_QA_SEEDER_APP = "sq0idp-FAqAf5Z8m7abeEur32Vz2Q"
PRODUCTION_QA_SCOPES = {"MERCHANT_PROFILE_READ", "ITEMS_READ", "CUSTOMERS_READ", "EMPLOYEES_READ",
                        "ORDERS_READ", "ORDERS_WRITE", "PAYMENTS_READ", "PAYMENTS_WRITE"}
PRODUCTION_QA_MAX_CASE_PENCE = 3000
PRODUCTION_QA_MAX_BATCH_PENCE = 30000
QA_MATRIX_STOCK = {"O5O6D4CYQBG54NGUOKZOGCCV": "BGL-MUG-EA"}


@dataclass(frozen=True)
class Case:
    name: str
    period: str
    lines: tuple
    discount: tuple = ()
    auto_discounts: bool = False
    customer: bool = False
    tip: int = 0
    service: bool = False
    cash_change: int = 0
    refunds: tuple = ()
    mode: str = "cash"
    expected_discount: str = ""
    pickup: bool = False
    automatic_discount_pence: int = 0
    automatic_discount_scope: str = "LINE_ITEM"
    automatic_discount_lines: tuple = ()


def item(sku, quantity="1", *modifiers):
    return (sku, quantity, modifiers)


PLAIN = item("BGL-PLAIN-EA")
EVERY = item("BGL-EVERY-EA")
MUG = item("BGL-MUG-EA")
TOTE = item("BGL-TOTE-EA")
COOKIE = item("BGL-COOKIE-EA")
BOX = item("BGL-BOX-DELI-8")
DRINK = item("BGL-WATER-500")
JUICE = item("BGL-OJ-250")
LATTE = item("BGL-LATTE-REG", "1", ("Oat Milk", 1), ("Extra Espresso Shot", 1))
HARISSA = item("BGL-QA-HARISSA-EA", "1", ("Chilli Crunch", 2), ("Pack Separately", 1))
CASES = (
    Case("smoke", "breakfast", (PLAIN,)),
    Case("cash-change", "breakfast", (item("BGL-SES-EA", "2"), LATTE), cash_change=500),
    Case("required-choice", "breakfast", (item("BGL-BEC-EA", "1", ("Plain", 1),
         ("Toasted", 1), ("Extra Egg", 1), ("Add Bacon", 1)),)),
    Case("variant-sizes", "breakfast", (item("BGL-AMER-REG"), item("BGL-AMER-LRG"))),
    Case("location-pricing", "breakfast", (HARISSA,)),
    Case("bogo-positive", "breakfast", (EVERY, PLAIN), auto_discounts=True,
         expected_discount="QA Buy Everything, Get Plain", automatic_discount_pence=150,
         automatic_discount_lines=(1,)),
    Case("bogo-negative", "breakfast", (EVERY,), auto_discounts=True, expected_discount="!"),
    Case("coffee-category", "breakfast", (LATTE, COOKIE), ("QA Coffee 15%", "percent", "15", 0)),
    Case("fixed-basket", "lunch", (EVERY, MUG), ("QA £2 Off", "amount", 200)),
    Case("percent-basket", "lunch", (PLAIN, item("BGL-LOX-EA", "1", ("Sesame", 1))),
         ("QA Staff 10%", "percent", "10")),
    Case("variable-amount", "lunch", (LATTE, COOKIE), ("QA Variable Amount", "amount", 135)),
    Case("variable-percent", "lunch", (LATTE, COOKIE), ("QA Variable Percent", "percent", "7.5")),
    Case("stacked-discounts", "lunch", (LATTE, MUG),
         (("QA Coffee 15%", "percent", "15", 0), ("QA £2 Off", "amount", 200))),
    Case("exact-two", "lunch", (DRINK, JUICE), ("QA Exactly 2 Cold Drinks", "percent", "5", 0, 1)),
    Case("exact-three-ineligible", "lunch", (DRINK, JUICE, item("BGL-RHUB-330"))),
    Case("minimum-three", "lunch", (item("BGL-COOKIE-EA", "3"),),
         ("QA 3+ Bakes", "percent", "8", 0)),
    Case("minimum-two-ineligible", "lunch", (item("BGL-COOKIE-EA", "2"),)),
    Case("spend-under", "lunch", (item("BGL-BOX-BKF-4"),)),
    Case("spend-eligible", "lunch", (item("BGL-BOX-DELI-4"),),
         ("QA Spend £20, Save 10%", "percent", "10", 0)),
    Case("spend-capped", "lunch", (BOX,), ("QA Spend £20, Save 10%", "amount", 400, 0)),
    Case("group-positive", "lunch", (item("BGL-CC-SCAL-SIDE"),), auto_discounts=True,
         customer=True, expected_discount="QA Tasters 12%", automatic_discount_pence=17,
         automatic_discount_scope="ORDER", automatic_discount_lines=(0,)),
    Case("group-negative", "lunch", (item("BGL-CC-SCAL-SIDE"),), auto_discounts=True,
         expected_discount="!"),
    Case("inclusive-vat", "lunch", (MUG, TOTE, PLAIN)),
    Case("fractional-quantity", "lunch", (item("BGL-QA-SCHMEAR-KG", "0.250"),)),
    Case("service-charge", "lunch", (MUG, PLAIN), service=True),
    Case("cash-tip", "lunch", (LATTE,), tip=100),
    Case("pickup-open", "lunch", (PLAIN, DRINK), pickup=True),
    Case("non-discountable-control", "afternoon", (item("BGL-QA-SETUP-EA"), PLAIN),
         ("QA Staff 10%", "percent", "10", 1)),
    Case("custom-open-price", "afternoon", (item("@custom"),)),
    Case("full-comp", "afternoon", (COOKIE,), ("QA Full Comp 100%", "percent", "100")),
    Case("split-cash", "afternoon", (MUG, TOTE), mode="split"),
    Case("full-refund", "afternoon", (MUG,), refunds=("full",)),
    Case("partial-refund", "afternoon", (LATTE, COOKIE), refunds=(125,)),
    Case("successive-refunds", "afternoon", (TOTE, COOKIE), refunds=(125, 200)),
    Case("discounted-refund", "afternoon", (MUG, COOKIE), ("QA £2 Off", "amount", 200),
         refunds=("full",)),
    Case("split-partial-refund", "afternoon", (MUG, TOTE), mode="split", refunds=(150,)),
    Case("split-tip-change-refund", "afternoon", (LATTE, COOKIE), mode="split", tip=100, cash_change=500,
         refunds=((2, 50),)),
    Case("mixed-stack-no-refund", "coverage", (EVERY, PLAIN, MUG), discount=("QA Matrix Manual", "amount", 100, 2),
         auto_discounts=True, expected_discount="QA Buy Everything, Get Plain", automatic_discount_pence=150,
         automatic_discount_lines=(1,)),
    Case("unpaid-open", "close", (PLAIN,), mode="open"),
    Case("unpaid-cancel", "close", (PLAIN, DRINK), mode="cancel"),
)
SANDBOX = (
    Case("sandbox-card-approved", "afternoon", (MUG,), mode="card"),
    Case("sandbox-card-refund", "afternoon", (TOTE,), mode="card", refunds=(125, "remainder")),
    Case("sandbox-card-declined", "afternoon", (PLAIN,), mode="declined"),
    Case("sandbox-card-cancelled", "afternoon", (PLAIN,), mode="card-cancel"),
    Case("sandbox-cash-card-split", "afternoon", (MUG, TOTE), mode="mixed"),
    Case("sandbox-external", "afternoon", (LATTE,), mode="external", refunds=(100,)),
)

VOLUME_BASKETS = (
    Case("office-breakfast", "volume", (
        item("BGL-BOX-BKF-4", "2"), item("BGL-CAP-LRG", "4"), item("BGL-BABKA-EA", "6"),
    )),
    Case("office-lunch", "volume", (
        BOX, item("BGL-WATER-500", "6"), item("BGL-COOKIE-EA", "6"),
    )),
    Case("weekend-preorder", "volume", (
        item("BGL-BOX-BKF-8"), item("BGL-PLAIN-12PK", "2"), item("BGL-CC-SCAL-TUB", "3"),
    )),
    Case("team-breakfast", "volume", (
        item("BGL-BEC-EA", "8", ("Plain", 1)), item("BGL-LATTE-REG", "8"),
    ), ("QA Staff 10%", "percent", "10")),
    Case("corporate-catering", "volume", (
        item("BGL-BOX-DELI-8", "2"), item("BGL-OJ-500", "2"),
    ), ("QA Spend £20, Save 10%", "amount", 400, 0)),
    Case("drinks-and-bakes", "volume", (
        item("BGL-LATTE-REG", "8", ("Oat Milk", 1), ("Extra Espresso Shot", 1)),
        item("BGL-COOKIE-EA", "6"), item("BGL-TEA-EA", "6"),
    )),
    Case("group-deli", "volume", (
        item("BGL-PAST-EA", "4"), item("BGL-BEEF-EA", "4"), item("BGL-RHUB-330", "6"),
    ), ("QA Variable Amount", "amount", 350)),
    Case("tasting-party", "volume", (
        item("BGL-QA-TASTE-TKT", "6"), item("BGL-CC-SCAL-TUB", "2"),
        item("BGL-QA-RECIPE-DIG", "2"),
    )),
)


def volume_cases(baskets_per_location):
    refunds = {4: (525,), 14: ("full",), 20: (450, 725)}
    for location in LOCATIONS:
        for index in range(1, baskets_per_location + 1):
            base = VOLUME_BASKETS[(index - 1) % len(VOLUME_BASKETS)]
            yield location, replace(base, name=f"volume-{index:02}-{base.name}",
                                    refunds=refunds.get(index, ()))


def cash_matrix_cases(*, manual_stack_only=False):
    existing = {
        ("cash", "none"): {"none", "partial", "full", "successive"},
        ("cash", "manual"): {"none", "partial", "full", "successive"},
        ("cash", "auto"): {"none"}, ("cash", "stacked"): {"none"},
        ("split", "none"): {"none", "partial"},
    }
    for mode in ("cash", "split"):
        for pricing in ("none", "manual", "auto", "stacked"):
            for outcome in ("none", "partial", "full", "successive"):
                if outcome in existing.get((mode, pricing), set()):
                    continue
                if manual_stack_only and pricing != "stacked":
                    continue
                if manual_stack_only:
                    refunds = {"none": (), "partial": ((2 if mode == "split" else 1, 25),),
                               "full": ("full",), "successive": ((1, 25), (2 if mode == "split" else 1, 50))}
                    yield Case(f"matrix-{mode}-stacked-manual-{outcome}", "matrix", (EVERY, PLAIN, MUG),
                               discount=(("QA Matrix Manual Line", "amount", 100, 2),
                                         ("QA Matrix Manual Basket", "amount", 50)), mode=mode, refunds=refunds[outcome])
                    continue
                auto = pricing in {"auto", "stacked"}
                refunds = {"none": (), "partial": ((2 if mode == "split" else 1, 25),),
                           "full": ("full",), "successive": ((1, 25), (2 if mode == "split" else 1, 50))}
                yield Case(f"matrix-{mode}-{pricing}-{outcome}", "matrix", (EVERY, PLAIN, MUG),
                           discount=("QA Matrix Manual", "amount", 100, 2) if pricing in {"manual", "stacked"} else (),
                           mode=mode, refunds=refunds[outcome], auto_discounts=auto,
                           expected_discount="QA Buy Everything, Get Plain" if auto else "",
                           automatic_discount_pence=150 if auto else 0, automatic_discount_lines=(1,) if auto else ())


def all_cases(environment, include_matrix=False, manual_stack_only=False):
    for location in LOCATIONS:
        for case in CASES + (SANDBOX if environment == "sandbox" else ()):
            yield location, case
        if include_matrix:
            yield from ((location, case) for case in cash_matrix_cases(manual_stack_only=manual_stack_only))
    yield "SH", Case("shoreditch-exclusive", "afternoon", (item("BGL-QA-SH-BATCH-EA"),))
    yield "SH", Case("shoreditch-dated", "afternoon", (COOKIE,), auto_discounts=True,
                     expected_discount="QA Shoreditch Bakes £1.25 Off", automatic_discount_pence=125,
                     automatic_discount_lines=(0,))
    yield "PL", Case("morning-schedule", "breakfast", (COOKIE,), auto_discounts=True,
                     expected_discount="QA Morning Bakes 20%", automatic_discount_pence=50,
                     automatic_discount_lines=(0,))


def money(pence):
    return {"amount": pence, "currency": CURRENCY}


def amount(obj, field="total_money"):
    value = obj[field]
    if value["currency"] != CURRENCY:
        raise ValueError(f"Unexpected currency in {field}")
    return value["amount"]


def key(run, location, name, step):
    return hashlib.sha256(f"{run}:{location}:{name}:{step}".encode()).hexdigest()[:40]


class Square:
    def __init__(self, environment, token, *, allow_mutations=False, allow_fixture_inventory=False):
        self.host = HOSTS[environment]
        self.environment = environment
        self.allow_mutations = environment == "sandbox" and allow_mutations
        self.allow_fixture_inventory = allow_fixture_inventory
        self.opener = urllib.request.build_opener(NoRedirect())
        self.headers = {
            "Authorization": f"Bearer {token}",
            "Square-Version": API_VERSION,
            "Content-Type": "application/json",
        }

    def call(self, route, body=None, method=None):
        path = route.split("?", 1)[0]
        verb = method or ("GET" if body is None else "POST")
        readonly = verb == "GET" or (verb == "POST" and path in {
            "customers/search", "team-members/search", "orders/calculate", "orders/search", "orders/batch-retrieve",
            "catalog/batch-retrieve", "/oauth2/token/status",
        })
        if not readonly and not self.allow_mutations:
            raise ValueError("Mutating Square requests are disabled for this run")
        if not readonly and self.environment == "qa":
            validate_production_mutation(path, body, verb, allow_fixture_inventory=self.allow_fixture_inventory)
        attempts = 3 if readonly else 1
        retry_budget = 20
        request = urllib.request.Request(
            self.host + (route if route == "/oauth2/token/status" else "/v2/" + route), headers=self.headers, method=verb,
            data=None if body is None else json.dumps(body).encode(),
        )
        for attempt in range(attempts):
            try:
                with self.opener.open(request, timeout=25) as response:
                    result = json.load(response)
                    if not isinstance(result, dict):
                        raise ValueError("Invalid Square response shape")
                    return result
            except urllib.error.HTTPError as error:
                if error.code in (429, 500, 502, 503, 504) and attempt < attempts - 1:
                    retry = retry_delay(error.headers.get("Retry-After") if error.headers else None, 1 + attempt)
                    if retry > retry_budget:
                        error.close()
                        raise SquareError(f"{verb} {path}", error.code, [f"RETRY_AFTER_{retry}_SECONDS_EXCEEDS_BUDGET"]) from None
                    retry_budget -= retry
                    error.close()
                    time.sleep(retry)
                    continue
                try:
                    result = json.load(error)
                    codes = [e["code"] for e in result.get("errors", [])
                             if re.fullmatch(r"[A-Z][A-Z0-9_]{0,63}", e["code"])]
                except (ValueError, AttributeError, TypeError, KeyError):
                    codes = []
                finally:
                    error.close()
                raise SquareError(f"{verb} {path}", error.code, codes) from None
            except (urllib.error.URLError, TimeoutError, ValueError):
                if attempt == attempts - 1 or 1 + attempt > retry_budget:
                    raise RuntimeError(f"{verb} {path}: unreadable or ambiguous response") from None
                retry_budget -= 1 + attempt
                time.sleep(1 + attempt)

    def enable_production_test_writes(self, merchant, application):
        if self.environment != "qa" or merchant != PRODUCTION_QA_MERCHANT or application != PRODUCTION_QA_SEEDER_APP:
            raise ValueError("Production writes are restricted to the designated QA merchant and seeder app")
        status = self.call("/oauth2/token/status", {})
        if status.get("merchant_id") != merchant or status.get("client_id") != application or not application:
            raise ValueError("Square credential is not bound to the selected QA seller and seeder app")
        missing = PRODUCTION_QA_SCOPES - set(status.get("scopes") or [])
        if missing:
            raise ValueError("Square QA credential is missing: " + ", ".join(sorted(missing)))
        self.allow_mutations = True

    def pages(self, route, field, filters=None):
        cursor = None
        seen = set()
        while True:
            if filters is None:
                path = route + ("&" if "?" in route else "?") + urllib.parse.urlencode(
                    {"cursor": cursor}) if cursor else route
                result = self.call(path)
            else:
                result = self.call(route, {**filters, **({"cursor": cursor} if cursor else {})})
            cursor = result.get("cursor")
            if cursor and (not isinstance(cursor, str) or cursor in seen):
                raise ValueError(f"{route.split('?')[0]}: invalid or repeated pagination cursor")
            yield from result.get(field, [])
            if not cursor:
                return
            seen.add(cursor)


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def retry_delay(header, fallback):
    if header and header.isascii() and header.isdecimal():
        return int(header) if len(header) < 10 else 1_000_000_000
    if header:
        try:
            parsed = email.utils.parsedate_to_datetime(header)
            if parsed.tzinfo is not None:
                return max(0, int((parsed - dt.datetime.now(dt.timezone.utc)).total_seconds()) + 1)
        except (ValueError, OverflowError, TypeError):
            pass
    return fallback


class SquareError(RuntimeError):
    def __init__(self, route, status, codes):
        super().__init__(f"{route}: HTTP {status} {', '.join(codes)}")
        self.codes = codes
        self.status = status


def validate_production_mutation(path, body, verb, *, allow_fixture_inventory=False):
    sites = {site_id for _, site_id in LOCATIONS.values()}
    if verb == "POST" and path == "orders":
        order = body.get("order", {})
        if order.get("location_id") in sites and order.get("reference_id", "").startswith("FQA-"):
            return
    if verb == "POST" and path == "payments":
        if (body.get("source_id") == "CASH" and body.get("location_id") in sites and body.get("order_id")
                and body.get("autocomplete") is False and body.get("reference_id", "").startswith("FQA-")
                and not body.get("app_fee_money") and body.get("cash_details")):
            paid = gbp(body, "amount_money")
            tip = gbp(body, "tip_money", True)
            received = gbp(body["cash_details"], "buyer_supplied_money")
            if paid >= 0 and tip >= 0 and paid + tip <= PRODUCTION_QA_MAX_CASE_PENCE and paid + tip <= received <= 2 * PRODUCTION_QA_MAX_CASE_PENCE:
                return
    if verb == "POST" and path == "refunds":
        if (body.get("payment_id") and body.get("payment_version_token") and not body.get("unlinked")
                and not body.get("destination_id") and not body.get("location_id")
                and body.get("reason", "").startswith("Fourth QA FQA-")
                and 0 < gbp(body, "amount_money") <= PRODUCTION_QA_MAX_CASE_PENCE):
            return
    if verb == "POST" and re.fullmatch(r"orders/[\w-]+/pay", path):
        if body.get("payment_ids") and type(body.get("order_version")) is int:
            return
    if verb == "PUT" and re.fullmatch(r"orders/[\w-]+", path):
        order = body.get("order", {})
        if order.get("state") == "CANCELED" and order.get("location_id") in sites and type(order.get("version")) is int:
            return
    if allow_fixture_inventory and verb == "POST" and path == "inventory/changes/batch-create":
        changes = body.get("changes", [])
        adjustments = [row.get("adjustment", {}) for row in changes]
        if (0 < len(changes) <= len(sites) and all(row.get("type") == "ADJUSTMENT" for row in changes)
                and len({a.get("to_location_id") for a in adjustments}) == len(changes)
                and all(a.get("catalog_object_id") in QA_MATRIX_STOCK and a.get("to_location_id") in sites
                        and a.get("from_location_id") == a.get("to_location_id")
                        and a.get("from_state") == "NONE" and a.get("to_state") == "IN_STOCK"
                        and a.get("reference_id", "").startswith("FQA-MATRIX-STOCK-")
                        and a.get("quantity", "").isdecimal() and 1 <= int(a["quantity"]) <= 40
                        and not a.get("total_price_money") and not a.get("unit_cost_money") for a in adjustments)):
            return
    raise ValueError("Request is outside the production cash-only QA allowlist")


def available(obj, location):
    if obj.get("is_deleted"):
        return False
    if location in obj.get("absent_at_location_ids", []):
        return False
    if obj.get("present_at_all_locations", True):
        return True
    return location in obj.get("present_at_location_ids", [])


def site_override(data, location):
    overrides = [o for o in data.get("location_overrides", []) if o.get("location_id") == location]
    if len(overrides) > 1:
        raise ValueError("Duplicate catalog location override")
    return overrides[0] if overrides else {}


def in_stock(data, location):
    override = site_override(data, location)
    sold_out = override if "sold_out" in override else data
    if not sold_out.get("sold_out", False):
        return True
    expiry = sold_out.get("sold_out_valid_until")
    return bool(expiry and parse_timestamp(expiry) <= dt.datetime.now(dt.timezone.utc))


def parse_timestamp(value):
    timestamp = dt.datetime.fromisoformat(value.replace("Z", "+00:00"))
    if timestamp.tzinfo is None:
        raise ValueError("Expected a timezone-aware Square timestamp")
    return timestamp


def eligible_variation(parent, variant, location):
    data = variant["item_variation_data"]
    if (not available(parent, location) or not available(variant, location)
            or data.get("sellable") is False or not in_stock(data, location)):
        return False
    override = site_override(data, location)
    price = override.get("price_money", data.get("price_money"))
    return (override.get("pricing_type", data.get("pricing_type")) == "FIXED_PRICING"
            and isinstance(price, dict) and price.get("currency") == CURRENCY
            and type(price.get("amount")) is int and price["amount"] >= 0)


def load_locations(square, environment, selected_codes=None):
    locations = {}
    active_locations = square.call("locations").get("locations", [])
    merchants = set()
    for code, (name, production_id) in LOCATIONS.items():
        if selected_codes is not None and code not in selected_codes:
            continue
        matches = [loc for loc in active_locations
                   if loc.get("name") == name and loc.get("status") == "ACTIVE"]
        if len(matches) != 1:
            raise ValueError(f"Expected one active location named {name}")
        loc = matches[0]
        if loc.get("currency") != CURRENCY or (environment == "qa" and loc["id"] != production_id):
            raise ValueError(f"Unexpected account, currency or ID for {name}")
        locations[code] = loc["id"]
        merchants.add(loc.get("merchant_id"))
    if len(merchants) != 1 or not next(iter(merchants)):
        raise ValueError("QA stores must have one confirmed Square seller")
    return locations, next(iter(merchants))


def load_catalog(square, environment, *, needs_customer=True):
    locations, merchant = load_locations(square, environment)

    variants = {}
    modifiers = {}
    discounts = {}
    for obj in square.pages("catalog/list?types=ITEM,MODIFIER_LIST,DISCOUNT", "objects"):
        if obj["type"] == "ITEM":
            data = obj["item_data"]
            if data.get("is_archived"):
                continue
            for variation in data.get("variations", []):
                sku = variation["item_variation_data"].get("sku", "")
                if sku.startswith("BGL-") and not variation.get("is_deleted"):
                    if sku in variants:
                        raise ValueError(f"Duplicate catalog SKU {sku}")
                    variants[sku] = (obj, variation)
        elif obj["type"] == "MODIFIER_LIST":
            for modifier in obj["modifier_list_data"].get("modifiers", []):
                identity = (obj["id"], modifier["modifier_data"]["name"])
                if identity in modifiers:
                    raise ValueError("Duplicate modifier label within a list")
                modifiers[identity] = modifier
        elif obj["type"] == "DISCOUNT" and not obj.get("is_deleted"):
            discounts.setdefault(obj["discount_data"]["name"], []).append(obj)
    if len(variants) < 64:
        raise ValueError(f"Expected at least 64 seeded Bagel QA SKUs, found {len(variants)}")

    customer_id = load_qa_customer(square) if needs_customer else None
    staff = {}
    for member in square.pages("team-members/search", "team_members", {}):
        ref = member.get("reference_id", "")
        if not ref.startswith("BGL-QA-") or member.get("status") != "ACTIVE":
            continue
        if ref in staff:
            raise ValueError("Duplicate active QA staff reference")
        assignment = member.get("assigned_locations", {})
        staff[ref] = (member["id"], set(locations.values()) if assignment.get("assignment_type") ==
                      "ALL_CURRENT_AND_FUTURE_LOCATIONS" else set(assignment.get("location_ids", [])))
    return locations, variants, modifiers, customer_id, staff, discounts, merchant


def load_qa_customer(square):
    customers = list(square.pages("customers/search", "customers", {"query": {"filter": {
        "reference_id": {"exact": "BGL-QA-CUST-001"}
    }}}))
    if len(customers) != 1 or customers[0].get("reference_id") != "BGL-QA-CUST-001" or not customers[0].get("id"):
        raise ValueError("Could not identify a unique synthetic QA customer across all search pages")
    return customers[0]["id"]


def compile_order(case, location, variants, modifiers, customer, reference):
    lines = []
    for sku, quantity, choices in case.lines:
        if sku == "@custom":
            lines.append({"name": "QA custom counter item", "quantity": quantity,
                          "base_price_money": money(275)})
            continue
        parent, variant = variants[sku]
        if not eligible_variation(parent, variant, location):
            raise ValueError(f"{sku} is not eligible with a fixed GBP price at the requested location")
        line = {"catalog_object_id": variant["id"], "quantity": quantity}
        if choices:
            assigned = {x["modifier_list_id"] for x in parent["item_data"].get("modifier_list_info", [])
                        if x.get("enabled", True)}
            line["modifiers"] = []
            for name, count in choices:
                matches = [m for (group, label), m in modifiers.items() if group in assigned and label == name]
                if len(matches) != 1:
                    raise ValueError(f"{sku}: could not resolve assigned modifier {name}")
                if not available(matches[0], location) or not in_stock(matches[0]["modifier_data"], location):
                    raise ValueError(f"{sku}: assigned modifier is unavailable at the requested location")
                line["modifiers"].append({"catalog_object_id": matches[0]["id"], "quantity": str(count)})
        lines.append(line)

    order = {
        "location_id": location,
        "reference_id": reference,
        "line_items": lines,
        "pricing_options": {"auto_apply_taxes": True, "auto_apply_discounts": case.auto_discounts},
    }
    if case.discount:
        rules = case.discount if isinstance(case.discount[0], tuple) else (case.discount,)
        order["discounts"] = []
        for i, (name, kind, value, *positions) in enumerate(rules, 1):
            uid = f"d{i}"
            rule = {"uid": uid, "name": name, "scope": "LINE_ITEM" if positions else "ORDER"}
            rule.update({"percentage": value} if kind == "percent" else {"amount_money": money(value)})
            for position in positions:
                lines[position].setdefault("applied_discounts", []).append({"discount_uid": uid})
            order["discounts"].append(rule)
    if case.customer:
        order["customer_id"] = customer
    if case.service:
        order["service_charges"] = [{
            "name": "QA Service Charge 10%", "percentage": "10",
            "calculation_phase": "SUBTOTAL_PHASE", "scope": "ORDER", "taxable": False,
        }]
    if case.pickup:
        order["fulfillments"] = [{
            "type": "PICKUP", "state": "PROPOSED",
            "pickup_details": {"schedule_type": "ASAP", "recipient": {"display_name": "QA Pickup"}},
        }]
    return order


def calculate(square, case, order, discounts):
    calculated = square.call("orders/calculate", {"order": order})["order"]
    discount = gbp(calculated, "total_discount_money", True)
    if case.expected_discount == "!" and discount:
        raise ValueError(f"{case.name}: an unexpected automatic discount applied")
    if case.expected_discount not in ("", "!"):
        ids = [d["id"] for d in discounts.get(case.expected_discount, []) if available(d, order["location_id"])]
        rules = [d for d in calculated.get("discounts", []) if d.get("catalog_object_id")]
        if (len(ids) != 1 or len(rules) != 1 or rules[0]["catalog_object_id"] != ids[0]
                or rules[0].get("scope") != case.automatic_discount_scope
                or gbp(rules[0], "applied_money") != case.automatic_discount_pence):
            raise ValueError(f"{case.name}: expected automatic discount ID, scope or amount did not match")
        applied = [(i, gbp(a, "applied_money")) for i, line in enumerate(calculated["line_items"])
                   for a in line.get("applied_discounts", [])
                   if a.get("discount_uid") == rules[0]["uid"] and gbp(a, "applied_money") > 0]
        if (tuple(i for i, _ in applied) != case.automatic_discount_lines
                or sum(p for _, p in applied) != case.automatic_discount_pence):
            raise ValueError(f"{case.name}: automatic discount landed on the wrong lines")
    for expected in order.get("discounts", []):
        actual = [d for d in calculated.get("discounts", []) if d.get("uid") == expected["uid"]]
        if len(actual) != 1 or any(actual[0].get(k) != expected[k] for k in ("name", "scope")) or gbp(actual[0], "applied_money") <= 0:
            raise ValueError(f"{case.name}: requested manual import discount did not apply")
        if expected["scope"] == "LINE_ITEM":
            def lines_with_discount(lines, require_amount):
                return [i for i, line in enumerate(lines) if any(d.get("discount_uid") == expected["uid"]
                        and (not require_amount or gbp(d, "applied_money") > 0) for d in line.get("applied_discounts", []))]
            if lines_with_discount(order["line_items"], False) != lines_with_discount(calculated["line_items"], True):
                raise ValueError(f"{case.name}: manual import discount went to different line items")
    if case.name == "full-comp" and amount(calculated) != 0:
        raise ValueError("100% comp did not produce a zero total")
    if case.name == "fractional-quantity" and amount(calculated) != 400:
        raise ValueError("0.250 kg did not price to £4.00")
    return calculated


DECLINES = {"CARD_DECLINED", "GENERIC_DECLINE"}


def gbp(obj, field, optional=False):
    if optional and field not in obj:
        return 0
    value = obj.get(field)
    if not isinstance(value, dict) or value.get("currency") != CURRENCY or type(value.get("amount")) is not int:
        raise ValueError(f"Invalid GBP field: {field}")
    return value["amount"]


def pricing_snapshot(order, *, include_catalog_versions=True):
    def components(items, fields):
        entries = {x["uid"]: tuple(x.get(f) for f in fields) for x in items}
        if len(entries) != len(items):
            raise ValueError("Duplicate Square allocation component ID")
        return entries
    discount = components(order.get("discounts", []), ("catalog_object_id", "pricing_rule_id", "name", "scope", "applied_money"))
    tax = components(order.get("taxes", []), ("catalog_object_id", "name", "scope", "applied_money"))
    service = components(order.get("service_charges", []), ("catalog_object_id", "name", "scope", "applied_money", "total_money"))
    def allocations(line, field, part, key):
        return sorted(((part[x[key]], x.get("applied_money")) for x in line.get(field, [])), key=str)
    fields = ("catalog_object_id", "name", "variation_name", "item_type", "quantity", "quantity_unit", "base_price_money", "gross_sales_money",
              "total_money", "total_tax_money", "total_discount_money", "total_service_charge_money")
    modifier_fields = ("catalog_object_id", "name", "quantity", "base_price_money", "total_price_money")
    if include_catalog_versions:
        fields += ("catalog_version",)
        modifier_fields += ("catalog_version",)
    total = order.get("total_money")
    if total is not None:
        total = money(gbp(order, "total_money") - gbp(order, "total_tip_money", True))
    return (
        [total] + [order.get(f) for f in ("total_tax_money", "total_discount_money", "total_service_charge_money")],
        sorted(discount.values(), key=str), sorted(tax.values(), key=str), sorted(service.values(), key=str),
        [([line.get(f) for f in fields],
          [[m.get(f) for f in modifier_fields] for m in line.get("modifiers", [])],
          allocations(line, "applied_discounts", discount, "discount_uid"),
          allocations(line, "applied_taxes", tax, "tax_uid"),
          allocations(line, "applied_service_charges", service, "service_charge_id"))
         for line in order.get("line_items", [])],
    )


def verify_order(order, expected_id, request, quote, actual_pricing=None):
    if (not expected_id or order.get("id") != expected_id
            or any(order.get(f) != request.get(f) for f in ("location_id", "reference_id", "customer_id"))
            or type(order.get("version")) is not int or order["version"] < 1
            or pricing_snapshot(order, include_catalog_versions=False) != pricing_snapshot(quote, include_catalog_versions=False)):
        raise ValueError("Square order identity or quoted pricing changed")
    if order.get("returns") or order.get("return_amounts"):
        raise ValueError("Unexpected item return/exchange on QA order")
    actual = digest(pricing_snapshot(order))
    if actual_pricing and actual != actual_pricing:
        raise ValueError("Square order's saved versioned pricing changed after verification")
    return actual


def normalized_payment(pay):
    return {"id": pay["id"], "source": pay["source_type"], "pence": gbp(pay, "total_money"),
            "principal_pence": gbp(pay, "amount_money"), "tip_pence": gbp(pay, "tip_money", True),
            "status": pay["status"], "refund_ids": pay.get("refund_ids", []),
            **{f: pay.get(f) for f in ("location_id", "customer_id", "team_member_id", "created_at", "updated_at",
                                       "cash_details", "external_details")}}


def legs_for(case, value):
    sources = {
        "open": (), "cancel": (), "cash": ("CASH",), "split": ("CASH", "CASH"),
        "external": ("EXTERNAL",), "mixed": ("CASH", "cnon:card-nonce-ok"),
        "card": ("cnon:card-nonce-ok",), "card-cancel": ("cnon:card-nonce-ok",),
        "declined": ("cnon:card-nonce-declined",),
    }[case.mode]
    if value < 0 or any(type(x) is not int or x < 0 for x in (case.tip, case.cash_change)):
        raise ValueError("Invalid order principal, tip or change")
    if (not sources and (case.refunds or case.tip or case.cash_change)
            or (case.cash_change and sources[0] != "CASH")
            or (len(sources) == 2 and value < 2)
            or (case.mode in {"card-cancel", "declined"} and case.refunds)):
        raise ValueError("Incompatible settlement recipe")
    portions = [value // 2, value - value // 2] if len(sources) == 2 else [value]
    return [(source, pence, case.tip if i == 0 else 0, case.cash_change if i == 0 else 0)
            for i, (source, pence) in enumerate(zip(sources, portions))]


def refund_plan(requests, capacities):
    left = list(capacities)
    actions = []
    for request in requests:
        if request == "full":
            candidates = [(i, p) for i, p in enumerate(left) if p]
            if not candidates:
                raise ValueError("Full reversal has no remaining payment balance")
        else:
            leg, p = request if isinstance(request, tuple) else (1, request)
            if type(leg) is not int or not 1 <= leg <= len(left):
                raise ValueError("Refund references an invalid payment leg")
            candidates = [(leg - 1, left[leg - 1] if p == "remainder" else p)]
        for i, pence in candidates:
            if type(pence) is not int or not 0 < pence <= left[i]:
                raise ValueError("Refund plan exceeds a confirmed leg balance or has an invalid amount")
            left[i] -= pence
            actions.append((i, pence))
    return actions


def verify_payment(pay, order, case, i, leg, staff):
    source, pence, tip, change = leg
    method = "CARD" if source.startswith("cnon:") else source
    note = f"Fourth QA {case.name} tender {i + 1}"
    if (not pay.get("id") or pay.get("order_id") != order["id"] or pay.get("note") != note
            or any(pay.get(f) != order.get(f) for f in ("location_id", "reference_id", "customer_id"))
            or pay.get("team_member_id") != staff or pay.get("source_type") != method
            or gbp(pay, "amount_money") != pence or gbp(pay, "tip_money", True) != tip
            or gbp(pay, "total_money") != pence + tip):
        raise ValueError("Unexpected Square tender ownership, amount or attribution")
    if method == "CASH":
        cash = pay.get("cash_details", {})
        if gbp(cash, "buyer_supplied_money") != pence + tip + change or gbp(cash, "change_back_money", True) != change:
            raise ValueError("Unexpected Square cash received or change")
    elif method == "EXTERNAL" and pay.get("external_details", {}).get("type") != "FOOD_VOUCHER":
        raise ValueError("Unexpected Square external tender subtype")


def settle(square, case, order, quote, request, make_key, staff, environment, entry, save, *, allow_writes=True):
    order_id = entry["order_id"]
    actual_pricing = verify_order(order, order_id, request, quote, entry.get("actual_pricing_sha256"))
    entry["actual_pricing_sha256"] = actual_pricing
    save()
    def verified_order():
        found = square.call(f"orders/{order_id}")["order"]
        verify_order(found, order_id, request, quote, actual_pricing)
        return found

    state = order.get("state")
    if state not in {"OPEN", "COMPLETED", "CANCELED"}:
        raise ValueError("Unexpected Square order state")
    legs = legs_for(case, gbp(quote, "total_money"))
    if environment != "sandbox" and case.mode not in {"open", "cancel", "cash", "split"}:
        raise ValueError("Only recorded cash is permitted on the seeded QA seller")
    if legs and not staff:
        raise ValueError("A verified staff member is required for this site")
    planned_refunds = refund_plan(case.refunds, [p + tip for _, p, tip, _ in legs])
    actions = entry.setdefault("actions", {})
    result = {"payments": [], "refunds": [], "total_pence": gbp(quote, "total_money")}

    def mutate(step, route, body, method=None, response_field=None):
        if not allow_writes or step in actions:
            raise ValueError(f"{step}: prior request already attempted; reconcile with Square before proceeding")
        actions[step] = {"payload_sha256": digest(body), "status": "attempted"}
        if body.get("idempotency_key"):
            actions[step]["idempotency_key"] = body["idempotency_key"]
        save()
        response = square.call(route, body, method)
        obj = response[response_field] if response_field else {}
        actions[step].update(status="acknowledged", id=obj.get("id"), provider_status=obj.get("status") or obj.get("state"))
        save()
        return obj

    def read_payments(active_order):
        tenders = active_order.get("tenders", [])
        ids = [t.get("payment_id") or t.get("id") for t in tenders]
        known = {action["id"] for step, action in actions.items()
                 if re.fullmatch(r"pay-\d+", step) and action.get("id")}
        if not all(ids) or len(ids) != len(set(ids)):
            raise ValueError("Duplicate or unidentified Square tender")
        all_ids = set(ids) | known
        entry["observed_payment_ids"] = sorted(all_ids)
        save()
        # ListPayments by exact location/time catches payments not yet attached as Order.tenders.
        start = parse_timestamp(active_order["created_at"]) - dt.timedelta(seconds=1)
        path = "payments?" + urllib.parse.urlencode({
            "location_id": active_order["location_id"], "begin_time": start.isoformat(),
        })
        listed = {p["id"] for p in square.pages(path, "payments") if p.get("order_id") == order_id}
        all_ids |= listed
        entry["observed_payment_ids"] = sorted(all_ids)
        save()
        if not legs:
            if all_ids:
                raise ValueError("Unpaid control has payment activity")
            return {}
        matched = {}
        for pid in sorted(all_ids):
            pay = square.call(f"payments/{pid}")["payment"]
            number = next((i for i in range(len(legs))
                           if pay.get("note") == f"Fourth QA {case.name} tender {i+1}"), None)
            if pid != pay.get("id") or number is None or number in matched:
                raise ValueError("Unexpected or duplicate payment leg")
            action = actions.get(f"pay-{number+1}")
            if not action or (action.get("id") and action["id"] != pid):
                raise ValueError("Payment is not linked to a journaled action")
            verify_payment(pay, active_order, case, number, legs[number], staff)
            if not action.get("id"):
                action.update(id=pid, status="reconciled", provider_status=pay["status"])
            matched[number] = pay
        save()
        return matched

    if not legs:
        read_payments(order)
        if case.mode == "cancel" and state == "OPEN":
            mutate("cancel-order", f"orders/{order_id}", {"idempotency_key": make_key("cancel-order"),
                   "order": {"state": "CANCELED", "version": order["version"], "location_id": order["location_id"]}}, "PUT")
        final = verified_order()
        read_payments(final)
        if final["state"] != ("CANCELED" if case.mode == "cancel" else "OPEN"):
            raise ValueError("Unpaid control has the wrong final order state")
        return result

    if state == "CANCELED":
        raise ValueError("A paid case cannot use a canceled order")
    existing = read_payments(order)
    if case.mode == "declined" and actions.get("pay-1", {}).get("status") == "declined":
        if not existing and state == "OPEN":
            result["expected_decline"] = actions["pay-1"]["provider_status"]
            return result
        raise ValueError("Decline control no longer has the expected unpaid state")
    for i, (source, pence, tip, change) in enumerate(legs):
        if i in existing:
            continue
        if any(p.get("status") != "APPROVED" for p in existing.values()):
            raise ValueError("Prior split leg is not approved; no additional payment sent")
        if state != "OPEN":
            raise ValueError("Completed order is missing an expected payment")
        latest = verified_order()
        if latest["state"] != "OPEN" or read_payments(latest).keys() != existing.keys():
            raise ValueError("Order changed before payment")
        body = {"idempotency_key": make_key(f"pay-{i+1}"), "source_id": source, "amount_money": money(pence),
                "autocomplete": False, "order_id": order_id, "location_id": order["location_id"],
                "reference_id": order["reference_id"], "note": f"Fourth QA {case.name} tender {i+1}",
                "team_member_id": staff}
        if order.get("customer_id"):
            body["customer_id"] = order["customer_id"]
        if tip:
            body["tip_money"] = money(tip)
        if source == "CASH":
            body["cash_details"] = {"buyer_supplied_money": money(pence + tip + change)}
        if source == "EXTERNAL":
            body["external_details"] = {"type": "FOOD_VOUCHER", "source": "Fourth QA voucher"}
        try:
            pay = mutate(f"pay-{i+1}", "payments", body, response_field="payment")
        except SquareError as error:
            if error.status not in {400, 402} or not DECLINES.intersection(error.codes):
                raise
            actions[f"pay-{i+1}"].update(status="declined", provider_status=error.codes)
            save()
            confirmed = read_payments(verified_order())
            if case.mode == "declined" and not confirmed and verified_order()["state"] == "OPEN":
                result["expected_decline"] = error.codes
                return result
            if verified_order()["state"] == "OPEN" and all(p["status"] == "APPROVED" for p in confirmed.values()):
                for number, p in confirmed.items():
                    # Approved only, never captured or pending. Read again just before cancellation.
                    fresh = square.call(f"payments/{p['id']}")["payment"]
                    if fresh["status"] != "APPROVED" or fresh["id"] != p["id"] or fresh.get("order_id") != order_id:
                        raise ValueError("Approval changed; require manual reconciliation") from None
                    verify_payment(fresh, order, case, number, legs[number], staff)
                    canceled = mutate(f"cancel-{p['id']}", f"payments/{p['id']}/cancel", {}, response_field="payment")
                    if canceled.get("id") != p["id"] or canceled.get("status") != "CANCELED":
                        raise ValueError("Approval cancellation was not confirmed") from None
            raise
        verify_payment(pay, order, case, i, legs[i], staff)
        existing[i] = pay
        if case.mode == "declined":
            raise ValueError("Decline fixture unexpectedly created a payment")
        if pay.get("status") != "APPROVED":
            raise ValueError("New payment did not return APPROVED; stop before creating another leg")

    checked_order = verified_order()
    existing = read_payments(checked_order)
    if set(existing) != set(range(len(legs))):
        raise ValueError("Exact expected payment set has not been confirmed")
    statuses = {p["status"] for p in existing.values()}
    pending_settlement = actions.get("pay-order", {}).get("status") in {"attempted", "acknowledged"}
    if case.mode == "card-cancel":
        if statuses == {"APPROVED"} and checked_order["state"] == "OPEN":
            pid = existing[0]["id"]
            mutate(f"cancel-{pid}", f"payments/{pid}/cancel", {}, response_field="payment")
    elif statuses == {"APPROVED"} and checked_order["state"] == "OPEN" and not pending_settlement:
        mutate("pay-order", f"orders/{order_id}/pay", {
            "idempotency_key": make_key("pay-order"), "order_version": checked_order["version"],
            "payment_ids": [existing[i]["id"] for i in range(len(legs))],
        }, response_field="order")
    elif statuses != {"COMPLETED"} and not (pending_settlement and statuses <= {"APPROVED", "PENDING", "COMPLETED"}):
        raise ValueError("Payment set is not wholly approved or wholly completed; reconcile before continuing")

    expected_state = "OPEN" if case.pickup or case.mode == "card-cancel" else "COMPLETED"
    expected_payment_status = "CANCELED" if case.mode == "card-cancel" else "COMPLETED"
    for attempt in range(7):
        final = verified_order()
        existing = read_payments(final)
        current_statuses = {p["status"] for p in existing.values()}
        if set(existing) != set(range(len(legs))):
            raise ValueError("Exact payment set changed during settlement confirmation")
        if final["state"] == expected_state and current_statuses == {expected_payment_status}:
            break
        if final["state"] not in {"OPEN", "COMPLETED"} or not current_statuses <= {
                "APPROVED", "PENDING", expected_payment_status} or attempt == 6:
            # A timeout cannot determine whether Square processed a previous settlement.
            raise ValueError("Settlement already attempted but final state is unconfirmed; no further writes")
        time.sleep(1 + attempt)
    if gbp(final, "total_tip_money", True) != (0 if case.mode == "card-cancel" else case.tip):
        raise ValueError("Order tip does not match the verified tender tips")
    if case.pickup and [(f.get("type"), f.get("state")) for f in final.get("fulfillments", [])] != [("PICKUP", "PROPOSED")]:
        raise ValueError("Paid pickup must have exactly one proposed pickup fulfillment")
    for i in range(len(legs)):
        p = existing[i]
        result["payments"].append(normalized_payment(p))
    entry["payments"] = result["payments"]
    save()

    def read_refunds(payments):
        by_id = {}
        for i, p in payments.items():
            ids = p.get("refund_ids", [])
            if len(ids) != len(set(ids)):
                raise ValueError("Duplicate refund IDs on Square payment")
            for rid in ids:
                r = square.call(f"refunds/{rid}")["refund"]
                if (r.get("id") != rid or rid in by_id or r.get("payment_id") != p["id"]
                        or r.get("location_id") != order["location_id"] or gbp(r, "amount_money") <= 0):
                    raise ValueError("Unexpected refund linkage or amount")
                by_id[rid] = (i, r)
        # Preserve all observed refunds, including contradictory duplicates/pending.
        result["refunds"] = [{"pence": gbp(r, "amount_money"), "destination": r.get("destination_type"),
            **{f: r.get(f) for f in ("id", "status", "payment_id", "location_id", "reason", "created_at", "updated_at")}}
            for _, r in by_id.values()]
        entry["refunds"] = result["refunds"]
        save()
        for i, p in payments.items():
            total = sum(gbp(r, "amount_money") for leg, r in by_id.values() if leg == i and r["status"] == "COMPLETED")
            if total > gbp(p, "total_money") or ("refunded_money" in p and gbp(p, "refunded_money") != total):
                raise ValueError("Refund IDs do not explain the provider payment balance")
        return by_id

    def check_refunds(payments):
        matched = {}
        reasons = {f"Fourth QA {request['reference_id']} refund {n+1}": n for n in range(len(planned_refunds))}
        for rid, (leg, r) in read_refunds(payments).items():
            n = reasons.get(r.get("reason"))
            if n is None or n in matched or (leg, gbp(r, "amount_money")) != planned_refunds[n]:
                raise ValueError("Unexpected, duplicate-reason or misallocated refund; no further writes")
            action = actions.get(f"refund-{n+1}")
            if not action or (action.get("id") and action["id"] != rid):
                raise ValueError("Refund is not linked to a journaled action")
            action.update(id=rid, provider_status=r["status"])
            save()
            if r["status"] != "COMPLETED":
                raise ValueError("Refund is pending or unsuccessful; no further writes")
            matched[n] = rid
        if set(matched) != set(range(len(matched))):
            raise ValueError("Refunds do not form a contiguous part of the original plan")
        return matched

    def await_acknowledged_refund(n, action, payments):
        rid = action["id"]
        leg, pence = planned_refunds[n]
        pid = payments[leg]["id"]
        reason = f"Fourth QA {request['reference_id']} refund {n+1}"
        for attempt in range(7):
            refund = square.call(f"refunds/{rid}")["refund"]
            if (refund.get("id") != rid or refund.get("payment_id") != pid or refund.get("reason") != reason
                    or refund.get("location_id") != order["location_id"] or gbp(refund, "amount_money") != pence):
                raise ValueError("Acknowledged refund does not match the journaled action")
            action["provider_status"] = refund.get("status")
            save()
            if refund.get("status") not in {"PENDING", "COMPLETED"}:
                raise ValueError("Refund unsuccessful; no further writes")
            current = square.call(f"payments/{pid}")["payment"]
            verify_payment(current, order, case, leg, legs[leg], staff)
            if refund["status"] == "COMPLETED" and rid in current.get("refund_ids", []):
                payments[leg] = current
                return
            if attempt < 6:
                time.sleep(1 + attempt)
        raise ValueError("Square has not yet confirmed the refund and its payment link; no further writes")

    for n in range(len(planned_refunds)):
        action = actions.get(f"refund-{n+1}", {})
        if action.get("id") and action["id"] not in existing[planned_refunds[n][0]].get("refund_ids", []):
            await_acknowledged_refund(n, action, existing)
        elif action.get("id") and action.get("provider_status") == "PENDING":
            await_acknowledged_refund(n, action, existing)
    matched = check_refunds(existing)
    if any(f"refund-{n+1}" in actions for n in range(len(matched), len(planned_refunds))):
        raise ValueError("Unconfirmed earlier refund request; no further writes")
    for n in range(len(matched), len(planned_refunds)):
        i, pence = planned_refunds[n]
        current = read_payments(verified_order())
        if len(check_refunds(current)) != n:
            raise ValueError("Refund state changed during execution")
        p = current[i]
        if p["status"] != "COMPLETED" or not p.get("version_token"):
            raise ValueError("No confirmed version for the refundable payment")
        mutate(f"refund-{n+1}", "refunds", {"idempotency_key": make_key(f"refund-{n+1}"),
                       "payment_id": p["id"], "payment_version_token": p["version_token"],
                       "amount_money": money(pence), "reason": f"Fourth QA {request['reference_id']} refund {n+1}"},
                        response_field="refund")
        action = actions[f"refund-{n+1}"]
        if not action.get("id"):
            raise ValueError("Square did not return a refund ID; no further writes")
        await_acknowledged_refund(n, action, current)
    final_payments = read_payments(verified_order())
    if len(check_refunds(final_payments)) != len(planned_refunds):
        raise ValueError("Square has not yet confirmed every expected refund")
    result["payments"] = [normalized_payment(final_payments[i]) for i in range(len(legs))]
    return result


def digest(value):
    return hashlib.sha256(json.dumps(value, sort_keys=True, separators=(",", ":")).encode()).hexdigest()


def catalog_cases(location, variants):
    basic = []
    for sku, (parent, variant) in sorted(variants.items()):
        if not eligible_variation(parent, variant, location):
            continue
        if sku == "BGL-QA-HARISSA-EA":
            basic.append(HARISSA)
        elif sku in ("BGL-BEC-EA", "BGL-LOX-EA"):
            basic.append(item(sku, "1", ("Plain", 1)))
        else:
            basic.append(item(sku, "0.250" if sku == "BGL-QA-SCHMEAR-KG" else "1"))
    for start in range(0, len(basic), 5):
        basket = tuple(basic[start:start + 5])
        fingerprint = digest([(line, variants[line[0]][1]["id"]) for line in basket])
        yield Case(f"sku-basket-{fingerprint[:12]}", "catalog", basket)


def save_journal(path, data):
    temp = path.with_suffix(".tmp")
    with temp.open("w", encoding="utf-8") as handle:
        json.dump(data, handle, indent=2)
        handle.flush()
        os.fsync(handle.fileno())
    temp.replace(path)


@contextmanager
def journal_lock(journal):
    lock = journal.with_suffix(".lock")
    try:
        fd = os.open(lock, os.O_CREAT | os.O_EXCL | os.O_WRONLY, 0o600)
    except FileExistsError:
        raise ValueError("Journal is locked; confirm no process owns it before removing a stale lock") from None
    try:
        with os.fdopen(fd, "w") as handle:
            handle.write(str(os.getpid()))
        yield
    finally:
        lock.unlink()


def load_journal(path):
    return json.loads(path.read_text(encoding="utf-8"))


def assert_unique_ids(records):
    seen = {"order_id": {}, "payments": {}, "refunds": {}}
    for name, entry in records.items():
        if name == "_run":
            continue
        for kind, ids in (("order_id", [entry["order_id"]] if entry.get("order_id") else []),
                          ("payments", [p.get("id") for p in entry.get("payments", [])]),
                          ("refunds", [r.get("id") for r in entry.get("refunds", [])])):
            for item_id in ids:
                if not item_id or item_id in seen[kind]:
                    raise ValueError(f"Missing or duplicate Square {kind} ID in {name}; first seen in {seen[kind].get(item_id)}")
                seen[kind][item_id] = name


def validate_report_records(records):
    scope = records.get("_run", {}).get("scope", {})
    sites = scope.get("locations") or {code: target for code, (_, target) in LOCATIONS.items()}
    rejected, legacy_links = [], 0
    for name, entry in records.items():
        if name == "_run":
            continue
        try:
            code, _, case = name.partition(":")
            if not case or code not in LOCATIONS or code not in sites:
                raise ValueError("unknown or missing location code")
            if scope.get("target") == "qa" and sites[code] != LOCATIONS[code][1]:
                raise ValueError("journal scope has the wrong production location ID")
            expected = sites[code]
            if any(row.get("location_id") not in (None, expected)
                   for row in [entry, entry.get("order_request", {}), entry.get("preview", {}),
                               *entry.get("payments", []), *entry.get("refunds", [])]):
                raise ValueError("Square location ID disagrees with the case")
            tenders = {}
            for p in entry.get("payments", []):
                if type(p.get("pence")) is not int or p["pence"] < 0:
                    raise ValueError("tender amount is not non-negative integer pence")
                if p.get("status") == "COMPLETED":
                    tenders[p["id"]] = p["pence"]
            for r in entry.get("refunds", []):
                if type(r.get("pence")) is not int or r["pence"] <= 0:
                    raise ValueError("refund amount is not positive integer pence")
                parent = r.get("payment_id")
                if not parent and not scope:
                    matches = [pid for pid in tenders if r["id"].startswith(pid + "_")]
                    if len(matches) == 1:
                        parent = matches[0]
                        legacy_links += 1
                if parent not in tenders:
                    raise ValueError("refund is not linked to a completed tender on this order")
                if r.get("status") == "COMPLETED":
                    tenders[parent] -= r["pence"]
                    if tenders[parent] < 0:
                        raise ValueError("cumulative completed refunds exceed the original tender")
            if not entry.get("order_id") and (entry.get("payments") or entry.get("refunds")):
                raise ValueError("payment/refund evidence lacks a Square order ID")
        except (KeyError, TypeError, ValueError, AttributeError) as error:
            rejected.append(f"{name}: {error}")
    if rejected:
        raise ValueError("Journal has rejected rows:\n" + "\n".join(rejected))
    return legacy_links


def summarize(path, location=None, case=None):
    records = load_journal(path)
    assert_unique_ids(records)
    legacy_links = validate_report_records(records)
    selected = {k: v for k, v in records.items() if k != "_run" and ":" in k
                and (not location or k.split(":", 1)[0] == location)
                and (not case or k.split(":", 1)[1] == case)}
    if not selected:
        raise ValueError("No recorded cases match the report scope")
    print(f"Report scope: {location or 'all sites'}; {case or 'all recorded cases'}")
    if legacy_links:
        print(f"Legacy journal: {legacy_links} inferred refund links in the full file; verify with Square before sign-off.")
    for loc, (name, _) in LOCATIONS.items():
        entries = [entry for scenario, entry in selected.items() if scenario.startswith(f"{loc}:")]
        if not entries:
            continue
        submitted = [e for e in entries if e.get("order_id")]
        tenders = [p for entry in submitted for p in entry.get("payments", []) if p["status"] == "COMPLETED"]
        refunds = [r for entry in submitted for r in entry.get("refunds", []) if r["status"] == "COMPLETED"]
        paid = sum(p["pence"] for p in tenders)
        returned = sum(r["pence"] for r in refunds)
        print(f"{name}: {len(entries)} planned, {len(submitted)} orders, {len(tenders)} completed tenders, "
              f"{len(refunds)} completed refunds, {sum(not e.get('done') for e in entries)} unfinished")
        print(f"  Captured £{paid / 100:.2f}, refunded £{returned / 100:.2f}, net £{(paid - returned) / 100:.2f}")


def london_now():
    try:
        return dt.datetime.now(ZoneInfo("Europe/London"))
    except ZoneInfoNotFoundError:
        raise ValueError("Europe/London time zone is unavailable; install the Python tzdata package") from None


def staff_for(loc, location_id, staff, make_key):
    staff_ids = ("001", "003") if loc == "SH" else ("002", "004")
    reference = f"BGL-QA-{staff_ids[int(make_key('staff')[0], 16) % 2]}"
    found = staff.get(reference)
    if not found or location_id not in found[1]:
        raise ValueError(f"{loc}: intended QA staff member is missing or not assigned to this site")
    return found[0]


def final_order_evidence(order):
    def fields(row, names):
        return {name: row.get(name) for name in names}

    def allocation_rows(line, kind, key):
        return [fields(a, ("uid", key, "applied_money")) for a in line.get(kind, [])]

    return {
        **fields(order, ("id", "reference_id", "location_id", "customer_id", "version", "state", "created_at", "updated_at", "closed_at",
                         "total_money", "total_tip_money", "total_discount_money", "total_tax_money", "total_service_charge_money")),
        "source": fields(order.get("source", {}), ("name",)),
        "creation_source": fields(order.get("creation_source", {}), ("name",)),
        "discounts": [fields(d, ("uid", "catalog_object_id", "catalog_version", "pricing_rule_id", "name", "scope", "applied_money"))
                      for d in order.get("discounts", [])],
        "taxes": [fields(t, ("uid", "catalog_object_id", "catalog_version", "name", "scope", "type", "applied_money"))
                  for t in order.get("taxes", [])],
        "service_charges": [fields(c, ("uid", "catalog_object_id", "catalog_version", "name", "scope", "applied_money", "total_money"))
                            for c in order.get("service_charges", [])],
        "line_items": [dict(fields(line, ("uid", "catalog_object_id", "catalog_version", "name", "quantity", "gross_sales_money",
                                           "variation_total_price_money", "total_money", "total_tax_money", "total_discount_money",
                                           "total_service_charge_money")),
                            applied_discounts=allocation_rows(line, "applied_discounts", "discount_uid"),
                            applied_taxes=allocation_rows(line, "applied_taxes", "tax_uid"),
                            applied_service_charges=allocation_rows(line, "applied_service_charges", "service_charge_id"),
                            modifiers=[fields(m, ("uid", "catalog_object_id", "catalog_version", "name", "quantity", "total_price_money"))
                                       for m in line.get("modifiers", [])]) for line in order.get("line_items", [])],
        "fulfillments": [fields(f, ("uid", "type", "state")) for f in order.get("fulfillments", [])],
    }


def execute_known_order(square, case, order, quote, request, make_key, staff_id, environment, entry, records, save):
    case_id = next(k for k, row in records.items() if row is entry)
    verify_order(order, entry["order_id"], request, quote, entry.get("actual_pricing_sha256"))
    if parse_timestamp(order["created_at"]).astimezone(london_now().tzinfo).date().isoformat() != records["_run"]["date"]:
        raise ValueError(f"{case_id}: Square order date does not match the run")
    previously_done = entry.get("done", False) or entry.get("recheck_only", False)
    if previously_done:
        entry["recheck_only"] = True
    entry["done"] = False
    save()
    entry.update(settle(square, case, order, quote, request, make_key, staff_id, environment, entry,
                        save, allow_writes=not previously_done))
    final = square.call(f"orders/{entry['order_id']}")["order"]
    verify_order(final, entry["order_id"], request, quote, entry.get("actual_pricing_sha256"))
    evidence = final_order_evidence(final)
    entry.update(final_order_state=final["state"], created_at=final["created_at"], closed_at=final.get("closed_at"),
                 line_items=evidence["line_items"], fulfillments=evidence["fulfillments"], final_order=evidence)
    assert_unique_ids(records)
    entry["done"] = True
    save()
    print(f"{case_id}: {entry['final_order_state']}, £{entry['total_pence'] / 100:.2f}, "
          f"{len(entry['payments'])} tenders, {len(entry['refunds'])} refunds", flush=True)


def recover_known_case(square, args, journal, cases):
    if not (args.apply and args.location and args.case and journal.is_file()):
        return False
    matches = [(loc, case) for loc, case in cases if loc == args.location and case.name == args.case
               and not args.skip_case and (not args.period or case.period == args.period)]
    if len(matches) != 1:
        return False
    loc, case = matches[0]
    with journal_lock(journal):
        records = load_journal(journal)
        entry = records.get(f"{loc}:{case.name}", {})
        if not entry.get("order_id") or "staff_id" not in entry:
            return False
        assert_unique_ids(records)
        locations, merchant = load_locations(square, args.target, {loc})
        scope = records.get("_run", {}).get("scope", {})
        request, quote, staff_id = entry["order_request"], entry["preview"], entry["staff_id"]
        make_key = lambda step: key(args.run, loc, case.name, step)
        expected_reference = f"FQA-{args.run}-{loc}-{make_key('reference')[:9]}"
        if (merchant != args.merchant_id or scope.get("merchant") != merchant or scope.get("target") != args.target
                or scope.get("run") != args.run or scope.get("seeder_app") != args.seeder_app_id
                or scope.get("locations", {}).get(loc) != locations[loc] or request.get("location_id") != locations[loc]
                or request.get("reference_id") != expected_reference or entry.get("reference") != expected_reference
                or entry.get("recipe_sha256") != digest([list(vars(case).values()), request, staff_id])
                or (entry.get("preview_sha256") and digest(quote) != entry["preview_sha256"])):
            raise ValueError("Targeted recovery does not match seller, site, recipe or reference")
        if args.target == "qa":
            square.enable_production_test_writes(merchant, args.seeder_app_id)
        entry["preview_sha256"] = digest(quote)
        order = square.call(f"orders/{entry['order_id']}")["order"]
        execute_known_order(square, case, order, quote, request, make_key, staff_id, args.target, entry, records,
                            lambda: save_journal(journal, records))
    return True


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--target", choices=HOSTS, default="qa")
    parser.add_argument("--run")
    parser.add_argument("--journal-dir", type=Path, default=Path.cwd())
    parser.add_argument("--merchant-id", help="Required expected Square merchant ID for a write")
    parser.add_argument("--seeder-app-id", help="Production application ID of the dedicated QA seeder")
    parser.add_argument("--case", help="Run one named scenario, e.g. smoke")
    parser.add_argument("--skip-case", action="append", default=[], help="Exclude a named scenario")
    parser.add_argument("--location", choices=LOCATIONS)
    parser.add_argument("--period", choices=("breakfast", "lunch", "afternoon", "close", "catalog", "volume", "matrix"))
    parser.add_argument("--volume-baskets", type=int, default=0, metavar="PER_LOCATION")
    parser.add_argument("--cash-matrix", action="store_true", help="Include 40 missing cash-matrix cases")
    parser.add_argument("--two-manual-stack", action="store_true", help="Use the 14 core two-manual-discount cases separately from auto+manual")
    stage = parser.add_mutually_exclusive_group()
    stage.add_argument("--check", action="store_true", help="Quote through Square without saving orders")
    stage.add_argument("--apply", action="store_true", help="Write to the selected test seller (production: synthetic cash only)")
    stage.add_argument("--report", action="store_true", help="Summarize the saved reconciliation journal")
    args = parser.parse_args()
    if args.run and not re.fullmatch(r"[A-Za-z0-9-]{1,16}", args.run):
        parser.error("--run accepts up to 16 letters, digits and hyphens")
    if not 0 <= args.volume_baskets <= 30:
        parser.error("--volume-baskets must be between 0 and 30")
    if args.report and (not args.run or args.skip_case or args.period or args.volume_baskets or args.cash_matrix
                        or args.merchant_id or args.seeder_app_id or args.two_manual_stack):
        parser.error("--report requires --run and supports only --location and --case filters")
    if args.apply and (not args.run or not args.merchant_id):
        parser.error("--apply requires an explicit --run and --merchant-id")
    if args.apply and args.run == "20261118-a":
        parser.error("The original QA baseline is read-only")
    if (args.merchant_id or args.seeder_app_id) and not args.apply:
        parser.error("--merchant-id and --seeder-app-id are only used for a write")
    if args.apply and args.target == "qa" and (args.merchant_id != PRODUCTION_QA_MERCHANT
            or args.seeder_app_id != PRODUCTION_QA_SEEDER_APP or not args.location
            or not (args.case or args.period == "matrix" and args.cash_matrix)):
        parser.error("Production writes require the designated merchant, seeder app, one location, and an exact case or cash matrix")
    journal = args.journal_dir / f".fourth-qa-{args.target}-{args.run}.json"
    if args.report:
        summarize(journal, args.location, args.case)
        return
    if args.two_manual_stack and not args.cash_matrix:
        parser.error("--two-manual-stack requires --cash-matrix")
    cases = list(all_cases(args.target, args.cash_matrix, args.two_manual_stack)) + list(volume_cases(args.volume_baskets))

    def select(candidates):
        names = {case.name for _, case in candidates}
        if set(args.skip_case) - names or (args.case and args.case not in names):
            raise ValueError("Unknown scenario name for this target")
        selected = [(loc, case) for loc, case in candidates
                    if (not args.case or args.case == case.name)
                    and case.name not in args.skip_case
                    and (not args.location or args.location == loc)
                    and (not args.period or args.period == case.period)]
        if not selected:
            raise ValueError("No scenarios match the requested filters")
        return selected

    if not args.check and not args.apply:
        if args.period == "catalog" and not args.case and not args.skip_case:
            print("Catalog coverage: pending Square catalog discovery; no scenarios executed.")
            return
        for location, case in select(cases):
            print(f"{location:<2} {case.period:<10} {case.name}")
        print(f"{len(select(cases))} scenarios selected; none executed.")
        return

    today = london_now().date()
    token = os.environ.get("SQUARE_ACCESS_TOKEN", "")
    if not token and os.environ.get("SQUARE_TOKEN_FILE"):
        token = Path(os.environ["SQUARE_TOKEN_FILE"]).read_text(encoding="utf-8").strip()
    if not token:
        raise ValueError("Square API access is missing. Use SQUARE_ACCESS_TOKEN or SQUARE_TOKEN_FILE.")
    square = Square(args.target, token, allow_mutations=args.apply)
    if recover_known_case(square, args, journal, cases):
        return
    location_case_slice = [(loc, case) for loc, case in cases if (not args.location or loc == args.location)
                           and (not args.case or args.case == case.name) and (not args.period or case.period == args.period)
                           and case.name not in args.skip_case]
    locations, variants, modifiers, customer, staff, discounts, merchant = load_catalog(
        square, args.target, needs_customer=any(case.customer for _, case in location_case_slice))
    if args.apply and merchant != args.merchant_id:
        raise ValueError("The token belongs to a different Square merchant")
    if args.apply and args.target == "qa":
        square.enable_production_test_writes(merchant, args.seeder_app_id)
    catalog = {loc: list(catalog_cases(loc_id, variants)) for loc, loc_id in locations.items()}
    cases.extend((loc, case) for loc, baskets in catalog.items() for case in baskets)
    selected = select(cases)

    def preflight(records):
        ready, blocked, total_pence = {}, 0, 0
        for loc, case in selected:
            cid = f"{loc}:{case.name}"
            make_key = lambda step: key(args.run or "preview", loc, case.name, step)
            reference = f"FQA-{args.run or 'preview'}-{loc}-{make_key('reference')[:9]}"
            try:
                request = compile_order(case, locations[loc], variants, modifiers, customer, reference)
                staff_id = (staff_for(loc, locations[loc], staff, make_key)
                            if case.mode not in {"open", "cancel"} else None)
                existing = records.get(cid)
                fingerprint = digest([list(vars(case).values()), request, staff_id])
                if existing and existing.get("recipe_sha256") != fingerprint:
                    raise ValueError("Saved recipe differs; use a new run or reconcile the original recipe")
                if existing and existing.get("preview_sha256") and digest(existing["preview"]) != existing["preview_sha256"]:
                    raise ValueError("Saved quote hash does not match its checkpoint")
                if not existing and skip_time_rule(case):
                    print(f"{cid}: deferred outside the configured promotion window")
                    blocked += 1
                    continue
                if not existing and args.apply and records["_run"]["date"] != today.isoformat():
                    raise ValueError("No new orders may be added to a run outside its recorded London date")
                quote = existing["preview"] if existing else calculate(square, case, request, discounts)
                if existing and existing.get("order_id"):
                    current = square.call(f"orders/{existing['order_id']}")["order"]
                    verify_order(current, existing["order_id"], request, quote, existing.get("actual_pricing_sha256"))
                    if parse_timestamp(current["created_at"]).astimezone(london_now().tzinfo).date().isoformat() != records["_run"]["date"]:
                        raise ValueError("Square order date does not match the run")
                if existing and existing.get("create_attempted") and not existing.get("order_id"):
                    raise ValueError("Prior order creation is ambiguous; reconcile by provider reference")
                legs = legs_for(case, gbp(quote, "total_money"))
                capacities = [p + tip for _, p, tip, _ in legs]
                refund_plan(case.refunds, capacities)
                case_pence = sum(capacities)
                if args.apply and args.target == "qa" and (case.mode not in {"open", "cancel", "cash", "split"}
                        or case_pence > PRODUCTION_QA_MAX_CASE_PENCE or case.cash_change > PRODUCTION_QA_MAX_CASE_PENCE):
                    raise ValueError("Case falls outside the production cash-only QA amount or tender limit")
                total_pence += case_pence
                ready[cid] = (request, quote, staff_id, fingerprint)
                if args.check:
                    print(f"{cid}: quoted £{gbp(quote, 'total_money') / 100:.2f}")
            except (KeyError, ValueError, RuntimeError) as error:
                print(f"{cid}: blocked: {error}", flush=True)
                blocked += 1
        print(f"Preflight: {len(ready)} ready, {blocked} blocked or deferred; {len(selected)} selected.")
        if blocked:
            raise ValueError("Selected cases did not all pass preflight; no new writes were sent")
        if args.apply and args.target == "qa" and total_pence > PRODUCTION_QA_MAX_BATCH_PENCE:
            raise ValueError("Selected batch exceeds the production cash-only QA amount limit; select a smaller batch")
        return ready

    if args.check:
        preflight({})
        return

    with journal_lock(journal):
        records = load_journal(journal) if journal.exists() else {}
        scope = {"target": args.target, "merchant": merchant, "seeder_app": args.seeder_app_id, "locations": locations, "run": args.run,
                 "catalog": {loc: [c.name for c in baskets] for loc, baskets in catalog.items()}}
        if records:
            saved_scope = records.get("_run", {}).get("scope", {})
            if any(saved_scope.get(k) != v for k, v in scope.items() if k != "catalog"):
                raise ValueError("Journal target/seller/site binding mismatch; use a new run")
            if any(c.period == "catalog" for _, c in selected) and saved_scope.get("catalog") != scope["catalog"]:
                raise ValueError("Catalog sweep manifest drifted; start a new sweep")
        records.setdefault("_run", {"scope": scope, "date": today.isoformat()})
        if not records["_run"].get("date"):
            raise ValueError("Journal has no binding to a London date")
        assert_unique_ids(records)
        ready = preflight(records)
        def save():
            save_journal(journal, records)
        for loc, case in selected:
            cid = f"{loc}:{case.name}"
            make_key = lambda step: key(args.run, loc, case.name, step)
            request, quote, staff_id, fingerprint = ready[cid]
            entry = records.setdefault(cid, {"reference": request["reference_id"], "order_request": request,
                                            "preview": quote, "recipe_sha256": fingerprint, "staff_id": staff_id})
            entry.setdefault("staff_id", staff_id)
            entry.setdefault("preview_sha256", digest(quote))
            if "order_id" not in entry:
                if "create_attempted" in entry:
                    raise ValueError(f"{cid}: prior order creation is ambiguous; reconcile by reference before any retry")
                if london_now().date() != today or skip_time_rule(case):
                    raise ValueError(f"{cid}: business date or promotion window changed before creation")
                body = {"idempotency_key": make_key("order"), "order": request}
                entry["create_attempted"] = digest(body)
                save()
                order = square.call("orders", body)["order"]
                entry["order_id"] = order["id"]
                assert_unique_ids(records)
                save()
            else:
                order = square.call(f"orders/{entry['order_id']}")["order"]
            execute_known_order(square, case, order, quote, request, make_key, staff_id, args.target, entry, records, save)


def skip_time_rule(case):
    now = london_now()
    if case.name == "morning-schedule":
        return now.weekday() != 4 or not (8 <= now.hour < 11)
    if case.name == "shoreditch-dated":
        return not (dt.date(2026, 11, 18) <= now.date() <= dt.date(2026, 11, 30))
    return False


if __name__ == "__main__":
    try:
        main()
    except (KeyError, ValueError, RuntimeError, OSError) as error:
        print(f"Stopped: {error}", file=sys.stderr)
        sys.exit(1)
