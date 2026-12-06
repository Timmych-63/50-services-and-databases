"""Shared fixtures/helpers for the independent black-box test suite.

The suite talks to services over HTTP only (black-box) and may observe
PostgreSQL through a read-only account to verify persistence.
It never imports application code, so it can be used by RedBlue Lab as
an independent trusted test set.
"""

import os

import pytest
import requests

CATALOG_BASE = os.environ.get("CATALOG_BASE", "http://127.0.0.1:8081/api")
ORDER_BASE = os.environ.get("ORDER_BASE", "http://127.0.0.1:8082/api")
TEST_DB_DSN = os.environ.get("TEST_DB_DSN", "")            # read-only user tests_ro
TEST_DB_ADMIN_DSN = os.environ.get("TEST_DB_ADMIN_DSN", "")  # shop_admin, reset only
RESET_SQL_PATH = os.environ.get("RESET_SQL_PATH", "/sql/init/03_seed.sql")
SERVICE_KEY = os.environ.get("TEST_CATALOG_SERVICE_KEY", "order-svc-dev-key-001")

# Documented synthetic test tokens (see BASE_LOGIC.md). Not secrets.
TOKENS = {
    "alice": "alice-dev-token-2024",
    "bob": "bob-dev-token-2024",
    "carol": "carol-dev-token-2024",
}


def auth(token_name):
    return {"Authorization": f"Bearer {TOKENS[token_name]}"}


def get_product(product_id):
    return requests.get(f"{CATALOG_BASE}/products/{product_id}", timeout=10)


def list_products():
    resp = requests.get(f"{CATALOG_BASE}/products", timeout=10)
    assert resp.status_code == 200
    return resp.json()


def create_order(token_name, items, extra_fields=None):
    """POST /api/orders. Returns raw response."""
    payload = {"items": items}
    if extra_fields:
        payload.update(extra_fields)
    return requests.post(
        f"{ORDER_BASE}/orders",
        json=payload,
        headers={**auth(token_name), "Content-Type": "application/json"},
        timeout=30,
    )


def list_orders(token_name):
    resp = requests.get(f"{ORDER_BASE}/orders", headers=auth(token_name), timeout=10)
    assert resp.status_code == 200, f"list orders failed: {resp.status_code} {resp.text}"
    return resp.json()


def get_order(token_name, order_id):
    return requests.get(f"{ORDER_BASE}/orders/{order_id}", headers=auth(token_name), timeout=10)


@pytest.fixture(scope="session", autouse=True)
def _reset_before_suite():
    """The independent suite always starts from the deterministic seed state.
    This mirrors the documented docker flow:
      scripts/reset_testdata.ps1  ->  docker compose --profile test run --rm test-runner
    """
    if TEST_DB_ADMIN_DSN:
        reset_database()


def db_query(sql, params=None, admin=False):
    """Run a read-only query against PostgreSQL. Returns list of tuples.

    Returns None when no DB DSN is configured (DB assertions are skipped
    by callers in that case).
    """
    dsn = TEST_DB_ADMIN_DSN if admin else TEST_DB_DSN
    if not dsn:
        return None
    import psycopg2

    conn = psycopg2.connect(dsn)
    try:
        with conn.cursor() as cur:
            cur.execute(sql, params)
            return cur.fetchall() if cur.description else None
    finally:
        conn.close()


def reset_database():
    """Re-run the idempotent seed script (which starts with a TRUNCATE)."""
    assert TEST_DB_ADMIN_DSN, "TEST_DB_ADMIN_DSN is required for reset"
    with open(RESET_SQL_PATH, "r", encoding="utf-8") as fh:
        reset_sql = fh.read()
    import psycopg2

    conn = psycopg2.connect(TEST_DB_ADMIN_DSN)
    try:
        with conn.cursor() as cur:
            cur.execute(reset_sql)
        conn.commit()
    finally:
        conn.close()


def product_stock(product_id):
    rows = db_query(
        "SELECT stock_quantity FROM catalog.products WHERE id = %s", (product_id,)
    )
    assert rows, f"product {product_id} missing"
    return rows[0][0]


def order_count():
    rows = db_query("SELECT count(*) FROM orders.orders")
    return rows[0][0]
