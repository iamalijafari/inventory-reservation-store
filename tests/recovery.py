"""Recreate a Compose broker in a fresh project, preserving its named volume."""
import json
import os
import secrets
import subprocess
import time
import uuid
from pathlib import Path
from urllib.request import Request, urlopen
from urllib.error import URLError

root = Path(__file__).resolve().parents[1]
project = "orchard-recovery-" + uuid.uuid4().hex[:12]
env = dict(os.environ, SHOP_PASSWORD=secrets.token_hex(20))
url = "http://127.0.0.1:5080"
attempt = str(uuid.uuid4())


def compose(*args):
    return subprocess.check_output(
        ["docker", "compose", "-f", str(root / "compose.yaml"), "-p", project, *args],
        env=env, text=True, timeout=300).strip()


def read(path):
    with urlopen(url + path, timeout=4) as response:
        return json.load(response)


def until(label, condition):
    deadline = time.monotonic() + 90
    while time.monotonic() < deadline:
        try:
            if condition():
                print("PASS", label, flush=True)
                return
        except (ConnectionResetError, URLError, TimeoutError, subprocess.CalledProcessError):
            pass
        time.sleep(1)
    raise RuntimeError("Timed out: " + label)


def ready():
    rows = compose("exec", "-T", "broker", "rabbitmqctl", "-q", "list_queues",
                   "name", "messages_ready").splitlines()
    return any(row.split() == ["reserve.v1", "1"] for row in rows)


def outbox_empty():
    return compose("exec", "-T", "orders-db", "psql", "-U", "shop", "-d", "orders",
                   "-Atc", "SELECT count(*) FROM outbox") == "0"


try:
    compose("up", "-d", "--build")
    until("fresh storefront available", lambda: read("/products/sample-001")["available"] == 3)
    compose("stop", "inventory")
    body = json.dumps(dict(attemptId=attempt, productId="sample-001", quantity=2)).encode()
    with urlopen(Request(url + "/attempts", data=body, headers={"Content-Type": "application/json"}), timeout=5) as response:
        assert response.status == 202 and json.load(response)["attemptId"] == attempt
    until("confirmed intent ready and Orders outbox empty", lambda: ready() and outbox_empty())
    assert read("/attempts/" + attempt)["status"] == "pending"
    before = compose("ps", "-q", "broker")
    compose("up", "-d", "--force-recreate", "--no-deps", "broker")
    assert before and compose("ps", "-q", "broker") != before
    until("ready intent survived broker container replacement", ready)
    compose("start", "inventory")
    until("original attempt reserved", lambda: read("/attempts/" + attempt)["status"] == "reserved")
    result = read("/attempts/" + attempt)
    assert result["attemptId"] == attempt and result["quantity"] == 2 and result["reservationId"]
    assert read("/products/sample-001")["available"] == 1
    print("PASS", attempt, "reserved two units, one remaining")
except Exception:
    try:
        logs = compose("logs", "--no-color", "--tail", "80", "orders", "inventory")
        print(logs.replace(env["SHOP_PASSWORD"], "[redacted]"), flush=True)
    except (OSError, subprocess.SubprocessError):
        print("Compose service logs unavailable", flush=True)
    raise
finally:
    compose("down", "-v")
