import { Activity, ArrowRight, BookOpen, Check, Clock3, Code2, FlaskConical, Lock, Radio, Send, ShieldCheck, Zap } from 'lucide-react'
import { type ReactNode, useState } from 'react'
import { Link, useNavigate, useSearchParams } from 'react-router-dom'
import { useQuery, useQueryClient } from '@tanstack/react-query'
import { useForm } from 'react-hook-form'
import { z } from 'zod'
import { PageHeader } from './App'
import { api, type Session, write } from './data'
import { Badge, ErrorState, Loading, Logo, datetime } from './ui'
import { useWorkspace } from './workspace'

function PublicShell({ children }: { children: ReactNode }) {
  return <div className="public-shell"><header className="public-header"><Logo link="/welcome"/><nav aria-label="Public navigation"><Link to="/features">Features</Link><Link to="/how-it-works">How it works</Link><Link to="/docs">Docs</Link><Link to="/status">Status</Link><Link className="button secondary" to="/login">Sign in</Link></nav></header>{children}</div>
}
const features = [
  [Radio, 'Durable delivery', 'HookRelay atomically commits an accepted event and its matching delivery jobs before responding to a publisher.'],
  [Clock3, 'Retries and recovery', 'Destination failures are classified and scheduled with jitter. Workers recover abandoned jobs when their leases expire.'],
  [ShieldCheck, 'Signed webhooks', 'HMAC signatures bind a delivery ID, timestamp, and raw request body so subscribers can verify each request.'],
  [Activity, 'Delivery visibility', 'Inspect status, retry times, response codes, and latency for individual endpoint delivery attempts.'],
  [Lock, 'Workspace isolation', 'Organization membership, application-scoped keys, and role permissions protect workspaces and their records.'],
  [Send, 'Replay and investigation', 'Queue a failed delivery again once the endpoint is ready and preserve earlier attempts in the timeline.'],
] as const

export function Landing({ mode }: { mode?: 'features' | 'workflow' }) {
  return <PublicShell><main>
    <section className="public-hero"><div><h1>{mode === 'features' ? 'Build on reliable webhook delivery' : mode === 'workflow' ? 'Follow an event from publish to delivery' : 'Reliable event delivery for modern applications'}</h1><p>Send one event, route it to the right destinations, and track every delivery attempt from a single workspace.</p><div className="inline-actions"><Link className="button primary" to="/demo"><FlaskConical size={17}/> Run an interactive demo</Link><Link className="button secondary" to="/docs"><BookOpen size={17}/> Read the docs</Link></div></div>
      <div className="hero-flow"><div className="inline-actions"><Zap size={17}/><strong className="mono">order.created</strong><Badge status="Delivered"/></div>
        <ol className="timeline"><li><i><Check size={14}/></i><div><strong>Publisher request accepted</strong><small>Event committed to PostgreSQL</small></div><time>HTTP 202</time></li><li><i><Send size={14}/></i><div><strong>Destination jobs created</strong><small>Warehouse, accounting and shipping</small></div><time>3 destinations</time></li><li><i><Check size={14}/></i><div><strong>Signed webhooks delivered</strong><small>Delivery attempts recorded</small></div><time>3 successful</time></li></ol>
        <pre className="code-block">{'{ "type": "order.created", "data": { "orderId": "ORD-1042" } }'}</pre>
      </div></section>
    {mode !== 'workflow' && <section className="public-section"><h2>Delivery infrastructure you can inspect</h2><p>Manage the full event lifecycle from your workspace.</p><div className="public-feature-grid">{features.map(([Icon, name, text]) => <article className="panel resource-card" key={name}><Icon size={20}/><h3>{name}</h3><p>{text}</p></article>)}</div></section>}
    {mode !== 'features' && <section className="public-section"><h2>How delivery works</h2><p>Register a destination, publish a sample order, and follow its timeline.</p><div className="public-feature-grid">{[
      ['Configure', 'Create an application, register an HTTPS endpoint, and subscribe to an event type.'],
      ['Publish', 'Send a JSON event with an application API key and an idempotency key. The API returns an acceptance ID.'],
      ['Observe', 'Track deliveries, inspect retry outcomes, and replay a terminal failure after recovery.'],
    ].map(([name, text]) => <article className="panel resource-card" key={name}><h3>{name}</h3><p>{text}</p></article>)}</div></section>}
    <section className="public-section"><Link to="/register" className="button primary">Create an account</Link> <Link to="/overview" className="button secondary">Explore the dashboard</Link></section>
  </main></PublicShell>
}
type Mode = 'login' | 'register' | 'forgot' | 'reset' | 'verify' | 'invite'
type Values = { email: string; password: string; displayName: string; token: string }
const contents: Record<Mode, { title: string; description: string; button: string; endpoint: string }> = {
  login: { title: 'Sign in to HookRelay', description: 'Open your workspace and monitor webhook activity.', button: 'Sign in', endpoint: 'login' },
  register: { title: 'Create an account', description: 'Set up an account to create a private workspace.', button: 'Create account', endpoint: 'register' },
  forgot: { title: 'Reset your password', description: 'Request a recovery link by email.', button: 'Send recovery link', endpoint: 'forgot-password' },
  reset: { title: 'Choose a new password', description: 'Set a new password using the link sent to your email.', button: 'Reset password', endpoint: 'reset-password' },
  verify: { title: 'Verify your email', description: 'Confirm your email address to finish setting up your account.', button: 'Verify email', endpoint: 'verify-email' },
  invite: { title: 'Join an organization', description: 'Accept the invitation using your verified HookRelay account.', button: 'Accept invitation', endpoint: 'accept-invitation' },
}
const emailSchema = z.email('Enter a valid email address.').max(254)
const passwordSchema = z.string().min(12, 'Use at least 12 characters.').max(256)
const nameSchema = z.string().trim().min(1, 'Enter a display name.').max(100)
const tokenSchema = z.string().min(1, 'Enter the token from your email.').max(4096)

export function AuthPage({ mode }: { mode: Mode }) {
  const { title, description, button, endpoint } = contents[mode]
  const [params] = useSearchParams()
  const email = params.get('email') ?? ''
  const token = params.get('token') ?? ''
  const returnRoute = params.get('return') ?? ''
  const [error, setError] = useState<unknown>()
  const [notice, setNotice] = useState('')
  const navigate = useNavigate()
  const client = useQueryClient()
  const { session, switchOrganization } = useWorkspace()
  const { register, handleSubmit, setError: fieldError, formState: { errors, isSubmitting } } = useForm<Values>({ defaultValues: { email, token, displayName: '', password: '' } })
  const needsPassword = ['login','register','reset'].includes(mode)
  const needsToken = ['reset','verify','invite'].includes(mode)
  async function submit(values: Values) {
    setError(undefined)
    const fields: Partial<Record<keyof Values, z.ZodType>> = {}
    if (mode !== 'invite') fields.email = emailSchema
    if (needsPassword) fields.password = mode === 'login' ? z.string().min(1, 'Enter your password.').max(256) : passwordSchema
    if (needsToken) fields.token = tokenSchema
    if (mode === 'register') fields.displayName = nameSchema
    let valid = true
    const body: Record<string, unknown> = {}
    for (const [field, schema] of Object.entries(fields)) {
      const name = field as keyof Values
      const parsed = schema.safeParse(values[name])
      if (!parsed.success) { fieldError(name, { message: parsed.error.issues[0]?.message }); valid = false }
      else body[name] = parsed.data
    }
    if (!valid) return
    try {
      if (mode === 'login') {
        const result = await write<Session>('/auth/' + endpoint, 'POST', body)
        client.setQueryData(['session'], result)
        const safeReturn = returnRoute.startsWith('/accept-invitation?') ? returnRoute : ''
        navigate(safeReturn || (result.organizations.length ? '/overview' : '/settings'), { replace: true })
      } else if (mode === 'invite') {
        const result = await write<{ organizationId: string }>('/auth/' + endpoint, 'POST', body)
        await client.invalidateQueries({ queryKey: ['session'] })
        switchOrganization(result.organizationId)
        navigate('/overview', { replace: true })
      } else {
        await write('/auth/' + endpoint, 'POST', body)
        if (mode === 'register') setNotice('Check your email for a verification link, then sign in.')
        if (mode === 'forgot') setNotice('If the account is eligible, a recovery link will be sent.')
        if (mode === 'reset') setNotice('Password changed. Sign in with your new password.')
        if (mode === 'verify') setNotice('Email verified. You can now sign in.')
      }
    } catch (failure) { setError(failure) }
  }
  return <PublicShell><main className="auth-main"><section className="panel auth-card"><h1>{title}</h1><p>{description}</p>
    {error != null && <ErrorState error={error}/>}
    {mode === 'invite' && !session ? <Link className="button primary" to={'/login?return=' + encodeURIComponent('/accept-invitation?token=' + encodeURIComponent(token))}>Sign in to accept</Link>
      : notice ? <><div className="notice success" role="status"><Check size={17}/>{notice}</div><Link className="button primary" to="/login">Continue to sign in</Link></>
      : <form className="form" onSubmit={handleSubmit(submit)} noValidate>
        {mode === 'register' && <label className="field">Display name<input autoComplete="name" maxLength={100} {...register('displayName')}/>{errors.displayName?.message && <small className="field-error">{errors.displayName.message}</small>}</label>}
        {mode !== 'invite' && <label className="field">Email<input autoComplete="email" type="email" maxLength={254} {...register('email')}/>{errors.email?.message && <small className="field-error">{errors.email.message}</small>}</label>}
        {needsPassword && <label className="field">Password<input autoComplete={mode === 'login' ? 'current-password' : 'new-password'} type="password" maxLength={256} {...register('password')}/>{errors.password?.message && <small className="field-error">{errors.password.message}</small>}</label>}
        {needsToken && (token ? <input type="hidden" {...register('token')}/> : <label className="field">Email token<input maxLength={4096} {...register('token')}/>{errors.token?.message && <small className="field-error">{errors.token.message}</small>}</label>)}
        <button className="button primary" disabled={isSubmitting}>{button}</button>
      </form>}
    {!notice && <div className="auth-links">{mode === 'login' ? <><Link to="/register">Create an account</Link><Link to="/forgot-password">Forgot password?</Link></> : <Link to="/login">Back to sign in</Link>}<Link to="/overview">Explore demo workspace</Link></div>}
  </section></main></PublicShell>
}

export function DocsPage({ reference = false }: { reference?: boolean }) {
  const base = window.location.origin
  const curl = [
    'curl -X POST ' + base + '/api/v1/events \\',
    '  -H "Authorization: Bearer $HOOKRELAY_KEY" \\',
    '  -H "Idempotency-Key: order-1001-created" \\',
    '  -H "Content-Type: application/json" \\',
    '  -d \'{"type":"order.created","data":{"order_id":"ORD-1001"}}\'',
  ].join('\n')
  return <>
    <PageHeader title={reference ? 'API reference' : 'Developer documentation'} description={reference ? 'Publish events and explore the management API.' : 'Configure a publisher and verify webhook delivery.'}><a className="button primary" href="/swagger/index.html"><Code2 size={16}/> Open API explorer</a></PageHeader>
    <div className="docs-nav"><Link to="/docs" className="button secondary">Getting started</Link><Link to="/api-reference" className="button secondary">Publishing API</Link><Link to="/demo" className="button secondary">Interactive demo <ArrowRight size={15}/></Link></div>
    <div className="docs-body">
      {!reference && <section className="panel section-card"><h2>Quick start</h2><ol><li><Link to="/register">Create an account</Link> and verify your email.</li><li>Create an organization and an application.</li><li>Add an HTTPS endpoint and subscribe to <code>order.created</code>.</li><li>Issue an <code>events:write</code> API key and store the one-time secret.</li><li>Publish an event and inspect its delivery timeline in <Link to="/events">Events</Link>.</li></ol></section>}
      <section className="panel section-card"><h2>Publish an event</h2><p><code>POST /api/v1/events</code> returns HTTP 202 after the event and its matching delivery jobs are committed. Repeat an identical request with its idempotency key to retrieve its acceptance result. Reusing that key with a changed request returns HTTP 409.</p><pre className="code-block">{curl}</pre></section>
      <section className="panel section-card"><h2>Webhook verification</h2><p>Validate the signed timestamp and use the original request bytes to verify HMAC-SHA256. Store delivery IDs alongside receiver-side effects so repeated attempts can be acknowledged without applying those effects twice.</p><p>HookRelay delivers at least once. A successful receiver may see a repeat when a response is lost during transport.</p></section>
      <section className="panel section-card"><h2>Delivery states</h2><p>Use the delivery record to inspect processing, retry scheduling, success, a terminal failure, or cancellation. Event status aggregates its endpoint delivery states.</p></section>
    </div>
  </>
}
export function StatusPage() {
  const query = useQuery({ queryKey: ['public-status'], queryFn: () => api<{ status: string; checkedAt: string }>('/status'), refetchInterval: 30000 })
  return <><PageHeader title="System status" description="Current health reported by this HookRelay installation."><button className="button secondary" disabled={query.isFetching} onClick={() => void query.refetch()}><Activity size={16}/> Refresh checks</button></PageHeader>
    {query.isLoading ? <Loading/> : query.error ? <ErrorState error={query.error} retry={() => void query.refetch()}/> : <div className="status-grid">
      <section className="panel section-card"><h2>API availability</h2><p>The HookRelay status endpoint responded.</p><Badge status="Healthy"/></section>
      <section className="panel section-card"><h2>Database readiness</h2><p>Last checked {datetime(query.data?.checkedAt)}.</p><Badge status={query.data?.status === 'operational' ? 'Healthy' : 'Degraded'}/></section>
    </div>}
  </>
}
