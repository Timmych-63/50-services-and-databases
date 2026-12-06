-- ============================================================
-- 03_seed.sql — synthetic seed data AND the reset/restore script.
--
-- The script starts with a controlled reset (TRUNCATE ...
-- RESTART IDENTITY), so it is safe to re-run at any time to
-- restore the initial test state deterministically:
--   docker compose exec -T postgres psql -U shop_admin -d shopdb \
--       -f /sql/init/03_seed.sql
--
-- All data is synthetic. Tokens listed in BASE_LOGIC.md are
-- documented synthetic test credentials, not secrets.
-- ============================================================

TRUNCATE orders.order_items, orders.orders, orders.users RESTART IDENTITY CASCADE;
TRUNCATE catalog.products RESTART IDENTITY CASCADE;

-- ------------------------------------------------------------
-- Products (8 items). SYN-CLK-008 deliberately has zero stock
-- for negative scenarios.
-- ------------------------------------------------------------
INSERT INTO catalog.products (sku, name, description, price, stock_quantity, is_active) VALUES
    ('SYN-LAMP-001', 'Desk Lamp L1',    'Synthetic test product (not a real product)',  12.50,  40, TRUE),
    ('SYN-MUG-002',  'Ceramic Mug M2',  'Synthetic test product (not a real product)',   6.90, 120, TRUE),
    ('SYN-NBK-003',  'Notebook N3',     'Synthetic test product (not a real product)',   3.20, 300, TRUE),
    ('SYN-KEY-004',  'Keyboard K4',     'Synthetic test product (not a real product)',  45.00,  25, TRUE),
    ('SYN-MON-005',  'Monitor 24in M5', 'Synthetic test product (not a real product)', 149.99,  10, TRUE),
    ('SYN-CBL-006',  'USB Cable C6',    'Synthetic test product (not a real product)',   4.50, 500, TRUE),
    ('SYN-BAG-007',  'Backpack B7',     'Synthetic test product (not a real product)',  29.90,  35, TRUE),
    ('SYN-CLK-008',  'Wall Clock W8',   'Synthetic test product (zero stock for negative scenarios)', 18.75, 0, TRUE);

-- ------------------------------------------------------------
-- Test users. token_hash = SHA-256 hex of the documented token.
--   alice -> 'alice-dev-token-2024'
--   bob   -> 'bob-dev-token-2024'
--   carol -> 'carol-dev-token-2024'
-- ------------------------------------------------------------
INSERT INTO orders.users (username, display_name, token_hash) VALUES
    ('alice', 'Alice (test user)', '7dd746ccfb7cbd73414cca5b4b5e0c4652176027317441373be13cc9e2e12cab'),
    ('bob',   'Bob (test user)',   '79c1f5152a12fa03cd8a3eeaefe279e6baf1bc01c9e208d75f04ccd33abd86cb'),
    ('carol', 'Carol (test user)', '6189415dec081820298c2792ee7e034a18f976de0422764e3e48c733f7c5e899');

-- ------------------------------------------------------------
-- Pre-created orders (deterministic):
--   order 1 (alice): 1x SYN-LAMP-001 (12.50) + 2x SYN-MUG-002 (6.90) = 26.30
--   order 2 (alice): 1x SYN-BAG-007  (29.90)                         = 29.90
--   order 3 (bob):   3x SYN-NBK-003  (3.20)                          = 9.60
-- Seeded orders are historical: they do not decrement current stock.
-- ------------------------------------------------------------
WITH alice AS (SELECT id FROM orders.users WHERE username = 'alice'),
     new_order AS (
         INSERT INTO orders.orders (user_id, status, total)
         SELECT id, 'created', 26.30 FROM alice
         RETURNING id
     ),
     items (sku, qty) AS (VALUES ('SYN-LAMP-001', 1), ('SYN-MUG-002', 2))
INSERT INTO orders.order_items (order_id, product_id, product_sku, product_name, unit_price, quantity, line_total)
SELECT o.id, p.id, p.sku, p.name, p.price, i.qty, p.price * i.qty
FROM new_order o
CROSS JOIN items i
JOIN catalog.products p ON p.sku = i.sku;

WITH alice AS (SELECT id FROM orders.users WHERE username = 'alice'),
     new_order AS (
         INSERT INTO orders.orders (user_id, status, total)
         SELECT id, 'created', 29.90 FROM alice
         RETURNING id
     ),
     items (sku, qty) AS (VALUES ('SYN-BAG-007', 1))
INSERT INTO orders.order_items (order_id, product_id, product_sku, product_name, unit_price, quantity, line_total)
SELECT o.id, p.id, p.sku, p.name, p.price, i.qty, p.price * i.qty
FROM new_order o
CROSS JOIN items i
JOIN catalog.products p ON p.sku = i.sku;

WITH bob AS (SELECT id FROM orders.users WHERE username = 'bob'),
     new_order AS (
         INSERT INTO orders.orders (user_id, status, total)
         SELECT id, 'created', 9.60 FROM bob
         RETURNING id
     ),
     items (sku, qty) AS (VALUES ('SYN-NBK-003', 3))
INSERT INTO orders.order_items (order_id, product_id, product_sku, product_name, unit_price, quantity, line_total)
SELECT o.id, p.id, p.sku, p.name, p.price, i.qty, p.price * i.qty
FROM new_order o
CROSS JOIN items i
JOIN catalog.products p ON p.sku = i.sku;
