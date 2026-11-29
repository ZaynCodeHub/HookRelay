import { createContext, useContext, useEffect, useState, type ReactNode } from 'react'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { HubConnectionBuilder, LogLevel } from '@microsoft/signalr'
import { api, demoAttempt, deriveEvent, sampleEvents, sampleDestinations, examples, type RelayEvent, type Session, type Organization } from './data'

type Workspace = {
  session?: Session; organization?: Organization; demo: boolean; base: string; canEdit: boolean; canAdmin: boolean
  switchOrganization: (id: string) => void; events: RelayEvent[]
  publish: (type: string, modes?: Record<string, string>) => RelayEvent
  replay: (ids: string[]) => void
}
const WorkspaceContext = createContext<Workspace | null>(null)
export function useWorkspace() {
  const value = useContext(WorkspaceContext)
  if (!value) throw new Error('Workspace provider is required.')
  return value
}

const eventStorage = 'hookrelay-demo-events-v1'
function initialEvents(): RelayEvent[] {
  try {
    const saved = localStorage.getItem(eventStorage)
    if (saved) {
      const value = JSON.parse(saved)
      if (Array.isArray(value)) return value
    }
  } catch { /* use demonstration data when local storage is unavailable */ }
  return sampleEvents
}

function advanceEvents(events: RelayEvent[]) {
  let changed = false
  const now = Date.now()
  const next = events.map((event) => {
    let updated = false
    const deliveries = event.deliveries?.map((delivery) => {
      if (!delivery.nextAttemptAt || new Date(delivery.nextAttemptAt).getTime() > now || !['Pending', 'Retrying'].includes(delivery.status)) return delivery
      updated = changed = true
      const number = (delivery.attempts?.length ?? 0) + 1
      const mode = delivery.note ?? 'Success'
      const status = mode === 'Permanent failure' ? 'Failed' : ['Temporary failure', 'Rate limiting', 'Timeout'].includes(mode) && number < 3 ? 'Retrying' : 'Delivered'
      const nextAttemptAt = status === 'Retrying' ? new Date(now + number * 3_000).toISOString() : null
      const attempted = demoAttempt(status, number, new Date(now).toISOString())
      if (status === 'Retrying' && mode === 'Rate limiting') { attempted.statusCode = 429; attempted.failureKind = 'Rate limited' }
      if (status === 'Retrying' && mode === 'Timeout') { attempted.statusCode = null; attempted.failureKind = 'Timed out' }
      return { ...delivery, status, nextAttemptAt, attempts: [...(delivery.attempts ?? []), { ...attempted, nextAttemptAt }] }
    })
    return updated ? deriveEvent({ ...event, deliveries }) : event
  })
  return changed ? next : events
}

export function WorkspaceProvider({ children }: { children: ReactNode }) {
  const client = useQueryClient()
  const sessionQuery = useQuery({ queryKey: ['session'], queryFn: () => api<Session>('/auth/me'), meta: { optional: true } })
  const session = sessionQuery.data
  const [selected, select] = useState(() => localStorage.getItem('hookrelay-org') || '')
  const organization = session?.organizations.find((org) => org.id === selected) ?? session?.organizations[0]
  const [events, setEvents] = useState<RelayEvent[]>(initialEvents)
  const demo = !session
  const base = organization ? '/organizations/' + organization.id : ''
  const canEdit = ['Owner','Administrator','Developer'].includes(organization?.role ?? '')
  const canAdmin = ['Owner','Administrator'].includes(organization?.role ?? '')

  useEffect(() => {
    if (!organization) return
    const connection = new HubConnectionBuilder().withUrl('/hubs/activity?organizationId=' + organization.id).withAutomaticReconnect().configureLogging(LogLevel.None).build()
    const refresh = () => void client.invalidateQueries({ queryKey: ['organization', organization.id] })
    connection.on('changed', refresh)
    connection.onreconnected(refresh)
    void connection.start().catch(() => {})
    return () => { void connection.stop().catch(() => {}) }
  }, [organization, client])

  useEffect(() => {
    const interval = window.setInterval(() => setEvents(advanceEvents), 1_000)
    return () => window.clearInterval(interval)
  }, [])
  useEffect(() => {
    try { localStorage.setItem(eventStorage, JSON.stringify(events)) } catch { /* storage quotas leave the active session usable */ }
  }, [events])

  function publish(type: string, modes: Record<string, string> = {}) {
    const uuid = () => crypto.randomUUID().slice(0, 8)
    const id = 'evt_' + uuid()
    const createdAt = new Date().toISOString()
    const app = examples[type.startsWith('payment') ? 1 : type.startsWith('shipment') ? 2 : 0]
    const relay = deriveEvent({
      id, type, applicationId: app.id, applicationName: app.name, createdAt, status: 'Pending',
      data: { id: 'ORD-' + Math.round(1000 + Math.random() * 9000), amount: 12500, currency: 'USD' },
      deliveries: sampleDestinations.slice(0, 3).map((endpoint, index) => ({
        id: 'dlv_' + uuid(), eventId: id, eventType: type, endpointId: endpoint.id, endpointName: endpoint.name, status: 'Pending',
        attempts: [], createdAt, nextAttemptAt: new Date(Date.now() + 600 + index * 550).toISOString(), note: modes[endpoint.id] ?? 'Success',
      })),
    })
    setEvents((current) => [relay, ...current].slice(0, 100))
    return relay
  }

  function replay(ids: string[]) {
    setEvents((current) => current.map((event) => deriveEvent({
      ...event, deliveries: event.deliveries?.map((delivery) => ids.includes(delivery.id)
        ? { ...delivery, status: 'Pending', note: 'Success', nextAttemptAt: new Date(Date.now() + 700).toISOString() }
        : delivery),
    })))
  }

  function switchOrganization(id: string) {
    localStorage.setItem('hookrelay-org', id)
    select(id)
  }

  return <WorkspaceContext.Provider value={{ session, organization, demo, base, canEdit, canAdmin, switchOrganization, events, publish, replay }}>
    {children}
  </WorkspaceContext.Provider>
}

export function useOrganizationQuery<T>(path: string, { poll = false }: { poll?: boolean } = {}) {
  const { organization, base } = useWorkspace()
  return useQuery({
    queryKey: ['organization', organization?.id, path],
    queryFn: () => api<T>(base + path),
    enabled: Boolean(organization),
    refetchInterval: poll ? 10_000 : false,
  })
}
