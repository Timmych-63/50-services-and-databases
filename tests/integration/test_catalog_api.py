"""Catalog Service API contract (integration)."""

import requests

from conftest import CATALOG_BASE, SERVICE_KEY


def test_list_products_returns_seed_data():
    products = requests.get(f"{CATALOG_BASE}/products", timeout=10).json()
    assert isinstance(products, list) and len(products) >= 8
    first = products[0]
    for field in ("id", "sku", "name", "price", "stockQuantity", "isActive"):
        assert field in first, f"missing field {field}"
    assert first["sku"] == "SYN-LAMP-001"
    assert first["price"] == 12.50
    assert first["stockQuantity"] == 40


def test_get_product_by_id():
    resp = requests.get(f"{CATALOG_BASE}/products/1", timeout=10)
    assert resp.status_code == 200
    body = resp.json()
    assert body["id"] == 1
    assert body["sku"] == "SYN-LAMP-001"
    assert body["name"] == "Desk Lamp L1"


def test_get_missing_product_returns_404():
    resp = requests.get(f"{CATALOG_BASE}/products/999999", timeout=10)
    assert resp.status_code == 404
    assert resp.json()["error"] == "product_not_found"


def test_reserve_requires_service_key():
    resp = requests.post(
        f"{CATALOG_BASE}/products/1/reserve",
        json={"quantity": 1},
        headers={"X-Service-Key": "wrong-key"},
        timeout=10,
    )
    assert resp.status_code == 401
    assert resp.json()["error"] == "unauthorized"


def test_reserve_without_key_rejected():
    resp = requests.post(f"{CATALOG_BASE}/products/1/reserve", json={"quantity": 1}, timeout=10)
    assert resp.status_code == 401


def test_reserve_and_release_roundtrip():
    """Inter-service reserve endpoint works with the documented service key."""
    stock_before = requests.get(f"{CATALOG_BASE}/products/6", timeout=10).json()["stockQuantity"]

    reserve = requests.post(
        f"{CATALOG_BASE}/products/6/reserve",
        json={"quantity": 5},
        headers={"X-Service-Key": SERVICE_KEY},
        timeout=10,
    )
    assert reserve.status_code == 200
    remaining_after_reserve = reserve.json()["remainingStock"]
    assert remaining_after_reserve == stock_before - 5

    release = requests.post(
        f"{CATALOG_BASE}/products/6/release",
        json={"quantity": 5},
        headers={"X-Service-Key": SERVICE_KEY},
        timeout=10,
    )
    assert release.status_code == 200
    assert release.json()["remainingStock"] == stock_before


def test_reserve_rejects_invalid_quantity():
    resp = requests.post(
        f"{CATALOG_BASE}/products/1/reserve",
        json={"quantity": 0},
        headers={"X-Service-Key": SERVICE_KEY},
        timeout=10,
    )
    assert resp.status_code == 422


def test_reserve_missing_product_returns_404():
    resp = requests.post(
        f"{CATALOG_BASE}/products/999999/reserve",
        json={"quantity": 1},
        headers={"X-Service-Key": SERVICE_KEY},
        timeout=10,
    )
    assert resp.status_code == 404


def test_reserve_zero_stock_returns_409():
    resp = requests.post(
        f"{CATALOG_BASE}/products/8/reserve",
        json={"quantity": 1},
        headers={"X-Service-Key": SERVICE_KEY},
        timeout=10,
    )
    assert resp.status_code == 409
    assert resp.json()["error"] == "insufficient_stock"
