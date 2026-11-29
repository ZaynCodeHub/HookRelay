import { Activity, ArrowDownRight, ArrowRight, ArrowUpRight, CalendarDays, ChevronDown, CircleCheck, Clock3, FlaskConical, Layers3, ListFilter, Radio, Server, Webhook } from 'lucide-react'
import { useState } from 'react'
import { Link } from 'react-router-dom'
import { Area, AreaChart, CartesianGrid, ResponsiveContainer, Tooltip, XAxis, YAxis } from 'recharts'
import { PageHeader } from './App'
import { Badge, Empty, ErrorState, Loading, compact, number } from './ui'
import { type Analytics, type Application, type Page, type RelayEvent, demoAnalytics, examples } from './data'
import { useOrganizationQuery, useWorkspace } from './workspace'
import { EventTable } from './History'

function Trend({ data, days }: { data: Analytics; days: number }) {
  const dates = [...new Map(data.series.map(({ date }) => [date.slice(0, 10), date])).values()]
  const ticks = days > 9 ? dates.filter((_, index) => index % Math.ceil(dates.length / 7) === 0 || index === dates.length - 1) : dates
  return <section className="panel trend-panel">
    <div className="panel-heading"><div><h2>Delivery throughput</h2><p>Webhook delivery activity over time</p></div><span className="chart-kicker"><Activity size={14}/> {number.format(data.totalDeliveries)} deliveries</span></div>
    <div className="chart" aria-label="Time series showing delivered webhooks and accepted events" role="img">
      {data.series.length ? <ResponsiveContainer width="100%" height="100%">
        <AreaChart data={data.series} margin={{ top: 10, right: 15, bottom: 0, left: 0 }}>
          <defs><linearGradient id="deliveryFill" x1="0" x2="0" y1="0" y2="1"><stop offset="0%" stopColor="#54ba9f" stopOpacity={.24}/><stop offset="100%" stopColor="#54ba9f" stopOpacity={.025}/></linearGradient></defs>
          <CartesianGrid stroke="var(--border)" vertical={false} strokeDasharray="3 4"/>
          <XAxis dataKey="date" tickFormatter={(value: string) => new Date(value).toLocaleDateString('en-US', { month: 'short', day: 'numeric' })} ticks={ticks} minTickGap={12} tickLine={false} axisLine={false} tick={{ fill: 'var(--muted)', fontSize: 11 }} tickMargin={12}/>
          <YAxis tickFormatter={(value: number) => value === 0 ? '0' : compact.format(value)} width={34} tickLine={false} axisLine={false} tick={{ fill: 'var(--muted)', fontSize: 11 }} tickMargin={8}/>
          <Tooltip labelFormatter={(value) => new Date(String(value)).toLocaleDateString('en-US', { month: 'long', day: 'numeric' })} contentStyle={{ border: '1px solid var(--border)', color: 'var(--text)', background: 'var(--panel)', borderRadius: 8, fontSize: 13 }}/>
          <Area dataKey="delivered" name="Delivered" type="monotone" stroke="#169877" strokeWidth={2.4} fill="url(#deliveryFill)" activeDot={{ r: 4 }} isAnimationActive={false}/>
          <Area dataKey="events" name="Events accepted" type="monotone" stroke="#87949c" strokeWidth={1.7} strokeDasharray="5 4" fill="none" dot={false} activeDot={{ r: 4 }} isAnimationActive={false}/>
        </AreaChart>
      </ResponsiveContainer> : <Empty title="No time series yet">Publish an event to start tracking delivery volume.</Empty>}
    </div>
    <div className="legend"><span><i/>Delivered</span><span><i className="dashed"/>Events accepted</span></div>
  </section>
}

function EndpointHealth({ data }: { data: Analytics }) {
  const healthy = data.endpointHealth.filter((item) => item.failed === 0).length
  return <section className="panel endpoint-panel">
    <div className="panel-heading"><div><h2>Endpoint health</h2><p>Delivery health by destination</p></div><span className="panel-symbol"><Webhook size={18}/></span></div>
    {data.endpointHealth.length ? <>
      <div className="health-number"><strong>{healthy}<span>/{data.endpointHealth.length}</span></strong><span>healthy endpoints</span></div>
      <div className="health-bar" aria-hidden="true">{data.endpointHealth.map((endpoint) => <span className={endpoint.failed ? 'degraded' : ''} key={endpoint.id}/>)}</div>
      <div className="endpoint-list">{data.endpointHealth.slice(0, 4).map((endpoint) => <div key={endpoint.id}><span><i className={endpoint.failed ? 'degraded' : ''}/>{endpoint.name}</span><Badge status={endpoint.failed ? 'Degraded' : 'Healthy'}/></div>)}</div>
    </> : <Empty title="No endpoints yet">Registered destinations appear here.</Empty>}
    <Link className="panel-link" to="/endpoints">View endpoints <ArrowRight size={15}/></Link>
  </section>
}

function Metrics({ data, demo }: { data: Analytics; demo: boolean }) {
  const list = [
    { label: 'Events accepted', value: number.format(data.totalEvents), icon: Layers3, detail: demo ? '+12.8%' : number.format(data.totalDeliveries) + ' delivery jobs', note: demo ? 'vs. last period' : '', color: 'teal', trend: demo ? 'up' : '' },
    { label: 'Delivery success', value: data.totalDeliveries ? data.successRate.toFixed(2) + '%' : '—', icon: CircleCheck, detail: demo ? '+0.6%' : number.format(data.delivered) + ' delivered', note: demo ? 'vs. last period' : '', color: 'teal', trend: demo ? 'up' : '' },
    { label: 'Pending deliveries', value: number.format(data.pending), icon: Clock3, detail: demo ? '−8.2%' : number.format(data.retryCount) + ' retry attempts', note: demo ? 'vs. last period' : '', color: 'amber', trend: demo ? 'down' : '' },
    { label: 'Avg. delivery latency', value: data.delivered ? String(Math.round(data.averageLatencyMs)) : '—', suffix: data.delivered ? 'ms' : undefined, icon: Activity, detail: data.delivered ? 'p95 ' + Math.round(data.p95LatencyMs) + ' ms' : 'No completed attempts', note: '', color: 'slate', trend: '' },
  ]
  return <div className="metrics">{list.map(({ label, value, suffix, icon: Icon, detail, note, color, trend }) => <section className="panel metric" key={label}>
    <div className="metric-label"><span>{label}</span><span className={'metric-icon ' + color}><Icon size={17} strokeWidth={1.8}/></span></div>
    <div className="metric-value">{value}{suffix && <small>{suffix}</small>}</div>
    <div className="metric-detail"><span className={trend ? 'metric-trend' : ''}>{trend === 'up' ? <ArrowUpRight size={13}/> : trend === 'down' ? <ArrowDownRight size={13}/> : null}{detail}</span>{note && <span>{note}</span>}</div>
  </section>)}</div>
}

function Queue({ data }: { data: Analytics }) {
  return <section className="panel queue-panel"><div className="panel-heading"><div><h2>Queue health</h2><p>Current delivery workload</p></div><span className="panel-symbol"><Server size={18}/></span></div>
    <div className="queue-list"><div><span>Queue depth</span><strong>{number.format(data.queueDepth)}</strong></div><div><span>Oldest pending job</span><strong>{Math.floor(data.oldestPendingAgeSeconds)}s</strong></div><div><span>Failed deliveries</span><strong>{number.format(data.failed)}</strong></div></div>
    <Link className="panel-link" to="/deliveries">View delivery queue <ArrowRight size={15}/></Link>
  </section>
}

export function Overview({ analytics = false }: { analytics?: boolean }) {
  const { demo, events, session, organization } = useWorkspace()
  const [days, setDays] = useState(7)
  const [applicationId, setApplicationId] = useState('')
  const dataQuery = useOrganizationQuery<Analytics>('/analytics?days=' + days + (applicationId ? '&applicationId=' + applicationId : ''), { poll: true })
  const eventQuery = useOrganizationQuery<Page<RelayEvent>>('/events?page=1&pageSize=8' + (applicationId ? '&applicationId=' + applicationId : ''), { poll: true })
  const appQuery = useOrganizationQuery<Page<Application>>('/applications')
  const data = demo ? demoAnalytics(days, applicationId, events) : dataQuery.data
  const recent = demo ? events.filter((event) => !applicationId || event.applicationId === applicationId).slice(0, 5) : eventQuery.data?.items.slice(0, 5) ?? []
  const apps = demo ? examples : appQuery.data?.items ?? []
  return <>
    <PageHeader title={analytics ? 'Analytics' : 'Overview'} description={analytics ? 'Explore delivery performance and usage across your workspace.' : 'Monitor the events and deliveries across your workspace.'}>
      <label className="select-button"><CalendarDays size={16}/><select aria-label="Date range" value={days} onChange={(event) => setDays(Number(event.target.value))}><option value="7">Last 7 days</option><option value="30">Last 30 days</option><option value="90">Last 90 days</option></select><ChevronDown size={14}/></label>
      <Link to={demo ? '/demo' : '/events'} className="button primary">{demo ? <FlaskConical size={16}/> : <Radio size={16}/>} {demo ? 'Run a demo' : 'Browse events'}</Link>
    </PageHeader>
    {demo && <div className="demo-banner"><span className="demo-banner-icon"><FlaskConical size={17}/></span><div><strong>You’re in the demo workspace</strong><span>Explore HookRelay with sample activity and simulated deliveries.</span></div><Link to="/demo">Try interactive demo <ArrowRight size={15}/></Link></div>}
    {!demo && session && !organization && <section className="panel"><Empty title="Create your first organization"><Link to="/settings">Set up a workspace</Link> to manage applications and issue API keys.</Empty></section>}
    {!demo && organization && dataQuery.isLoading && <Loading/>}
    {!demo && dataQuery.error && <ErrorState error={dataQuery.error} retry={() => void dataQuery.refetch()}/>}
    {data && <>
      <Metrics data={data} demo={demo}/>
      <div className="overview-grid"><Trend data={data} days={days}/><EndpointHealth data={data}/></div>
      {analytics ? <><div className="overview-grid analytics-grid">
        <section className="panel outcome-panel"><div className="panel-heading"><div><h2>Delivery outcomes</h2><p>Current status for jobs in the selected period</p></div><span className="panel-symbol"><Activity size={18}/></span></div>
          <div className="outcome-bar">{[['Delivered', data.delivered], ['Failed', data.failed], ['Pending', data.pending]].map(([name, count]) => <i key={name} className={String(name).toLowerCase()} style={{ width: data.totalDeliveries ? Number(count) / data.totalDeliveries * 100 + '%' : '0%' }}/>)}</div>
          <div className="queue-list"><div><span>Delivered</span><strong>{number.format(data.delivered)}</strong></div><div><span>Failed</span><strong>{number.format(data.failed)}</strong></div><div><span>Pending</span><strong>{number.format(data.pending)}</strong></div></div>
        </section><Queue data={data}/>
      </div><div className="breakdown-grid">{[['Failure reasons', data.failureReasons], ['Event types', data.eventTypes], ['Application usage', data.applications]].map(([name, rows]) => <section className="panel breakdown" key={String(name)}><div className="panel-heading"><h2>{String(name)}</h2></div>{(rows as Analytics['failureReasons']).length ? <div className="queue-list">{(rows as Analytics['failureReasons']).map((item) => <div key={item.name}><span>{item.name}</span><strong>{number.format(item.count)}</strong></div>)}</div> : <Empty title="No activity in this period"/>}</section>)}</div></> :
      <div className="overview-grid lower-grid"><section className="panel recent-panel">
        <div className="panel-heading"><div><h2>Recent events</h2><p>Latest events accepted into your workspace</p></div><div className="recent-actions"><label className="select-button compact"><ListFilter size={15}/><select aria-label="Filter by application" value={applicationId} onChange={(event) => setApplicationId(event.target.value)}><option value="">All applications</option>{apps.map((app) => <option key={app.id} value={app.id}>{app.name}</option>)}</select><ChevronDown size={13}/></label><Link className="button secondary small" to="/events">View all <ArrowRight size={14}/></Link></div></div>
        {eventQuery.error && !demo ? <ErrorState error={eventQuery.error} retry={() => void eventQuery.refetch()}/> : eventQuery.isLoading && !demo ? <Loading/> : <EventTable events={recent} compact/>}
      </section><Queue data={data}/></div>}
    </>}
  </>
}
