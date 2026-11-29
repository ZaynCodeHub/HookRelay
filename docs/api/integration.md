# Publish events

Create an application and an API key with `events:write` in the dashboard. Copy the key on creation and keep it server-side. These examples use the local Compose deployment at `http://localhost:8080`.

## HTTP

```sh
export HOOKRELAY_API_KEY='paste-the-one-time-value'
curl --fail-with-body -sS http://localhost:8080/api/v1/events \
  -H "Authorization: Bearer $HOOKRELAY_API_KEY" \
  -H 'Content-Type: application/json' \
  -H 'Idempotency-Key: order-1001-created' \
  -d '{"type":"order.created","data":{"order_id":"ORD-1001","amount":5000,"currency":"PKR"}}'
```

HTTP 202 confirms that HookRelay accepted the event. The response includes `eventId`, `status`, and `deliveryCount`. Fetch the event from the application dashboard to see delivery progress. For HTTP 429, back off according to `Retry-After` when available. An identical resubmission under the same idempotency key returns the original event. Reusing that key with different content returns HTTP 409.

## C#

```csharp
using System.Net.Http.Headers;
using System.Net.Http.Json;

using var client = new HttpClient { BaseAddress = new Uri("http://localhost:8080") };
var key = Environment.GetEnvironmentVariable("HOOKRELAY_API_KEY")
    ?? throw new InvalidOperationException("Set HOOKRELAY_API_KEY.");
using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/events");
request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
request.Headers.Add("Idempotency-Key", "order-1001-created");
request.Content = JsonContent.Create(new
{
    type = "order.created",
    data = new { order_id = "ORD-1001", amount = 5000, currency = "PKR" }
});
using var response = await client.SendAsync(request);
response.EnsureSuccessStatusCode();
Console.WriteLine(await response.Content.ReadAsStringAsync());
```

## Python

```python
import json
import os
from urllib.request import Request, urlopen

body = json.dumps({
    "type": "order.created",
    "data": {"order_id": "ORD-1001", "amount": 5000, "currency": "PKR"},
}).encode()
request = Request("http://localhost:8080/api/v1/events", data=body, headers={
    "Authorization": f"Bearer {os.environ['HOOKRELAY_API_KEY']}",
    "Content-Type": "application/json",
    "Idempotency-Key": "order-1001-created",
})
with urlopen(request, timeout=10) as response:
    print(json.load(response))
```

## JavaScript

```js
const key = process.env.HOOKRELAY_API_KEY;
if (!key) throw new Error("Set HOOKRELAY_API_KEY.");
const response = await fetch("http://localhost:8080/api/v1/events", {
  method: "POST",
  headers: {
    Authorization: `Bearer ${key}`,
    "Content-Type": "application/json",
    "Idempotency-Key": "order-1001-created"
  },
  body: JSON.stringify({
    type: "order.created",
    data: { order_id: "ORD-1001", amount: 5000, currency: "PKR" }
  })
});
if (!response.ok) throw new Error(await response.text());
console.log(await response.json());
```

## Verify a delivery

The JSON body contains `id` (event ID), `deliveryId`, `type`, `createdAt`, and `data`. Read `X-HookRelay-Id` and `X-HookRelay-Timestamp`. Validate the timestamp against your clock within a five-minute tolerance. Compute an HMAC-SHA256 with the signing secret's UTF-8 bytes over the UTF-8 prefix `<delivery-id>.<unix-timestamp>.` followed by the exact body bytes. The expected `X-HookRelay-Signature` is `v1=` plus the lowercase hex digest. Use a constant-time comparison. Use the delivery ID for durable receiver-side deduplication.

The development API exposes [Swagger UI](http://localhost:8080/swagger/index.html) when routed by the local reverse proxy. The executable request collection is in [hookrelay.http](hookrelay.http).
