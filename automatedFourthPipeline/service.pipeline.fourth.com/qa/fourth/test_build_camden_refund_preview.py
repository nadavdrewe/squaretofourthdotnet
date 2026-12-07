import csv
import io
import unittest
from decimal import Decimal
from pathlib import Path

from build_camden_refund_preview import allocate_pence, make_preview, verify, void_type


class CamdenRefundCases(unittest.TestCase):
    def setUp(self):
        self.adjustment = {"refund_id": "rf1", "catalog_object_id": "var",
                           "to_location_id": "Camden", "from_state": "SOLD",
                           "to_state": "IN_STOCK", "quantity": "1"}

    def test_restock_requires_exact_quantity_and_offerable_stock(self):
        self.assertEqual(("VOID_ITEM", -1), void_type("rf1", "Camden", "var", Decimal(1), 1, [self.adjustment]))
        for value in ({"to_state": "RETURNED_BY_CUSTOMER"}, {"quantity": "2"}, {"refund_id": "wrong"},
                      {"to_location_id": "wrong"}, {"catalog_object_id": "wrong"}):
            with self.subTest(value=value), self.assertRaises(ValueError):
                void_type("rf1", "Camden", "var", Decimal(1), 1, [dict(self.adjustment, **value)])

    def test_missing_duplicate_and_line_ambiguous_evidence_dont_guess(self):
        for count, entries in ((1, []), (1, [self.adjustment, self.adjustment]), (2, [self.adjustment])):
            with self.subTest(count=count, entries=entries), self.assertRaises(ValueError):
                void_type("rf1", "Camden", "var", Decimal(1), count, entries)
        self.assertEqual(("VOID_ERROR", 0), void_type("rf1", "Camden", "var", Decimal(1), 1, [], True))
        with self.assertRaises(ValueError):
            void_type("rf1", "Camden", "var", Decimal(1), 1, [self.adjustment], True)

    def test_amount_only_penny_allocation(self):
        self.assertEqual([206, 105, 190], allocate_pence(501, [755, 385, 695]))
        self.assertEqual([2, 1], allocate_pence(3, [100, 100]))
        self.assertEqual([0, 99, 1], allocate_pence(100, [0, 99, 1]))
        for invalid in (0, -1, 201, 1):
            with self.assertRaises(ValueError):
                allocate_pence(invalid, [100, 100])

    def test_preview_is_deterministic_and_refuses_a_tampered_refund_line(self):
        path = Path(__file__).resolve().parents[2] / "output/fourth-test/CAMDEN-2026-12-01-FOURTH-TEST-EXPANDED.csv"
        payload, manifest = make_preview(path)
        self.assertEqual((payload, manifest), make_preview(path))
        self.assertEqual(2436, manifest["refund_pence"])
        self.assertEqual(1754, manifest["net_after_refunds_pence"])
        self.assertEqual("HOLD_DO_NOT_UPLOAD", manifest["status"])
        self.assertEqual(1, manifest["VOID_ITEM"])
        self.assertEqual(6, manifest["VOID_ERROR"])
        self.assertEqual("2026-12-01", manifest["cases"][-1]["original_date"])
        reader = csv.DictReader(io.StringIO(payload.decode("utf-8")))
        rows = list(reader)
        next(r for r in rows if r["TransactionTypeCode"] == "VOID_ITEM")["Qty"] = "0"
        forged = io.StringIO()
        writer = csv.DictWriter(forged, fieldnames=reader.fieldnames, quoting=csv.QUOTE_ALL)
        writer.writeheader()
        writer.writerows(rows)
        with self.assertRaises(ValueError):
            verify(forged.getvalue().encode("utf-8"), reader.fieldnames, manifest["cases"])

    def test_expanded_preview_refunds_exactly_200_pounds_with_distinct_ids(self):
        path = Path(__file__).resolve().parents[2] / "output/fourth-test/CAMDEN-2026-12-01-FOURTH-TEST-EXPANDED.csv"
        base, baseline = make_preview(path)
        payload, manifest = make_preview(path, expanded_200=True)
        self.assertEqual((payload, manifest), make_preview(path, expanded_200=True))
        self.assertEqual("982DBE1BE4F0CB22A7C57D5885C65840AFF4A21BCAE5FB4992F11B5501FE4747", baseline["sha256"])
        self.assertEqual((79, 8, 22035, 20000, 2035, 4, 17),
                         tuple(manifest[key] for key in ("data_rows", "refund_checks", "gross_collected_pence",
                               "refund_pence", "net_after_refunds_pence", "VOID_ITEM", "VOID_ERROR")))
        self.assertEqual([1095, 450, 501, 390, 4730, 4615, 4430, 3789],
                         [case["refund_pence"] for case in manifest["cases"]])
        self.assertEqual("HOLD_DO_NOT_UPLOAD", manifest["status"])
        self.assertTrue(manifest["not_live_restock_evidence"])
        def ids(data):
            return {row["TransactionId"] for row in csv.DictReader(io.StringIO(data.decode("utf-8")))}
        self.assertFalse(ids(base) & ids(payload))
        self.assertFalse(ids(path.read_bytes()) & ids(payload))

    def test_signed_tender_revision_keeps_existing_ids_and_rejects_money_or_list_price_changes(self):
        path = Path(__file__).resolve().parents[2] / "output/fourth-test/CAMDEN-2026-12-01-FOURTH-TEST-EXPANDED.csv"
        old_payload, _ = make_preview(path, expanded_200=True)
        payload, manifest = make_preview(path, expanded_200=True, refund_tenders=True)
        self.assertEqual((87, 8, -20000, 2035), tuple(manifest[key] for key in
                         ("data_rows", "negative_tender_rows", "negative_tender_pence", "net_after_refunds_pence")))
        self.assertEqual("HOLD_DO_NOT_UPLOAD", manifest["status"])
        original = {row["TransactionId"]: row for row in csv.DictReader(io.StringIO(old_payload.decode("utf-8")))}
        reader = csv.DictReader(io.StringIO(payload.decode("utf-8")))
        rows = list(reader)
        revised = {row["TransactionId"]: row for row in rows}
        self.assertTrue(original.keys() <= revised.keys())
        for key, before in original.items():
            allowed = {"RecordActivityCode"} if before["TransactionTypeCode"] == "TAB_CLOSE" else {"ListPrice", "ListPriceConv"} if before["TransactionTypeCode"] == "VOID_ERROR" else set()
            self.assertEqual(set(), {field for field in before if before[field] != revised[key][field]} - allowed)
        row = revised[manifest["cases"][2]["refund_tender"]["transaction_id"]]
        changed = next(r for r in rows if r["TransactionId"] == manifest["cases"][2]["lines"][0]["transaction_id"])
        for target, field, value in ((row, "TenderAmount", "-5.00"), (row, "TenderTypeCode", "OTHER"), (changed, "ListPrice", "0.00")):
            with self.subTest(field=field):
                current = target[field]
                target[field] = value
                forged = io.StringIO()
                writer = csv.DictWriter(forged, fieldnames=reader.fieldnames, quoting=csv.QUOTE_ALL)
                writer.writeheader()
                writer.writerows(rows)
                with self.assertRaises(ValueError):
                    verify(forged.getvalue().encode("utf-8"), reader.fieldnames, manifest["cases"])
                target[field] = current


if __name__ == "__main__":
    unittest.main()
