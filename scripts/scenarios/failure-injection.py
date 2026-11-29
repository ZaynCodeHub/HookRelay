#!/usr/bin/env python3
"""Exercise delivery faults on a disposable local HookRelay environment."""
import argparse
import http.cookiejar
import json
import os
import pathlib
import subprocess
import time
import urllib.request


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("mode", choices=["worker-crash", "endpoint-outage", "lost-response"])
    parser.add_argument("--confirm-disposable-environment", action="store_true", required=True)
    parser.add_argument("--base-url", default="http://localhost:8080")
    parser.add_argument("--receiver-url", help="Loopback URL for controlled receiver statistics")
    parser.add_argument("--worker-dll", help="Spawn and manage this local worker instead of Docker Compose")
    parser.add_argument("--deadline", type=int, default=125)
    args = parser.parse_args()

    require_loopback(args.base_url)
    if args.mode == "lost-response":
        if not args.receiver_url or not os.environ.get("Demo__ControlSecret"):
            parser.error("lost-response requires --receiver-url and Demo__ControlSecret")
        require_loopback(args.receiver_url)

    shell = pathlib.Path(__file__).resolve().parents[2]
    client = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(http.cookiejar.CookieJar()))
    demo = args.base_url.rstrip("/") + "/api/v1/demo/sessions"
    session = request(client, demo, "POST", {})
    session_path = f"{demo}/{session['id']}"
    endpoint_id = next(item["id"] for item in session["endpoints"] if item["name"] == "Warehouse")
    endpoint_path = f"{session_path}/endpoints/{endpoint_id}"

    def set_mode(mode):
        return request(client, endpoint_path, "PUT", {"mode": mode})

    def job():
        snapshot = request(client, session_path)
        current = next((item for item in snapshot["events"] if item["id"] == event["eventId"]), None)
        return next((item for item in current["deliveries"] if item["endpointId"] == endpoint_id), None) if current else None

    worker = None
    stopped_container = None
    try:
        if args.worker_dll:
            worker = start_worker(args.worker_dll)
        elif args.mode == "worker-crash":
            live = subprocess.check_output(["docker", "compose", "ps", "-q", "worker"], cwd=shell, text=True).split()
            if len(live) != 1:
                raise RuntimeError("Start exactly one Compose worker for deterministic failure injection.")

        if args.mode == "worker-crash":
            set_mode("timeout")
        elif args.mode == "endpoint-outage":
            set_mode("temporary")
        else:
            set_mode("lostResponse")
        event = request(client, f"{session_path}/events", "POST", {"type": "order.created"})

        if args.mode == "worker-crash":
            before = poll(job, lambda item: item["status"] == "Processing", 15, 0.10)
            if worker is not None:
                worker.kill()
                worker.wait(timeout=10)
                worker = None
            else:
                stopped_container = live[0]
                subprocess.run(["docker", "kill", "--signal", "KILL", stopped_container], check=True)
            set_mode("success")
            if args.worker_dll:
                worker = start_worker(args.worker_dll)
            else:
                subprocess.run(["docker", "start", stopped_container], check=True)
                stopped_container = None
            outcome = poll(job, lambda item: item["status"] == "Delivered", args.deadline, 2)
            assert outcome["id"] == before["id"], outcome
            assert any(attempt["failureKind"] == "lease_expired" for attempt in outcome["attempts"]), outcome
        elif args.mode == "endpoint-outage":
            before = poll(job, lambda item: item["status"] == "RetryScheduled", 25)
            assert before["nextAttemptAt"]
            assert any(attempt["statusCode"] == 503 for attempt in before["attempts"]), before
            set_mode("success")
            outcome = poll(job, lambda item: item["status"] == "Delivered", args.deadline)
        else:
            outcome = poll(job, lambda item: item["status"] == "Delivered", args.deadline)
            session_n = session["id"].replace("-", "")
            stats = request(client, f"{args.receiver_url.rstrip('/')}/control/{session_n}/warehouse",
                            headers={"X-HookRelay-Demo-Control": os.environ["Demo__ControlSecret"]})
            assert len(outcome["attempts"]) >= 2, outcome
            assert stats["processed"] == 1 and stats["lostResponses"] == 1 and stats["duplicates"] >= 1, stats
            print(json.dumps({"receiver": stats}))

        print(json.dumps({"scenario": args.mode, "eventId": event["eventId"], "delivery": outcome}, indent=2))
    finally:
        if stopped_container:
            subprocess.run(["docker", "start", stopped_container], check=False)
        if worker is not None:
            worker.terminate()
            try:
                worker.wait(timeout=25)
            except subprocess.TimeoutExpired:
                worker.kill()
                worker.wait(timeout=10)


def require_loopback(url):
    parsed = urllib.parse.urlsplit(url)
    if parsed.scheme not in {"http", "https"} or parsed.hostname not in {"localhost", "127.0.0.1", "::1"}:
        raise ValueError("Scenarios require a disposable loopback environment.")


def request(client, url, method="GET", body=None, headers=None):
    request_headers = headers or {}
    data = None
    if body is not None:
        data = json.dumps(body).encode("utf-8")
        request_headers = {**request_headers, "Content-Type": "application/json"}
    request = urllib.request.Request(url, data=data, headers=request_headers, method=method)
    with client.open(request, timeout=8) as response:
        payload = response.read()
        return json.loads(payload) if payload else None


def poll(read, done, timeout, interval=0.5):
    cutoff = time.monotonic() + timeout
    latest = None
    while time.monotonic() < cutoff:
        latest = read()
        if latest and done(latest):
            return latest
        time.sleep(interval)
    raise TimeoutError(f"Expected delivery state did not arrive. Last state: {latest}")


def start_worker(dll):
    binary = os.environ.get("DOTNET_BIN", "dotnet")
    return subprocess.Popen([binary, str(pathlib.Path(dll).resolve())], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


if __name__ == "__main__":
    main()
