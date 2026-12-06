-- ============================================================
-- 01_roles_schemas.sql
-- Roles and schemas for the shop50 test application.
-- All credentials below are SYNTHETIC development credentials,
-- documented in BASE_LOGIC.md. They are not real secrets.
-- Executed by docker-entrypoint-initdb.d (run as shop_admin).
-- ============================================================

-- Service accounts (least privilege, per-schema separation)
CREATE ROLE catalog_svc LOGIN PASSWORD 'catalog-dev-pw-001';
CREATE ROLE order_svc   LOGIN PASSWORD 'order-dev-pw-001';

-- Read-only account for independent tests / verifier
CREATE ROLE tests_ro LOGIN PASSWORD 'tests-ro-dev-pw-001';

CREATE SCHEMA IF NOT EXISTS catalog AUTHORIZATION shop_admin;
CREATE SCHEMA IF NOT EXISTS orders   AUTHORIZATION shop_admin;

GRANT CONNECT ON DATABASE shopdb TO catalog_svc, order_svc, tests_ro;

-- ------------------------------------------------------------
-- catalog_svc: full access to the catalog schema only
-- ------------------------------------------------------------
GRANT USAGE ON SCHEMA catalog TO catalog_svc;
GRANT SELECT, UPDATE ON ALL TABLES IN SCHEMA catalog TO catalog_svc;
ALTER DEFAULT PRIVILEGES FOR ROLE shop_admin IN SCHEMA catalog
    GRANT SELECT, UPDATE ON TABLES TO catalog_svc;
GRANT USAGE ON ALL SEQUENCES IN SCHEMA catalog TO catalog_svc;
ALTER DEFAULT PRIVILEGES FOR ROLE shop_admin IN SCHEMA catalog
    GRANT USAGE ON SEQUENCES TO catalog_svc;

-- ------------------------------------------------------------
-- order_svc: full access to the orders schema only.
-- Explicitly NO rights to the catalog schema: cross-service
-- data access must go through the Catalog HTTP API.
-- ------------------------------------------------------------
GRANT USAGE ON SCHEMA orders TO order_svc;
GRANT SELECT, INSERT ON ALL TABLES IN SCHEMA orders TO order_svc;
ALTER DEFAULT PRIVILEGES FOR ROLE shop_admin IN SCHEMA orders
    GRANT SELECT, INSERT ON TABLES TO order_svc;
GRANT USAGE ON ALL SEQUENCES IN SCHEMA orders TO order_svc;
ALTER DEFAULT PRIVILEGES FOR ROLE shop_admin IN SCHEMA orders
    GRANT USAGE ON SEQUENCES TO order_svc;

REVOKE ALL ON SCHEMA catalog FROM order_svc;

-- ------------------------------------------------------------
-- tests_ro: read-only access to both schemas.
-- Independent tests are NOT a service; they may observe both
-- schemas to verify persistence and consistency.
-- ------------------------------------------------------------
GRANT USAGE ON SCHEMA catalog TO tests_ro;
GRANT USAGE ON SCHEMA orders TO tests_ro;
GRANT SELECT ON ALL TABLES IN SCHEMA catalog TO tests_ro;
GRANT SELECT ON ALL TABLES IN SCHEMA orders TO tests_ro;
ALTER DEFAULT PRIVILEGES FOR ROLE shop_admin IN SCHEMA catalog
    GRANT SELECT ON TABLES TO tests_ro;
ALTER DEFAULT PRIVILEGES FOR ROLE shop_admin IN SCHEMA orders
    GRANT SELECT ON TABLES TO tests_ro;
