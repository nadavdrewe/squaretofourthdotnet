import contextlib
import copy
import io
import tempfile
import unittest
import urllib.error
import urllib.request
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import patch

import seed_sales as seed
import audit_square_journal as audit


def pm(i, case, status="APPROVED"):
    return dict(id=f"p{i}", order_id="o1", location_id="l1", reference_id="r1", status=status,
                note=f"Fourth QA {case.name} tender {i}", source_type="CASH", team_member_id="staff1",
                amount_money=seed.money(600), total_money=seed.money(600), version_token=f"p{i}-version",
                cash_details={"buyer_supplied_money": seed.money(600)})


class FakeSquare:
    def __init__(self, case, statuses=("APPROVED", "APPROVED")):
        self.o = dict(id="o1", location_id="l1", reference_id="r1", version=7, state="OPEN",
                      total_money=seed.money(1200), created_at="2026-11-19T09:00:00Z")
        self.pay = {f"p{i}": pm(i, case, status) for i, status in enumerate(statuses, 1)}
        self.ref = {}
        self.writes = []
        self.o["tenders"] = [{"payment_id": a} for a in self.pay]
        self.ambiguous = False

    def pages(self, route, field):
        self.assert_list(route, field)
        return iter(copy.deepcopy(list(self.pay.values())))

    @staticmethod
    def assert_list(route, field):
        assert route.startswith("payments?location_id=l1&") and field == "payments"

    def call(self, route, body=None, method=None):
        if body is None:
            prefix, value = route.split("/")
            if prefix == "orders":
                return {"order": copy.deepcopy(self.o)}
            if prefix == "payments":
                return {"payment": copy.deepcopy(self.pay[value])}
            if prefix == "refunds":
                return {"refund": copy.deepcopy(self.ref[value])}
        self.writes.append((route, body))
        if route == "orders/o1/pay":
            assert body["order_version"] == 7
            self.o["state"] = "COMPLETED"
            for pay in self.pay.values():
                pay["status"] = "COMPLETED"
            if self.ambiguous:
                raise RuntimeError("Connection dropped after accepted settlement")
            return {"order": copy.deepcopy(self.o)}
        if route == "refunds":
            p = self.pay[body["payment_id"]]
            assert body["payment_version_token"] == p["version_token"]
            r = {"id": f"r{len(self.ref)+1}", "amount_money": body["amount_money"], "location_id": "l1",
                 "payment_id": p["id"], "reason": body["reason"], "status": "COMPLETED"}
            self.ref[r["id"]] = r
            p.setdefault("refund_ids", []).append(r["id"])
            return {"refund": copy.deepcopy(r)}
        raise AssertionError(f"Unexpected request: {route}")


def resume(square, case, entry=None, *, allow_writes=True, quote=None, request=None):
    if entry is None:
        entry = {"order_id": "o1", "actions": {f"pay-{i}": {"id": f"p{i}"}
                                                for i in range(1, 1 + len(square.pay))}}
    if request is None:
        request = {"reference_id": "r1", "location_id": "l1"}
    return seed.settle(square, case, copy.deepcopy(square.o), quote or copy.deepcopy(square.o), request,
                       lambda step: step, "staff1", "sandbox", entry, lambda: None, allow_writes=allow_writes)


class SettlementTests(unittest.TestCase):
    def setUp(self):
        self.case = seed.Case("split", "matrix", (), mode="split")

    def test_both_approvals_resume_and_repeat_once(self):
        q = FakeSquare(self.case)
        result = resume(q, self.case)
        self.assertEqual(["orders/o1/pay"], [path for path, _ in q.writes])
        self.assertEqual(1200, sum(p["pence"] for p in result["payments"]))
        resume(q, self.case, allow_writes=False)
        self.assertEqual(1, len(q.writes))

    def test_ambiguous_settlement_is_confirmed_without_second_write(self):
        q = FakeSquare(self.case)
        q.ambiguous = True
        entry = {"order_id": "o1", "actions": {"pay-1": {"id": "p1"}, "pay-2": {"id": "p2"}}}
        with self.assertRaisesRegex(RuntimeError, "dropped"):
            resume(q, self.case, entry)
        self.assertEqual("attempted", entry["actions"]["pay-order"]["status"])
        resume(q, self.case, entry)
        self.assertEqual(1, len(q.writes))

    def test_attempted_settlement_not_retried_while_approved(self):
        q = FakeSquare(self.case)
        entry = {"order_id": "o1", "actions": {"pay-1": {"id": "p1"}, "pay-2": {"id": "p2"},
                                                "pay-order": {"status": "attempted"}}}
        with patch.object(seed.time, "sleep"), self.assertRaisesRegex(ValueError, "already attempted"):
            resume(q, self.case, entry)
        self.assertEqual([], q.writes)

    def test_completed_order_waits_for_payment_replication_without_resubmitting(self):
        q = FakeSquare(self.case, ("COMPLETED", "APPROVED"))
        q.o["state"] = "COMPLETED"
        entry = {"order_id": "o1", "actions": {"pay-1": {"id": "p1"}, "pay-2": {"id": "p2"},
                                                "pay-order": {"status": "acknowledged"}}}

        def replicate(_):
            q.pay["p2"]["status"] = "COMPLETED"

        with patch.object(seed.time, "sleep", side_effect=replicate):
            result = resume(q, self.case, entry)
        self.assertEqual(["COMPLETED", "COMPLETED"], [p["status"] for p in result["payments"]])
        self.assertEqual([], q.writes)

    def test_paid_open_is_not_an_unpaid_control(self):
        q = FakeSquare(self.case, ("COMPLETED",))
        for mode in ("open", "cancel"):
            with self.subTest(mode=mode), self.assertRaisesRegex(ValueError, "Unpaid control"):
                resume(q, seed.replace(self.case, mode=mode))
        self.assertEqual([], q.writes)

    def test_wrong_order_location_or_equal_total_with_edited_line(self):
        q = FakeSquare(self.case)
        with self.assertRaisesRegex(ValueError, "order identity"):
            resume(q, self.case, request={"reference_id": "r1", "location_id": "other"})
        q.o["line_items"] = [{"catalog_object_id": "actual"}]
        wrong = dict(q.o, line_items=[{"catalog_object_id": "expected"}])
        with self.assertRaisesRegex(ValueError, "quoted pricing"):
            resume(q, self.case, quote=wrong)
        self.assertEqual([], q.writes)

    def test_quote_catalog_version_drift_preserves_actual_snapshot_and_holds_subsequent_change(self):
        q = FakeSquare(self.case)
        q.o["line_items"] = [{"catalog_object_id": "variation", "catalog_version": 8}]
        quote = dict(q.o, line_items=[{"catalog_object_id": "variation", "catalog_version": 7}])
        req = {"reference_id": "r1", "location_id": "l1"}
        pin = seed.verify_order(q.o, "o1", req, quote)
        q.o["line_items"][0]["catalog_version"] = 9
        with self.assertRaisesRegex(ValueError, "versioned pricing changed"):
            seed.verify_order(q.o, "o1", req, quote, pin)

    def test_order_tip_is_not_part_of_checked_sale_principal(self):
        square = FakeSquare(self.case)
        quote = copy.deepcopy(square.o)
        square.o.update(total_money=seed.money(1300), total_tip_money=seed.money(100))
        req = {"reference_id": "r1", "location_id": "l1"}
        pin = seed.verify_order(square.o, "o1", req, quote)
        square.o["total_tip_money"] = seed.money(50)
        with self.assertRaisesRegex(ValueError, "quoted pricing changed"):
            seed.verify_order(square.o, "o1", req, quote, pin)

    def test_failed_first_leg_never_creates_second_or_settles(self):
        for bad in ("FAILED", "CANCELED", "PENDING"):
            with self.subTest(status=bad):
                q = FakeSquare(self.case, ())
                delegate = q.call

                def call(route, body=None, method=None):
                    if route == "payments" and body is not None:
                        q.writes.append((route, body))
                        q.pay["p1"] = pm(1, self.case, bad)
                        return {"payment": copy.deepcopy(q.pay["p1"])}
                    return delegate(route, body, method)

                q.call = call
                entry = {"order_id": "o1", "actions": {}}
                with self.assertRaisesRegex(ValueError, "did not return APPROVED"):
                    resume(q, self.case, entry)
                with self.assertRaisesRegex(ValueError, "not approved"):
                    resume(q, self.case, entry)
                self.assertEqual(["payments"], [path for path, _ in q.writes])

    def test_refund_poll_rejects_changed_identity_link_and_amount(self):
        c = seed.replace(self.case, refunds=(150,))
        for field, value in (("id", "other"), ("payment_id", "p2"), ("amount_money", seed.money(200)),
                             ("amount_money", {"amount": 150, "currency": "USD"})):
            q = FakeSquare(c, ("COMPLETED", "COMPLETED"))
            q.o["state"] = "COMPLETED"
            q.ref["r1"] = dict(id="r1", reason="Fourth QA r1 refund 1", amount_money=seed.money(150),
                               location_id="l1", status="COMPLETED", payment_id="p1")
            q.ref["r1"][field] = value
            entry = {"order_id": "o1", "actions": {"pay-1": {"id": "p1"}, "pay-2": {"id": "p2"},
                                                    "refund-1": {"id": "r1", "provider_status": "PENDING"}}}
            with self.subTest(field=field, value=value), self.assertRaises(ValueError):
                resume(q, c, entry)
            self.assertEqual([], q.writes)

    def test_wrong_payment_amount_location_and_duplicate_tenders(self):
        for field, value in (("location_id", "other"), ("amount_money", seed.money(900)), ("source_type", "EXTERNAL")):
            q = FakeSquare(self.case)
            q.pay["p1"][field] = value
            with self.subTest(field=field), self.assertRaisesRegex(ValueError, "tender ownership"):
                resume(q, self.case)
            self.assertEqual([], q.writes)
        q = FakeSquare(self.case)
        q.o["tenders"].append({"payment_id": "p1"})
        with self.assertRaisesRegex(ValueError, "Duplicate"):
            resume(q, self.case)
        self.assertEqual([], q.writes)

    def test_refund_plan_preflights_all_steps(self):
        q = FakeSquare(self.case)
        with self.assertRaisesRegex(ValueError, "balances?|amount"):
            resume(q, seed.replace(self.case, refunds=(600, 100)))
        self.assertEqual([], q.writes)
        self.assertEqual([(0, 125), (0, 475), (1, 600)], seed.refund_plan((125, "full"), [600, 600]))
        self.assertEqual([(1, 125), (0, 200)], seed.refund_plan(((2, 125), 200), [600, 600]))

    def test_two_refunds_persist_with_distinct_ids_and_payment_links(self):
        c = seed.replace(self.case, refunds=((1, 125), (2, 200)))
        q = FakeSquare(c, ("COMPLETED", "COMPLETED"))
        q.o["state"] = "COMPLETED"
        result = resume(q, c)
        self.assertEqual([("p1", 125), ("p2", 200)], [(r["payment_id"], r["pence"]) for r in result["refunds"]])
        self.assertEqual(["refunds", "refunds"], [path for path, _ in q.writes])

    def test_pending_acknowledged_refund_is_polled_and_reused_without_posting(self):
        c = seed.replace(self.case, refunds=(150,))
        q = FakeSquare(c, ("COMPLETED", "COMPLETED"))
        q.o["state"] = "COMPLETED"
        q.ref["r1"] = dict(id="r1", reason="Fourth QA r1 refund 1", amount_money=seed.money(150),
                           location_id="l1", status="PENDING", payment_id="p1")
        entry = {"order_id": "o1", "actions": {"pay-1": {"id": "p1"}, "pay-2": {"id": "p2"},
                                                "refund-1": {"id": "r1", "provider_status": "PENDING"}}}

        def settle_link(_):
            q.ref["r1"]["status"] = "COMPLETED"
            q.pay["p1"]["refund_ids"] = ["r1"]

        with patch.object(seed.time, "sleep", side_effect=settle_link) as wait:
            result = resume(q, c, entry)
            wait.assert_called_once()
        self.assertEqual(["r1"], [r["id"] for r in result["refunds"]])
        self.assertEqual("COMPLETED", entry["actions"]["refund-1"]["provider_status"])
        self.assertEqual([], q.writes)

    def test_unexpected_or_duplicate_reason_refunds_block_and_retain_all_evidence(self):
        for expected in ((), (200,)):
            for status in ("COMPLETED", "PENDING"):
                c = seed.replace(self.case, refunds=expected)
                q = FakeSquare(c, ("COMPLETED", "COMPLETED"))
                q.o["state"] = "COMPLETED"
                count = 2 if expected else 1
                for i in range(count):
                    rid = f"refund{i}"
                    q.ref[rid] = dict(id=rid, reason="Fourth QA r1 refund 1", amount_money=seed.money(200),
                                      location_id="l1", status=status, payment_id="p1")
                    q.pay["p1"].setdefault("refund_ids", []).append(rid)
                entry = {"order_id": "o1", "actions": {"pay-1": {"id": "p1"}, "pay-2": {"id": "p2"}}}
                if expected:
                    entry["actions"]["refund-1"] = {"id": "refund0"}
                with self.subTest(expected=expected, status=status), self.assertRaises(ValueError):
                    resume(q, c, entry)
                self.assertEqual(200 * count, sum(r["pence"] for r in entry["refunds"]))
                self.assertEqual([], q.writes)

    def test_odd_penny_split_does_not_duplicate_tip_or_change(self):
        c = seed.replace(self.case, tip=100, cash_change=500)
        self.assertEqual([("CASH", 1050, 100, 500), ("CASH", 1051, 0, 0)], seed.legs_for(c, 2101))

    def test_definitive_second_leg_decline_cleans_up_only_known_uncaptured_payment(self):
        for outcome in ("CARD_DECLINED", "PAYMENT_METHOD_ERROR", None):
            with self.subTest(outcome=outcome):
                case = seed.replace(self.case, mode="mixed", customer=True)
                q = FakeSquare(case, ("APPROVED",))
                q.o["customer_id"] = q.pay["p1"]["customer_id"] = "qa-customer"
                delegate = q.call

                def response(route, body=None, method=None):
                    if route == "payments" and body is not None:
                        self.assertEqual("qa-customer", body["customer_id"])
                        q.writes.append((route, body))
                        if outcome:
                            raise seed.SquareError("payments", 400, [outcome])
                        raise RuntimeError("Unclear payment outcome")
                    if route == "payments/p1/cancel":
                        q.writes.append((route, body))
                        q.pay["p1"]["status"] = "CANCELED"
                        return {"payment": copy.deepcopy(q.pay["p1"])}
                    return delegate(route, body, method)

                q.call = response
                entry = {"order_id": "o1", "actions": {"pay-1": {"id": "p1"}}}
                with self.assertRaises(RuntimeError):
                    resume(q, case, entry, request={"reference_id": "r1", "location_id": "l1", "customer_id": "qa-customer"})
                self.assertEqual(["payments", "payments/p1/cancel"] if outcome == "CARD_DECLINED" else ["payments"],
                                 [path for path, _ in q.writes])
                self.assertEqual("CANCELED" if outcome == "CARD_DECLINED" else "APPROVED", q.pay["p1"]["status"])
                self.assertIn("pay-2", entry["actions"])


class TransportAndReportTests(unittest.TestCase):
    def test_single_site_recovery_does_not_require_other_site_catalog_or_customer(self):
        with tempfile.TemporaryDirectory() as d:
            journal = Path(d) / "journal.json"
            case = next(c for c in seed.CASES if c.name == "smoke")
            site_name, expected_site = seed.LOCATIONS["PL"]
            merchant, app = seed.PRODUCTION_QA_MERCHANT, seed.PRODUCTION_QA_SEEDER_APP
            run = "recover"
            ref = f"FQA-{run}-PL-{seed.key(run, 'PL', case.name, 'reference')[:9]}"
            request = {"location_id": expected_site, "reference_id": ref}
            row = {"order_id": "order", "reference": ref, "order_request": request, "preview": {}, "staff_id": "staff",
                   "recipe_sha256": seed.digest([list(vars(case).values()), request, "staff"])}
            seed.save_journal(journal, {"PL:smoke": row, "_run": {"scope": {"locations": {"PL": expected_site},
                              "target": "qa", "run": run, "seeder_app": app, "merchant": merchant}}})
            args = SimpleNamespace(apply=True, target="qa", skip_case=[], period=None, run=run,
                                   location="PL", case="smoke", merchant_id=merchant, seeder_app_id=app)
            for supplied_site in (expected_site, "wrong-site"):
                square = seed.Square("qa", "synthetic")
                location = {"id": supplied_site, "name": site_name, "status": "ACTIVE", "currency": "GBP", "merchant_id": merchant}
                def read(route):
                    if route == "locations":
                        return {"locations": [location]}
                    if route == "orders/order":
                        return {"order": {"id": "order"}}
                    raise AssertionError(f"Unexpected prerequisite: {route}")
                with patch.object(square, "call", side_effect=read), patch.object(square, "enable_production_test_writes"), \
                        patch.object(seed, "execute_known_order") as execute:
                    if supplied_site == expected_site:
                        self.assertTrue(seed.recover_known_case(square, args, journal, [("PL", case)]))
                        execute.assert_called_once()
                    else:
                        with self.assertRaisesRegex(ValueError, "ID for"):
                            seed.recover_known_case(square, args, journal, [("PL", case)])
                        execute.assert_not_called()

    def test_reports_reject_wrong_location_overrefund_and_wrong_or_negative_link(self):
        base = {"order_id": "o", "payments": [{"id": "p", "status": "COMPLETED", "pence": 1200}],
                "refunds": [{"id": "r", "payment_id": "p", "status": "COMPLETED", "pence": 1200}]}
        self.assertEqual(0, seed.validate_report_records({"PL:x": base}))
        for key, updates in (("XX:x", {}), ("PL:x", {"order_request": {"location_id": "wrong"}}),
                             ("PL:x", {"refunds": [dict(base["refunds"][0], payment_id="other")]}),
                             ("PL:x", {"refunds": [dict(base["refunds"][0], pence=1201)]}),
                             ("PL:x", {"refunds": [dict(base["refunds"][0], pence=-200)]})):
            with self.subTest(key=key, updates=updates), self.assertRaisesRegex(ValueError, key):
                seed.validate_report_records({key: dict(base, **updates)})

    def test_customer_lookup_follows_empty_pages_and_rejects_late_duplicates(self):
        square = seed.Square("qa", "synthetic")
        row = {"id": "buyer", "reference_id": "BGL-QA-CUST-001"}
        with patch.object(square, "call", side_effect=[{"customers": [], "cursor": "a"}, {"customers": [row]}]):
            self.assertEqual("buyer", seed.load_qa_customer(square))
        with patch.object(square, "call", side_effect=[{"customers": [row], "cursor": "a"},
                                                       {"customers": [dict(row, id="another")]}]):
            with self.assertRaisesRegex(ValueError, "unique"):
                seed.load_qa_customer(square)

    def test_rate_limit_honors_delay_fallback_and_exhausted_budget(self):
        for header, wait_time in (("6", 6), ("invalid", 1), (None, 1), ("30", None)):
            with self.subTest(header=header):
                square = seed.Square("qa", "synthetic")
                error = urllib.error.HTTPError("https://connect.squareup.com", 429, "Rate limit", {"Retry-After": header}, io.BytesIO(b"{}"))
                with patch.object(square.opener, "open", side_effect=[error, io.BytesIO(b"{}")] ) as sent, patch.object(seed.time, "sleep") as wait:
                    if wait_time is None:
                        with self.assertRaisesRegex(seed.SquareError, "EXCEEDS_BUDGET"):
                            square.call("locations")
                        self.assertEqual(1, sent.call_count)
                        wait.assert_not_called()
                    else:
                        self.assertEqual({}, square.call("locations"))
                        wait.assert_called_once_with(wait_time)

    def test_historical_crosswalk_does_not_fall_back_to_newer_sku(self):
        square = seed.Square("qa", "synthetic")
        order = {"order": {"line_items": [{"catalog_object_id": "old", "catalog_version": 100},
                                         {"catalog_object_id": "newer", "catalog_version": 100}]}}
        def variation(oid, version, sku):
            return {"id": oid, "type": "ITEM_VARIATION", "version": version, "item_variation_data": {"sku": sku}}
        with patch.object(square, "call", return_value={"objects": [variation("old", 99, "old-sku"),
                                                                   variation("newer", 101, "new-sku")]}) as call:
            self.assertEqual({("old", 100): ("old-sku", 99)}, audit.historical_crosswalk(square, order))
            call.assert_called_once_with("catalog/batch-retrieve", {"catalog_version": 100, "object_ids": ["newer", "old"]})

    def test_payment_list_staleness_needs_exact_get_before_audit_accepts_it(self):
        c = seed.Case("split", "matrix", (), mode="split")
        pay = pm(1, c, "COMPLETED")
        orders = {"PL:split": {"id": "o1", "created_at": "2026-11-19T08:00:00Z"}}
        records = {"PL:split": {"reference": "r1", "payments": [{"id": "p1", "source": "CASH",
                    "status": "COMPLETED", "pence": 600}]}}
        square = seed.Square("qa", "synthetic")
        with patch.object(square, "pages", return_value=[dict(pay, status="APPROVED")]), \
                patch.object(square, "call", return_value={"payment": pay}) as get:
            self.assertEqual("COMPLETED", audit.fetch_payments(square, records, orders, {"PL": "l1"})["p1"]["status"])
            get.assert_called_once_with("payments/p1")
        with patch.object(square, "pages", return_value=[]), \
                patch.object(square, "call", return_value={"payment": dict(pay, order_id="unrelated")}):
            with self.assertRaisesRegex(ValueError, "order_id"):
                audit.fetch_payments(square, records, orders, {"PL": "l1"})

    def test_report_line_gross_already_discounted_without_double_subtraction(self):
        order = {"total_discount_money": seed.money(123), "discounts": [{"uid": "d1"}], "line_items": [{
            "uid": "line", "variation_total_price_money": seed.money(350), "modifiers": [{"total_price_money": seed.money(130)}],
            "gross_sales_money": seed.money(357), "total_money": seed.money(357), "total_discount_money": seed.money(123),
            "applied_discounts": [{"discount_uid": "d1", "applied_money": seed.money(123)}]}]}
        self.assertEqual({"line_total_pence": 357, "discount_pence": 123, "tax_pence": 0,
                          "gross_basis": {"extended_less_discount": 1}}, audit.reconcile_lines(order))

    def test_prod_write_credentials_require_merchant_app_and_required_scopes(self):
        merchant = seed.PRODUCTION_QA_MERCHANT
        app = seed.PRODUCTION_QA_SEEDER_APP
        for wrong in ({"merchant_id": "wrong"}, {"client_id": "wrong"}, {"scopes": ["ORDERS_READ"]}):
            square = seed.Square("qa", "synthetic", allow_mutations=True)
            status = {"merchant_id": merchant, "client_id": app, "scopes": list(seed.PRODUCTION_QA_SCOPES)}
            status.update(wrong)
            with patch.object(square, "call", return_value=status), self.assertRaises(ValueError):
                square.enable_production_test_writes(merchant, app)
            self.assertFalse(square.allow_mutations)
        square = seed.Square("qa", "synthetic", allow_mutations=True)
        with patch.object(square, "call", return_value={"merchant_id": merchant, "client_id": app,
                          "scopes": list(seed.PRODUCTION_QA_SCOPES)}) as call:
            square.enable_production_test_writes(merchant, app)
            call.assert_called_once_with("/oauth2/token/status", {})
        self.assertTrue(square.allow_mutations)

    def test_prod_write_allowlist_holds_cards_wrong_sites_unlinked_refunds_and_over_limit(self):
        cash = {"source_id": "CASH", "location_id": seed.LOCATIONS["PL"][1], "order_id": "order1",
                "reference_id": "FQA-run-PL-001", "autocomplete": False, "amount_money": seed.money(150),
                "cash_details": {"buyer_supplied_money": seed.money(150)}}
        seed.validate_production_mutation("payments", cash, "POST")
        for route, body in (("payments", dict(cash, source_id="cnon:card-nonce-ok")),
                            ("payments", dict(cash, location_id="other")),
                            ("payments", dict(cash, amount_money=seed.money(3001))),
                            ("refunds", {"unlinked": True, "amount_money": seed.money(150)}),
                            ("catalog/object", {})):
            with self.subTest(route=route), self.assertRaisesRegex(ValueError, "allowlist"):
                seed.validate_production_mutation(route, body, "POST")

    def test_redirect_is_rejected_regardless_of_destination(self):
        request = urllib.request.Request("https://connect.squareup.com/v2/locations", headers={"Authorization": "Bearer synthetic"})
        for target in ("https://example.invalid/", "http://connect.squareup.com/", "https://connect.squareup.com:444/",
                       "https://connect.squareup.com/other"):
            self.assertIsNone(seed.NoRedirect().redirect_request(request, None, 302, "redirect", {}, target))

    def test_non_json_http_error_keeps_method_status_and_hides_body(self):
        square = seed.Square("sandbox", "synthetic")
        error = urllib.error.HTTPError("https://example.invalid", 403, "Forbidden", {}, io.BytesIO(b"<secret>"))
        with patch.object(square.opener, "open", side_effect=error):
            with self.assertRaisesRegex(seed.SquareError, r"^GET locations: HTTP 403\s*$"):
                square.call("locations?cursor=hidden")

    def test_repeated_cursor_fails_before_yielding_repeated_rows_get_and_post(self):
        for filters in (None, {}):
            square = seed.Square("sandbox", "synthetic")
            with patch.object(square, "call", side_effect=[{"rows": [], "cursor": "a"}, {"rows": [1], "cursor": "b"},
                                                           {"rows": [2], "cursor": "b"}]):
                pages = square.pages("orders/search", "rows", filters)
                self.assertEqual(1, next(pages))
                with self.assertRaisesRegex(ValueError, "repeated pagination"):
                    next(pages)

    def test_filtered_report_counts_only_submitted_orders_and_rejects_duplicate_ids_globally(self):
        with tempfile.TemporaryDirectory() as d:
            path = Path(d) / "journal.json"
            cases = {"PL:smoke": {"order_id": "sample-o", "payments": [{"id": "t", "pence": 150, "status": "COMPLETED"}]},
                     "PL:queued": {"preview": {}}, "SH:smoke": {"order_id": "other-o"}}
            seed.save_journal(path, cases)
            out = io.StringIO()
            with contextlib.redirect_stdout(out):
                seed.summarize(path, "PL")
            self.assertIn("2 planned, 1 orders", out.getvalue())
            self.assertNotIn("Shoreditch", out.getvalue())
            self.assertIn("£1.50", out.getvalue())
            cases["SH:smoke"]["payments"] = [{"id": "t", "pence": 700, "status": "COMPLETED"}]
            seed.save_journal(path, cases)
            with self.assertRaisesRegex(ValueError, "duplicate"):
                seed.summarize(path, "PL", "smoke")

    def test_journal_lock_refuses_a_competing_lock(self):
        with tempfile.TemporaryDirectory() as d:
            path = Path(d) / "journal.json"
            with seed.journal_lock(path), self.assertRaisesRegex(ValueError, "locked"), seed.journal_lock(path):
                pass
            self.assertFalse(path.with_suffix(".lock").exists())

    def test_pricing_stock_and_manifest_matrix(self):
        data = {"pricing_type": "FIXED_PRICING", "price_money": seed.money(0), "location_overrides": [
            {"location_id": "v", "pricing_type": "VARIABLE_PRICING"}, {"location_id": "sold", "sold_out": True}]}
        variation = {"item_variation_data": data}
        self.assertTrue(seed.eligible_variation({}, variation, "available"))
        self.assertFalse(seed.eligible_variation({}, variation, "v"))
        self.assertFalse(seed.eligible_variation({}, variation, "sold"))
        data["sellable"] = False
        self.assertFalse(seed.eligible_variation({}, variation, "available"))
        self.assertEqual(40, sum(c.period == "matrix" for _, c in seed.all_cases("qa", True)))

    def test_automatic_discount_checks_its_own_money_id_and_line(self):
        c = next(c for c in seed.CASES if c.name == "bogo-positive")
        rule = {"uid": "d", "catalog_object_id": "catalog", "scope": "LINE_ITEM", "applied_money": seed.money(150)}
        quote = {"discounts": [rule], "total_discount_money": seed.money(150), "line_items": [
            {}, {"applied_discounts": [{"discount_uid": "d", "applied_money": seed.money(150)}]}]}
        square = seed.Square("sandbox", "synthetic")
        discounts = {c.expected_discount: [{"id": "catalog"}]}
        with patch.object(square, "call", return_value={"order": quote}):
            seed.calculate(square, c, {"location_id": "l"}, discounts)
            rule["applied_money"] = seed.money(0)
            with self.assertRaisesRegex(ValueError, "expected automatic discount"):
                seed.calculate(square, c, {"location_id": "l"}, discounts)
            rule.update(applied_money=seed.money(150), catalog_object_id="wrong")
            with self.assertRaisesRegex(ValueError, "expected automatic discount"):
                seed.calculate(square, c, {"location_id": "l"}, discounts)


if __name__ == "__main__":
    unittest.main()
