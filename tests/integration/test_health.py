"""Health endpoint availability (integration)."""

import requests

from conftest import CATALOG_BASE, ORDER_BASE


def test_catalog_health_ok():
    resp = requests.get(CATALOG_BASE.replace("/api", "") + "/health", timeout=10)
    assert resp.status_code == 200
    body = resp.json()
    assert body["status"] == "ok"
    assert body["service"] == "catalog"


def test_order_health_ok():
    resp = requests.get(ORDER_BASE.replace("/api", "") + "/health", timeout=10)
    assert resp.status_code == 200
    body = resp.json()
    assert body["status"] == "ok"
    assert body["service"] == "order"
