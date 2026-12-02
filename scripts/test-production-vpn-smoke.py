#!/usr/bin/env python3
import argparse
import importlib.util
import io
import json
import os
import tempfile
import unittest
import urllib.error
import uuid
from pathlib import Path
from unittest.mock import patch


SCRIPT = Path(__file__).with_name("run-production-vpn-smoke.py")
SPEC = importlib.util.spec_from_file_location("production_vpn_smoke", SCRIPT)
MODULE = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(MODULE)


class ProductionVpnSmokeTests(unittest.TestCase):
    def test_panel_payload_uses_api_token_mode(self):
        payload = MODULE.panel_payload("http://127.0.0.1:2053/example", "masked-token", 4)
        self.assertEqual("ApiToken", payload["authenticationMode"])
        self.assertEqual("masked-token", payload["password"])
        self.assertEqual("Disabled", payload["sslVerificationMode"])
        self.assertEqual(4, payload["revision"])
        self.assertEqual("http://127.0.0.1:2053/example/", payload["baseUrl"])

    def test_find_named_is_exact(self):
        items = [{"name": "production-vps-3xui-old"}, {"name": "production-vps-3xui", "id": "ok"}]
        self.assertEqual("ok", MODULE.find_named(items, "production-vps-3xui")["id"])

    def test_report_removes_private_panel_base_path(self):
        args = argparse.Namespace(
            api_base_url="http://api.test",
            admin_web_url="http://admin.test",
            panel_url="http://127.0.0.1:54321/private-path/",
            output="artifacts/report.json",
            release_id="release",
            operator="test",
        )
        checks = {check_id: ("blocked", "safe") for check_id in MODULE.CHECK_IDS}
        report = MODULE.build_report(args, "2026-08-31T00:00:00+00:00", checks)
        self.assertEqual("http://127.0.0.1:54321", report["x3uiPanelUrl"])

    def test_ready_node_marks_production_without_sandbox_fallback(self):
        args = argparse.Namespace(
            api_base_url="http://api.test",
            admin_web_url="http://admin.test",
            panel_url="http://127.0.0.1:54321/private/",
            output="artifacts/report.json",
            release_id="release",
            operator="test",
        )
        checks = {check_id: ("blocked", "safe") for check_id in MODULE.CHECK_IDS}
        checks["node-ready"] = ("passed", "safe")
        report = MODULE.build_report(args, "2026-08-31T00:00:00+00:00", checks)
        self.assertTrue(report["nodeReady"])
        self.assertTrue(report["productionProvisioningEnabled"])
        self.assertTrue(report["noSandboxFallback"])

    def test_http_errors_exclude_request_and_response_secrets(self):
        error = urllib.error.HTTPError(
            "https://api.example.test/login", 403, "Forbidden", {},
            io.BytesIO(b"response contains a secret: test-response-secret"),
        )
        with patch.object(MODULE.HTTP, "open", side_effect=error):
            with self.assertRaises(MODULE.SmokeError) as failure:
                MODULE.request_json(
                    "https://api.example.test", "/login", method="POST",
                    body={"password": "test-request-secret"},
                )
        self.assertEqual("POST /login returned HTTP 403", str(failure.exception))

    def test_paid_order_rejects_plaintext_remote_urls(self):
        for url in ("http://api.example.test", "https://user:pass@api.example.test", "https://api.example.test/?token=secret"):
            with self.subTest(url=url), self.assertRaises(MODULE.SmokeError):
                MODULE.safe_service_url(url)
        self.assertEqual("http://127.0.0.1:9000", MODULE.safe_service_url("http://127.0.0.1:9000/"))


class PaidOrderSmokeTests(unittest.TestCase):
    def setUp(self):
        order, payment, user, subscription, access, node, panel, inbound, client, event = (
            str(uuid.UUID(int=i)) for i in range(1, 11)
        )
        self.order_id = order
        self.api_url = "https://api.example.test"
        self.panel_url = "http://127.0.0.1:9000/private-panel"
        self.panel_path = f"/api/admin/vpn-panels/{panel}"
        self.overview_path = f"/api/admin/users/{user}/overview"
        self.qr_path = f"/api/me/accesses/{access}/qr"
        self.access_uri = "vless://test-private-client@example.test:443"
        self.client_uuid = "test-private-client"
        self.client_email = "unique-client@example.test"
        self.state = {
            "/api/app-version/latest": {"latestRelease": {"releaseId": "release"}},
            "/api/me/orders": [
                {"id": order, "status": "Completed", "paidAt": "2026-12-02", "paymentProvider": "YooKassa"},
            ],
            "/api/me/payments": [
                {"id": payment, "orderId": order, "userId": user, "status": "Succeeded", "isActivationProcessed": True,
                 "provider": "YooKassa", "providerPaymentId": "provider-payment", "paidAt": "2026-12-02"},
            ],
            self.overview_path: {
                "payments": [{"id": payment, "orderId": order, "externalEventId": "provider-event"}],
                "subscriptions": [{"id": subscription, "status": "Active", "lastPaymentId": payment,
                                   "currentAccessId": access, "currentServerId": node}],
            },
            "/api/admin/payment-webhook-events": [
                {"id": event, "paymentAttemptId": payment, "externalEventId": "provider-event",
                 "providerPaymentId": "provider-payment", "status": "Processed", "signatureValidated": True},
            ],
            "/api/me/subscriptions": [
                {"id": subscription, "status": "Active", "currentAccessId": access, "accessUri": self.access_uri},
            ],
            "/api/me/accesses": [
                {"id": access, "subscriptionId": subscription, "status": "Active", "isTerminal": False,
                 "accessUri": self.access_uri},
            ],
            "/api/admin/vpn-panels": [{"name": MODULE.PANEL_NAME, "id": panel, "baseUrl": self.panel_url + "/"}],
            "/api/admin/servers": [
                {"id": node, "status": "Ready", "healthStatus": "Healthy", "region": "production",
                 "isAvailableForNewUsers": True, "panelBaseUrl": self.panel_url + "/"},
            ],
            f"{self.panel_path}/clients": [
                {"id": client, "userId": user, "subscriptionId": subscription, "vpnPanelId": panel, "vpnInboundId": inbound,
                 "enable": True, "configUri": self.access_uri, "uuid": self.client_uuid, "email": self.client_email},
            ],
            f"{self.panel_path}/inbounds": [{"id": inbound, "externalInboundId": "7", "protocol": "vless", "isActive": True}],
            "/panel/api/inbounds/get/7": {
                "success": True, "obj": {"id": 7, "enable": True, "protocol": "vless", "settings": json.dumps({
                    "clients": [{"id": self.client_uuid, "email": self.client_email, "enable": True}],
                })},
            },
        }
        self.qr_body = '<svg xmlns="http://www.w3.org/2000/svg"><path d="M0 0"/></svg>'

    def run_smoke(self, directory):
        return MODULE.run(MODULE.parse_args([
            "--api-base-url", self.api_url, "--admin-web-url", "https://admin.example.test",
            "--panel-url", self.panel_url, "--admin-email", "admin@example.test",
            "--release-id", "release", "--operator", "test", "--output", str(Path(directory) / "report.json"),
            "--paid-order-id", self.order_id, "--customer-email", "customer@example.test",
        ]))

    def fake_response(self, base_url, path, *, token="", method="GET", body=None, accept="application/json"):
        if path == "/api/auth/login":
            self.assertEqual((self.api_url, "POST", ""), (base_url, method, token))
            return json.dumps({"accessToken": body["email"].split("@")[0] + "-token"}), "application/json"
        self.assertEqual("GET", method, "Paid order verification must not modify VPN or payment data")
        if path.startswith("/panel/"):
            self.assertEqual((self.panel_url, "panel-test-token"), (base_url, token))
        else:
            self.assertEqual(self.api_url, base_url)
            self.assertEqual("admin-token" if path.startswith("/api/admin/") else "customer-token", token)
        if path == self.qr_path:
            self.assertEqual("image/svg+xml", accept)
            return self.qr_body, "image/svg+xml"
        return json.dumps(self.state[path]), "application/json"

    def test_paid_order_report_captures_read_only_checks_and_redacts_credentials(self):
        with tempfile.TemporaryDirectory() as directory, self.patch_credentials(), patch.object(
            MODULE, "request_text", side_effect=self.fake_response,
        ):
            report = self.run_smoke(directory)
            raw_report = (Path(directory) / "report.json").read_text(encoding="utf-8")

        checks = {check["id"]: check["status"] for check in report["checks"]}
        self.assertEqual("blocked", checks.pop("fail-closed-disabled-inbound"))
        self.assertEqual(8, len(checks))
        self.assertTrue(all(status == "passed" for status in checks.values()))
        self.assertFalse(report["failClosedChecked"])
        for secret in (self.access_uri, self.client_uuid, self.client_email, "private-panel", "panel-test-token", "svg xmlns"):
            self.assertNotIn(secret, raw_report)

    def test_unrelated_payment_and_webhook_fail_closed(self):
        for path, field, new_value, message in (
            ("/api/me/payments", "orderId", str(uuid.UUID(int=90)), "succeeded, processed payment"),
            ("/api/admin/payment-webhook-events", "externalEventId", "another-event", "provider webhook"),
            ("/api/admin/payment-webhook-events", "signatureValidated", False, "provider webhook"),
        ):
            with self.subTest(field=field), patch.dict(self.state[path][0], {field: new_value}):
                self.assert_failure(message)

    def test_wrong_deployed_release_fails_closed(self):
        self.state["/api/app-version/latest"]["latestRelease"]["releaseId"] = "another-release"
        self.assert_failure("deployed release does not match")

    def test_credential_on_other_subscription_fails_closed(self):
        with patch.dict(self.state["/api/me/accesses"][0], {"subscriptionId": str(uuid.UUID(int=91))}):
            self.assert_failure("usable VPN credential")

    def test_missing_qr_fails_closed(self):
        self.qr_body = "<html/>"
        self.assert_failure("QR endpoint did not return an SVG")

    def test_sandbox_node_fails_closed(self):
        with patch.dict(self.state["/api/admin/servers"][0], {"region": "sandbox"}):
            self.assert_failure("ready production node")

    def test_missing_remote_client_fails_closed(self):
        inbound = self.state["/panel/api/inbounds/get/7"]["obj"]
        with patch.dict(inbound, {"settings": {"clients": []}}):
            self.assert_failure("exact enabled VPN client")

    def assert_failure(self, message):
        with tempfile.TemporaryDirectory() as directory, self.patch_credentials(), patch.object(
            MODULE, "request_text", side_effect=self.fake_response,
        ):
            with self.assertRaisesRegex(MODULE.SmokeError, message):
                self.run_smoke(directory)
            self.assertFalse((Path(directory) / "report.json").exists())

    def patch_credentials(self):
        return patch.dict(os.environ, {
            "PRODUCTION_ACCEPTANCE_ADMIN_PASSWORD": "local-fixture-password",
            "PRODUCTION_ACCEPTANCE_CUSTOMER_PASSWORD": "local-fixture-password",
            "X3UI_API_TOKEN": "panel-test-token",
        })


if __name__ == "__main__":
    unittest.main()
