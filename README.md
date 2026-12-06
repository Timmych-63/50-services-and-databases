# shop50 — Test Shop Microservices

Компактное распределённое тестовое приложение (этап 2.1 проекта RedBlue Lab):
два C#-сервиса, JavaScript-frontend и PostgreSQL. Предназначено для того,
чтобы RedBlue Lab (RED / Verifier / BLUE / Architect) в дальнейшем анализировал
и исправлял его на исходных языках (C#/.NET, JavaScript).

Все данные синтетические. Учётные данные тестовых пользователей задокументированы
и не являются секретами (см. [BASE_LOGIC.md](BASE_LOGIC.md)).

## Состав

| Компонент | Технология | Расположение |
| --- | --- | --- |
| Catalog Service | C#, ASP.NET Core 10 (минимальные API) | `services/catalog-service` |
| Order Service | C#, ASP.NET Core 10 (минимальные API) | `services/order-service` |
| Frontend (vanilla JS) | HTML/CSS/JavaScript, без фреймворков | `services/catalog-service/src/Catalog.Api/wwwroot` |
| PostgreSQL | PostgreSQL 16, две логические схемы | `db/init/*.sql` |
| Независимые тесты | Python 3 + pytest (black-box) | `tests/integration` |
| Unit-тесты | C#, xUnit | `tests` внутри каждого сервиса |

Frontend обслуживается Catalog Service — отдельный контейнер не нужен.

## Документы

- [ARCHITECTURE.md](ARCHITECTURE.md) — архитектура, зависимости, формат манифеста `app.manifest.json`.
- [BASE_LOGIC.md](BASE_LOGIC.md) — бизнес-правила (используется Architect в RedBlue Lab).
- [DATABASE_SCHEMA.md](DATABASE_SCHEMA.md) — структура PostgreSQL, роли и права.
- [TESTING.md](TESTING.md) — перечень тестов, критерии, команды.
- [ROADMAP.md](ROADMAP.md) — расширение от 2 до ~50 микросервисов.
- [REPORT.txt](REPORT.txt) — фактические результаты разработки и проверок.
- [app.manifest.json](app.manifest.json) — машиночитаемое описание структуры приложения.

## Требования к оборудованию

- Windows 11, Docker Desktop с WSL2 (приёмка на Windows пройдена; см. REPORT.txt).
- Свободная RAM: целевой бюджет контейнеров приложения 500–1000 МБ в штатной работе,
  первоначальный допустимый бюджет — до 1,5 ГБ.
- GPU не требуется и не используется.
- Приложение рассчитано на совместную работу с RedBlue Lab и одной моделью Ollama
  (qwen2.5:7b, num_ctx 8192); порты не пересекаются (Ollama: 11434, приложение: 8081/8082 на 127.0.0.1).

## Необходимые инструменты

- .NET SDK 10.0 (для сборки вне Docker; `dotnet --version` должен быть 10.0.x).
- Docker Desktop (движок Compose v2: `docker compose version`).
- Windows PowerShell 5.1 (встроен в Windows 10/11).
- Для Docker-прогона SDK на хосте не обязателен: сборка идёт в multi-stage Dockerfile.

## Запуск и остановка (Windows PowerShell 5.1)

```powershell
# 1. Обычный запуск (закрытая сеть, БД не публикуется, порты не открываются)
cd C:\path\to\50-services-and-databases
docker compose up -d --build

# 2. Dev-режим для доступа с Windows: frontend и API публикуются ТОЛЬКО на 127.0.0.1
docker compose -f docker-compose.yml -f docker-compose.dev.yml up -d --build
# Frontend:  http://127.0.0.1:8081/        (Catalog Service отдаёт статику)
# Order API: http://127.0.0.1:8082/api     (Order Service)

# 3. Остановка (тестовые данные сохраняются в volume pgdata)
docker compose down

# 3a. Остановка с полным удалением данных
docker compose down -v
```

Порядок запуска контролируется через `depends_on` + healthchecks:
postgres → catalog → order. Frontend доступен после того, как оба сервиса healthy.

## Тестирование (Windows PowerShell 5.1)

```powershell
# Unit-тесты (требуется .NET SDK 10)
dotnet test Shop.sln -c Release

# Независимые интеграционные/бизнес-тесты (контейнерный runner, профиль test):
powershell -ExecutionPolicy Bypass -File scripts\reset_testdata.ps1
docker compose --profile test run --rm test-runner

# Восстановление тестовых данных (контролируемый сброс к seed-состоянию):
powershell -ExecutionPolicy Bypass -File scripts\reset_testdata.ps1
```

Ожидаемые результаты: unit — 68 passed (20 Catalog + 48 Order);
pytest — 34 passed + 1 отдельный тест недоступности. Фактические прогоны зафиксированы в REPORT.txt.

## Диагностика

```powershell
docker compose ps                          # состояние и health
docker compose logs catalog --tail 50      # логи Catalog Service
docker compose logs order --tail 50        # логи Order Service
docker compose logs postgres --tail 50     # логи PostgreSQL
docker stats --no-stream                   # память/CPU контейнеров
curl.exe http://127.0.0.1:8081/health      # health Catalog (dev-режим)
curl.exe http://127.0.0.1:8082/health      # health Order (dev-режим)

# Диагностика ресурсов (RAM/commit/подкачка/GPU/Ollama/контейнеры) по 5 фазам:
powershell -ExecutionPolicy Bypass -File scripts\measure_resources.ps1 -Phase all
```

Признаки проблем: контейнер не healthy (`docker compose ps`), строки `OOMKilled`
(`docker inspect`), рост `PagesPerSec` в отчёте measure_resources.ps1.

## Ограничения первой версии

1. Docker-изоляция, лимиты и healthchecks проверены на Windows (PASS, 2026-12-06).
   Скрипт приёмки создаёт отдельный Compose project shop50-acceptance и не трогает обычный shop50 или SEC.
2. Аутентификация — контролируемая тестовая схема (Bearer-токены из BASE_LOGIC.md),
   не продакшн-безопасность.
3. Согласованность reserve→insert защищена компенсацией (release), но не распределённой
   транзакцией; остаточные риски описаны в ARCHITECTURE.md.
4. Сценарий недоступности Catalog проверяется отдельным внешним запуском: остановка Catalog, независимый тест 503 и неизменности данных, повторный baseline. Проверен локально вне Docker и на Windows с Docker (PASS).
5. ClickHouse, MongoDB, Kubernetes не входят в этап 2.1 (см. ROADMAP.md).
6. Ресурсная приёмка Windows пройдена для SEC UI + одного нейтрального запроса Ollama; полный цикл SEC не проверен. См. REPORT.txt.

## Приёмка на Windows (отдельный тестовый project)

Запусти Docker Desktop и штатный веб-сервер SEC на 127.0.0.1:8766, без активного
прогона. Закрой/выгрузи загруженные модели Ollama до сборки. Нативная Ollama
должна работать на 11434, модель qwen2.5:7b должна быть установлена.

```powershell
# Из корня shop50
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\measure_resources.ps1 -Phase all
```

Скрипт создаёт отдельный проект shop50-acceptance (три основных контейнера,
база с отдельным volume). Проверяет конфигурацию, сборку, health, лимиты, отсутствие
публикации портов, внутреннюю сеть и отсутствие default route в runner.
Затем прогоняет обычные тесты, отключает Catalog, проверяет реальную недоступность,
восстанавливает Catalog и повторяет baseline. Фаза combined запускает один
нейтральный запрос Ollama (8192 / 1700 / 0.2) параллельно тестам, при доступном
веб-сервере SEC. Она НЕ является полным LLM-прогоном SEC.
Собирает серии измерений, журналы, summary.json и resource_summary.txt.
Сохраняет вывод в results/acceptance-*. Удаляет только созданные контейнеры
и сеть приёмки, не удаляет volume и не останавливает SEC/Ollama.
При ошибке завершает с ненулевым кодом. Для проверки без SEC/Ollama:
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File scripts\measure_resources.ps1 -Phase isolated
```
Режим isolated не подтверждает совместную работу.

Frontend: запусти dev-профиль отдельно и проверь в браузере вручную или
опциональным tests/browser/smoke.cjs (Node и Playwright с установленным Chromium
вне контейнеров; синтетический стенд, изменяет тестовые данные).

Дополнительный DOM smoke (не заменяет настоящий браузер): после запуска dev-профиля
на чистых seed-данных, с Node.js 22+ установи локальную тестовую зависимость
`npm install --no-save --package-lock=false jsdom@26.1.0` и выполни
`node tests/browser/dom-smoke.cjs`. Тест обращается к реальным локальным API,
но использует имитацию браузерного DOM и изменяет тестовые данные.
