# Reproduce an order submitted during a broker outage

From the repository root, use one Bash shell with Docker Compose v2, curl, OpenSSL, Python 3 and ports 5080 and 5081 free. Use the default Compose file and fresh volumes so the stock observations are comparable.

```bash
export COMPOSE_FILE=compose.yaml
export COMPOSE_PROJECT_NAME="fold-outage-$(openssl rand -hex 6)"
export SHOP_PASSWORD="$(openssl rand -hex 20)"
id=$(python3 -c 'import uuid; print(uuid.uuid4())')
url=http://127.0.0.1:5080

submit() {
  curl -sS -w '\nHTTP %{http_code}\n' -H 'Content-Type: application/json' \
    -d "{\"attemptId\":\"$id\",\"productId\":\"sample-001\",\"quantity\":$1}" \
    "$url/attempts"
}

snapshot() {
  curl -fsS "$url/attempts/$id"
  docker compose exec -T orders-db psql -U shop -d orders -c \
    "SELECT count(*) AS matching_outbox FROM outbox WHERE body::jsonb->>'AttemptId' = '$id';"
  docker compose exec -T inventory-db psql -U shop -d inventory -c \
    "SELECT available FROM product WHERE id='sample-001';
     SELECT id, quantity FROM reservation WHERE product='sample-001';"
}

docker compose up -d --build
# Wait for the product read to succeed. Confirm three available and zero reservations.
curl -fsS "$url/products/sample-001"
docker compose exec -T inventory-db psql -U shop -d inventory -c \
  "SELECT count(*) FROM reservation WHERE product='sample-001';"

docker compose stop broker
docker compose ps -a    # Confirm only the broker stopped.
submit 2                # Send once. Expect HTTP 202.
snapshot                # Pending, one matching outbox row, three available, no reservation.
docker compose start broker
```

Repeat `snapshot` until the original attempt reports `reserved` and its outbox row has cleared. Record its reservation ID. Check for one available journal and one two-unit reservation before sending the replay requests.

```bash
submit 2                # Identical replay returns 202.
submit 1                # Reused ID with a different quantity returns 409.
snapshot                # Same reservation ID, stock and row counts.
docker compose down -v  # Remove this disposable project and its volumes.
```
