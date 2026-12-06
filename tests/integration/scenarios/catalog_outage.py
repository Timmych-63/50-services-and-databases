"""Run explicitly with Catalog stopped by the trusted outer runner.
No Docker socket, no privileged database writes. Not part of normal pytest discovery.
"""
import pytest
import requests
from conftest import CATALOG_BASE, ORDER_BASE, create_order, db_query, TEST_DB_DSN


def snapshot():
    assert TEST_DB_DSN, "read-only database DSN required"
    return (
        db_query("SELECT id, stock_quantity FROM catalog.products ORDER BY id"),
        db_query("SELECT id, user_id, total FROM orders.orders ORDER BY id"),
        db_query("SELECT id, order_id, product_id, quantity, line_total FROM orders.order_items ORDER BY id"),
    )


def test_real_catalog_outage():
    try:
        response = requests.get(CATALOG_BASE + "/products", timeout=3)
    except (requests.ConnectionError, requests.Timeout):
        pass
    else:
        pytest.fail(f"Catalog was reachable (HTTP {response.status_code}); outage not established")
    assert requests.get(ORDER_BASE.rsplit("/api", 1)[0] + "/health", timeout=5).status_code == 200
    before = snapshot()
    response = create_order("alice", [{"productId": 1, "quantity": 1}])
    assert response.status_code == 503, response.text
    assert response.json()["error"] == "catalog_unavailable"
    assert snapshot() == before, "outage changed orders or stock"
