# Load and recovery tests

The publisher load injects synthetic events into a disposable workspace. The receiver is a local controlled endpoint. Use Docker and PostgreSQL, .NET 10, k6, curl, jq and OpenSSL.

```sh
tests/load/local-stack.sh --confirmed-disposable-database smoke
tests/load/local-stack.sh --confirmed-disposable-database burst
tests/load/local-stack.sh --confirmed-disposable-database compare
tests/load/local-stack.sh --confirmed-disposable-database sustained
tests/load/local-stack.sh --confirmed-disposable-database stress
```

The harness builds the Release configuration, starts its own database and processes, and removes them on exit. Use a separate stack from any environment containing real data. `burst` uses 100 virtual users by default and makes 10,000 submissions. `compare` runs the same volume with one, two, and four workers. `sustained` defaults to 20 events per second for two minutes. `stress` ramps the offered arrival rate up to 200 events per second. View the exact thresholds in `events.js`.

The script writes the k6 summary, queue and resource samples, pre/post database statistics, and durable record reconciliation under `artifacts/load`. The API response count must match the PostgreSQL event count. The reconciler also checks that the expected job count matches persisted deliveries and the queue drains.

Use `scripts/scenarios/demo-outage.py` to exercise the standard demo. `scripts/scenarios/failure-injection.py --help` describes controlled hard worker termination and recovery. The production backup and restoration procedure is in the [operations runbook](../../docs/runbooks/operations.md).

See the [measured runs](../../docs/showcase/benchmarks.md) for test conditions and results.
