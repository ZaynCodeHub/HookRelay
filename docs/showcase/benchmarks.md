# HookRelay load test

Runs used a local .NET 10 API and workers, a PostgreSQL 17.12 container, and a separate receiver that verified the HMAC signature for each delivery. All events belonged to one publisher application and matched one healthy receiver. Workers used 12 concurrent slots each. The benchmark-only tenant cap was raised to 20,000 events per minute. This workload exercises durable acceptance and HTTP delivery on loopback.

The November 29, 2026 environment exposed three logical CPUs on AMD EPYC 9V45, with a two-CPU cgroup quota and an 8 GiB memory limit. The API, database, receiver, workers, and k6 generator shared that environment. The measured programs used Release builds. Each workload was sampled once. The comparison reused a warm stack as worker count increased, and local verification tasks shared the machine during the session.

| Run | Workers | Accepted | Delivered | Accepted/s | Delivered/s | HTTP p50 / p95 / p99 | Peak sampled queue |
| --- | ---: | ---: | ---: | ---: | ---: | --- | ---: |
| Smoke | 1 | 10 | 10 | 9.1 | 166.4 | 53.5 / 505.1 / 506.4 ms | 0 |
| Comparison | 1 | 1,000 | 1,000 | 34.6 | 35.6 | 493.2 / 1904.1 / 2453.5 ms | 19 |
| Comparison | 2 | 1,000 | 1,000 | 132.9 | 133.0 | 166.5 / 347.7 / 491.8 ms | 3 |
| Comparison | 4 | 1,000 | 1,000 | 77.5 | 80.0 | 267.5 / 677.3 / 1109.3 ms | 10 |
| 10,000-event burst | 2 | 10,000 | 10,000 | 126.1 | 128.0 | 717.3 / 1409.1 / 2279.3 ms | 23 |
| Sustained | 1 | 2,374 | 2,374 | 19.8 | 19.9 | 7.8 / 1355.1 / 2581.4 ms | 8 |
| Stress | 1 | 11,325 | 11,325 | 75.7 | 76.1 | 633.1 / 1937.5 / 2180.6 ms | 151 |

| Run | Dropped iterations | Rate-limit / backpressure / unexpected responses | Acceptance-to-last completion | k6 thresholds |
| --- | ---: | --- | ---: | --- |
| Smoke, 1 worker(s) | 0 | 0 / 0 / 0 | 0.96 s | Passed |
| Comparison, 1 worker(s) | 0 | 0 / 0 / 0 | 28.79 s | Passed |
| Comparison, 2 worker(s) | 0 | 0 / 0 / 0 | 7.55 s | Passed |
| Comparison, 4 worker(s) | 0 | 0 / 0 / 0 | 12.92 s | Passed |
| 10,000-event burst, 2 worker(s) | 0 | 0 / 0 / 0 | 78.96 s | Passed |
| Sustained, 1 worker(s) | 27 | 0 / 0 / 0 | 119.94 s | Passed |
| Stress, 1 worker(s) | 1,687 | 0 / 0 / 0 | 149.37 s | Passed |

Every run reconciled accepted events with persisted events and expected delivery rows. The burst finished 0.067 seconds after the last accepted event timestamp. The measured delivery rate uses the time between the first and last terminal records. Queue peaks come from periodic SQL samples, which can miss short spikes. Dropped iterations are planned arrivals that k6 did not inject when it ran out of available virtual users.

In the burst, Docker sampled the PostgreSQL container at up to 201.8% CPU and 2.725GiB memory. PostgreSQL reported 65,833 additional committed transactions, 83,802,177 shared buffer hits, 0 additional block reads, and no additional deadlocks. Cumulative block-write time increased by 82.2 ms. The API reached 302 MiB sampled process RSS. The raw data includes RSS and lifetime CPU time by process and Docker samples for the database.

Two workers delivered the most events per second in the worker comparison. Four workers had lower throughput on this shared host. The comparison began with colder processes than the later runs and has one trial per worker count. Use repetitions and controlled warm-up when choosing production capacity.

The burst submitted 10,000 requests over the duration of the run with 100 concurrent virtual users. Simultaneous 10,000-request capacity, multiple receiver fan-out, real-world network latency, and production capacity remain unmeasured.

## Frontend bundle measurement

Moving secondary routes behind dynamic imports reduced the Vite entry bundle from 1,181.28 kB to 1,029.66 kB. The corresponding gzip sizes were 355.87 kB and 311.19 kB. This measures built file size.

[Run the scenarios locally](../../tests/load/README.md) · [Raw measurements and database reconciliation](benchmarks-data/)
