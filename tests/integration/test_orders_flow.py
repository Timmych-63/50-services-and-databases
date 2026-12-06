"""Order creation and inter-service flow (integration + persistence)."""

from conftest import (
    create_order,
    db_query,
    get_order,
    get_product,
    list_orders,
    order_count,
    product_stock,
)


def test_create_order_happy_path():
    product = get_product(1).json()  # SYN-LAMP-001, price 12.50
    stock_before = product["stockQuantity"]

    resp = create_order("alice", [{"productId": 1, "quantity": 2}])
    assert resp.status_code == 201, resp.text
    order = resp.json()

    assert order["status"] == "created"
    assert order["total"] == 2 * product["price"] == 25.00
    assert len(order["items"]) == 1
    item = order["items"][0]
    assert item["productId"] == 1
    assert item["sku"] == "SYN-LAMP-001"
    assert item["name"] == product["name"]
    assert item["unitPrice"] == product["price"]
    assert item["quantity"] == 2
    assert item["lineTotal"] == 25.00

    # Stock was reserved in the Catalog Service.
    assert product_stock(1) == stock_before - 2

    # The order is persisted in PostgreSQL.
    rows = db_query(
        """
        SELECT o.id, o.user_id, o.total, i.quantity, i.unit_price, i.line_total
        FROM orders.orders o
        JOIN orders.order_items i ON i.order_id = o.id
        JOIN orders.users u ON u.id = o.user_id
        WHERE o.id = %s AND u.username = 'alice'
        """,
        (order["id"],),
    )
    assert rows and rows[0][2] == 25.00 and rows[0][3] == 2 and rows[0][5] == 25.00


def test_created_order_is_retrievable_by_id():
    resp = create_order("bob", [{"productId": 3, "quantity": 4}])
    assert resp.status_code == 201
    order_id = resp.json()["id"]

    got = get_order("bob", order_id)
    assert got.status_code == 200
    assert got.json()["id"] == order_id
    assert got.json()["total"] == 4 * 3.20

    # Another user cannot see it.
    assert get_order("alice", order_id).status_code == 404


def test_list_orders_contains_created_order():
    resp = create_order("carol", [{"productId": 6, "quantity": 3}])
    assert resp.status_code == 201
    order_id = resp.json()["id"]

    orders = list_orders("carol")
    ids = [o["id"] for o in orders]
    assert order_id in ids
    created = next(o for o in orders if o["id"] == order_id)
    assert created["total"] == 3 * 4.50
    assert all(it["sku"] == "SYN-CBL-006" for it in created["items"])


def test_insufficient_stock_rejected_and_releases():
    product = get_product(5).json()  # Monitor, stock 10
    stock_before = product["stockQuantity"]

    too_many = create_order("alice", [{"productId": 5, "quantity": stock_before + 1}])
    assert too_many.status_code == 409
    assert too_many.json()["error"] == "insufficient_stock"
    # Stock untouched after rejection.
    assert product_stock(5) == stock_before

    # Exact remaining stock still works.
    exact = create_order("alice", [{"productId": 5, "quantity": stock_before}])
    assert exact.status_code == 201
    assert product_stock(5) == 0


def test_zero_stock_product_rejected():
    resp = create_order("alice", [{"productId": 8, "quantity": 1}])
    assert resp.status_code == 409
    assert resp.json()["error"] == "insufficient_stock"


def test_missing_product_returns_404_and_no_order_created():
    before = order_count()
    resp = create_order("alice", [{"productId": 999999, "quantity": 1}])
    assert resp.status_code == 404
    assert resp.json()["error"] == "product_not_found"
    assert order_count() == before


def test_multi_item_order_reserves_every_product():
    stock_lamp = product_stock(1)
    stock_mug = product_stock(2)

    resp = create_order("bob", [
        {"productId": 1, "quantity": 1},
        {"productId": 2, "quantity": 5},
    ])
    assert resp.status_code == 201, resp.text
    order = resp.json()
    assert order["total"] == 12.50 + 5 * 6.90
    assert {it["productId"] for it in order["items"]} == {1, 2}

    assert product_stock(1) == stock_lamp - 1
    assert product_stock(2) == stock_mug - 5
