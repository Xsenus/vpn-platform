#!/usr/bin/env python3
"""Run sanitized application-level checks against a real production 3x-ui panel."""

from __future__ import annotations

import argparse
import http.client
import json
import os
import sys
import urllib.error
import urllib.parse
import urllib.request
import uuid
import xml.etree.ElementTree as ET
from datetime import datetime, timezone
from pathlib import Path


CHECK_IDS = (
    "panel-connection",
    "inbound-sync",
    "node-ready",
    "order-create",
    "payment-webhook",
    "subscription-activated",
    "vpn-client-created",
    "access-uri-qr",
    "fail-closed-disabled-inbound",
)


class SmokeError(RuntimeError):
    pass


class NoRedirectHandler(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


HTTP = urllib.request.build_opener(NoRedirectHandler())
PANEL_NAME = "production-vps-3xui"


def request_text(base_url: str, path: str, *, method: str = "GET", token: str = "", body=None, accept="application/json"):
    headers = {"Accept": accept}
    data = None
    if token:
        headers["Authorization"] = f"Bearer {token}"
    if body is not None:
        headers["Content-Type"] = "application/json"
        data = json.dumps(body, separators=(",", ":")).encode("utf-8")
    request = urllib.request.Request(
        f"{base_url.rstrip('/')}/{path.lstrip('/')}",
        data=data,
        headers=headers,
        method=method,
    )
    try:
        with HTTP.open(request, timeout=45) as response:
            return response.read().decode("utf-8"), response.headers.get_content_type()
    except urllib.error.HTTPError as error:
        error.close()
        raise SmokeError(f"{method} {path} returned HTTP {error.code}") from None
    except (OSError, http.client.HTTPException, UnicodeError):
        raise SmokeError(f"{method} {path} failed while reading the response") from None


def request_json(base_url: str, path: str, **kwargs):
    raw, _ = request_text(base_url, path, **kwargs)
    if not raw.strip():
        return None, raw
    try:
        return json.loads(raw), raw
    except json.JSONDecodeError:
        raise SmokeError(f"{path} returned invalid JSON") from None


def find_named(items, name: str):
    return next((item for item in items if item.get("name") == name), None)


def panel_payload(panel_url: str, api_token: str, revision=None):
    payload = {
        "name": PANEL_NAME,
        "baseUrl": panel_url.rstrip("/") + "/",
        "login": "api-token",
        "password": api_token,
        "region": "production",
        "capacity": 5000,
        "sslVerificationMode": "Disabled",
        "apiVariant": "X3UiOfficial",
        "authenticationMode": "ApiToken",
        "autoCreateInbound": False,
        "defaultInboundTemplateJson": "{}",
    }
    if revision is not None:
        payload["revision"] = revision
        payload["status"] = "Active"
    return payload


def build_report(args, started_at: str, checks: dict[str, tuple[str, str]]):
    completed_at = datetime.now(timezone.utc).isoformat()
    parsed_panel_url = urllib.parse.urlsplit(args.panel_url)
    sanitized_panel_url = urllib.parse.urlunsplit(
        (parsed_panel_url.scheme, parsed_panel_url.netloc, "", "", "")
    )
    return {
        "reportId": f"vpn-live-smoke-{datetime.now(timezone.utc).strftime('%Y%m%d-%H%M%S')}",
        "environmentName": "production-vps",
        "apiBaseUrl": args.api_base_url.rstrip("/"),
        "adminWebUrl": args.admin_web_url.rstrip("/"),
        "x3uiPanelUrl": sanitized_panel_url,
        "smokeReportPath": str(Path(args.output).resolve()),
        "startedAt": started_at,
        "completedAt": completed_at,
        "releaseId": args.release_id,
        "operator": args.operator,
        "notes": "Application-level production VPS smoke. Evidence is sanitized; credentials, headers, cookies and VPN URIs are excluded.",
        "panelConnected": checks["panel-connection"][0] == "passed",
        "inboundSynced": checks["inbound-sync"][0] == "passed",
        "nodeReady": checks["node-ready"][0] == "passed",
        "productionProvisioningEnabled": checks["node-ready"][0] == "passed",
        "noSandboxFallback": checks["node-ready"][0] == "passed",
        "failClosedChecked": checks["fail-closed-disabled-inbound"][0] == "passed",
        "checks": [
            {"id": check_id, "status": checks[check_id][0], "evidence": checks[check_id][1]}
            for check_id in CHECK_IDS
        ],
    }


def login(api_url, email, password):
    auth, _ = request_json(
        api_url,
        "/api/auth/login",
        method="POST",
        body={"email": email, "password": password},
    )
    access_token = auth.get("accessToken") if isinstance(auth, dict) else None
    if not access_token:
        raise SmokeError("Login response did not contain an access token.")
    return access_token


def safe_service_url(value):
    try:
        url = urllib.parse.urlsplit(value)
        _ = url.port
    except ValueError:
        raise SmokeError("Acceptance URL is invalid.") from None
    if (
        not url.hostname or url.username is not None or url.query or url.fragment
        or (url.scheme != "https" and not (url.scheme == "http" and url.hostname in {"localhost", "127.0.0.1", "::1"}))
    ):
        raise SmokeError("Paid order verification requires HTTPS or loopback HTTP URLs without credentials, query or fragment.")
    return value.rstrip("/")


def evidence_id(value):
    try:
        return str(uuid.UUID(str(value)))
    except ValueError:
        raise SmokeError("Acceptance data did not contain a valid ID.") from None


def require_one(items, predicate, message):
    matches = [item for item in items if isinstance(item, dict) and predicate(item)] if isinstance(items, list) else []
    if len(matches) != 1:
        raise SmokeError(message)
    return matches[0]


def verify_paid_order(args, admin_token, panel_token, customer_password):
    api_url = args.api_base_url
    customer_token = login(api_url, args.customer_email, customer_password)

    def get(path, token=customer_token):
        return request_json(api_url, path, token=token)[0]

    version = get("/api/app-version/latest")
    latest = version.get("latestRelease") if isinstance(version, dict) else None
    if not isinstance(latest, dict) or latest.get("releaseId") != args.release_id:
        raise SmokeError("The deployed release does not match the requested acceptance release.")

    order_id = str(args.paid_order_id)
    order = require_one(get("/api/me/orders"), lambda x: x.get("id") == order_id,
                        "Order was not found in the test customer's cabinet.")
    if order.get("status") != "Completed" or not order.get("paidAt"):
        raise SmokeError("The requested order is not completed and paid.")
    payment = require_one(
        get("/api/me/payments"),
        lambda x: x.get("orderId") == order_id and x.get("status") == "Succeeded"
        and x.get("isActivationProcessed") is True and x.get("provider") == order.get("paymentProvider")
        and bool(x.get("providerPaymentId")) and bool(x.get("paidAt")),
        "The order does not have exactly one succeeded, processed payment.",
    )
    payment_id = evidence_id(payment.get("id"))
    user_id = evidence_id(payment.get("userId"))
    overview = get(f"/api/admin/users/{user_id}/overview", admin_token)
    if not isinstance(overview, dict):
        raise SmokeError("Admin account overview was unavailable for the test customer.")
    admin_payment = require_one(
        overview.get("payments"),
        lambda x: x.get("id") == payment_id and x.get("orderId") == order_id and bool(x.get("externalEventId")),
        "The test payment did not reference a provider event in the admin account overview.",
    )
    event = require_one(
        get("/api/admin/payment-webhook-events", admin_token),
        lambda x: x.get("paymentAttemptId") == payment_id and x.get("providerPaymentId") == payment["providerPaymentId"]
        and x.get("externalEventId") == admin_payment["externalEventId"]
        and x.get("status") == "Processed" and x.get("signatureValidated") is True,
        "No verified and processed provider webhook was found for this payment.",
    )
    event_id = evidence_id(event.get("id"))

    subscription = require_one(
        overview.get("subscriptions"),
        lambda x: x.get("lastPaymentId") == payment_id and x.get("status") == "Active",
        "No unique active subscription was linked to the payment.",
    )
    subscription_id = evidence_id(subscription.get("id"))
    access_id = evidence_id(subscription.get("currentAccessId"))
    node_id = evidence_id(subscription.get("currentServerId"))
    cabinet_subscription = require_one(
        get("/api/me/subscriptions"),
        lambda x: x.get("id") == subscription_id and x.get("status") == "Active"
        and x.get("currentAccessId") == access_id,
        "The paid subscription and access are not active in the test customer's cabinet.",
    )
    access = require_one(
        get("/api/me/accesses"),
        lambda x: x.get("id") == access_id and x.get("subscriptionId") == subscription_id
        and x.get("status") == "Active" and x.get("isTerminal") is False,
        "The paid subscription did not expose a usable VPN credential.",
    )
    access_uri = access.get("accessUri")
    if (
        not isinstance(access_uri, str) or not access_uri.startswith(("vless://", "vmess://", "trojan://"))
        or cabinet_subscription.get("accessUri") != access_uri
    ):
        raise SmokeError("The paid subscription did not expose a matching VPN URI.")
    qr, media_type = request_text(api_url, f"/api/me/accesses/{access_id}/qr", token=customer_token, accept="image/svg+xml")
    try:
        qr_valid = media_type == "image/svg+xml" and ET.fromstring(qr).tag == "{http://www.w3.org/2000/svg}svg"
    except ET.ParseError:
        qr_valid = False
    if not qr_valid:
        raise SmokeError("The cabinet QR endpoint did not return an SVG.")

    panel = require_one(
        get("/api/admin/vpn-panels", admin_token),
        lambda x: x.get("name") == PANEL_NAME and (x.get("baseUrl") or "").rstrip("/") == args.panel_url,
        "The production panel does not match the configured 3x-ui endpoint.",
    )
    panel_id = evidence_id(panel.get("id"))
    require_one(
        get("/api/admin/servers", admin_token),
        lambda x: x.get("id") == node_id and x.get("status") == "Ready" and x.get("healthStatus") == "Healthy"
        and x.get("isAvailableForNewUsers") is True and (x.get("region") or "").lower() not in {"", "sandbox"}
        and (x.get("panelBaseUrl") or "").rstrip("/") == args.panel_url,
        "The subscription is not linked to the ready production node for the configured panel.",
    )
    client = require_one(
        get(f"/api/admin/vpn-panels/{panel_id}/clients", admin_token),
        lambda x: x.get("subscriptionId") == subscription_id and x.get("userId") == user_id and x.get("enable") is True
        and x.get("vpnPanelId") == panel_id and x.get("configUri") == access_uri,
        "The paid subscription does not have a matching enabled client for the configured panel.",
    )
    client_id = evidence_id(client.get("id"))
    inbound = require_one(
        get(f"/api/admin/vpn-panels/{panel_id}/inbounds", admin_token),
        lambda x: x.get("id") == client.get("vpnInboundId") and x.get("isActive") is True,
        "The client did not use an active synchronized inbound.",
    )
    external_inbound_id = str(inbound.get("externalInboundId"))
    if not external_inbound_id.isascii() or not external_inbound_id.isdecimal():
        raise SmokeError("The synchronized inbound did not have a numeric 3x-ui ID.")
    remote, _ = request_json(args.panel_url, f"/panel/api/inbounds/get/{external_inbound_id}", token=panel_token)
    remote_inbound = remote.get("obj") if isinstance(remote, dict) and remote.get("success") is True else None
    if (
        not isinstance(remote_inbound, dict) or str(remote_inbound.get("id")) != external_inbound_id
        or remote_inbound.get("enable") is not True or remote_inbound.get("protocol") != inbound.get("protocol")
    ):
        raise SmokeError("3x-ui did not confirm the active synchronized inbound.")
    settings = remote_inbound.get("settings")
    if isinstance(settings, str):
        try:
            settings = json.loads(settings)
        except json.JSONDecodeError:
            raise SmokeError("3x-ui returned invalid inbound settings.") from None
    remote_uuid = client.get("uuid")
    remote_email = client.get("email")
    require_one(
        settings.get("clients") if isinstance(settings, dict) else None,
        lambda x: bool(remote_uuid) and bool(remote_email) and x.get("id") == remote_uuid
        and x.get("email") == remote_email and x.get("enable") is True,
        "The panel did not confirm the exact enabled VPN client.",
    )

    return {
        "panel-connection": ("passed", f"3x-ui bearer request reached the configured production panel {panel_id}."),
        "inbound-sync": ("passed", f"Synchronized inbound {evidence_id(inbound.get('id'))} matched an active 3x-ui inbound."),
        "node-ready": ("passed", f"Subscription used ready production node {node_id}."),
        "order-create": ("passed", f"Test customer has completed order {order_id}."),
        "payment-webhook": ("passed", f"Verified webhook {event_id} was processed for payment {payment_id}."),
        "subscription-activated": ("passed", f"Payment {payment_id} activated subscription {subscription_id}."),
        "vpn-client-created": ("passed", f"3x-ui confirmed enabled client {client_id} for subscription {subscription_id}."),
        "access-uri-qr": ("passed", f"Cabinet exposed matching URI and SVG QR for VPN access {access_id}."),
        "fail-closed-disabled-inbound": ("blocked", "Requires a separate test with an isolated inbound or node disabled."),
    }


def configure_panel(args, access_token, panel_token):

    panels, _ = request_json(args.api_base_url, "/api/admin/vpn-panels", token=access_token)
    existing = find_named(panels, PANEL_NAME)
    if existing:
        panel, _ = request_json(
            args.api_base_url,
            f"/api/admin/vpn-panels/{existing['id']}",
            method="PATCH",
            token=access_token,
            body=panel_payload(args.panel_url, panel_token, existing["revision"]),
        )
    else:
        panel, _ = request_json(
            args.api_base_url,
            "/api/admin/vpn-panels",
            method="POST",
            token=access_token,
            body=panel_payload(args.panel_url, panel_token),
        )

    panel_id = panel["id"]
    health, _ = request_json(
        args.api_base_url,
        f"/api/admin/vpn-panels/{panel_id}/test-connection",
        method="POST",
        token=access_token,
    )
    if str(health.get("status", "")).lower() not in {"healthy", "success"}:
        raise SmokeError("3x-ui connection check was not healthy.")

    sync, _ = request_json(
        args.api_base_url,
        f"/api/admin/vpn-panels/{panel_id}/sync",
        method="POST",
        token=access_token,
    )
    inbounds, _ = request_json(
        args.api_base_url,
        f"/api/admin/vpn-panels/{panel_id}/inbounds",
        token=access_token,
    )
    active = [item for item in inbounds if item.get("isActive") and item.get("protocol")]
    if not active:
        raise SmokeError("No active real 3x-ui inbound was synchronized.")

    api_host = urllib.parse.urlsplit(args.api_base_url).hostname or ""
    if not api_host:
        raise SmokeError("Production API URL did not contain a public hostname.")
    node, _ = request_json(
        args.api_base_url,
        f"/api/admin/vpn-panels/{panel_id}/adopt-ready-node",
        method="POST",
        token=access_token,
        body={
            "publicHostname": api_host,
            "publicPort": int(active[0]["port"]),
            "country": "RU",
            "datacenter": "production-vps",
        },
    )
    if (
        node.get("status") != "Ready"
        or node.get("healthStatus") != "Healthy"
        or not node.get("isAvailableForNewUsers")
        or node.get("region") == "sandbox"
        or node.get("publicHostname") != api_host
    ):
        raise SmokeError("Adopted VPN node did not satisfy the production Ready contract.")
    servers, _ = request_json(args.api_base_url, "/api/admin/servers", token=access_token)
    persisted_node = next((item for item in servers if item.get("id") == node.get("id")), None)
    if not persisted_node or persisted_node.get("status") != "Ready" or not persisted_node.get("isAvailableForNewUsers"):
        raise SmokeError("Admin readiness did not expose the adopted VPN node as Ready and allocatable.")

    sanitized_panel, panel_raw = request_json(
        args.api_base_url,
        f"/api/admin/vpn-panels/{panel_id}",
        token=access_token,
    )
    if panel_token in panel_raw or any(key.lower() in {"password", "encryptedpassword"} for key in sanitized_panel):
        raise SmokeError("VPN panel API response exposed a secret field or token.")

    checks = {
        check_id: ("blocked", "Requires a real paid order and production provisioning acceptance run.")
        for check_id in CHECK_IDS
    }
    checks["panel-connection"] = (
        "passed",
        f"Application health-check succeeded for panel {panel_id}; API response omitted credentials.",
    )
    checks["inbound-sync"] = (
        "passed",
        f"Application sync run {sync.get('id', 'completed')} imported {len(active)} active inbound(s).",
    )
    checks["node-ready"] = (
        "passed",
        f"Admin readiness exposed production node {node['id']} as Ready/Healthy with allocation enabled.",
    )
    return checks


def run(args):
    started_at = datetime.now(timezone.utc).isoformat()
    admin_password = os.environ.get("PRODUCTION_ACCEPTANCE_ADMIN_PASSWORD", "")
    panel_token = os.environ.get("X3UI_API_TOKEN", "")
    if len(admin_password) < 16 or not panel_token:
        raise SmokeError("Required acceptance credentials are missing.")

    if args.paid_order_id:
        args.api_base_url = safe_service_url(args.api_base_url)
        args.admin_web_url = safe_service_url(args.admin_web_url)
        args.panel_url = safe_service_url(args.panel_url)
        customer_password = os.environ.get("PRODUCTION_ACCEPTANCE_CUSTOMER_PASSWORD", "")
        if not customer_password:
            raise SmokeError("The test customer password is missing.")
        admin_token = login(args.api_base_url, args.admin_email, admin_password)
        checks = verify_paid_order(args, admin_token, panel_token, customer_password)
    else:
        admin_token = login(args.api_base_url, args.admin_email, admin_password)
        checks = configure_panel(args, admin_token, panel_token)

    report = build_report(args, started_at, checks)
    output = Path(args.output)
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(report, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    return report


def parse_args(argv=None):
    parser = argparse.ArgumentParser()
    parser.add_argument("--api-base-url", required=True)
    parser.add_argument("--admin-web-url", required=True)
    parser.add_argument("--panel-url", required=True)
    parser.add_argument("--admin-email", required=True)
    parser.add_argument("--release-id", required=True)
    parser.add_argument("--operator", required=True)
    parser.add_argument("--output", required=True)
    parser.add_argument("--paid-order-id", type=uuid.UUID, help="Verify an existing, completed test order without changing VPN settings.")
    parser.add_argument("--customer-email", help="Email of the test account that owns the paid order.")
    args = parser.parse_args(argv)
    if bool(args.paid_order_id) != bool(args.customer_email):
        parser.error("--paid-order-id and --customer-email must be supplied together")
    return args


def main(argv=None):
    try:
        report = run(parse_args(argv))
        passed = sum(check["status"] == "passed" for check in report["checks"])
        print(f"production VPN smoke completed: {passed}/{len(report['checks'])} checks passed")
        return 0
    except SmokeError as error:
        print(f"production VPN smoke failed: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
