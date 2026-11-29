#!/usr/bin/env python3
"""Verify the server-backed demonstration and its durable attempt history."""
import argparse
import http.cookiejar
import json
import time
from urllib.error import HTTPError
from urllib.request import HTTPCookieProcessor, Request, build_opener


class Demo:
    def __init__(self, base):
        self.base = f"{base.rstrip('/')}/api/v1/demo"
        self.http = build_opener(HTTPCookieProcessor(http.cookiejar.CookieJar()))

    def request(self, path, method="GET", payload=None, expected=200):
        body = None if payload is None else json.dumps(payload).encode()
        request = Request(self.base + path, data=body, method=method, headers={
            "Content-Type": "application/json",
        })
        try:
            response = self.http.open(request, timeout=10)
        except HTTPError as error:
            response = error

        with response:
            raw = response.read()
            if response.status != expected:
                raise RuntimeError(f"{method} {path} returned {response.status}: {raw.decode()}")
            return json.loads(raw) if raw else None

    def wait_for_delivery(self, session, event_id, endpoint_id, accepted_states, seconds=25):
        stop = time.monotonic() + seconds
        while time.monotonic() < stop:
            snapshot = self.request(session)
            event = next(item for item in snapshot["events"] if item["id"] == event_id)
            delivery = next(item for item in event["deliveries"] if item["endpointId"] == endpoint_id)
            if delivery["status"] in accepted_states:
                return delivery
            time.sleep(0.6)
        raise RuntimeError(f"Delivery {delivery['id']} stayed in state {delivery['status']}")


def exercise(base):
    client = Demo(base)
    assert client.request("/")["enabled"], "Enable the server-backed demo for this scenario."
    session = client.request("/sessions", "POST")
    root = f"/sessions/{session['id']}"
    Demo(base).request(root, expected=404)
    destinations = {item["name"]: item["id"] for item in session["endpoints"]}
    assert set(destinations) == {"Warehouse", "Accounting", "Shipping"}

    accounting = destinations["Accounting"]
    control = f"{root}/endpoints/{accounting}"
    client.request(control, "PUT", {"mode": "temporary"}, expected=204)
    event = client.request(f"{root}/events", "POST", {"type": "order.created"}, expected=202)["eventId"]
    failed = client.wait_for_delivery(root, event, accounting, {"RetryScheduled"})
    assert failed["attempts"][0]["statusCode"] >= 500
    assert failed["nextAttemptAt"]

    client.request(control, "PUT", {"mode": "success"}, expected=204)
    recovered = client.wait_for_delivery(root, event, accounting, {"Delivered"})
    assert recovered["id"] == failed["id"]
    assert len(recovered["attempts"]) >= 2
    assert 200 <= recovered["attempts"][-1]["statusCode"] < 300
    for endpoint in ("Warehouse", "Shipping"):
        delivered = client.wait_for_delivery(root, event, destinations[endpoint], {"Delivered"})
        assert len(delivered["attempts"]) == 1

    client.request(control, "PUT", {"mode": "lostResponse"}, expected=204)
    event = client.request(f"{root}/events", "POST", {"type": "payment.completed"}, expected=202)["eventId"]
    recovered = client.wait_for_delivery(root, event, accounting, {"Delivered"})
    assert len(recovered["attempts"]) == 2
    assert recovered["attempts"][0]["statusCode"] is None
    assert 200 <= recovered["attempts"][-1]["statusCode"] < 300
    print("Verified demo isolation, 3-way fan-out, persisted retry, recovery, and a lost-response retry.")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--base", default="http://localhost:8080")
    exercise(parser.parse_args().base)
