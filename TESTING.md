# TESTING.md — независимое тестирование shop50

Набор проверок не зависит от LLM и воспроизводим. Тесты отделены от исходников
приложения: pytest-набор — black-box (только HTTP + наблюдение БД под read-only
ролью), он не импортирует код приложения и может использоваться RedBlue Lab как
независимый доверенный набор. Критерии тестов не подгоняются под результат.

## 1. Unit-тесты (C#, xUnit)

| Файл | Что покрывает |
| --- | --- |
| `services/catalog-service/tests/Catalog.UnitTests/LogicTests.cs` | QuantityValidator (границы 0/1/1000/отрицательные), ReservationPolicy (в пределах/за пределами stock, нулевой/отрицательный запрос), ServiceKeyAuthorizer (совпадение/отличие/пустые/null, константное время) |
| `services/order-service/tests/Order.UnitTests/OrderLogicTests.cs` | OrderValidator (пустые/дубликаты/границы/id/quantity), OrderCalculator (точные суммы 26.30, 449.97, банковское округление), TokenHasher (известный SHA-256, формат, детерминизм), BearerTokenParser (схемы, длины), ForeignOrderPolicy (свой/чужой заказ), CatalogClientMappingTests (200/404/500/таймаут/отказ соединения → закрытый набор результатов; 409 → Insufficient с available; release не бросает исключений) |

Команда:

```powershell
dotnet test Shop.sln -c Release
```

Ожидание: **68 passed** (20 Catalog + 48 Order).

## 2. Независимый pytest-набор (black-box)

Расположение: `tests/integration`. Запуск в Docker:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\reset_testdata.ps1
docker compose --profile test run --rm test-runner
```

Runner — временный контейнер в закрытой сети; переменные окружения
(`CATALOG_BASE`, `ORDER_BASE`, `TEST_DB_DSN`, `TEST_DB_ADMIN_DSN`,
`RESET_SQL_PATH`, `TEST_CATALOG_SERVICE_KEY`) заданы в docker-compose.yml.
Сеансовая фикстура conftest перед прогоном восстанавливает seed-состояние
(тот же `03_seed.sql`) — набор всегда стартует детерминированно.

### 2.1 Доступность сервисов (test_health.py)

- `/health` catalog и order: 200, `status=ok`, имя сервиса.

### 2.2 Каталог (test_catalog_api.py)

- Список товаров: ≥ 8 позиций, поля, seed-значения (SYN-LAMP-001, 12.50, 40).
- Товар по id; несуществующий → 404 `product_not_found`.
- reserve/release: без ключа → 401; неверный ключ → 401; корректный ключ →
  резерв списывает stock, release возвращает; quantity 0 → 422; отсутствующий
  товар → 404; нулевой stock → 409.

### 2.3 Аутентификация (test_orders_auth.py)

- /api/orders и POST /api/orders без токена → 401.
- Неверный токен → 401; схема Basic → 401.
- /api/me возвращает имя пользователя.

### 2.4 Функциональный поток (test_orders_flow.py)

- Создание заказа: 201, total = цена каталога × qty, снимок позиций,
  stock уменьшился, данные есть в PostgreSQL (через tests_ro).
- Получение заказа по id; чужой пользователь → 404.
- Список заказов содержит созданный.
- Недостаточно stock: +1 сверх остатка → 409 и stock не тронут; ровно остаток → 201, stock = 0.
- Товар с нулевым stock → 409. Несуществующий товар → 404, число заказов не изменилось.
- Мульти-позиционный заказ: резервируются все товары, total корректен.

### 2.5 Бизнес-логика (test_business_rules.py) — соответствие BASE_LOGIC.md

| Тест | Правило |
| --- | --- |
| test_rule1_user_sees_only_own_orders / rule1_list | R1 |
| test_rule2_order_for_missing_product_rejected | R2 |
| test_rule3_invalid_quantity_rejected_no_data_damage | R3, R5 |
| test_rule4_price_computed_server_side (клиентские поля цены игнорируются) | R4 |
| test_rule5_malformed_request_does_not_damage_data | R5 |
| test_rule7_contract_change_isolated_to_declared_endpoints (права order_svc на catalog пусты) | R7 |
| scenarios/catalog_outage.py (запускается отдельно) | R6: реальная недоступность до резерва, HTTP 503, неизменность данных |
| test_multi_item_partial_failure_keeps_consistency | R5 (компенсация резервов) |
| test_seeded_users_exist | аутентификация |

### 2.6 Восстановление и повторяемость (test_recovery.py)

- Восстановленное состояние совпадает с seed: 8 товаров с точными ценами/stock,
  3 заказа с точными суммами и числом позиций, 3 пользователя.
- Повторный прогон того же сценария даёт идентичный результат: после сброса
  новый заказ получает id 4 (RESTART IDENTITY), те же total и снимки позиций;
  снимок товаров до/после совпадает; изоляция сохраняется (чужой заказ → 404).

Критерии PASS: все перечисленные проверки зелёные в ОДНОМ прогоне без правок
критериев. Запуск без предварительного сброса не допускается (фикстура сбрасывает
сама при наличии admin-DSN).

Запуск вне Docker (для сред без контейнеров): те же переменные окружения
передаются процессу pytest; PostgreSQL и сервисы должны быть запущены отдельно.

## 3. Что тесты НЕ проверяют

- Потерю ответа после commit в реальной распределённой среде; неопределённые результаты покрыты unit-тестами RecoveryTests.
- Полный LLM-прогон SEC с C#-мишенью; совместный нагрузочный smoke SEC UI + Ollama + fixture пройден.
- Kubernetes/ClickHouse/MongoDB (вне этапа 2.1).
- Нагрузочные характеристики.

## 4. Зафиксированные фактические прогоны

См. REPORT.txt (Linux и Windows) — числа там приведены как факт, а не как
обещание для других машин. Артефакты: `artifacts/local_run/*.log`,
`artifacts/stage-2.1.1/` (в том числе Windows acceptance summary).

## Сценарий недоступности и полная приёмка

Обычный pytest-набор: 34 теста. Отдельный сценарий R6 (1 тест) запускается
с Catalog, остановленным доверенным внешним скриптом, без доступа к Docker socket.
После восстановления Catalog повторяется весь обычный набор.
В `scripts/measure_resources.ps1` этот порядок автоматизирован.
Новые unit-тесты: 2 варианта HTTP ответа release, 7 случаев RecoveryTests.
Итог ожидается: 68 unit (20 Catalog + 48 Order).
