"""Copy the verified B Bagel POS catalogue into dedicated Pipeline.London locations."""
import argparse
from collections import Counter
import hashlib
import json
import re
import time
import urllib.error
from urllib.parse import quote
from pathlib import Path

from square_qa_mirror_access import SELLER, load_token, private_token_path, square

PREFIX = "B Bagel QA - "
MARKER = "Isolated B Bagel catalogue mirror for Pipeline.London QA only"
STORES = {"Camden", "Canning Town", "Fulham", "New Oxford Street (NOS)", "Soho",
          "Strand", "Swain’s Lane", "Tottenham Court Road (TCR)"}
TYPES = {"ITEM", "ITEM_VARIATION", "CATEGORY", "TAX", "MODIFIER_LIST", "MODIFIER", "PRODUCT_SET"}
SCOPED = TYPES - {"CATEGORY", "PRODUCT_SET"}
SKIP = {"version", "created_at", "updated_at", "is_deleted", "root_category",
        "description", "description_plaintext", "image_ids", "channels",
        "tax_type_id", "tax_type_name", "ecom_visibility", "present_at_location_ids",
        "absent_at_location_ids", "present_at_all_locations"}
REFS = {"id", "item_id", "tax_ids", "modifier_list_id", "child_modifier_list_ids",
        "applies_to_product_set_id"}

class RateLimited(RuntimeError):
    pass


def nodes(obj):
    yield obj
    for field, children in (("item_data", "variations"), ("modifier_list_data", "modifiers")):
        for child in obj.get(field, {}).get(children, []):
            yield from nodes(child)


def digest(data):
    return hashlib.sha256(data).hexdigest()


def encode(data):
    return json.dumps(data, ensure_ascii=False, sort_keys=True, separators=(",", ":")).encode()


def transform(obj, ids, locations):
    if isinstance(obj, list):
        return [transform(x, ids, locations) for x in obj]
    if not isinstance(obj, dict):
        return obj
    result = {}
    for key, value in obj.items():
        if key in SKIP:
            continue
        if key in REFS:
            result[key] = [ids[x] for x in value] if isinstance(value, list) else ids[value]
        elif key == "online_visibility":
            result[key] = False
        elif isinstance(value, dict) and "currency" in value:
            if value["currency"] != "GBP":
                raise ValueError("Non-GBP money in catalogue")
            result[key] = value
        else:
            result[key] = transform(value, ids, locations)
    if obj.get("type") in SCOPED:
        explicit = set(obj.get("present_at_location_ids", []))
        excluded = set(obj.get("absent_at_location_ids", []))
        if (explicit | excluded) - locations.keys():
            raise ValueError("Location references outside the verified active store set")
        included = set(locations) if obj.get("present_at_all_locations", True) else explicit
        if not included - excluded:
            raise ValueError("Catalogue object has no active store")
        result["present_at_all_locations"] = False
        result["present_at_location_ids"] = sorted(locations[x] for x in included - excluded)
    if obj.get("type") == "CATEGORY":
        # Preserve relative order in a separate range from the existing QA categories.
        parent = result["category_data"].get("parent_category", {})
        if "ordinal" in parent:
            parent["ordinal"] += 1 << 32
    return result


def api(path, token, body=None, method=None):
    try:
        return square(path, token, body, method)
    except urllib.error.HTTPError as error:
        reply = json.loads(error.read(8_000_000))
        errors = reply.get("errors", [])
        unique = {}
        for e in errors:
            shape = re.sub(r"#bbqa[a-f0-9]+", "#ID", str(e.get("detail", "")))
            unique.setdefault((e.get("code"), shape[:400]), e)
        for e in list(unique.values())[:10]:
            detail = str(e.get("detail", ""))[:400]
            print(f"Square HTTP {error.code}: {e.get('code')} {e.get('field', '')} {detail}", flush=True)
        print(f"Square validation error counts: {dict(Counter((e.get('code'), e.get('field')) for e in errors))}"[:4000])
        if error.code == 429:
            raise RateLimited() from None
        raise RuntimeError(f"Square rejected {path.split('?')[0]} (HTTP {error.code})") from None


def get_locations(token):
    locations = api("/v2/locations", token)["locations"]
    if not locations or any(x["merchant_id"] != SELLER for x in locations):
        raise ValueError("Target is not Pipeline.London")
    return locations


def verify_location(location, name):
    if (location["name"] != name or location.get("description") != MARKER or
        location["merchant_id"] != SELLER or location["status"] != "ACTIVE" or
        location["country"] != "GB" or location["currency"] != "GBP" or
        location["timezone"] != "Europe/London"):
        raise ValueError("QA location has unexpected identity, ownership, or settings")


def create_locations(source, token, existing):
    index = {x["name"]: x for x in existing}
    for name in {PREFIX + x["Name"] for x in source} & index.keys():
        verify_location(index[name], name)
    result = {}
    for store in source:
        name = PREFIX + store["Name"]
        location = index.get(name)
        if location is None:
            for attempt in range(5):
                try:
                    location = api("/v2/locations", token, {"location": {"name": name, "description": MARKER,
                        "timezone": "Europe/London", "type": "PHYSICAL", "status": "ACTIVE"}})["location"]
                    break
                except RateLimited:
                    if attempt == 4:
                        raise
                    time.sleep(6 * (attempt + 1))
                    location = next((x for x in get_locations(token) if x["name"] == name), None)
                    if location is not None:
                        break
            time.sleep(2)
        verify_location(location, name)
        print(f"QA store verified: {name} ({location['id']})", flush=True)
        result[store["Id"]] = location["id"]
    return result


def batch(name, objects, source_ids, location_ids, token, state):
    submitted = [transform(x, source_ids, location_ids) for x in objects]
    client_ids = {n["id"] for obj in submitted for n in nodes(obj)}
    if len(client_ids) > 1000 or not all(x.startswith("#") for x in client_ids):
        raise ValueError("Unexpected size or non-create ID in catalogue batch")
    body = {"batches": [{"objects": submitted}]}
    body["idempotency_key"] = digest(encode([SELLER, name, body]))[:40]
    plan = state / f"{name}-{body['idempotency_key']}.json"
    receipt = plan.with_suffix(".receipt.json")
    if any(p != plan and not p.name.endswith((".receipt.json", ".rejected.json")) for p in state.glob(f"{name}-*.json")):
        raise ValueError("Other batch request already recorded; check it before a different write")
    if not plan.exists():
        with plan.open("xb") as file:
            file.write(encode(body))
    elif plan.read_bytes() != encode(body):
        raise ValueError("Recorded payload has changed")
    if receipt.exists():
        mappings = json.loads(receipt.read_bytes())
    else:
        reply = api("/v2/catalog/batch-upsert", token, body)
        mappings = {m["client_object_id"]: m["object_id"] for m in reply.get("id_mappings", [])}
        if mappings.keys() != client_ids or len(set(mappings.values())) != len(client_ids):
            raise ValueError("Incomplete catalogue mapping from Square; inspect before another write")
        with receipt.open("xb") as file:
            file.write(encode(mappings))
    print(f"QA catalogue {name}: {len(mappings)} mapped objects.", flush=True)
    return {source: mappings[mapped] for source, mapped in source_ids.items() if mapped in mappings}


def differences(expected, actual, path, counts):
    if isinstance(expected, dict) and isinstance(actual, dict):
        for key, value in expected.items():
            if key not in actual and value in (None, [], {}, False):
                continue
            differences(value, actual.get(key), f"{path}.{key}", counts)
    elif isinstance(expected, list) and isinstance(actual, list) and len(expected) == len(actual):
        for left, right in zip(expected, actual):
            differences(left, right, path + "[]", counts)
    elif expected != actual:
        # Square computes this read-only field from position; list order is compared above.
        if path == "ITEM.item_data.variations[].item_variation_data.ordinal":
            return
        if path.endswith(".present_at_location_ids") and isinstance(actual, list) and sorted(actual) == expected:
            return
        counts[path] += 1


def check(objects, ids, locations, token):
    totals = Counter()
    diffs = Counter()
    channels = set()
    for offset in range(0, len(objects), 50):
        chunk = objects[offset:offset+50]
        expected = {ids[x["id"]]: transform(x, ids, locations) for x in chunk}
        response = api("/v2/catalog/batch-retrieve", token, {"object_ids": list(expected)})
        for obj in response.get("objects", []):
            match = expected.pop(obj["id"])
            if obj.get("category_data", {}).get("online_visibility"):
                raise ValueError("Unexpected online visibility for a QA catalogue object")
            for node in nodes(obj):
                totals[node["type"]] += 1
                channels.update(node.get(node["type"].lower() + "_data", {}).get("channels", []))
                visible = set(node.get("present_at_location_ids", []))
                if node["type"] in SCOPED and (node.get("present_at_all_locations", True) or not visible or not visible <= set(locations.values())):
                    raise ValueError(f"{node['type']} is not isolated to QA locations")
            differences(match, obj, obj["type"], diffs)
        if expected:
            raise ValueError("Square did not return all cloned objects")
    for channel_id in channels:
        ch = api("/v2/channels/" + quote(channel_id, safe=""), token)["channel"]
        if ch["merchant_id"] != SELLER or ch.get("reference", {}).get("type") != "POINT_OF_SALE":
            raise ValueError("QA catalogue appears on a channel other than Pipeline.London Point of Sale")
    print("Verified counts:", dict(totals))
    print("Verified channels: Pipeline.London Point of Sale only.")
    print("Readback differences:", dict(sorted(diffs.items())))
    return not diffs


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("snapshot", type=Path)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--apply", action="store_true")
    mode.add_argument("--verify-only", action="store_true")
    args = parser.parse_args()
    raw = args.snapshot.read_bytes()
    data = json.loads(raw)
    locations, objects = data["Locations"], data["Objects"]
    if (len(locations) != 8 or {x["Name"] for x in locations} != STORES or
        any(x["Timezone"] != "Europe/London" for x in locations) or
        Counter(x["type"] for x in objects) != {"ITEM":337, "CATEGORY":59, "MODIFIER_LIST":58, "TAX":1, "PRODUCT_SET":1}):
        raise ValueError("Unexpected source inventory; recheck the source before mirroring")
    source_nodes = [n for obj in objects for n in nodes(obj)]
    ids = {obj["id"]: "#bbqa" + digest(obj["id"].encode())[:23] for obj in source_nodes}
    if len(ids) != len(source_nodes) or len(set(ids.values())) != len(ids):
        raise ValueError("Ambiguous catalogue IDs")
    for obj in objects:
        transform(obj, ids, {x["Id"]: "QA-" + x["Id"] for x in locations})
    print(f"Snapshot {digest(raw)}: {len(locations)} stores, {len(source_nodes)} catalogue objects including children.", flush=True)
    token = load_token()
    existing = get_locations(token)
    print("QA destination verified:", len(existing), "locations before this run.", flush=True)
    if not args.apply and not args.verify_only:
        return 0
    state = private_token_path().parent / "b-bagel-catalogue-mirror"
    if args.verify_only:
        for group in ("dependencies", "items"):
            receipts = list(state.glob(f"{group}-*.receipt.json"))
            if len(receipts) != 1:
                raise ValueError(f"Missing unique {group} receipt")
            issued = json.loads(receipts[0].read_bytes())
            ids = {source: issued.get(target, target) for source, target in ids.items()}
        if any(x.startswith("#") for x in ids.values()):
            raise ValueError("Missing created catalogue IDs")
        by_name = {x["name"]: x for x in existing}
        loc_ids = {}
        for store in locations:
            name = PREFIX + store["Name"]
            location = by_name[name]
            verify_location(location, name)
            loc_ids[store["Id"]] = location["id"]
        return 0 if check(objects, ids, loc_ids, token) else 2
    state.mkdir(exist_ok=True)
    loc_ids = create_locations(locations, token, existing)
    deps = [x for x in objects if x["type"] != "ITEM"]
    items = [x for x in objects if x["type"] == "ITEM"]
    ids.update(batch("dependencies", deps, ids, loc_ids, token, state))
    ids.update(batch("items", items, ids, loc_ids, token, state))
    return 0 if check(objects, ids, loc_ids, token) else 2


if __name__ == "__main__":
    raise SystemExit(main())
