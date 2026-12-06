# Архитектура shop50

## Обзор

```
            (Windows host, только dev-профиль)
        127.0.0.1:8081                127.0.0.1:8082
              |                            |
┌─────────────▼────────────┐   ┌───────────▼────────────┐
│  Catalog Service (C#)    │   │  Order Service (C#)    │
│  ASP.NET Core 10          │   │  ASP.NET Core 10        │
│  - /api/products*        │◄──┼  - /api/orders*        │
│  - reserve/release (svc) │   │  - /api/me             │
│  - статика frontend      │   │  - Bearer-аутентификация│
└─────────────┬────────────┘   └───────────┬────────────┘
              | schema: catalog            | schema: orders
        ┌─────▼────────────────────────────▼─────┐
        │        PostgreSQL 16 (shopdb)          │
        │  роли: catalog_svc / order_svc /       │
        │        tests_ro / shop_admin           │
        └────────────────────────────────────────┘
                    закрытая сеть shopnet (internal: true)
```

- Frontend (vanilla JS) отдаётся Catalog Service вместе с API каталога.
  К Order Service браузер обращается напрямую по опубликованному в dev-профиле
  порту; CORS Order Service ограничен origins Catalog Service.
- В штатном (не dev) запуске ни один порт не публикуется: сеть `shopnet`
  объявлена `internal: true`, база данных недоступна извне.
- Межсервисное взаимодействие: только HTTP. Order Service получает доверенные
  данные товара (цена, наличие) из Catalog Service и резервирует stock через
  `POST /api/products/{id}/reserve` с заголовком `X-Service-Key`.

## Ключевые сценарии

### Создание заказа (Order Service)

1. Валидация запроса (`OrderValidator`): 1..20 позиций, quantity 1..1000, без дубликатов.
2. Загрузка товара из Catalog Service (`CatalogClient.GetProductAsync`).
   404 → заказ отклоняется; недоступность → `503 catalog_unavailable`.
3. Резервирование stock (`reserve`): атомарный
   `UPDATE ... WHERE stock_quantity >= qty RETURNING` в Catalog Service.
4. При известном отказе выполняется компенсация подтверждённых резервов.
   Неопределённый результат reserve/release/commit обозначается как recovery_required.
5. Запись заказа + позиций (со снимком данных товара) в схему `orders`
   одной транзакцией. `line_total` и `total` считаются сервером
   (`OrderCalculator`); БД проверяет `line_total = unit_price * quantity`.
6. Только подтверждённый откат транзакции и успешный release дают `500 order_persist_failed`; неизвестный исход требует controlled recovery.

### Аутентификация

- Bearer-токен → SHA-256 → поиск в `orders.users.token_hash`.
- Сырые токены не хранятся. Токены синтетические и задокументированы в BASE_LOGIC.md.
- Чужой заказ неотличим от несуществующего (404) — `ForeignOrderPolicy`.

## Изоляция и права

| Роль | Права |
| --- | --- |
| `catalog_svc` | SELECT, UPDATE в схеме `catalog` (идентичности + sequences) |
| `order_svc` | SELECT, INSERT в схеме `orders`; в `catalog` прав НЕТ (REVOKE) |
| `tests_ro` | SELECT в обеих схемах (только для независимых тестов) |
| `shop_admin` | владелец схем, миграции, восстановление данных |

Межсервисное чтение данных чужой схемы запрещено правами БД и кодом:
`orders.order_items.product_id` сознательно не имеет FK на `catalog.products`
(снимок данных на момент заказа).

## Контракты ошибок (стабильные коды)

| Ситуация | HTTP | Код |
| --- | --- | --- |
| Нет/неверный Bearer-токен | 401 | `unauthorized` |
| Неверный service key (reserve/release) | 401 | `unauthorized` |
| Сломанный JSON при валидном токене | 400 | (ASP.NET binding) |
| Товар не существует/неактивен | 404 | `product_not_found` |
| Заказ не существует или чужой | 404 | `order_not_found` |
| Недостаточно stock | 409 | `insufficient_stock` + `details.available` |
| Некорректное количество/состав заказа | 422 | `validation_error` + `details.reasons` |
| Catalog недоступен/нарушил контракт | 503 | `catalog_unavailable` |
| Подтверждённый откат записи и компенсация | 500 | `order_persist_failed` |
| Неопределённость резервирования, компенсации или commit | 503 | `recovery_required` |

Правило 6 BASE_LOGIC.md реализовано этим набором кодов; поведение CatalogClient
при недоступности зафиксировано unit-тестами (`CatalogClientMappingTests`).

## Согласованность: остаточные риски

Резервирование (HTTP) и запись заказа (транзакция БД) — разные транзакции.
Компенсация подтверждается ответом сервиса. Если release не подтверждён или
результат reserve/commit нельзя определить, сообщается recovery_required (503);
повторять заказ автоматически нельзя. Остановить тест, проверить состояние и
восстановить отдельную тестовую БД из seed перед продолжением. При неизвестном
commit не освобождать возможный резерв уже записанного заказа. Это не
распределённая транзакция: crash, отмена, потеря ответа и частичный сбой
по-прежнему могут требовать восстановления; полноценные saga/outbox — в ROADMAP.
Фактический отказ до первого резерва покрывается независимым outage-тестом;
неизвестная компенсация/commit покрываются unit-тестами RecoveryTests.

## Docker

- Multi-stage сборки: `sdk:10.0-alpine` → `aspnet:10.0-alpine`, non-root `USER app`.
- Runtime-образы без SDK. Лимиты: postgres 256M, catalog 192M, order 224M,
  test-runner 256M (временный, профиль `test`). CPU: по 0.5 ядра на контейнер.
- Healthchecks: `pg_isready` и `wget /health` (в alpine-образе busybox wget).
- Порядок: depends_on с `condition: service_healthy`.
- Dev-публикация портов только `127.0.0.1:8081/8082` (docker-compose.dev.yml).

## Машиночитаемый манифест app.manifest.json

Формат (версия `manifestVersion: "1.0"`):

- `application` — идентификатор, репозиторий, ветка, ссылки на бизнес-правила,
  compose-файлы, версию SDK.
- `databases[]` — id, тип, мажорная версия, имя БД, схемы с ролями доступа,
  init-скрипты, скрипт восстановления, команды сброса.
- `services[]` — идентификатор сервиса, путь к исходникам, проект, Dockerfile,
  язык, фреймворк, runtime-образ, `dependsOn` (id-шники других сервисов),
  блок `database` (какая БД/схема/роль), внутренний HTTP-порт и dev-публикация,
  health endpoint и его проверки, список API-эндпоинтов с типом авторизации,
  команды сборки и unit-тестов, расположение тестов, расположение бизнес-правил.
- `frontend` — источник, язык, хостинг-сервис.
- `independentTests` — фреймворк, источник, образ runner-а, команды запуска,
  требуемые сервисы, политика утверждений (black-box, без импорта кода приложения).
- `resourceBudget` — лимиты контейнеров и целевые ориентиры.
- `futureExtensionsPlanned` — только задокументированные намерения (не заглушки).

Поле `dependsOn` — список id из этого же манифеста; циклические зависимости
не допускаются. Импортер RedBlue Lab может построить топологию, команды
сборки/тестов и health-проверки, не анализируя исходники.

## Что сознательно НЕ сделано (этап 2.1)

- Kubernetes, ClickHouse, MongoDB, Kafka/Redis/Elasticsearch — не входят,
  точки расширения описаны в ROADMAP.md и `futureExtensionsPlanned`.
- Автообнаружение K8s-топологии — не реализовано.
- Продакшн-аутентификация (OAuth/JWT с внешним провайдером) — не входит.
