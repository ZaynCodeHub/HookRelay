#!/usr/bin/env python3
"""Submit a signed-in application's sample commerce event using the standard library."""

from argparse import ArgumentParser
from json import dumps
from os import environ
from uuid import NAMESPACE_URL, uuid4, uuid5
from urllib.error import HTTPError
from urllib.request import HTTPRedirectHandler, Request, build_opener


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, request, fp, code, msg, headers, newurl):
        return None


def main():
    parser = ArgumentParser(description=__doc__)
    parser.add_argument("--base-url", default="http://localhost:8080")
    parser.add_argument("--type", choices=[
        "order.created", "order.cancelled", "payment.completed", "payment.failed",
        "shipment.created", "user.registered",
    ], default="order.created")
    parser.add_argument("--idempotency-key", default=None)
    parser.add_argument("--order-id", default=None)
    args = parser.parse_args()

    api_key = environ.get("HOOKRELAY_API_KEY")
    if not api_key:
        parser.error("Set HOOKRELAY_API_KEY to your publisher key.")

    idempotency_key = args.idempotency_key or str(uuid4())
    order_id = args.order_id or f"ORD-{uuid5(NAMESPACE_URL, idempotency_key).hex[:8].upper()}"
    payload = {
        "type": args.type,
        "data": {
            "order_id": order_id,
            "amount": 5000,
            "currency": "PKR",
        },
    }
    request = Request(
        f"{args.base_url.rstrip('/')}/api/v1/events",
        data=dumps(payload).encode("utf-8"),
        headers={
            "Authorization": f"Bearer {api_key}",
            "Content-Type": "application/json",
            "Idempotency-Key": idempotency_key,
        },
        method="POST",
    )
    try:
        with build_opener(NoRedirect()).open(request, timeout=10) as response:
            print(f"HTTP {response.status}\n{response.read().decode()}")
    except HTTPError as error:
        raise SystemExit(f"HTTP {error.code}\n{error.read().decode()}") from error


if __name__ == "__main__":
    main()
