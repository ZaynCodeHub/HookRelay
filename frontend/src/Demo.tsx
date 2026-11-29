import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { Activity, FlaskConical, Play, Send, Workflow } from 'lucide-react'
import { useState } from 'react'
import { PageHeader } from './App'
import { api, eventTypes, sampleDestinations, type Attempt } from './data'
import { Badge, datetime, Empty, ErrorState, Loading } from './ui'
import { useWorkspace } from './workspace'
import './demo.css'

type DemoEndpoint = { id: string; name: string; mode: string }
type DemoDelivery = {
  id: string; endpointId: string; endpointName: string; status: string
  nextAttemptAt?: string | null; attempts: Attempt[]
}
type DemoEvent = { id: string; type: string; createdAt: string; deliveries: DemoDelivery[] }
type DemoSession = {
  id: string; expiresAt: string; endpoints: DemoEndpoint[]; remainingEvents: number; events: DemoEvent[]
}

const modes = [
  ['success', 'Success'],
  ['temporary', 'Temporary failure'],
  ['permanent', 'Permanent failure'],
  ['rateLimited', 'Rate limiting'],
  ['slow', 'Slow response'],
  ['timeout', 'Timeout'],
  ['recoverAfter', 'Recover after N attempts'],
  ['lostResponse', 'Lost response after processing'],
] as const
const browserModes = modes.filter(([mode]) => ['success', 'temporary', 'permanent', 'rateLimited', 'timeout'].includes(mode))
const browserLabels = new Map<string, string>(browserModes)

function DemoTimeline({ events, selected, select }: {
  events: DemoEvent[]; selected: string; select: (id: string) => void
}) {
  const event = events.find((item) => item.id === selected) ?? events[0]
  if (!event) return <section className="panel section-card">
    <div className="section-heading"><Activity size={18}/><h2>Delivery timeline</h2></div>
    <Empty title="No events in this session">Publish an event to see its deliveries and attempts here.</Empty>
  </section>
  return <section className="panel section-card">
    <div className="section-heading"><Activity size={18}/><h2>Delivery timeline</h2></div>
    <label className="field"><span>Event</span><select value={event.id} onChange={(change) => select(change.target.value)}>
      {events.map((item) => <option key={item.id} value={item.id}>{item.type} · {item.id.slice(0, 8)}</option>)}
    </select></label>
    <p className="muted">Accepted {datetime(event.createdAt)}</p>
    <div className="demo-delivery-list">
      {event.deliveries.map((delivery) => <article className="card demo-attempt-card" key={delivery.id}>
        <div className="demo-attempt-header"><div><h3>{delivery.endpointName}</h3><code>{delivery.id.slice(0, 12)}</code></div><Badge status={delivery.status}/></div>
        {['RetryScheduled', 'Retrying'].includes(delivery.status) && delivery.nextAttemptAt &&
          <p className="muted">Next retry {datetime(delivery.nextAttemptAt)}</p>}
        <ul className="demo-attempts">
          {delivery.attempts.length ? delivery.attempts.map((attempt) => <li key={attempt.number}>
            <strong>Attempt {attempt.number}</strong>
            <span>{attempt.statusCode ? 'HTTP ' + attempt.statusCode : (attempt.failureKind || 'Working')}</span>
            {typeof attempt.latencyMs === 'number' && <span>{attempt.latencyMs} ms</span>}
            {attempt.failureKind && attempt.statusCode && attempt.failureKind !== 'success' && <span>{attempt.failureKind.replaceAll('_', ' ')}</span>}
          </li>) : <li><span>Waiting for the worker</span></li>}
        </ul>
      </article>)}
    </div>
  </section>
}

function ServerDemo() {
  const client = useQueryClient()
  const [sessionId, setSessionId] = useState('')
  const [selected, select] = useState('')
  const [eventType, setEventType] = useState(eventTypes[0])
  const queryKey = ['controlled-demo', sessionId]
  const session = useQuery({
    queryKey,
    queryFn: () => api<DemoSession>('/demo/sessions/' + sessionId),
    enabled: Boolean(sessionId),
    retry: false,
    refetchInterval: (query) => query.state.data?.events.some((event) => event.deliveries.some(
      (delivery) => ['Pending', 'Processing', 'RetryScheduled'].includes(delivery.status),
    )) ? 1_200 : false,
  })
  const start = useMutation({
    mutationFn: () => api<DemoSession>('/demo/sessions', { method: 'POST' }),
    onSuccess: (result) => {
      client.setQueryData(['controlled-demo', result.id], result)
      setSessionId(result.id)
    },
  })
  const publish = useMutation({
    mutationFn: () => api<{ eventId: string }>('/demo/sessions/' + sessionId + '/events', {
      method: 'POST', body: JSON.stringify({ type: eventType }),
    }),
    onSuccess: ({ eventId }) => {
      select(eventId)
      void client.invalidateQueries({ queryKey })
    },
  })
  const setMode = useMutation({
    mutationFn: ({ endpoint, mode, failuresBeforeRecovery }: { endpoint: string; mode: string; failuresBeforeRecovery?: number }) =>
      api<void>('/demo/sessions/' + sessionId + '/endpoints/' + endpoint, {
        method: 'PUT', body: JSON.stringify({ mode, failuresBeforeRecovery }),
      }),
    onSuccess: () => { void client.invalidateQueries({ queryKey }) },
  })
  if (!sessionId || session.isError) return <section className="panel section-card demo-start">
    <Workflow size={26}/><h2>Start a live demonstration</h2>
    <p>Send a full event through PostgreSQL, a delivery worker, and three controlled receivers. Each session lasts 30 minutes and can publish 10 events.</p>
    {(start.isError || session.isError) && <ErrorState error={start.error ?? session.error}/>}
    <button type="button" className="button primary" disabled={start.isPending} onClick={() => start.mutate()}>
      <Play size={16}/>{start.isPending ? 'Starting…' : 'Start demo session'}
    </button>
  </section>
  if (!session.data) return <Loading/>
  const records = session.data
  return <div className="demo-layout">
    <section className="panel section-card">
      <div className="section-heading"><Workflow size={18}/><h2>Live demo controls</h2></div>
      <p className="muted" role="status">{records.remainingEvents} events remaining · Expires {datetime(records.expiresAt)}</p>
      <div className="form demo-settings">
        {records.endpoints.map((endpoint) => <div key={endpoint.id}>
          <label className="field"><span>{endpoint.name}</span><select
            aria-label={endpoint.name + ' response'} value={endpoint.mode} disabled={setMode.isPending}
            onChange={(change) => setMode.mutate({ endpoint: endpoint.id, mode: change.target.value })}>
            {modes.map(([value, label]) => <option key={value} value={value}>{label}</option>)}
          </select></label>
          {endpoint.mode === 'recoverAfter' && <label className="field"><span>Temporary failures before recovery</span>
            <select aria-label={endpoint.name + ' failure count'} defaultValue="2" disabled={setMode.isPending}
              onChange={(change) => setMode.mutate({ endpoint: endpoint.id, mode: 'recoverAfter', failuresBeforeRecovery: Number(change.target.value) })}>
              {[1, 2, 3, 4, 5].map((count) => <option key={count} value={count}>{count}</option>)}
            </select></label>}
        </div>)}
        {setMode.isError && <ErrorState error={setMode.error}/>}
        {publish.isError && <ErrorState error={publish.error}/>}
        <form className="form" onSubmit={(event) => { event.preventDefault(); publish.mutate() }}>
          <label className="field"><span>Event type</span><select value={eventType} onChange={(event) => setEventType(event.target.value)}>
            {eventTypes.map((type) => <option key={type}>{type}</option>)}
          </select></label>
          <button className="button primary" disabled={publish.isPending || setMode.isPending || !records.remainingEvents}>
            <Send size={16}/>{publish.isPending ? 'Publishing…' : 'Publish event'}
          </button>
        </form>
      </div>
    </section>
    <DemoTimeline events={records.events} selected={selected} select={select}/>
  </div>
}

function BrowserDemo() {
  const workspace = useWorkspace()
  const [eventType, setEventType] = useState(eventTypes[0])
  const [settings, setSettings] = useState<Record<string, string>>({})
  const [published, setPublished] = useState<string[]>([])
  const [selected, select] = useState('')
  const events = workspace.events.filter((event) => published.includes(event.id)).map(
    (event): DemoEvent => ({ ...event, deliveries: (event.deliveries ?? []).map((delivery) => ({ ...delivery, attempts: delivery.attempts ?? [] })) }),
  )
  return <div className="demo-layout">
    <section className="panel section-card">
      <div className="section-heading"><FlaskConical size={18}/><h2>Browser simulation</h2></div>
      <p className="muted">Practice inspecting deliveries using sample data generated in this browser.</p>
      <form className="form demo-settings" onSubmit={(event) => {
        event.preventDefault()
        const configured = Object.fromEntries(Object.entries(settings).map(([id, value]) => [id, browserLabels.get(value) ?? 'Success']))
        const relay = workspace.publish(eventType, configured)
        select(relay.id)
        setPublished((current) => [relay.id, ...current].slice(0, 20))
      }}>
        {sampleDestinations.slice(0, 3).map((endpoint) => <label className="field" key={endpoint.id}><span>{endpoint.name}</span>
          <select value={settings[endpoint.id] ?? 'success'} onChange={(event) => setSettings({ ...settings, [endpoint.id]: event.target.value })}>
            {browserModes.map(([value, label]) => <option key={value} value={value}>{label}</option>)}
          </select>
        </label>)}
        <label className="field"><span>Event type</span><select value={eventType} onChange={(event) => setEventType(event.target.value)}>
          {eventTypes.map((type) => <option key={type}>{type}</option>)}
        </select></label>
        <button className="button primary"><Send size={16}/> Publish simulated event</button>
      </form>
    </section>
    <DemoTimeline events={events} selected={selected} select={select}/>
  </div>
}

export function DemoPage() {
  const [simulate, setSimulate] = useState(false)
  const configuration = useQuery({
    queryKey: ['demo-availability'], queryFn: () => api<{ enabled: boolean }>('/demo/'),
    refetchOnWindowFocus: false, retry: false,
  })
  return <>
    <PageHeader title="Interactive demo" description="Publish a commerce event, trigger a receiver failure, and follow the delivery attempts." />
    {configuration.isPending && <Loading/>}
    {configuration.isError && !simulate && <div className="form">
      <ErrorState error={configuration.error} retry={() => void configuration.refetch()}/>
      <div><button className="button secondary" type="button" onClick={() => setSimulate(true)}>Open browser simulation</button></div>
    </div>}
    {(simulate || configuration.data?.enabled === false) && <BrowserDemo/>}
    {!simulate && configuration.data?.enabled && <ServerDemo/>}
  </>
}
