-- ============================================================
-- 02_tables.sql
-- Tables for the shop50 test application.
-- Full description with column comments: DATABASE_SCHEMA.md
-- ============================================================

-- ------------------------------------------------------------
-- catalog.products — goods of the shop (synthetic data)
-- Owned by schema "catalog" (Catalog Service).
-- ------------------------------------------------------------
CREATE TABLE IF NOT EXISTS catalog.products (
    id             BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    sku            VARCHAR(32)   NOT NULL,
    name           VARCHAR(120)  NOT NULL,
    description    TEXT          NULL,
    price          NUMERIC(12,2) NOT NULL,
    stock_quantity INTEGER       NOT NULL,
    is_active      BOOLEAN       NOT NULL DEFAULT TRUE,
    created_at     TIMESTAMPTZ   NOT NULL DEFAULT now(),
    updated_at     TIMESTAMPTZ   NOT NULL DEFAULT now(),
    CONSTRAINT products_sku_unique        UNIQUE (sku),
    CONSTRAINT products_name_not_blank    CHECK (length(btrim(name)) BETWEEN 1 AND 120),
    CONSTRAINT products_sku_not_blank     CHECK (length(btrim(sku)) BETWEEN 1 AND 32),
    CONSTRAINT products_price_positive    CHECK (price > 0),
    CONSTRAINT products_stock_nonnegative CHECK (stock_quantity >= 0)
);
COMMENT ON TABLE  catalog.products              IS 'Catalog of shop products (synthetic test data). Owned by Catalog Service.';
COMMENT ON COLUMN catalog.products.id           IS 'Surrogate primary key (identity).';
COMMENT ON COLUMN catalog.products.sku          IS 'Stock keeping unit, unique within catalog.';
COMMENT ON COLUMN catalog.products.name         IS 'Human-readable product name (1..120 chars).';
COMMENT ON COLUMN catalog.products.description  IS 'Optional free-text description.';
COMMENT ON COLUMN catalog.products.price        IS 'Trusted unit price in conventional units; only the server uses it to price orders.';
COMMENT ON COLUMN catalog.products.stock_quantity IS 'Available quantity; never negative; decremented atomically on reserve.';
COMMENT ON COLUMN catalog.products.is_active    IS 'Inactive products are hidden and cannot be ordered (treated as not found by the API).';
COMMENT ON COLUMN catalog.products.created_at   IS 'Creation timestamp (UTC).';
COMMENT ON COLUMN catalog.products.updated_at   IS 'Last modification timestamp (UTC).';

-- ------------------------------------------------------------
-- orders.users — synthetic test users with token hashes
-- Owned by schema "orders" (Order Service).
-- ------------------------------------------------------------
CREATE TABLE IF NOT EXISTS orders.users (
    id           BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    username     VARCHAR(50)  NOT NULL,
    display_name VARCHAR(100) NOT NULL,
    token_hash   CHAR(64)     NOT NULL,
    created_at   TIMESTAMPTZ  NOT NULL DEFAULT now(),
    CONSTRAINT users_username_unique   UNIQUE (username),
    CONSTRAINT users_token_hash_unique UNIQUE (token_hash),
    CONSTRAINT users_username_format   CHECK (username ~ '^[a-z0-9_-]{1,50}$'),
    CONSTRAINT users_token_hash_format CHECK (token_hash ~ '^[0-9a-f]{64}$')
);
COMMENT ON TABLE  orders.users             IS 'Synthetic test users. Authentication: Bearer token, stored as SHA-256 hex digest. Tokens are documented synthetic values, not secrets.';
COMMENT ON COLUMN orders.users.id          IS 'Surrogate primary key (identity).';
COMMENT ON COLUMN orders.users.username    IS 'Login name, lowercase letters/digits/_/-.';
COMMENT ON COLUMN orders.users.display_name IS 'Display name shown in UI.';
COMMENT ON COLUMN orders.users.token_hash  IS 'SHA-256 hex digest of the Bearer token (64 lowercase hex chars). The raw token is never stored.';
COMMENT ON COLUMN orders.users.created_at  IS 'Creation timestamp (UTC).';

-- ------------------------------------------------------------
-- orders.orders — user orders
-- ------------------------------------------------------------
CREATE TABLE IF NOT EXISTS orders.orders (
    id         BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    user_id    BIGINT        NOT NULL,
    status     VARCHAR(20)   NOT NULL DEFAULT 'created',
    total      NUMERIC(14,2) NOT NULL,
    created_at TIMESTAMPTZ   NOT NULL DEFAULT now(),
    CONSTRAINT orders_fk_user         FOREIGN KEY (user_id) REFERENCES orders.users (id),
    CONSTRAINT orders_status_allowed  CHECK (status IN ('created')),
    CONSTRAINT orders_total_positive  CHECK (total > 0)
);
COMMENT ON TABLE  orders.orders            IS 'Customer orders. Each order belongs to exactly one user; users may access only their own orders.';
COMMENT ON COLUMN orders.orders.id         IS 'Surrogate primary key (identity).';
COMMENT ON COLUMN orders.orders.user_id    IS 'Owner of the order (FK to orders.users).';
COMMENT ON COLUMN orders.orders.status     IS 'Lifecycle status; only ''created'' exists in v1.';
COMMENT ON COLUMN orders.orders.total      IS 'Server-computed order total = sum of line_total; trusted value, never taken from the client.';
COMMENT ON COLUMN orders.orders.created_at IS 'Creation timestamp (UTC).';

-- ------------------------------------------------------------
-- orders.order_items — order lines with product snapshots
-- NOTE (deliberate design decision): product_id has NO foreign
-- key to catalog.products. The catalog schema belongs to a
-- different service; cross-service consistency is maintained
-- by the Order Service calling the Catalog HTTP API, and the
-- order stores a point-in-time snapshot of product data.
-- ------------------------------------------------------------
CREATE TABLE IF NOT EXISTS orders.order_items (
    id           BIGINT GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
    order_id     BIGINT        NOT NULL,
    product_id   BIGINT        NOT NULL,
    product_sku  VARCHAR(32)   NOT NULL,
    product_name VARCHAR(120)  NOT NULL,
    unit_price   NUMERIC(12,2) NOT NULL,
    quantity     INTEGER       NOT NULL,
    line_total   NUMERIC(14,2) NOT NULL,
    CONSTRAINT order_items_fk_order        FOREIGN KEY (order_id) REFERENCES orders.orders (id) ON DELETE CASCADE,
    CONSTRAINT order_items_product_id_pos  CHECK (product_id > 0),
    CONSTRAINT order_items_sku_not_blank   CHECK (length(btrim(product_sku)) BETWEEN 1 AND 32),
    CONSTRAINT order_items_name_not_blank  CHECK (length(btrim(product_name)) BETWEEN 1 AND 120),
    CONSTRAINT order_items_price_positive  CHECK (unit_price > 0),
    CONSTRAINT order_items_qty_positive    CHECK (quantity > 0),
    CONSTRAINT order_items_line_total_math CHECK (line_total = unit_price * quantity),
    CONSTRAINT order_items_order_product_unique UNIQUE (order_id, product_id)
);
COMMENT ON TABLE  orders.order_items                 IS 'Order lines. Store a snapshot of product data at order time; no cross-schema FK by design.';
COMMENT ON COLUMN orders.order_items.id              IS 'Surrogate primary key (identity).';
COMMENT ON COLUMN orders.order_items.order_id        IS 'Owning order (FK, cascade delete).';
COMMENT ON COLUMN orders.order_items.product_id      IS 'Product id in the Catalog Service at order time (snapshot, no FK).';
COMMENT ON COLUMN orders.order_items.product_sku     IS 'Product SKU snapshot.';
COMMENT ON COLUMN orders.order_items.product_name    IS 'Product name snapshot.';
COMMENT ON COLUMN orders.order_items.unit_price      IS 'Trusted unit price snapshot from the catalog.';
COMMENT ON COLUMN orders.order_items.quantity        IS 'Ordered quantity; must be positive.';
COMMENT ON COLUMN orders.order_items.line_total      IS 'Line total; enforced by DB to equal unit_price * quantity.';

CREATE INDEX IF NOT EXISTS idx_orders_user_id      ON orders.orders (user_id);
CREATE INDEX IF NOT EXISTS idx_order_items_order_id ON orders.order_items (order_id);
