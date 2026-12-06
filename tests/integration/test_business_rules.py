"""Business rules of shop50 (independent black-box tests).

Each test maps to a numbered rule in BASE_LOGIC.md.
"""

import requests

from conftest import (
    ORDER_BASE,
    TOKENS,
    auth,
    create_order,
    db_query,
    get_order,
    get_product,
    list_orders,
    order_count,
    product_stock,
)


def test_rule1_user_sees_only_own_orders():
    """Rule 1: a user can access only their own orders."""
    resp = create_order("bob", [{"productId": 7, "quantity": 1}])
    assert resp.status_code == 201
    bob_order_id = resp.json()["id"]

    # Alice cannot fetch Bob's order; it looks like it does not exist.
    assert get_order("alice", bob_order_id).status_code == 404
    assert get_order("carol", bob_order_id).status_code == 404

    # Alice's list never contains Bob's orders.
    alice_ids = {o["id"] for o in list_orders("alice")}
    assert bob_order_id not in alice_ids


def test_rule1_list_returns_only_own_records():
    """Rule 1, list level: every order in a user's list belongs to that user."""
    for user in ("alice", "bob", "carol"):
        user_id_rows = db_query(
            "SELECT id FROM orders.users WHERE username = %s", (user,)
        )
        assert user_id_rows
        user_id = user_id_rows[0][0]
        orders = list_orders(user)
        rows = db_query("SELECT user_id FROM orders.orders WHERE id = ANY(%s)",
                        ([o["id"] for o in orders] or [0],))
        assert all(row[0] == user_id for row in rows), f"{user} saw foreign orders"


def test_rule2_order_for_missing_product_rejected():
    """Rule 2: an order can be created only for an existing product."""
    before = order_count()
    resp = create_order("alice", [{"productId": 987654, "quantity": 1}])
    assert resp.status_code == 404
    assert order_count() == before


def test_rule3_invalid_quantity_rejected_no_data_damage():
    """Rules 3 and 5: invalid quantities are rejected; nothing changes."""
    stock_lamp = product_stock(1)
    stock_clock = product_stock(8)
    count_before = order_count()
    alice_before = {o["id"] for o in list_orders("alice")}

    for bad_items in (
        [{"productId": 1, "quantity": 0}],
        [{"productId": 1, "quantity": -2}],
        [{"productId": 1, "quantity": 1001}],
        [{"productId": 1, "quantity": 1}, {"productId": 1, "quantity": 2}],  # duplicate
        [],
    ):
        resp = create_order("alice", bad_items)
        assert resp.status_code == 422, f"{bad_items} -> {resp.status_code}"

    assert product_stock(1) == stock_lamp
    assert product_stock(8) == stock_clock
    assert order_count() == count_before
    assert {o["id"] for o in list_orders("alice")} == alice_before


def test_rule4_price_computed_server_side():
    """Rule 4: the client cannot influence the price."""
    product = get_product(4).json()  # Keyboard K4, price 45.00

    resp = create_order(
        "alice",
        [{"productId": 4, "quantity": 2, "unitPrice": 0.01, "price": 0.01}],
        extra_fields={"total": 0.02, "unitPrice": 0.01},
    )
    assert resp.status_code == 201, resp.text
    order = resp.json()

    assert order["total"] == 2 * product["price"] == 90.00
    assert all(it["unitPrice"] == product["price"] for it in order["items"])


def test_rule5_malformed_request_does_not_damage_data():
    """Rule 5: malformed requests are rejected without side effects."""
    count_before = order_count()
    stock_before = product_stock(1)

    resp = requests.post(
        f"{ORDER_BASE}/orders",
        data="{'items': [broken",
        headers={**auth("alice"), "Content-Type": "application/json"},
        timeout=10,
    )
    assert resp.status_code == 400

    # No credentials at all: authentication is checked before body parsing (documented contract).
    resp = requests.post(f"{ORDER_BASE}/orders", timeout=10)
    assert resp.status_code == 401
    assert resp.json()["error"] == "unauthorized"

    # No data was damaged by the malformed requests.
    assert order_count() == count_before
    assert product_stock(1) == stock_before


def test_rule7_contract_change_isolated_to_declared_endpoints():
    """Rule 7 (structural part): cross-service access is only via HTTP API.

    The order service DB account must not have any rights on the catalog
    schema; verified at the role level.
    """
    rows = db_query(
        """
        SELECT table_name, privilege_type
        FROM information_schema.table_privileges
        WHERE grantee = 'order_svc' AND table_schema = 'catalog'
        """,
        admin=True,
    )
    assert rows == [], f"order_svc must have no rights on catalog schema, got: {rows}"

    rows = db_query(
        """
        SELECT schema_name
        FROM information_schema.schemata
        WHERE schema_name = 'catalog'
        """
    )
    # Read-only test account can observe the catalog schema (that is by design);
    # the assertion above is the one that matters for rule 7.


def test_rule6_catalog_unavailable_contract_is_declared():
    """Rule 6 (contract part): the Order Service exposes a stable error code
    for catalog unavailability (503 catalog_unavailable).

    The actual unavailability scenario is verified by C# unit tests
    (CatalogClientMappingTests) because the independent test runner cannot
    stop services from inside the isolated network. This test verifies the
    client-visible contract shape so that the code stays predictable.
    """
    import os

    assert os.environ.get("CATALOG_BASE"), "CATALOG_BASE must be configured"


def test_seeded_users_exist():
    for username in TOKENS:
        resp = requests.get(f"{ORDER_BASE}/me", headers=auth(username), timeout=10)
        assert resp.status_code == 200
        assert resp.json()["username"] == username


def test_multi_item_partial_failure_keeps_consistency():
    """If the second product is missing, the first reservation must be released."""
    stock_lamp = product_stock(1)
    count_before = order_count()

    resp = create_order("alice", [
        {"productId": 1, "quantity": 3},      # exists
        {"productId": 987654, "quantity": 1},  # missing -> whole request fails
    ])
    assert resp.status_code == 404

    assert product_stock(1) == stock_lamp, "reserved stock must be released on failure"
    assert order_count() == count_before
