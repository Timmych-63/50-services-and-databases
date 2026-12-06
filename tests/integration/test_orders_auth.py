"""Authentication contract of the Order Service (integration)."""

import requests

from conftest import ORDER_BASE, auth


def test_orders_require_auth():
    resp = requests.get(f"{ORDER_BASE}/orders", timeout=10)
    assert resp.status_code == 401
    assert resp.json()["error"] == "unauthorized"


def test_create_order_requires_auth():
    resp = requests.post(
        f"{ORDER_BASE}/orders",
        json={"items": [{"productId": 1, "quantity": 1}]},
        timeout=10,
    )
    assert resp.status_code == 401


def test_invalid_token_rejected():
    resp = requests.get(
        f"{ORDER_BASE}/orders",
        headers={"Authorization": "Bearer not-a-real-token"},
        timeout=10,
    )
    assert resp.status_code == 401


def test_non_bearer_scheme_rejected():
    resp = requests.get(
        f"{ORDER_BASE}/orders",
        headers={"Authorization": "Basic dXNlcjpwYXNz"},
        timeout=10,
    )
    assert resp.status_code == 401


def test_me_returns_username():
    resp = requests.get(f"{ORDER_BASE}/me", headers=auth("alice"), timeout=10)
    assert resp.status_code == 200
    body = resp.json()
    assert body["username"] == "alice"
    assert isinstance(body["userId"], int)
