# Fold & Field

[![Broker recovery CI](https://github.com/iamalijafari/inventory-reservation-store/actions/workflows/broker-recovery.yml/badge.svg?event=pull_request)](https://github.com/iamalijafari/inventory-reservation-store/actions/workflows/broker-recovery.yml)

A small stationery storefront with a real reservation workflow. Orders serves the handcrafted storefront and accepts attempts. Inventory owns the stock ledger. Each ASP.NET Core service owns a PostgreSQL database. RabbitMQ carries reservation intents and outcomes.

## Interactive Failure Lab

Explore the [Interactive Failure Lab](https://failure-lab.iamalijafari.chatgpt.site) for browser-based educational simulations of broker downtime and the transactional outbox, idempotency and message redelivery, and concurrent stock reservations. These are simulations, not live infrastructure.

## Storefront demo

Start with three journals in stock. Reserve the last three, and the storefront confirms the reservation and marks the product sold out.

![Fold & Field desktop storefront with three journals available](docs/images/storefront.jpg)

<img src="docs/images/reservation-sold-out.jpg" width="330" alt="Mobile storefront showing a successful three-journal reservation and sold-out inventory">

The screenshots come from the running app. In a separate local test, ten parallel requests to the Inventory API competed for those three units: one returned `201 Created`, nine returned `409 insufficient_stock`, and available stock ended at zero. The [broker recovery check](https://github.com/iamalijafari/inventory-reservation-store/actions/runs/49948175151) independently verifies that an order completes after its queued message survives a RabbitMQ container replacement.

## Run the demo

With Docker Compose v2, from the project root:

```sh
export SHOP_PASSWORD="$(openssl rand -hex 20)"
docker compose up --build -d
curl -fsS http://localhost:5080/products/sample-001
```

Open http://localhost:5080. A fresh volume starts with three journals. Refreshing or restarting preserves stock. Keep the generated password for this local stack. Run `docker compose down` to stop it. To see a genuine conflict, open two tabs before reserving all three journals in one. Submit the stale quantity in the other tab. Both shoppers see the final stock.

## Repeat the checks

Stop the demo first to free ports 5080 and 5081. Start a new disposable Compose project each run:

```sh
export SHOP_PASSWORD="$(openssl rand -hex 20)"
export COMPOSE_PROJECT_NAME="orchard-test-$(date +%s)"
export COMPOSE_FILE=compose.yaml:compose.test.yaml
docker compose up -d --build inventory orders broker
until curl -fsS http://localhost:5080/products/sample-001; do sleep 1; done
docker compose build checks
docker compose run --rm checks
```

The C# executable exits with an error on a failed assertion. Use the following commands on that disposable stack for the browser check. It restocks the sample consumed by the inventory checks. Python with Playwright and Chromium are needed on the host.

```sh
docker compose exec -T inventory-db psql -U shop -d inventory_test -c "UPDATE product SET available=3 WHERE id='sample-001'"
python -m venv .venv
. .venv/bin/activate
pip install playwright
playwright install chromium
python tests/shop.py
docker compose down -v
```

## Architecture and API

**Inventory** uses the `Reserve` domain request to enforce a named product and positive quantity. `ClaimStock` coordinates a conditional SQL update, reservation insert and recorded outcome in one transaction. The predicate checks availability while PostgreSQL locks the row. A database check independently enforces nonnegative stock. Direct clients can POST `{"productId":"sample-001","quantity":3}` to `http://localhost:5081/reservations`. Success returns a 201 receipt. Insufficient availability returns a 409 problem with code `insufficient_stock`. `ReadProduct` handles product queries.

**Orders** accepts a client-generated attempt ID, product and quantity at `POST /attempts`. `SubmitAttempt` creates a pending attempt and queues its intent in one transaction. The same ID and payload can be safely retried. Reuse with different values returns 409. `ReadAttempt` returns the status at `GET /attempts/{id}`. The product read goes through Inventory over HTTP. The browser keeps an unfinished attempt in session storage so a lost response or reload can resume it.

**Delivery** uses durable queues, persistent messages, publisher confirms and transactional outboxes. Each relay acknowledges a delivery after the receiving service commits. Failure after publish but before deletion, or after handling but before acknowledgement, can produce redelivery. Inventory's unique attempt key prevents a second stock claim. Orders applies a terminal outcome only to a pending attempt. Broker or consumer downtime leaves accepted attempts pending. After reconnection, queued work drains. If a service cannot open its own database at startup, restart that service once its database is available. This local demo assumes intact database and broker volumes and trusted, schema-compatible publishers.

**Tests** hold the product row from a test connection, observe two API backends waiting at the actual conditional update in PostgreSQL and release them together. A disposable trigger forces a failure after the reservation insert, before commit. The test then reads stock and reservations from a new connection. Further checks exercise the database constraint, competing Orders requests and replay through RabbitMQ. The test-only trigger and locking logic live in Checks.

## Broker recreation check

With Docker Compose v2, Python 3 and ports 5080 and 5081 free, run `python3 tests/recovery.py`. The script creates a disposable Compose project and removes its volumes on exit. It stops Inventory, submits one synthetic attempt through Orders, and observes a ready intent in RabbitMQ after the Orders outbox empties. It replaces the broker container with its volume attached, verifies the intent is still ready, starts Inventory and checks the original attempt and remaining stock. Compose pins the hostname to `broker` so the replacement node opens the same RabbitMQ data directory. This covers volumes initialized with the stable hostname. Existing installations with an older generated node name require migration before recreation.

The storefront pauses after eight pending status reads. **Check again** reads the original accepted attempt. If initial submission was interrupted before acknowledgement, **Try again** retries with the original idempotency key.

## Submitting an order while RabbitMQ is offline

On 2026-12-20, a manual check on a disposable Compose stack with both services, PostgreSQL and RabbitMQ verified that Orders accepted a request for two journals while the broker was offline. After restart, the original attempt completed without a second POST. Tested revision: `8f6e61156dc145ee5817dfa59cd6136909adbe3d`.

| Observation (UTC) | Orders response | Matching Orders outbox rows | Available journals | Reservations |
|---|---|---:|---:|---:|
| Healthy baseline | — | — | 3 | 0 |
| 09:18:54, broker offline | POST returned `202`. GET returned `pending` with no reservation ID. | 1 | 3 | 0 |
| 09:18:58, after restart | GET returned `reserved` for the original attempt. | 0 | 1 | 1 for two units |

Replaying the same POST after recovery returned `202` and preserved the reservation ID. Reusing the ID with quantity `1` returned `409`. Stock, reservations and the outbox stayed at their post-recovery counts.

[Reproduce the offline submission](docs/broker-offline-submission.md) to inspect the intent in PostgreSQL before publication. The [broker recreation check](tests/recovery.py) examines an intent already queued in RabbitMQ. The ten-request Inventory concurrency check used independent requests. This manual run did not force broker redelivery.
