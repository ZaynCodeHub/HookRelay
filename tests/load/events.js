import http from 'k6/http'
import { check } from 'k6'
import { scenario } from 'k6/execution'
import { Counter, Rate } from 'k6/metrics'

const mode = __ENV.MODE || 'smoke'
const baseUrl = (__ENV.HOOKRELAY_BASE_URL || 'http://localhost:8080').replace(/\/$/, '')
const key = __ENV.HOOKRELAY_API_KEY
const runId = __ENV.HOOKRELAY_RUN_ID
const type = __ENV.HOOKRELAY_EVENT_TYPE || 'order.created'

if (!key || !runId) {
  throw new Error('Set HOOKRELAY_API_KEY and a unique HOOKRELAY_RUN_ID for the test application')
}

const scenarios = {
  smoke: { executor: 'shared-iterations', vus: 2, iterations: 10, maxDuration: '30s' },
  compare: { executor: 'shared-iterations', vus: Number(__ENV.K6_COMPARE_VUS || 25), iterations: Number(__ENV.K6_COMPARE_EVENTS || 1000), maxDuration: '3m' },
  burst: { executor: 'shared-iterations', vus: Number(__ENV.K6_BURST_VUS || 100), iterations: 10000, maxDuration: '5m' },
  sustained: {
    executor: 'constant-arrival-rate', rate: Number(__ENV.K6_RATE || 20), timeUnit: '1s',
    duration: __ENV.K6_SUSTAINED_DURATION || '2m', preAllocatedVUs: 20, maxVUs: 100,
  },
  stress: {
    executor: 'ramping-arrival-rate', startRate: 5, timeUnit: '1s',
    stages: [{ target: 25, duration: '30s' }, { target: 100, duration: '45s' }, { target: 200, duration: '45s' }, { target: 0, duration: '30s' }],
    preAllocatedVUs: 30, maxVUs: 200,
  },
}

if (!Object.hasOwn(scenarios, mode)) throw new Error('MODE must be smoke, compare, burst, sustained or stress')

const minimumAccepted = Number(__ENV.K6_MIN_ACCEPTANCE || (mode === 'stress' ? 0.01 : mode === 'burst' ? 0.50 : 0.95))
const maximumP95 = Number(__ENV.K6_MAX_P95_MS || (mode === 'smoke' ? 1500 : 2500))
if (!Number.isFinite(minimumAccepted) || minimumAccepted < 0 || minimumAccepted > 1 ||
    !Number.isFinite(maximumP95) || maximumP95 <= 0 || !/^[A-Za-z0-9_-]{1,48}$/.test(runId)) {
  throw new Error('Invalid run identifier or thresholds')
}

export const options = {
  scenarios: { [mode]: scenarios[mode] },
  summaryTrendStats: ['min', 'avg', 'p(50)', 'p(95)', 'p(99)', 'max'],
  thresholds: {
    'http_req_duration{expected_response:true}': [`p(95)<${maximumP95}`],
    accepted_rate: [`rate>=${minimumAccepted}`],
    unexpected_rate: ['rate<0.01'],
  },
}

// Capacity rejections are counted separately from programming and infrastructure errors.
http.setResponseCallback(http.expectedStatuses(202, 429, 503))
const accepted = new Counter('events_accepted')
const limited = new Counter('requests_rate_limited')
const backpressure = new Counter('requests_backpressure')
const unexpected = new Rate('unexpected_rate')
const acceptedRate = new Rate('accepted_rate')

export default function () {
  const sequence = scenario.iterationInTest
  const response = http.post(`${baseUrl}/api/v1/events`, JSON.stringify({
    type,
    data: { benchmarkRun: runId, sequence, orderId: `ORD-${sequence}`, amount: 5000, currency: 'USD' },
  }), {
    headers: {
      Authorization: `Bearer ${key}`,
      'Content-Type': 'application/json',
      'Idempotency-Key': `${runId}-${sequence}`,
    },
    tags: { name: 'POST /api/v1/events' },
    timeout: '30s',
  })

  const validAcceptance = response.status === 202 &&
    check(response, { 'accepted response has an event identifier': item => {
      const id = item.json('eventId')
      return typeof id === 'string' && id !== '00000000-0000-0000-0000-000000000000'
    } })
  accepted.add(validAcceptance ? 1 : 0)
  acceptedRate.add(validAcceptance)
  const queueFull = response.status === 429 && response.json('title') === 'The organization delivery queue is full.'
  limited.add(response.status === 429 && !queueFull ? 1 : 0)
  backpressure.add(queueFull || response.status === 503 ? 1 : 0)
  unexpected.add(!validAcceptance && response.status !== 429 && response.status !== 503)
}
