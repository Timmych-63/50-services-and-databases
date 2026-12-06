# DATABASE_SCHEMA.md — PostgreSQL 16 (shopdb)

Один экземпляр PostgreSQL, одна база `shopdb`, две логические схемы — по одной
на сервис. Полные DDL с COMMENT-описаниями: `db/init/02_tables.sql`.

## Роли и права

| Роль | Назначение | Права |
| --- | --- | --- |
| `shop_admin` | владелец схем; миграции, seed, сброс | владелец обеих схем |
| `catalog_svc` | Catalog Service | `USAGE` schema catalog; `SELECT, UPDATE` на таблицы catalog; `USAGE` на sequences |
| `order_svc` | Order Service | `USAGE` schema orders; `SELECT, INSERT` на таблицы orders; в catalog — **все права REVOKE** |
| `tests_ro` | независимые тесты (наблюдение) | `SELECT` на обе схемы |

Пароли — синтетические dev-значения (см. BASE_LOGIC.md, раздел 3).
Ни один сервис не использует схему другого сервиса: это гарантируется правами
на уровне БД и проверяется независимым тестом `test_rule7_contract_change_isolated_to_declared_endpoints`.

## Схема catalog

### catalog.products

| Колонка | Тип | Ограничения |
| --- | --- | --- |
| id | BIGINT IDENTITY | PK |
| sku | VARCHAR(32) | NOT NULL, UNIQUE, btrim 1..32 |
| name | VARCHAR(120) | NOT NULL, btrim 1..120 |
| description | TEXT | NULL |
| price | NUMERIC(12,2) | NOT NULL, `price > 0` |
| stock_quantity | INTEGER | NOT NULL, `>= 0` |
| is_active | BOOLEAN | NOT NULL, DEFAULT TRUE |
| created_at | TIMESTAMPTZ | NOT NULL, DEFAULT now() |
| updated_at | TIMESTAMPTZ | NOT NULL, DEFAULT now() |

Атомарный резерв: `UPDATE ... SET stock_quantity = stock_quantity - @qty
WHERE id = @id AND is_active AND stock_quantity >= @qty RETURNING stock_quantity`
— проверка и списание в одном операторе, состояние гонки исключено.

## Схема orders

### orders.users

| Колонка | Тип | Ограничения |
| --- | --- | --- |
| id | BIGINT IDENTITY | PK |
| username | VARCHAR(50) | NOT NULL, UNIQUE, `^[a-z0-9_-]{1,50}$` |
| display_name | VARCHAR(100) | NOT NULL |
| token_hash | CHAR(64) | NOT NULL, UNIQUE, `^[0-9a-f]{64}$` (SHA-256 hex токена) |
| created_at | TIMESTAMPTZ | NOT NULL, DEFAULT now() |

### orders.orders

| Колонка | Тип | Ограничения |
| --- | --- | --- |
| id | BIGINT IDENTITY | PK |
| user_id | BIGINT | NOT NULL, FK → orders.users(id) |
| status | VARCHAR(20) | NOT NULL, DEFAULT 'created', CHECK `status IN ('created')` |
| total | NUMERIC(14,2) | NOT NULL, CHECK `total > 0` |
| created_at | TIMESTAMPTZ | NOT NULL, DEFAULT now() |

Индекс: `idx_orders_user_id (user_id)`.

### orders.order_items

| Колонка | Тип | Ограничения |
| --- | --- | --- |
| id | BIGINT IDENTITY | PK |
| order_id | BIGINT | NOT NULL, FK → orders.orders(id) ON DELETE CASCADE |
| product_id | BIGINT | NOT NULL, `> 0`, **без FK** (снимок из другого сервиса) |
| product_sku | VARCHAR(32) | NOT NULL, btrim 1..32 |
| product_name | VARCHAR(120) | NOT NULL, btrim 1..120 |
| unit_price | NUMERIC(12,2) | NOT NULL, `> 0` |
| quantity | INTEGER | NOT NULL, `> 0` |
| line_total | NUMERIC(14,2) | NOT NULL, CHECK `line_total = unit_price * quantity` |

Ограничение `UNIQUE (order_id, product_id)` — одна строка на товар в заказе.
Индекс: `idx_order_items_order_id (order_id)`.

Отсутствие FK на `catalog.products` — осознанное решение: схема catalog
принадлежит другому сервису; целостность межсервисных данных обеспечивается
вызовом Catalog API и снимком данных в момент заказа.

## Связи

- orders.users 1—N orders.orders (FK user_id).
- orders.orders 1—N orders.order_items (FK order_id, CASCADE).
- orders.order_items N—1 catalog.products — ЛОГИЧЕСКИ (product_id), без FK.

## Синтетические данные (seed)

`db/init/03_seed.sql` — одновременно сид и скрипт восстановления (начинается
с `TRUNCATE ... RESTART IDENTITY CASCADE`, детерминирован):

- 8 товаров SYN-*-001..008; SYN-CLK-008 имеет stock = 0 (негативный сценарий).
- 3 пользователя: alice, bob, carol (токены в BASE_LOGIC.md).
- 3 предзаполненных заказа: №1 alice (12.50 + 2×6.90 = 26.30),
  №2 alice (29.90), №3 bob (3×3.20 = 9.60). Сид-заказы исторические
  и не списывают текущий stock.

## Миграции и восстановление

- Начальное состояние: `db/init/01_roles_schemas.sql`, `02_tables.sql`,
  `03_seed.sql` (docker-entrypoint-initdb.d при первом старте тома).
- Последующие миграции: новые файлы `db/migrations/NNNN_*.sql`, применяются
  `psql -f` вручную (в v1 миграций после 0001 нет; расширение схемы в ROADMAP).
- Контролируемое восстановление тестового состояния:
  `scripts/reset_testdata.ps1` (Windows) или
  `docker compose exec -T postgres psql -v ON_ERROR_STOP=1 -U shop_admin -d shopdb < db/init/03_seed.sql`.
  Скрипт идемпотентен и может применяться повторно в любой момент.

## Замечания по типам

- Денежные значения — NUMERIC(12,2)/(14,2): точная десятичная арифметика,
  совпадает с decimal в C#.
- Временные метки — TIMESTAMPTZ (UTC).
- Идентичности — `GENERATED ALWAYS AS IDENTITY`; сервисные роли имеют `USAGE`
  на sequences для вставок.
