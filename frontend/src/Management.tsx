import { AppWindow, Check, ChevronDown, Copy, Edit3, KeyRound, Plus, Search, Settings2, Shield, Trash2, UserPlus, Webhook } from 'lucide-react'
import { useState, type FormEvent, type ReactNode } from 'react'
import { Link, useNavigate, useSearchParams } from 'react-router-dom'
import { useQueryClient } from '@tanstack/react-query'
import { PageHeader } from './App'
import { Badge, Empty, ErrorState, Loading, Modal, Pagination, datetime } from './ui'
import { type ApiKey, type Application, type Audit, type Destination, type Member, type Organization, type Page, type Role, type Session, examples, sampleDestinations, write } from './data'
import { useOrganizationQuery, useWorkspace } from './workspace'

type Kind = 'applications' | 'environments' | 'endpoints' | 'api-keys' | 'audit'
type Environment = { id: string; name: string; applicationCount: number }
type Row = Application | Destination | ApiKey | Audit | Environment
type Edit = { kind: 'create' | 'edit'; row?: Row } | { kind: 'confirm'; title: string; description: string; action: () => Promise<unknown>; button: string }
const descriptions = {
  applications: ['Applications', 'Manage the applications that publish events into this workspace.'],
  environments: ['Environments', 'Keep development, staging, and production traffic isolated by application.'],
  endpoints: ['Endpoints', 'Configure destination URLs, subscriptions, signing, and delivery settings.'],
  'api-keys': ['API keys', 'Issue application credentials for event publishing and manage their lifecycle.'],
  audit: ['Activity & audit', 'Review administrative and security-sensitive activity in this workspace.'],
} satisfies Record<Kind, [string, string]>
const sampleKeys: ApiKey[] = [{ id: 'key_demo', applicationId: examples[0].id, name: 'Storefront publisher', prefix: 'hr_demo_…', createdAt: examples[0].createdAt, lastUsedAt: new Date().toISOString(), scopes: ['events:write'] }]
const sampleAudits: Audit[] = ['endpoint.created', 'api_key.created', 'application.created', 'organization.created'].map((action, index) => ({ id: 'audit_' + index, action, resourceType: action.split('.')[0], resourceId: 'demo_' + index, actorId: 'demo_user', createdAt: new Date(Date.now() - (index + 1) * 1440000).toISOString() }))
const environmentNames = ['development', 'staging', 'production']
const sampleRows: Record<Kind, Row[]> = {
  applications: examples, endpoints: sampleDestinations, 'api-keys': sampleKeys, audit: sampleAudits,
  environments: environmentNames.map((name) => ({ id: name, name, applicationCount: examples.filter((application) => application.environment.toLowerCase() === name).length })),
}
function sent(form: HTMLFormElement) { return new FormData(form) }
function field(data: FormData, key: string) { return String(data.get(key) ?? '').trim() }
function validatedTime(value: string) { return value ? new Date(value).toISOString() : undefined }
function StatusNotice({ children }: { children: ReactNode }) { return <div className="notice success" role="status"><Check size={17}/>{children}</div> }

function SecretPanel({ secret, close }: { secret: string; close: () => void }) {
  const [copy, setCopy] = useState('')
  async function copySecret() {
    try { await navigator.clipboard.writeText(secret); setCopy('Copied') }
    catch { setCopy('Select the secret to copy it manually') }
  }
  return <Modal title="Copy your secret" description="Store this secret securely. HookRelay displays it once." open={Boolean(secret)} onOpenChange={(open) => { if (!open) close() }}>
    <pre className="code-block">{secret}</pre><div className="form-actions"><button className="button secondary" onClick={() => void copySecret()}><Copy size={15}/> {copy || 'Copy secret'}</button><button className="button primary" onClick={close}>Done</button></div>
  </Modal>
}

function InventoryFields({ type, row, applications }: { type: Kind; row?: Row; applications: Application[] }) {
  const application = type === 'applications' ? row as Application | undefined : undefined
  const endpoint = type === 'endpoints' ? row as Destination | undefined : undefined
  return <>
    <label className="field">Name<input name="name" maxLength={100} required defaultValue={row && 'name' in row ? row.name : ''}/></label>
    {(type === 'endpoints' || type === 'api-keys') && <label className="field">Application<select name="applicationId" required defaultValue={endpoint?.applicationId ?? ''} disabled={Boolean(endpoint)}><option value="" disabled>Select an application</option>{applications.map((item) => <option key={item.id} value={item.id}>{item.name}</option>)}</select></label>}
    {type === 'applications' && <label className="field">Environment<select name="environment" defaultValue={application?.environment.toLowerCase() ?? 'development'}>{environmentNames.map((name) => <option key={name}>{name}</option>)}</select></label>}
    {(type === 'applications' || type === 'endpoints') && <label className="field">Description<textarea name="description" maxLength={500} defaultValue={application?.description ?? endpoint?.description}/></label>}
    {type === 'endpoints' && <>
      <label className="field">Destination URL<input name="url" type="url" required maxLength={2048} placeholder="https://example.com/webhooks" defaultValue={endpoint?.url}/></label>
      <label className="field">Event types<input name="eventTypes" required maxLength={400} placeholder="order.created, payment.completed" defaultValue={endpoint?.eventTypes?.join(', ')}/><small>Separate types with commas, or enter * for any event.</small></label>
      <div className="form-grid">
        <label className="field">Timeout (seconds)<input name="timeoutSeconds" required type="number" min={1} max={60} defaultValue={endpoint?.timeoutSeconds ?? 10}/></label>
        <label className="field">Maximum attempts<input name="maxAttempts" required type="number" min={1} max={30} defaultValue={endpoint?.maxAttempts ?? 10}/></label>
        <label className="field">Retry window (hours)<input name="maxRetryHours" required type="number" min={0.01} max={168} step="any" defaultValue={endpoint?.maxRetryHours ?? 24}/></label>
        <label className="field">Rate limit (per minute)<input name="rateLimit" required type="number" min={1} max={60000} defaultValue={endpoint?.rateLimit ?? 60}/></label>
        <label className="field">Concurrent deliveries<input name="concurrencyLimit" required type="number" min={1} max={100} defaultValue={endpoint?.concurrencyLimit ?? 4}/></label>
        <label className="field">Status<select name="enabled" defaultValue={endpoint?.enabled === false ? 'false' : 'true'}><option value="true">Enabled</option><option value="false">Disabled</option></select></label>
      </div>
    </>}
    {type === 'api-keys' && <><label className="field">Expires at (optional)<input name="expiresAt" type="datetime-local"/></label><p className="form-help">Scope granted · events:write</p></>}
    {(type === 'endpoints' || type === 'api-keys') && !applications.length && <div className="notice"><Link className="pilot-link" to="/applications">Create an application</Link> before adding this resource.</div>}
  </>
}

export function InventoryPage({ type }: { type: Kind }) {
  const { demo, organization, base, canEdit, session } = useWorkspace()
  const client = useQueryClient()
  const [search, setSearch] = useState('')
  const [searchParams, setSearchParams] = useSearchParams()
  const environment = type === 'applications' ? searchParams.get('environment') ?? '' : ''
  const [page, setPage] = useState(1)
  const [edit, setEdit] = useState<Edit>()
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<unknown>()
  const [notice, setNotice] = useState('')
  const [secret, setSecret] = useState('')
  const params = new URLSearchParams({ page: String(page), pageSize: '12' })
  if (search) params.set('search', search)
  if (environment) params.set('environment', environment)
  const query = useOrganizationQuery<Page<Row>>('/' + type + '?' + params)
  const appsQuery = useOrganizationQuery<Page<Application>>('/applications?pageSize=100')
  const samples = sampleRows[type].filter((row) => Object.values(row).map(String).some((value) => value.toLowerCase().includes(search.toLowerCase())) && (!environment || 'environment' in row && row.environment.toLowerCase() === environment))
  const rows = demo ? samples.slice((page - 1) * 12, page * 12) : query.data?.items ?? []
  const total = demo ? samples.length : query.data?.total ?? 0
  const applications = demo ? examples : appsQuery.data?.items ?? []
  const editable = ['applications', 'endpoints', 'api-keys'].includes(type)
  const [title, description] = descriptions[type]
  const itemName = type === 'applications' ? 'application' : type === 'endpoints' ? 'endpoint' : 'API key'
  const open = (value: Edit) => { setError(undefined); setEdit(value) }
  const clear = () => { setEdit(undefined); setError(undefined) }
  const path = (id: string) => base + '/' + type + '/' + id

  async function change(action: () => Promise<unknown>, success: string) {
    setBusy(true); setError(undefined)
    try {
      const result = await action() as { secret?: string; signingSecret?: string; success?: boolean; statusCode?: number; durationMs?: number } | undefined
      const value = result?.secret ?? result?.signingSecret
      if (value) setSecret(value)
      setNotice(result?.statusCode ? 'Connection test returned HTTP ' + result.statusCode + ' in ' + result.durationMs + ' ms.' : success)
      await client.invalidateQueries({ queryKey: ['organization', organization?.id] })
      clear()
    } catch (failure) { setError(failure) }
    finally { setBusy(false) }
  }
  function save(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!edit || edit.kind === 'confirm') return
    const data = sent(event.currentTarget)
    const name = field(data, 'name')
    const body = type === 'applications' ? { name, environment: field(data, 'environment'), description: field(data, 'description') }
      : type === 'api-keys' ? { name, applicationId: field(data, 'applicationId'), expiresAt: validatedTime(field(data, 'expiresAt')), scopes: ['events:write'] }
      : {
          name, applicationId: field(data, 'applicationId') || undefined, description: field(data, 'description'),
          enabled: field(data, 'enabled') === 'true', url: field(data, 'url'), eventTypes: field(data, 'eventTypes').split(',').map((item) => item.trim()).filter(Boolean),
          timeoutSeconds: Number(field(data, 'timeoutSeconds')), maxAttempts: Number(field(data, 'maxAttempts')),
          maxRetryHours: Number(field(data, 'maxRetryHours')), rateLimit: Number(field(data, 'rateLimit')), concurrencyLimit: Number(field(data, 'concurrencyLimit')),
        }
    void change(() => write(edit.row ? path(edit.row.id) : base + '/' + type, edit.row ? 'PATCH' : 'POST', body), edit.row ? 'Changes saved.' : 'Created successfully.')
  }
  const headers = {
    applications: ['Name', 'Environment', 'Description', 'Created'], endpoints: ['Destination', 'Subscription', 'Rate / min', 'Status'],
    environments: ['Environment', 'Applications'], 'api-keys': ['Name', 'Prefix', 'Scope', 'Last used', 'Status'],
    audit: ['Action', 'Resource', 'Actor', 'Timestamp'],
  }[type]

  function rowCells(row: Row) {
    if (type === 'applications') {
      const app = row as Application
      return <><td><strong>{app.name}</strong></td><td className="capitalize">{app.environment}</td><td>{app.description || '—'}</td><td>{datetime(app.createdAt)}</td></>
    }
    if (type === 'endpoints') {
      const endpoint = row as Destination
      return <><td><strong>{endpoint.name}</strong><div className="mono muted">{endpoint.url}</div></td><td>{endpoint.eventTypes.slice(0, 3).join(', ')}{endpoint.eventTypes.length > 3 && ' …'}</td><td>{endpoint.rateLimit}</td><td><Badge status={endpoint.enabled ? 'Enabled' : 'Disabled'}/></td></>
    }
    if (type === 'api-keys') {
      const key = row as ApiKey
      return <><td><strong>{key.name}</strong></td><td className="mono">{key.prefix}</td><td className="mono">{key.scopes.join(', ')}</td><td>{datetime(key.lastUsedAt)}</td><td><Badge status={key.revokedAt ? 'Revoked' : key.expiresAt && +new Date(key.expiresAt) < Date.now() ? 'Expired' : 'Active'}/></td></>
    }
    if (type === 'environments') {
      const item = row as Environment
      return <><td className="capitalize"><strong>{item.name}</strong></td><td><Link className="pilot-link" to={'/applications?environment=' + item.name}>{item.applicationCount} {item.applicationCount === 1 ? 'application' : 'applications'}</Link></td></>
    }
    const audit = row as Audit
    return <><td className="mono">{audit.action}</td><td>{audit.resourceType ?? '—'}</td><td className="mono" title={audit.actorId}>{audit.actorId?.slice(0, 12) ?? 'System'}</td><td>{datetime(audit.createdAt)}</td></>
  }

  return <>
    <PageHeader title={title} description={description}>
      {editable && (canEdit ? <button className="button primary" onClick={() => open({ kind: 'create' })}><Plus size={16}/> New {itemName}</button> : demo ? <Link className="button secondary" to="/login">Sign in to manage {title.toLowerCase()}</Link> : null)}
    </PageHeader>
    {notice && <StatusNotice>{notice}</StatusNotice>}
    {session && !organization ? <div className="panel"><Empty title="Create an organization first"><Link to="/settings">Set up your workspace</Link></Empty></div> : <section className="panel table-card">
      {type !== 'environments' && <div className="toolbar"><label className="input"><Search size={15}/><input aria-label={'Search ' + title.toLowerCase()} placeholder="Search records…" value={search} onChange={(event) => { setSearch(event.target.value); setPage(1) }}/></label>{type === 'applications' && <label className="select-button"><select aria-label="Filter by environment" value={environment} onChange={(event) => { setSearchParams(event.target.value ? { environment: event.target.value } : {}); setPage(1) }}><option value="">All environments</option>{environmentNames.map((name) => <option key={name}>{name}</option>)}</select><ChevronDown size={14}/></label>}</div>}
      {!demo && query.isLoading ? <Loading/> : !demo && query.error ? <ErrorState error={query.error} retry={() => void query.refetch()}/> : rows.length ? <div className="table-scroll"><table><thead><tr>{headers.map((header) => <th key={header}>{header}</th>)}{canEdit && editable && <th>Actions</th>}</tr></thead><tbody>
        {rows.map((row) => <tr key={row.id}>{rowCells(row)}{canEdit && editable && <td><div className="inline-actions">
          {type !== 'api-keys' && <button className="button secondary small" onClick={() => open({ kind: 'edit', row })}><Edit3 size={13}/> Edit</button>}
          {type === 'endpoints' && <><button className="button secondary small" onClick={() => open({ kind: 'confirm', title: 'Test endpoint?', description: 'Send a signed test event to the configured destination.', action: () => write(path(row.id) + '/test', 'POST'), button: 'Send test' })}>Test</button><button className="button secondary small" onClick={() => open({ kind: 'confirm', title: 'Rotate signing secret?', description: 'Update your receiver to use the new secret before verifying subsequent deliveries.', action: () => write(path(row.id) + '/rotate-secret', 'POST'), button: 'Rotate secret' })}>Rotate</button><button className="icon-button" aria-label={'Delete endpoint ' + (row as Destination).name} onClick={() => open({ kind: 'confirm', title: 'Delete endpoint?', description: 'Existing history remains available. Outstanding jobs are cancelled.', action: () => write(path(row.id), 'DELETE'), button: 'Delete endpoint' })}><Trash2 size={15}/></button></>}
          {type === 'api-keys' && !(row as ApiKey).revokedAt && <><button className="button secondary small" onClick={() => open({ kind: 'confirm', title: 'Rotate API key?', description: 'The current key will stop working. Update the publisher with the generated key.', action: () => write(path(row.id) + '/rotate', 'POST'), button: 'Rotate key' })}>Rotate</button><button className="button secondary small" onClick={() => open({ kind: 'confirm', title: 'Revoke API key?', description: 'Publishers using this key will lose access to the event API.', action: () => write(path(row.id), 'DELETE'), button: 'Revoke key' })}>Revoke</button></>}
        </div></td>}</tr>)}
      </tbody></table></div> : <Empty title={'No ' + title.toLowerCase() + ' found'}/>}
      {type !== 'environments' && <Pagination page={page} pages={Math.ceil(total / 12)} total={total} onChange={setPage}/>}
    </section>}
    <Modal title={edit?.kind === 'confirm' ? edit.title : (edit?.kind === 'edit' ? 'Edit ' : 'New ') + itemName}
      description={edit?.kind === 'confirm' ? edit.description : 'Configure this resource for your current workspace.'} open={Boolean(edit)} onOpenChange={(value) => { if (!value) clear() }}>
      {error != null && <ErrorState error={error}/>}
      {edit?.kind === 'confirm' ? <div className="form-actions"><button className="button secondary" onClick={clear}>Cancel</button><button className={'button ' + (/^(Delete|Revoke)/.test(edit.button) ? 'danger' : 'primary')} disabled={busy} onClick={() => void change(edit.action, 'Action completed.')}>{edit.button}</button></div>
        : <form className="form" onSubmit={save}><InventoryFields key={edit?.row?.id ?? 'new'} type={type} row={edit?.row} applications={applications}/><div className="form-actions"><button type="button" className="button secondary" onClick={clear}>Cancel</button><button className="button primary" disabled={busy || (type !== 'applications' && !applications.length)}>{edit?.kind === 'edit' ? 'Save changes' : 'Create ' + itemName}</button></div></form>}
    </Modal>
    {secret && <SecretPanel secret={secret} close={() => setSecret('')}/>}
  </>
}

function SignInPrompt() {
  return <section className="panel"><Empty title="Sign in to manage your workspace"><Link to="/login">Sign in</Link> or <Link to="/register">create an account</Link> to configure a live, private organization.</Empty></section>
}

export function OrganizationPage() {
  const { session, organization, canAdmin, base, switchOrganization } = useWorkspace()
  const client = useQueryClient()
  const [create, setCreate] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<unknown>()
  const [notice, setNotice] = useState('')
  const [theme, setTheme] = useState(localStorage.getItem('hookrelay-theme') ?? 'light')
  function setAppearance(value: string) {
    setTheme(value); localStorage.setItem('hookrelay-theme', value); document.documentElement.dataset.theme = value
  }

  async function save(event: FormEvent<HTMLFormElement>, add: boolean) {
    event.preventDefault(); setBusy(true); setError(undefined)
    const name = field(sent(event.currentTarget), 'name')
    try {
      const result = await write<Organization>(add ? '/organizations' : base, add ? 'POST' : 'PATCH', { name })
      await client.invalidateQueries({ queryKey: ['session'] })
      if (add) switchOrganization(result.id)
      setCreate(false); setNotice(add ? 'Organization created.' : 'Organization updated.')
    } catch (failure) { setError(failure) }
    finally { setBusy(false) }
  }
  return <>
    <PageHeader title="Organization settings" description="Manage your organization and dashboard preferences.">{session && <button className="button primary" onClick={() => { setError(undefined); setCreate(true) }}><Plus size={16}/> New organization</button>}</PageHeader>
    {notice && <StatusNotice>{notice}</StatusNotice>}
    {!session ? <SignInPrompt/> : organization ? <section className="panel section-card">
      <h2>Organization details</h2><p>Your role in {organization.name} is {organization.role}.</p>
      <form className="form-inline" key={organization.id} onSubmit={(event) => void save(event, false)}><label className="field">Organization name<input name="name" defaultValue={organization.name} required maxLength={100} disabled={!canAdmin}/></label>{canAdmin && <button className="button primary" disabled={busy}>Save organization</button>}</form>
      {error != null && !create && <ErrorState error={error}/>}
    </section> : <section className="panel section-card"><h2>Create an organization</h2><p>Organize applications, team members, and keys in an isolated workspace.</p><button className="button primary" onClick={() => setCreate(true)}>Create organization</button></section>}
    <section className="panel section-card"><h2>Appearance</h2><p>Choose the color theme for this browser.</p><label className="select-button"><Settings2 size={16}/><select aria-label="Color theme" value={theme} onChange={(event) => setAppearance(event.target.value)}><option value="light">Light</option><option value="dark">Dark</option></select><ChevronDown size={14}/></label></section>
    <Modal title="New organization" description="Create a private workspace for your applications and team." open={create} onOpenChange={setCreate}>
      <form className="form" onSubmit={(event) => void save(event, true)}><label className="field">Organization name<input name="name" required maxLength={100}/></label>{error != null && <ErrorState error={error}/>}<div className="form-actions"><button type="button" className="button secondary" onClick={() => setCreate(false)}>Cancel</button><button className="button primary" disabled={busy}>Create organization</button></div></form>
    </Modal>
  </>
}

type Invitation = { id: string; email: string; role: Role; expiresAt: string; acceptedAt?: string }
export function TeamPage() {
  const { session, organization, base, canAdmin } = useWorkspace()
  const client = useQueryClient()
  const [search, setSearch] = useState('')
  const [page, setPage] = useState(1)
  const [form, setForm] = useState<{ mode: 'invite' } | { mode: 'edit' | 'remove'; member: Member } | { mode: 'revoke'; invitation: Invitation }>()
  const [error, setError] = useState<unknown>()
  const [busy, setBusy] = useState(false)
  const [notice, setNotice] = useState('')
  const members = useOrganizationQuery<Page<Member>>('/members?pageSize=12&page=' + page + '&search=' + encodeURIComponent(search))
  const invitations = useOrganizationQuery<Page<Invitation>>(canAdmin ? '/invitations?pageSize=100' : '/members?pageSize=1')
  const roles: Role[] = organization?.role === 'Owner' ? ['Administrator','Developer','Viewer'] : ['Developer','Viewer']

  async function submit(event: FormEvent<HTMLFormElement>) {
    event.preventDefault()
    if (!form) return
    const data = sent(event.currentTarget)
    const role = field(data, 'role')
    const member = 'member' in form ? '/members/' + (form.member.userId ?? form.member.id) : ''
    setBusy(true); setError(undefined)
    try {
      if (form.mode === 'invite') await write(base + '/invitations', 'POST', { email: field(data, 'email'), role })
      else if (form.mode === 'edit') await write(base + member, 'PATCH', { role })
      else if (form.mode === 'revoke') await write(base + '/invitations/' + form.invitation.id, 'DELETE')
      else await write(base + member, 'DELETE')
      await client.invalidateQueries({ queryKey: ['organization', organization?.id] })
      setForm(undefined); setNotice('Team updated.')
    } catch (failure) { setError(failure) }
    finally { setBusy(false) }
  }
  return <>
    <PageHeader title="Team" description="Manage organization memberships and invite collaborators.">{canAdmin && <button className="button primary" onClick={() => { setError(undefined); setForm({ mode: 'invite' }) }}><UserPlus size={16}/> Invite member</button>}</PageHeader>
    {notice && <StatusNotice>{notice}</StatusNotice>}
    {!session ? <SignInPrompt/> : !organization ? <section className="panel"><Empty title="Create an organization first"><Link to="/settings">Set up your workspace</Link></Empty></section> : <>
      <section className="panel table-card"><div className="toolbar"><label className="input"><Search size={15}/><input placeholder="Search members…" aria-label="Search members" value={search} onChange={(event) => { setSearch(event.target.value); setPage(1) }}/></label></div>
        {members.isLoading ? <Loading/> : members.error ? <ErrorState error={members.error}/> : members.data?.items.length ? <div className="table-scroll"><table><thead><tr><th>Member</th><th>Email</th><th>Role</th><th>Joined</th><th>Actions</th></tr></thead><tbody>
          {members.data.items.map((member) => <tr key={member.id}><td>{member.displayName ?? member.email}</td><td>{member.email}</td><td>{member.role}</td><td>{datetime(member.createdAt)}</td><td>{canAdmin && roles.includes(member.role) && member.id !== session.id && <div className="inline-actions"><button className="button secondary small" onClick={() => { setError(undefined); setForm({ mode: 'edit', member }) }}>Edit role</button><button className="button secondary small" onClick={() => { setError(undefined); setForm({ mode: 'remove', member }) }}>Remove</button></div>}</td></tr>)}
        </tbody></table></div> : <Empty title="No matching members"/>}
        <Pagination page={page} pages={Math.ceil((members.data?.total ?? 0) / 12)} total={members.data?.total ?? 0} onChange={setPage}/>
      </section>
      {canAdmin && <section className="panel section-card"><h2>Invitations</h2>{invitations.isLoading ? <Loading/> : invitations.error ? <ErrorState error={invitations.error}/> : invitations.data?.items.length
        ? <div className="table-scroll"><table><thead><tr><th>Email</th><th>Role</th><th>Expires</th><th>Status</th><th>Actions</th></tr></thead><tbody>{invitations.data.items.map((invite) => <tr key={invite.id}><td>{invite.email}</td><td>{invite.role}</td><td>{datetime(invite.expiresAt)}</td><td><Badge status={invite.acceptedAt ? 'Accepted' : +new Date(invite.expiresAt) <= Date.now() ? 'Expired' : 'Pending'}/></td><td>{!invite.acceptedAt && roles.includes(invite.role) && <button className="button secondary small" onClick={() => { setError(undefined); setForm({ mode: 'revoke', invitation: invite }) }}>Revoke</button>}</td></tr>)}</tbody></table></div> : <p>No invitations have been sent.</p>}</section>}
    </>}
    <Modal title={form?.mode === 'invite' ? 'Invite a team member' : form?.mode === 'edit' ? 'Change member role' : form?.mode === 'revoke' ? 'Revoke invitation?' : 'Remove member?'} description="Organization permissions apply immediately to protected resources." open={Boolean(form)} onOpenChange={(value) => { if (!value) setForm(undefined) }}>
      <form className="form" onSubmit={(event) => void submit(event)}>
        {form?.mode === 'invite' && <label className="field">Email<input name="email" type="email" required maxLength={254}/></label>}
        {(form?.mode === 'invite' || form?.mode === 'edit') && <label className="field">Role<select name="role" defaultValue={form.mode === 'edit' ? form.member.role : 'Viewer'}>{roles.map((role) => <option key={role}>{role}</option>)}</select></label>}
        {error != null && <ErrorState error={error}/>}<div className="form-actions"><button type="button" className="button secondary" onClick={() => setForm(undefined)}>Cancel</button><button className={'button ' + (form?.mode === 'remove' || form?.mode === 'revoke' ? 'danger' : 'primary')} disabled={busy}>{form?.mode === 'invite' ? 'Send invitation' : form?.mode === 'remove' ? 'Remove member' : form?.mode === 'revoke' ? 'Revoke invitation' : 'Save role'}</button></div>
      </form>
    </Modal>
  </>
}

export function AccountPage() {
  const { session } = useWorkspace()
  const client = useQueryClient()
  const navigate = useNavigate()
  const [error, setError] = useState<unknown>()
  const [notice, setNotice] = useState('')
  const [busy, setBusy] = useState(false)
  const [signOut, setSignOut] = useState(false)
  async function update(event: FormEvent<HTMLFormElement>) {
    event.preventDefault(); setBusy(true); setError(undefined)
    try {
      const profile = await write<Session>('/auth/me', 'PATCH', { displayName: field(sent(event.currentTarget), 'displayName') })
      client.setQueryData(['session'], profile); setNotice('Profile updated.')
    } catch (failure) { setError(failure) }
    finally { setBusy(false) }
  }
  async function logout() {
    setBusy(true); setError(undefined)
    try {
      await write('/auth/logout', 'POST'); client.removeQueries({ queryKey: ['organization'] }); client.removeQueries({ queryKey: ['session'] }); navigate('/login')
    } catch (failure) { setError(failure) }
    finally { setBusy(false) }
  }
  return <><PageHeader title="Profile" description="Manage your account and workspace session."/>
    {!session ? <SignInPrompt/> : <><section className="panel section-card"><h2>Profile details</h2><p>{session.email}</p>
      {notice && <StatusNotice>{notice}</StatusNotice>}{error != null && !signOut && <ErrorState error={error}/>}
      <form className="form-inline" onSubmit={(event) => void update(event)}><label className="field">Display name<input name="displayName" defaultValue={session.displayName} required maxLength={100}/></label><button className="button primary" disabled={busy}>Save profile</button></form></section>
      <section className="panel section-card"><h2>Account security</h2><p>Request a password reset or end your active session.</p><div className="inline-actions"><Link className="button secondary" to="/forgot-password"><Shield size={15}/> Reset password</Link><button className="button secondary" onClick={() => setSignOut(true)}>Sign out</button></div></section></>}
    <Modal title="Sign out?" description="End the current browser session." open={signOut} onOpenChange={setSignOut}>{error != null && <ErrorState error={error}/>}<div className="form-actions"><button className="button secondary" onClick={() => setSignOut(false)}>Cancel</button><button className="button primary" disabled={busy} onClick={() => void logout()}>Sign out</button></div></Modal>
  </>
}
