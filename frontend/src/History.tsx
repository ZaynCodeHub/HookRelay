import { ArrowDownToLine, ArrowRight, Check, ChevronDown, ChevronLeft, Clock3, Code2, ListFilter, Plus, RotateCcw, Search, Send, Zap } from 'lucide-react'
import { useState } from 'react'
import { Link, useParams } from 'react-router-dom'
import { useQueryClient } from '@tanstack/react-query'
import { PageHeader } from './App'
import { Badge, Empty, ErrorState, Loading, Modal, Pagination, datetime, relative } from './ui'
import { type Attempt, type Delivery, type Page, type RelayEvent, write } from './data'
import { useOrganizationQuery, useWorkspace } from './workspace'

function Filters({ search, onSearch, status, onStatus, options }: { search: string; onSearch: (value: string) => void; status: string; onStatus: (value: string) => void; options: string[] }) {
  return <div className="toolbar"><label className="input"><Search size={15}/><input aria-label="Search records" placeholder="Search records…" value={search} onChange={(event) => onSearch(event.target.value)}/></label>
    {options.length > 0 && <label className="select-button"><ListFilter size={15}/><select aria-label="Filter by status" value={status} onChange={(event) => onStatus(event.target.value)}><option value="">All statuses</option>{options.map((option) => <option key={option}>{option}</option>)}</select><ChevronDown size={14}/></label>}
  </div>
}

function shortId(id: string) { return id.length > 20 ? id.slice(0, 12) + '…' : id }
function matchesStatus(status: string, selection: string) {
  if (!selection) return true
  if (selection === 'Retrying') return ['Retrying','RetryScheduled'].includes(status)
  if (selection === 'Failed') return ['Failed','DeadLettered','FailedPartially'].includes(status)
  return status === selection
}

export function EventTable({ events, compact = false }: { events: RelayEvent[]; compact?: boolean }) {
  if (!events.length) return <Empty title="No events found">New webhook events will appear here as they are accepted.</Empty>
  return <div className="table-scroll"><table><thead><tr><th>Event type</th><th>Event ID</th>{!compact && <th>Application</th>}<th>Status</th><th>Deliveries</th><th>Received</th><th><span className="sr-only">Details</span></th></tr></thead>
    <tbody>{events.map((event) => <tr key={event.id}><td><Link className="event-type" to={'/events/' + event.id}><Zap size={15}/>{event.type}</Link></td><td><span className="mono" title={event.id}>{shortId(event.id)}</span></td>{!compact && <td>{event.applicationName ?? '—'}</td>}<td><Badge status={event.status}/></td><td>{event.deliveredCount ?? event.deliveries?.filter((item) => item.status === 'Delivered').length ?? 0}/{event.deliveryCount ?? event.deliveries?.length ?? 0}</td><td title={datetime(event.createdAt)}>{relative(event.createdAt)}</td><td><Link className="row-arrow" to={'/events/' + event.id} aria-label={'Inspect event ' + event.id}><ArrowRight size={14}/></Link></td></tr>)}</tbody>
  </table></div>
}

export function EventsPage() {
  const [search, setSearch] = useState('')
  const [status, setStatus] = useState('')
  const [page, setPage] = useState(1)
  const { demo, events } = useWorkspace()
  const searchParams = new URLSearchParams({ page: String(page), pageSize: '12' })
  if (search) searchParams.set('search', search)
  if (status) searchParams.set('status', status === 'Retrying' ? 'RetryScheduled' : status)
  const query = useOrganizationQuery<Page<RelayEvent>>('/events?' + searchParams, { poll: true })
  const filtered = demo ? events.filter((event) => matchesStatus(event.status, status) && (event.type + ' ' + event.id + ' ' + (event.applicationName ?? '')).toLowerCase().includes(search.toLowerCase())) : []
  const rows = demo ? filtered.slice((page - 1) * 12, page * 12) : query.data?.items ?? []
  const total = demo ? filtered.length : query.data?.total ?? 0
  return <>
    <PageHeader title="Events" description="Inspect accepted events and follow each delivery from ingestion to outcome.">{demo ? <Link className="button primary" to="/demo"><Plus size={16}/> Generate event</Link> : <Link className="button secondary" to="/api-reference"><Code2 size={16}/> Publishing reference</Link>}</PageHeader>
    <section className="panel table-card">
      <Filters search={search} onSearch={(value) => { setSearch(value); setPage(1) }} status={status} onStatus={(value) => { setStatus(value); setPage(1) }} options={['Delivered','Retrying','Failed','Pending','Accepted']}/>
      {!demo && query.isLoading ? <Loading/> : !demo && query.error ? <ErrorState error={query.error} retry={() => void query.refetch()}/> : <EventTable events={rows}/>}
      <Pagination page={page} pages={Math.ceil(total / 12)} total={total} onChange={setPage}/>
    </section>
  </>
}
function DeliveriesTable({ rows, selectable, selected, onChange }: { rows: Delivery[]; selectable?: boolean; selected?: string[]; onChange?: (id: string) => void }) {
  if (!rows.length) return <Empty title="No matching deliveries">Delivery jobs will appear here after an event matches a destination.</Empty>
  return <div className="table-scroll"><table><thead><tr>{selectable && <th>Select</th>}<th>Destination</th><th>Delivery ID</th><th>Status</th><th>Attempts</th><th>Next retry</th><th><span className="sr-only">Details</span></th></tr></thead>
    <tbody>{rows.map((delivery) => <tr key={delivery.id}>{selectable && <td><input type="checkbox" aria-label={'Select delivery ' + delivery.id} checked={selected?.includes(delivery.id) ?? false} onChange={() => onChange?.(delivery.id)}/></td>}<td><Link to={'/deliveries/' + delivery.id}>{delivery.endpointName}</Link></td><td><span className="mono" title={delivery.id}>{shortId(delivery.id)}</span></td><td><Badge status={delivery.status}/></td><td>{delivery.attemptCount ?? delivery.attempts?.length ?? '—'}</td><td>{delivery.nextAttemptAt ? datetime(delivery.nextAttemptAt) : '—'}</td><td><Link className="row-arrow" to={'/deliveries/' + delivery.id} aria-label={'Inspect delivery ' + delivery.id}><ArrowRight size={14}/></Link></td></tr>)}</tbody>
  </table></div>
}
function ReplayModal({ selected, open, done, close }: { selected: string[]; open: boolean; done: () => void; close: () => void }) {
  const { demo, base, replay, organization } = useWorkspace()
  const client = useQueryClient()
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<unknown>()
  async function submit() {
    setBusy(true); setError(undefined)
    try {
      if (demo) replay(selected)
      else {
        await write(base + '/deliveries/replay', 'POST', { ids: selected })
        await client.invalidateQueries({ queryKey: ['organization', organization?.id] })
      }
      done()
    } catch (failure) { setError(failure) }
    finally { setBusy(false) }
  }
  return <Modal open={open} onOpenChange={(value) => { if (!value) { setError(undefined); close() } }} title="Replay deliveries?" description="The selected deliveries will be queued again. Previous attempts stay in the delivery timeline.">
    {error != null && <ErrorState error={error}/>}<div className="form-actions"><button className="button secondary" onClick={close}>Cancel</button><button className="button primary" disabled={busy} onClick={() => void submit()}><RotateCcw size={15}/> Replay {selected.length} {selected.length === 1 ? 'delivery' : 'deliveries'}</button></div>
  </Modal>
}
export function DeliveriesPage({ failed = false }: { failed?: boolean }) {
  const [search, setSearch] = useState('')
  const [status, setStatus] = useState('')
  const [page, setPage] = useState(1)
  const [selected, setSelected] = useState<string[]>([])
  const [replayOpen, setReplayOpen] = useState(false)
  const [notice, setNotice] = useState('')
  const { demo, events, canEdit } = useWorkspace()
  const searchParams = new URLSearchParams({ page: String(page), pageSize: '12' })
  if (search) searchParams.set('search', search)
  if (status) searchParams.set('status', status === 'Retrying' ? 'RetryScheduled' : status === 'Failed' ? 'DeadLettered' : status)
  const query = useOrganizationQuery<Page<Delivery>>((failed ? '/failed-deliveries?' : '/deliveries?') + searchParams, { poll: true })
  const filtered = demo ? events.flatMap((event) => event.deliveries ?? []).filter((delivery) =>
    (!failed || matchesStatus(delivery.status, 'Failed')) && matchesStatus(delivery.status, status) && (delivery.endpointName + ' ' + delivery.id + ' ' + (delivery.eventType ?? '')).toLowerCase().includes(search.toLowerCase())) : []
  const rows = demo ? filtered.slice((page - 1) * 12, page * 12) : query.data?.items ?? []
  const total = demo ? filtered.length : query.data?.total ?? 0
  const selectable = failed && (demo || canEdit)
  function exportRows() {
    const sanitized = rows.map(({ id, eventId, endpointName, status, nextAttemptAt, attemptCount }) => ({ id, eventId, endpointName, status, nextAttemptAt, attemptCount }))
    const url = URL.createObjectURL(new Blob([JSON.stringify(sanitized, null, 2)], { type: 'application/json' }))
    const download = document.createElement('a')
    download.href = url; download.download = 'hookrelay-deliveries.json'; download.click()
    window.setTimeout(() => URL.revokeObjectURL(url), 500)
  }
  return <>
    <PageHeader title={failed ? 'Failed deliveries' : 'Deliveries'} description={failed ? 'Investigate terminal failures and replay deliveries when destinations are ready.' : 'Track delivery jobs, failures, and scheduled retries.'}>
      <button className="button secondary" disabled={!rows.length} onClick={exportRows}><ArrowDownToLine size={16}/> Export current page</button>
      {selectable && <button className="button primary" onClick={() => setReplayOpen(true)} disabled={!selected.length}><RotateCcw size={16}/> Replay selected{selected.length ? ' (' + selected.length + ')' : ''}</button>}
    </PageHeader>
    {notice && <div className="notice success" role="status"><Check size={17}/>{notice}</div>}
    <section className="panel table-card">
      <Filters search={search} onSearch={(value) => { setSearch(value); setPage(1); setSelected([]) }} status={status} onStatus={(value) => { setStatus(value); setPage(1); setSelected([]) }} options={failed ? [] : ['Delivered','Retrying','Failed','Pending','Processing','Cancelled']}/>
      {!demo && query.isLoading ? <Loading/> : !demo && query.error ? <ErrorState error={query.error} retry={() => void query.refetch()}/> : <DeliveriesTable rows={rows} selectable={selectable} selected={selected} onChange={(id) => setSelected((items) => items.includes(id) ? items.filter((item) => item !== id) : [...items, id])}/>}
      <Pagination page={page} pages={Math.ceil(total / 12)} total={total} onChange={(value) => { setPage(value); setSelected([]) }}/>
    </section>
    <ReplayModal selected={selected} open={replayOpen} close={() => setReplayOpen(false)} done={() => { setReplayOpen(false); setNotice('Deliveries queued for replay.'); setSelected([]) }}/>
  </>
}

function BackLink({ to, children }: { to: string; children: string }) {
  return <Link to={to} className="button secondary small"><ChevronLeft size={15}/>{children}</Link>
}
export function EventDetail() {
  const { id } = useParams()
  const { demo, events, canEdit } = useWorkspace()
  const [replayOpen, setReplayOpen] = useState(false)
  const [notice, setNotice] = useState('')
  const query = useOrganizationQuery<RelayEvent>('/events/' + id, { poll: true })
  const event = demo ? events.find((item) => item.id === id) : query.data
  if (!demo && query.isLoading) return <Loading/>
  if (!demo && query.error) return <ErrorState error={query.error}/>
  if (!event) return <Empty title="Event not found"><Link to="/events">Back to events</Link></Empty>
  const deliveries = event.deliveries ?? []
  const failedIds = deliveries.filter((delivery) => matchesStatus(delivery.status, 'Failed')).map((delivery) => delivery.id)
  const steps = [
    { key: 'accepted', title: 'Event accepted', detail: event.applicationName ?? 'Accepted by the ingestion API', date: event.createdAt, icon: Zap },
    ...deliveries.flatMap((delivery) => [
      { key: delivery.id, title: 'Delivery created', detail: delivery.endpointName, date: delivery.createdAt || event.createdAt, icon: Send, to: '/deliveries/' + delivery.id },
      ...(delivery.attempts ?? []).map((attempt) => ({ key: delivery.id + '-' + attempt.number, title: 'Delivery attempt ' + attempt.number, detail: delivery.endpointName + (attempt.statusCode ? ' · HTTP ' + attempt.statusCode : '') + (attempt.failureKind ? ' · ' + attempt.failureKind : ''), date: attempt.attemptedAt, icon: Clock3, to: '/deliveries/' + delivery.id })),
      ...(delivery.nextAttemptAt && matchesStatus(delivery.status, 'Retrying') ? [{ key: delivery.id + '-retry', title: 'Retry scheduled', detail: delivery.endpointName, date: delivery.nextAttemptAt, icon: RotateCcw, to: '/deliveries/' + delivery.id }] : []),
    ]),
  ].sort((a, b) => String(a.date).localeCompare(String(b.date)))
  return <>
    <PageHeader title={event.type} description="Follow the event from acceptance through its endpoint deliveries."><BackLink to="/events">All events</BackLink><Badge status={event.status}/>{failedIds.length > 0 && (demo || canEdit) && <button className="button primary" onClick={() => setReplayOpen(true)}><RotateCcw size={16}/> Replay failed deliveries</button>}</PageHeader>
    {notice && <div className="notice success" role="status"><Check size={17}/>{notice}</div>}
    <div className="detail-grid"><section className="panel section-card"><h2>Event timeline</h2><ol className="timeline">{steps.map(({ key, title, detail, date, icon: Icon, ...step }) => <li key={key}><i><Icon size={14}/></i><div>{'to' in step ? <Link to={String(step.to)}><strong>{title}</strong></Link> : <strong>{title}</strong>}<small>{detail}</small></div><time>{datetime(date)}</time></li>)}</ol></section>
      <section className="panel section-card"><h2>Event payload</h2><dl className="details-list"><dt>Event ID</dt><dd className="mono">{event.id}</dd><dt>Application</dt><dd>{event.applicationName ?? event.applicationId}</dd><dt>Accepted at</dt><dd>{datetime(event.createdAt)}</dd></dl><pre className="code-block">{JSON.stringify(event.data ?? event.payload ?? null, null, 2)}</pre></section>
    </div><section className="panel table-card"><div className="panel-heading"><div><h2>Endpoint deliveries</h2><p>Destinations matched at acceptance</p></div></div><DeliveriesTable rows={deliveries}/></section>
    <ReplayModal selected={failedIds} open={replayOpen} close={() => setReplayOpen(false)} done={() => { setReplayOpen(false); setNotice('Failed deliveries queued for replay.') }}/>
  </>
}

export function DeliveryDetail() {
  const { id } = useParams()
  const { demo, events, canEdit, base, organization } = useWorkspace()
  const client = useQueryClient()
  const query = useOrganizationQuery<Delivery>('/deliveries/' + id, { poll: true })
  const delivery = demo ? events.flatMap((event) => event.deliveries ?? []).find((item) => item.id === id) : query.data
  const [replayOpen, setReplayOpen] = useState(false)
  const [notice, setNotice] = useState('')
  const [note, setNote] = useState('')
  const [noteError, setNoteError] = useState<unknown>()
  const [saving, setSaving] = useState(false)
  if (!demo && query.isLoading) return <Loading/>
  if (!demo && query.error) return <ErrorState error={query.error}/>
  if (!delivery) return <Empty title="Delivery not found"><Link to="/deliveries">Back to deliveries</Link></Empty>
  async function saveNote() {
    setSaving(true); setNoteError(undefined)
    try {
      await write(base + '/deliveries/' + id + '/note', 'PATCH', { note })
      await client.invalidateQueries({ queryKey: ['organization', organization?.id] })
      setNote(''); setNotice('Investigation note saved.')
    } catch (error) { setNoteError(error) }
    finally { setSaving(false) }
  }
  const attempts = delivery.attempts ?? []
  return <>
    <PageHeader title="Delivery details" description={'Track the attempt history for ' + delivery.endpointName + '.'}><BackLink to="/deliveries">All deliveries</BackLink>{(demo || canEdit) && matchesStatus(delivery.status, 'Failed') && <button className="button primary" onClick={() => setReplayOpen(true)}><RotateCcw size={16}/> Replay delivery</button>}</PageHeader>
    {notice && <div className="notice success" role="status"><Check size={17}/>{notice}</div>}
    <div className="detail-grid"><section className="panel section-card"><h2>Attempts</h2>{attempts.length ? <ol className="timeline">
      {attempts.map((attempt) => <li key={attempt.id ?? attempt.number}><i>{attempt.statusCode && attempt.statusCode < 300 ? <Check size={14}/> : <Clock3 size={14}/>}</i><div><Link to={'/deliveries/' + delivery.id + '/attempts/' + (attempt.id ?? attempt.number)}><strong>Attempt {attempt.number ?? attempt.attemptNumber}{attempt.statusCode ? ' · HTTP ' + attempt.statusCode : ''}</strong></Link><small>{attempt.latencyMs != null ? attempt.latencyMs + ' ms' : 'Latency unavailable'}{attempt.failureKind ? ' · ' + attempt.failureKind : ''}</small>{attempt.nextAttemptAt && <small>Next retry {datetime(attempt.nextAttemptAt)}</small>}{attempt.response && <pre className="code-block">{attempt.response}</pre>}</div><time>{datetime(attempt.attemptedAt)}</time></li>)}
    </ol> : <Empty title="No attempts yet">The worker will write an attempt after sending the webhook.</Empty>}</section>
      <section className="panel section-card"><h2>Delivery metadata</h2><dl className="details-list"><dt>Status</dt><dd><Badge status={delivery.status}/></dd><dt>Delivery ID</dt><dd className="mono">{delivery.id}</dd><dt>Destination</dt><dd>{delivery.endpointName}</dd><dt>Event</dt><dd><Link className="pilot-link" to={'/events/' + delivery.eventId}>{shortId(delivery.eventId)}</Link></dd><dt>Next retry</dt><dd>{datetime(delivery.nextAttemptAt ?? undefined)}</dd></dl></section></div>
    {canEdit && !demo && <section className="panel section-card"><h2>Investigation note</h2>{delivery.note && <p>{delivery.note}</p>}<form className="form" onSubmit={(event) => { event.preventDefault(); void saveNote() }}><label className="field">Note<textarea value={note} onChange={(event) => setNote(event.target.value)} maxLength={1500} required/></label>{noteError != null && <ErrorState error={noteError}/>}<div><button className="button secondary" disabled={saving || !note.trim()}>Save note</button></div></form></section>}
    <ReplayModal selected={[delivery.id]} open={replayOpen} close={() => setReplayOpen(false)} done={() => { setReplayOpen(false); setNotice('Delivery queued for replay.') }}/>
  </>
}

export function AttemptDetail() {
  const { id, attemptId } = useParams()
  const { demo, events } = useWorkspace()
  const query = useOrganizationQuery<Attempt>('/deliveries/' + id + '/attempts/' + attemptId)
  const localDelivery = events.flatMap((event) => event.deliveries ?? []).find((delivery) => delivery.id === id)
  const attempt = demo ? localDelivery?.attempts?.find((item) => String(item.id ?? item.number) === attemptId) : query.data
  if (!demo && query.isLoading) return <Loading/>
  if (!demo && query.error) return <ErrorState error={query.error}/>
  if (!attempt) return <Empty title="Attempt not found"><Link to={'/deliveries/' + id}>Back to delivery</Link></Empty>
  const number = attempt.number ?? attempt.attemptNumber
  return <><PageHeader title={'Delivery attempt ' + number} description="Review the sanitized outcome recorded by the delivery worker."><BackLink to={'/deliveries/' + id}>Delivery history</BackLink></PageHeader>
    <section className="panel section-card"><h2>Attempt metadata</h2><dl className="details-list"><dt>Status</dt><dd><Badge status={attempt.status ?? (attempt.statusCode === 200 ? 'Delivered' : 'Failed')}/></dd><dt>Started</dt><dd>{datetime(attempt.attemptedAt ?? attempt.startedAt)}</dd><dt>Finished</dt><dd>{datetime(attempt.finishedAt)}</dd><dt>HTTP response</dt><dd>{attempt.statusCode ?? 'No HTTP response'}</dd><dt>Latency</dt><dd>{attempt.latencyMs != null ? attempt.latencyMs + ' ms' : '—'}</dd><dt>Classification</dt><dd>{attempt.failureKind ?? attempt.classification ?? '—'}</dd><dt>Next retry</dt><dd>{datetime(attempt.nextAttemptAt ?? undefined)}</dd></dl>
    {(attempt.response ?? attempt.detail) && <pre className="code-block">{attempt.response ?? attempt.detail}</pre>}</section>
  </>
}
