# TicketRush

Розподілена система продажу квитків з піковим навантаженням (flash sale). Іспитовий проєкт:
Габрук Богдан, Астахов Богдан. Архітектура і рішення — у [docs/architecture.md](docs/architecture.md).

Матеріали до іспиту: [звіт](docs/report.pdf), [презентація](docs/presentation.pdf)
і [нотатки доповідача](docs/presentation-notes.md) (хто розповідає кожен слайд).

## Структура

```
src/TicketRush.Shared/        контракти між сервісами (змінювати лише за згодою обох)
src/TicketRush.BookingApi/    Booking API — Габрук
src/TicketRush.OrderWorker/   Order Worker — Астахов
tests/                        тести Booking API на справжньому Redis (Testcontainers)
loadtests/                    сценарії k6: spike.js (Габрук), load.js і scaling.js (Астахов)
nginx/, docker-compose.yml    інфраструктура — Астахов
results/                      HTML-звіти k6
docs/                         архітектура, звіт, презентація і нотатки доповідача
```

Відкриті задачі: `grep -rn "TODO(" .`

## Вимоги

- Docker Desktop (Compose v2);
- .NET SDK 8+ — лише для локальної збірки й тестів (у Docker усе збирається само).

## Запуск системи

```powershell
docker compose up -d --build
```

| Що | Адреса |
| --- | --- |
| API (через Nginx) | http://localhost:8080 |
| RabbitMQ UI | http://localhost:15672 (ticketrush / ticketrush) |
| PostgreSQL | localhost:5432 (ticketrush / ticketrush) |
| Redis | localhost:6379 |

Паролі за замовчуванням — лише для локального запуску; змінити можна у `.env` (див. `.env.example`).

Масштабування Booking API до 3 інстансів:

```powershell
docker compose up -d --scale booking-api=3
```

Перезапускати Nginx не потрібно: він перечитує адреси інстансів із DNS Docker (`resolver` + `server ... resolve`
у `nginx/nginx.conf`), тому нові інстанси отримують запити за кілька секунд. Кожен інстанс обмежений
0.5 CPU і 256 МБ (`docker-compose.yml`), щоб порівняння 1 vs 3 було чесним на одній машині.

Зупинка з видаленням даних: `docker compose down -v`.

### Локальний запуск сервісу без Docker (для розробки)

Інфраструктура — у Docker, сервіс — через `dotnet run`. `appsettings.json` уже налаштовані на `localhost`
і на ті самі логіни, що й compose:

```powershell
docker compose up -d redis rabbitmq postgres
dotnet run --project src/TicketRush.BookingApi --urls http://localhost:5099
```

Якщо у `.env` змінено паролі, передайте їх змінними середовища, наприклад `$env:RabbitMq__Password = "..."`.
Ендпоінт `/admin/...` локально вимкнений; увімкнути — `$env:Admin__Enabled = "true"`.

## API

| Метод | Шлях | Відповіді |
| --- | --- | --- |
| GET | `/events` | 200 — список подій із залишком місць |
| GET | `/events/{id}` | 200 / 404 |
| POST | `/events/{id}/reservations` + заголовок `Idempotency-Key`, тіло `{"userId":"u1"}` (1–64 символи: літери, цифри, `.` `_` `@` `-`) | 201 — бронь на 5 хв; 200 — повтор з тим самим ключем; 409 — місць немає; 404 |
| POST | `/reservations/{id}/confirm` | 202 — підтверджено, замовлення в черзі; 410 — бронь прострочена/не існує; 503 — черга недоступна, повторіть |
| POST | `/admin/events/{id}/reset`, тіло `{"capacity":100}` | 204 — скинути подію перед тестом (лише при `Admin__Enabled=true`) |
| GET | `/health` | 200 |

Кожна відповідь містить заголовок `X-Instance` — ім'я контейнера, що обробив запит.

## Тести

Потрібен запущений Docker (Testcontainers піднімає Redis):

```powershell
dotnet test
```

Ключовий тест — `ParallelReservations_NeverSellMoreThanCapacity`: 1000 паралельних бронювань на 100 місць → рівно 100 успішних.

## Навантажувальне тестування (k6)

k6 запускається в контейнері (профіль `k6` у compose), локально встановлювати не потрібно.
Під час тесту живий дашборд — http://localhost:5665, після завершення HTML-звіт у `results/`.

**Windows (Docker Desktop):** k6 запускається від uid 1000 і може створити звіт, але не перезаписати наявний
(`permission denied` наприкінці тесту). Перед командами k6 у PowerShell виконайте:

```powershell
$env:K6_USER = "0:0"
```

**Spike (flash sale)** — Габрук (3 інстанси, як в архітектурі):

```powershell
docker compose up -d --scale booking-api=3
docker compose run --rm --no-deps --service-ports -e K6_WEB_DASHBOARD_EXPORT=/results/spike.html k6 run /scripts/spike.js
```

На одному інстансі (ліміт 0.5 CPU) пік у 1000 запитів/с не вміщується: p95 ≈ 2.6 с і k6 не встигає надіслати
частину запитів, хоча oversell і помилок немає.

Параметри: `-e SEATS=100 -e PEAK_RPS=1000 -e CONFIRM_RATIO=0.5 -e EVENT_ID=1`.
Thresholds: p95 бронювання < 300 мс, помилки < 1%, `reservations_ok <= SEATS` (немає oversell);
у teardown перевіряється, що `available >= 0`, і друкується `capacity / available / sold`.

**Load** — Астахов (3 інстанси, 3 хвилини):

```powershell
docker compose up -d --scale booking-api=3
docker compose run --rm --no-deps --service-ports -e K6_WEB_DASHBOARD_EXPORT=/results/load.html k6 run /scripts/load.js
```

Параметри: `-e RATE=600 -e DURATION=3m -e BROWSE_RATIO=0.3 -e CONFIRM_RATIO=0.3 -e EVENT_ID=2`.
Thresholds: p95 бронювання < 300 мс, помилки < 1%, ≥ 500 успішних бронювань/с, жодної відповіді «місць немає».

**Scaling (1 vs 3 інстанси)** — Астахов. Перед кожним запуском дані очищуються, щоб умови були однаковими:

```powershell
docker compose down -v
docker compose up -d --scale booking-api=1
docker compose run --rm --no-deps --service-ports -e K6_WEB_DASHBOARD_EXPORT=/results/scaling-1.html k6 run -e INSTANCES=1 /scripts/scaling.js

docker compose down -v
docker compose up -d --scale booking-api=3
docker compose run --rm --no-deps --service-ports -e K6_WEB_DASHBOARD_EXPORT=/results/scaling-3.html k6 run -e INSTANCES=3 /scripts/scaling.js
```

200 віртуальних користувачів бронюють без пауз (20 с прогрів + 60 с вимірювання). Наприкінці друкуються
бронювання/с, p95 і розподіл запитів між інстансами.

`--no-deps` обов'язковий: без нього `docker compose run` повертає `booking-api` до одного інстансу.

## Результати

Звіти лежать у `results/`, висновки — у звіті до іспиту.

| Метрика | Ціль | Spike, 3 інстанси ([spike.html](results/spike.html)) | Load, 3 інстанси ([load.html](results/load.html)) | Scaling 1 → 3 ([1](results/scaling-1.html), [3](results/scaling-3.html)) |
| --- | --- | --- | --- | --- |
| Пропускна здатність бронювання | ≥ 500 запитів/с | 686 запитів/с у середньому за тест, пік сценарію 1000 запитів/с | 600 бронювань/с (961 запит/с разом з каталогом і confirm) | 12 058 → 20 374 бронювань/с |
| Затримка бронювання | p95 ≤ 300 мс | p95 = 16.7 мс | p95 = 0.46 мс | p95 = 78 → 57 мс (під максимальним навантаженням) |
| Oversell | 0 | 0 (100 броней на 100 місць, `available = 0`) | — (місць більше, ніж бронювань) | — |
| Помилки 5xx | < 1% | 0% | 0% | 0% |
| Масштабування | приріст RPS | — | — | ×1.7 |

Spike: 37 730 запитів за 55 с, з них 100 успішних броней, решта — очікувані `409` («місць немає»);
54 підтвердження → рівно 54 замовлення в PostgreSQL, черга порожня.
Середовище spike: Windows, Docker Desktop, усе на одній машині, 3 інстанси API по 0.5 CPU.
Для порівняння: той самий тест на 1 інстансі з лімітом 0.5 CPU — p95 = 2.62 с, 7 019 запитів k6 не встиг
надіслати (стеля ~557 запитів/с), oversell і помилок немає.

Load: 3 хвилини, 108 001 бронювання, 32 553 підтвердження → рівно 32 553 замовлення в PostgreSQL, черга порожня.

Scaling — медіана трьох запусків (1 інстанс: 11 295 / 12 313 / 12 058; 3 інстанси: 20 176 / 20 374 / 20 439);
HTML-звіти — з першого запуску. Під навантаженням кожен інстанс впирався у свій ліміт 0.5 CPU, а Redis, Nginx
і k6 мали запас, тобто міряється саме Booking API. Приріст менший за ×3: імовірно тому, що ті самі 200
користувачів на 3 інстанси дають кожному менше паралельних запитів і більше витрат CPU на запит
(окремо не перевірялося).

Середовище load і scaling: Linux, AMD Ryzen 7 7700 (8 ядер / 16 потоків), усе на одній машині.

### Знайдені вузькі місця

| Проблема | Симптом | Рішення | Ефект |
| --- | --- | --- | --- |
| Nginx без keepalive до upstream | 16% помилок, p95 1.85 с; у логах nginx `connect() failed (99: Address not available)` — вичерпано ефемерні порти | `keepalive 128` в upstream | 0% помилок, p95 2.4 мс |
| Redis без персистентності | після рестарту Redis і API залишок повертався до початкового — продані місця йшли в продаж удруге | AOF (`appendfsync everysec`) | залишок переживає рестарт |
| `docker compose run k6` прибирав інстанси | після `--scale booking-api=3` запуск k6 лишав один інстанс — тест 1 vs 3 міряв би одне й те саме | `--no-deps`; `scaling.js` перевіряє кількість інстансів перед стартом | усі 3 інстанси отримують порівну запитів |
| Nginx резолвив API лише при старті | нові інстанси після `--scale` не отримували б запитів без перезапуску Nginx | `resolver 127.0.0.11` + `server ... resolve` | інстанси підхоплюються без перезапуску |
| k6 на Linux не міг записати звіт | `Permission denied` у `results/` (контейнер під uid 12345) | `user:` у сервісі `k6` | HTML-звіти зберігаються |
| k6 на Windows не міг перезаписати звіт | з uid 1000 новий файл у `results/` створюється, а наявний — `permission denied` | `$env:K6_USER = "0:0"` перед запуском | звіти перезаписуються |
| 1 інстанс API з лімітом 0.5 CPU під spike | p95 = 2.62 с, 7 019 запитів k6 не встиг надіслати, стеля ~557 запитів/с | spike на 3 інстансах, як в архітектурі | p95 = 16.7 мс, 0% помилок, 100 броней на 100 місць |
