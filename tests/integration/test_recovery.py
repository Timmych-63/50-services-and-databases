"""Recovery / reproducibility tests.

The seed script db/init/03_seed.sql is idempotent: it starts with
TRUNCATE ... RESTART IDENTITY, so re-running it restores the exact
initial state. These tests verify that the restored state is identical
and that repeating the same scenario produces the same result.
"""

from conftest import (
    TOKENS,
    create_order,
    db_query,
    get_order,
    list_products,
    list_orders,
    reset_database,
)

SEED_PRODUCTS = {
    "SYN-LAMP-001": 12.50,
    "SYN-MUG-002": 6.90,
    "SYN-NBK-003": 3.20,
    "SYN-KEY-004": 45.00,
    "SYN-MON-005": 149.99,
    "SYN-CBL-006": 4.50,
    "SYN-BAG-007": 29.90,
    "SYN-CLK-008": 18.75,
}


def _snapshot_products():
    return {p["sku"]: (p["price"], p["stockQuantity"]) for p in list_products()}


def _snapshot_orders():
    rows = db_query(
        """
        SELECT o.id, u.username, o.total,
               (SELECT count(*) FROM orders.order_items i WHERE i.order_id = o.id)
        FROM orders.orders o JOIN orders.users u ON u.id = o.user_id
        ORDER BY o.id
        """,
        admin=True,
    )
    # psycopg2 returns NUMERIC as Decimal; convert to float so that
    # comparisons with JSON literals are exact for 2-decimal values.
    return [(r[0], r[1], float(r[2]), r[3]) for r in rows]


def _run_scenario():
    """Creates a deterministic order and returns comparable values."""
    resp = create_order("alice", [
        {"productId": 1, "quantity": 1},   # lamp 12.50
        {"productId": 2, "quantity": 2},   # mug 6.90 x2
    ])
    assert resp.status_code == 201, resp.text
    order = resp.json()
    items = [(it["sku"], it["quantity"], it["unitPrice"], it["lineTotal"]) for it in order["items"]]
    return order["id"], order["total"], items


def test_restored_state_matches_seed():
    reset_database()

    products = _snapshot_products()
    assert len(products) == 8
    for sku, price in SEED_PRODUCTS.items():
        assert sku in products, f"seed product {sku} missing after restore"
        assert products[sku][0] == price

    orders = _snapshot_orders()
    assert len(orders) == 3, f"seed defines 3 orders, got {len(orders)}: {orders}"
    assert orders[0][1] == "alice", f"order 1 owner: {orders[0]}"
    assert orders[0][2] == 26.30, f"order 1 total: {orders[0]}"
    assert orders[0][3] == 2, f"order 1 item count: {orders[0]}"
    assert orders[1][1] == "alice" and orders[1][2] == 29.90 and orders[1][3] == 1, f"order 2: {orders[1]}"
    assert orders[2][1] == "bob" and orders[2][2] == 9.60 and orders[2][3] == 1, f"order 3: {orders[2]}"

    users = db_query("SELECT username FROM orders.users ORDER BY id", admin=True)
    assert [u[0] for u in users] == ["alice", "bob", "carol"]


def test_repeat_run_produces_identical_result():
    reset_database()
    first_products = _snapshot_products()
    first_id, first_total, first_items = _run_scenario()

    # Deterministic identity restart: after reset the new order gets id 4.
    assert first_id == 4, f"expected deterministic order id 4 after reset, got {first_id}"
    assert first_total == 26.30
    assert first_items == [
        ("SYN-LAMP-001", 1, 12.50, 12.50),
        ("SYN-MUG-002", 2, 6.90, 13.80),
    ]
    alice_orders = list_orders("alice")
    assert [o["id"] for o in alice_orders] == [1, 2, 4]

    # Restore again and repeat the exact same scenario.
    reset_database()
    second_products = _snapshot_products()
    second_id, second_total, second_items = _run_scenario()

    assert first_products == second_products, "product snapshot differs after restore"
    assert (second_id, second_total, second_items) == (first_id, first_total, first_items)
    assert second_id == 4

    # Seeded orders survive the restore with identical contents.
    orders = _snapshot_orders()
    assert orders[0][2] == 26.30 and orders[1][2] == 29.90 and orders[2][2] == 9.60
    # Isolation is preserved after restore: alice cannot see bob's seeded order 3.
    assert get_order("alice", 3).status_code == 404
    assert get_order("bob", 3).status_code == 200
    assert get_order("bob", 3).json()["total"] == 9.60
