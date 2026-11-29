export type Role = 'Owner' | 'Administrator' | 'Developer' | 'Viewer'
export type Organization = { id: string; name: string; role: Role }
export type Session = { id: string; email: string; displayName: string; organizations: Organization[] }
export type Page<T> = { items: T[]; total: number; page: number; pageSize: number }
export type Application = { id: string; name: string; description: string; environment: string; createdAt: string }
export type Destination = {
  id: string; applicationId: string; name: string; url: string; description: string; enabled: boolean
  eventTypes: string[]; timeoutSeconds: number; maxAttempts: number; maxRetryHours: number
  rateLimit: number; concurrencyLimit: number; createdAt: string
}
export type Attempt = { id?: string | number; number: number; attemptedAt: string; statusCode?: number | null; latencyMs?: number; failureKind?: string; nextAttemptAt?: string | null; status?: string; response?: string; startedAt?: string; finishedAt?: string; attemptNumber?: number; classification?: string; detail?: string }
export type Delivery = { id: string; eventId: string; endpointId: string; endpointName: string; eventType?: string; status: string; createdAt: string; nextAttemptAt?: string | null; attempts?: Attempt[]; attemptCount?: number; note?: string; investigationNote?: string; lastFailure?: string }
export type RelayEvent = { id: string; type: string; applicationId: string; applicationName?: string; createdAt: string; status: string; data?: unknown; payload?: unknown; deliveries?: Delivery[]; deliveryCount?: number; deliveredCount?: number }
export type ApiKey = { id: string; applicationId: string; name: string; prefix: string; expiresAt?: string; revokedAt?: string; lastUsedAt?: string; createdAt: string; scopes: string[]; secret?: string }
export type Audit = { id: string; action: string; resourceType?: string; resourceId?: string; actorId?: string; createdAt: string }
export type Member = { id: string; userId?: string; email: string; displayName?: string; role: Role; createdAt?: string }
export type SeriesPoint = { date: string; events: number; delivered: number; failed: number; retries: number }
export type EndpointHealth = { id: string; name: string; delivered: number; failed: number; pending: number; successRate: number }
export type Breakdown = { name: string; count: number }
export type Analytics = {
  totalEvents: number; totalDeliveries: number; delivered: number; failed: number; pending: number
  retryCount: number; successRate: number; averageLatencyMs: number; p95LatencyMs: number
  queueDepth: number; oldestPendingAgeSeconds: number; series: SeriesPoint[]
  endpointHealth: EndpointHealth[]; failureReasons: Breakdown[]; eventTypes: Breakdown[]; applications: Breakdown[]
}

export class ApiError extends Error {
  constructor(readonly status: number, message: string) { super(message) }
}
export async function api<T>(path: string, options: RequestInit = {}, csrf = false): Promise<T> {
  const headers = new Headers(options.headers)
  if (options.body) headers.set('Content-Type', 'application/json')
  if (csrf && options.method && options.method !== 'GET') {
    const { token } = await api<{ token: string }>('/auth/csrf')
    headers.set('X-CSRF-Token', token)
  }
  let response: Response
  try {
    response = await fetch('/api/v1' + path, { ...options, headers, credentials: 'same-origin' })
  } catch {
    throw new ApiError(0, 'HookRelay could not reach the API. Please try again.')
  }
  if (response.status === 204) return undefined as T
  const contentType = response.headers.get('content-type') ?? ''
  const body = contentType.includes('json') ? await response.json() : null
  if (!response.ok) {
    const details = body?.errors ? Object.values(body.errors).flat().join(' ') : ''
    throw new ApiError(response.status, details || body?.detail || body?.title || ('The API returned HTTP ' + response.status + '.'))
  }
  if (body === null && response.status !== 202) throw new ApiError(0, 'The API returned an unexpected response.')
  return body as T
}

export function write<T>(path: string, method: string, body?: unknown) {
  return api<T>(path, { method, body: body === undefined ? undefined : JSON.stringify(body) }, true)
}

export const eventTypes = ['order.created', 'order.cancelled', 'payment.completed', 'payment.failed', 'shipment.created', 'user.registered']
const ago = (minutes: number) => new Date(Date.now() - minutes * 60_000).toISOString()
export const examples = [
  { id: 'app_storefront', name: 'Storefront API', environment: 'Production', description: 'Order and customer lifecycle for the online storefront.', createdAt: ago(28_800) },
  { id: 'app_payments', name: 'Payments', environment: 'Production', description: 'Payment processor notifications and reconciliation.', createdAt: ago(22_400) },
  { id: 'app_logistics', name: 'Logistics', environment: 'Staging', description: 'Shipment and fulfillment pipeline.', createdAt: ago(19_200) },
] satisfies Application[]
export const sampleDestinations = ['Warehouse API', 'Accounting Sync', 'Shipping Gateway', 'Customer CRM'].map((name, index): Destination => ({
  id: 'ep_' + (index + 1), applicationId: examples[index === 1 ? 1 : index === 2 ? 2 : 0].id, name, url: 'https://' + name.toLowerCase().replace(/ /g, '-') + '.example/webhooks',
  description: 'Demonstration destination.', enabled: true, eventTypes: eventTypes.slice(index, index + 3), timeoutSeconds: 10,
  maxAttempts: 8, maxRetryHours: 24, rateLimit: 60, concurrencyLimit: 4, createdAt: ago(12_000),
}))
const seedRows = [
  ['a7f3c92b', 'order.created', 'Delivered', '2 min ago', 3, 3],
  ['d81e04ac', 'payment.completed', 'Delivered', '5 min ago', 2, 2],
  ['c3bf8019', 'shipment.created', 'Retrying', '8 min ago', 2, 1],
  ['f094e6d7', 'order.cancelled', 'Delivered', '12 min ago', 3, 3],
  ['8b72aefe', 'payment.failed', 'Failed', '18 min ago', 2, 1],
  ['5c2a90fe', 'user.registered', 'Delivered', '24 min ago', 1, 1],
  ['f702ac88', 'order.created', 'Delivered', '36 min ago', 3, 3],
  ['ecc29747', 'shipment.created', 'Pending', '47 min ago', 2, 0],
] as const

export function demoAttempt(status: string, number: number, attemptedAt: string): Attempt {
  const succeeded = status === 'Delivered'
  return {
    number, attemptedAt, statusCode: succeeded ? 200 : status === 'Retrying' ? 503 : 410,
    latencyMs: succeeded ? 112 + number * 11 : 37, failureKind: succeeded ? undefined : status === 'Retrying' ? 'Temporary server error' : 'Endpoint returned HTTP 410',
    status,
  }
}
export function deriveEvent(event: RelayEvent): RelayEvent {
  const deliveries = event.deliveries ?? []
  const deliveredCount = deliveries.filter((delivery) => delivery.status === 'Delivered').length
  let status = 'Accepted'
  if (deliveries.some((delivery) => delivery.status === 'Retrying')) status = 'Retrying'
  else if (deliveries.some((delivery) => delivery.status === 'Pending')) status = 'Pending'
  else if (deliveries.some((delivery) => delivery.status === 'Failed')) status = 'Failed'
  else if (deliveries.length) status = 'Delivered'
  return { ...event, deliveredCount, deliveryCount: deliveries.length, status }
}
export const sampleEvents: RelayEvent[] = seedRows.map(([id, type, status, minutes, count, done], index) => {
  const createdAt = ago(parseInt(minutes, 10))
  const application = examples[type.startsWith('payment') ? 1 : type.startsWith('shipment') ? 2 : 0]
  const deliveries = Array.from({ length: count }, (_, j): Delivery => {
    const deliveryStatus = j < done ? 'Delivered' : status
    return {
      id: 'dlv_' + id.slice(0, 4) + j, eventId: 'evt_' + id, endpointId: sampleDestinations[j].id, endpointName: sampleDestinations[j].name,
      eventType: type, status: deliveryStatus, createdAt,
      attempts: deliveryStatus === 'Pending' ? [] : [demoAttempt(deliveryStatus, 1, createdAt)],
      nextAttemptAt: deliveryStatus === 'Retrying' ? new Date(Date.now() + 180_000).toISOString() : null,
    }
  })
  return deriveEvent({ id: 'evt_' + id, type, applicationId: application.id, applicationName: application.name, createdAt, status, deliveries, data: { id: 'ORD-10' + (index + 31), customerId: 'CUS-501', amount: 12500, currency: 'USD' } })
})

export function demoAnalytics(days: number, applicationId: string, events: RelayEvent[]): Analytics {
  const factor = applicationId ? applicationId === examples[0].id ? .55 : .23 : 1
  const sampleShape = [1220, 1770, 1510, 2910, 2310, 3720, 3110, 4860, 4220, 5270, 4720, 6840]
  const eventShape = [830, 1160, 980, 1810, 1520, 2450, 2120, 3100, 2750, 3390, 3100, 4270]
  const current = events.filter((event) => !sampleEvents.some((entry) => entry.id === event.id) && (!applicationId || event.applicationId === applicationId))
  const base = new Date()
  const series = sampleShape.map((value, index): SeriesPoint => {
    const date = new Date(base)
    date.setHours(12, 0, 0, 0)
    date.setDate(date.getDate() - Math.floor((11 - index) * (days - 1) / 11))
    if (days === 7 && index % 2 === 1 && index !== 11) date.setHours(16)
    return { date: date.toISOString(), events: Math.round(eventShape[index] * factor), delivered: Math.round(value * factor), failed: Math.round((190 + 24 * (index % 5)) * factor), retries: Math.round((20 + 10 * (index % 4)) * factor) }
  })
  const liveDeliveries = current.flatMap((event) => event.deliveries ?? [])
  const pending = Math.round(128 * factor) + liveDeliveries.filter((delivery) => ['Retrying', 'Pending'].includes(delivery.status)).length
  const failed = Math.round(107 * factor * days / 7) + liveDeliveries.filter((delivery) => delivery.status === 'Failed').length
  const delivered = Math.round(31924 * factor * days / 7) + liveDeliveries.filter((delivery) => delivery.status === 'Delivered').length
  const last = series.at(-1)
  if (last) { last.events += current.length; last.delivered += liveDeliveries.filter((delivery) => delivery.status === 'Delivered').length }
  return {
    totalEvents: Math.round(24892 * factor * days / 7) + current.length, totalDeliveries: delivered + failed + pending, delivered, failed, pending,
    retryCount: Math.round(147 * factor * days / 7) + liveDeliveries.filter((delivery) => delivery.status === 'Retrying').length,
    successRate: delivered / (delivered + failed) * 100, averageLatencyMs: 142, p95LatencyMs: 381, queueDepth: pending, oldestPendingAgeSeconds: 18,
    series, endpointHealth: sampleDestinations.map((endpoint, index) => ({ id: endpoint.id, name: endpoint.name, delivered: 8120 - index * 781, failed: index === 2 ? 6 : 0, pending: index === 2 ? 22 : 0, successRate: index === 2 ? 96.9 : 100 })),
    failureReasons: [{ name: 'HTTP 503', count: 61 }, { name: 'Timeout', count: 32 }, { name: 'HTTP 410', count: 14 }],
    eventTypes: [{ name: 'order.created', count: 10429 }, { name: 'payment.completed', count: 8421 }, { name: 'shipment.created', count: 6042 }],
    applications: [{ name: 'Storefront API', count: 15127 }, { name: 'Payments', count: 6599 }, { name: 'Logistics', count: 3166 }],
  }
}
