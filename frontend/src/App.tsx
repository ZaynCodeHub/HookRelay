import { Activity, AppWindow, Bell, BookOpen, Boxes, ChartNoAxesCombined, ChevronDown, ChevronsUpDown, CircleDot, CircleHelp, Command, Ellipsis, FlaskConical, Gauge, KeyRound, Menu, Radio, Search, Settings2, ShieldAlert, Users, Webhook, X, Zap } from 'lucide-react'
import { lazy, Suspense, useEffect, useState, type ReactNode } from 'react'
import { Link, NavLink, Navigate, Outlet, Route, Routes, useLocation, useNavigate } from 'react-router-dom'
import { motion, useReducedMotion } from 'motion/react'
import { Loading, Logo, Modal } from './ui'
import { WorkspaceProvider, useWorkspace } from './workspace'
import { Overview } from './Overview'

const EventDetail = lazy(() => import('./History').then((pages) => ({ default: pages.EventDetail })))
const DeliveryDetail = lazy(() => import('./History').then((pages) => ({ default: pages.DeliveryDetail })))
const AttemptDetail = lazy(() => import('./History').then((pages) => ({ default: pages.AttemptDetail })))
const EventsPage = lazy(() => import('./History').then((pages) => ({ default: pages.EventsPage })))
const DeliveriesPage = lazy(() => import('./History').then((pages) => ({ default: pages.DeliveriesPage })))
const AccountPage = lazy(() => import('./Management').then((pages) => ({ default: pages.AccountPage })))
const InventoryPage = lazy(() => import('./Management').then((pages) => ({ default: pages.InventoryPage })))
const OrganizationPage = lazy(() => import('./Management').then((pages) => ({ default: pages.OrganizationPage })))
const TeamPage = lazy(() => import('./Management').then((pages) => ({ default: pages.TeamPage })))
const AuthPage = lazy(() => import('./Public').then((pages) => ({ default: pages.AuthPage })))
const DocsPage = lazy(() => import('./Public').then((pages) => ({ default: pages.DocsPage })))
const Landing = lazy(() => import('./Public').then((pages) => ({ default: pages.Landing })))
const StatusPage = lazy(() => import('./Public').then((pages) => ({ default: pages.StatusPage })))
const DemoPage = lazy(() => import('./Demo').then((pages) => ({ default: pages.DemoPage })))

const navigation = [
  { title: 'Workspace', links: [
    { name: 'Overview', to: '/overview', icon: Gauge },
    { name: 'Applications', to: '/applications', icon: AppWindow },
    { name: 'Environments', to: '/environments', icon: Boxes },
    { name: 'Endpoints', to: '/endpoints', icon: Webhook },
  ] },
  { title: 'Delivery', links: [
    { name: 'Events', to: '/events', icon: Zap },
    { name: 'Deliveries', to: '/deliveries', icon: Radio },
    { name: 'Failed deliveries', to: '/failed-deliveries', icon: ShieldAlert },
    { name: 'Analytics', to: '/analytics', icon: ChartNoAxesCombined },
  ] },
  { title: 'Administration', links: [
    { name: 'API keys', to: '/api-keys', icon: KeyRound },
    { name: 'Activity & audit', to: '/audit', icon: Activity },
    { name: 'Team', to: '/team', icon: Users },
    { name: 'Settings', to: '/settings', icon: Settings2 },
  ] },
]
const navItems = navigation.flatMap((group) => group.links)
const supplemental = [{ name: 'Developer docs', to: '/docs', icon: BookOpen }, { name: 'Interactive demo', to: '/demo', icon: FlaskConical }, { name: 'System status', to: '/status', icon: Activity }]

function Shell() {
  const { pathname } = useLocation()
  const navigate = useNavigate()
  const { organization, session, demo, switchOrganization } = useWorkspace()
  const [mobile, setMobile] = useState(false)
  const [search, setSearch] = useState(false)
  const [term, setTerm] = useState('')
  const label = navItems.find((item) => pathname.startsWith(item.to))?.name ?? supplemental.find((item) => pathname.startsWith(item.to))?.name ?? (pathname === '/profile' ? 'Profile' : 'Overview')
  const reduced = useReducedMotion()

  useEffect(() => {
    function shortcut(event: KeyboardEvent) {
      if ((event.metaKey || event.ctrlKey) && event.key.toLowerCase() === 'k') {
        event.preventDefault()
        setSearch((value) => !value)
      }
    }
    window.addEventListener('keydown', shortcut)
    return () => window.removeEventListener('keydown', shortcut)
  }, [])

  const initials = (organization?.name ?? 'Acme Workspace').split(/\s+/).slice(0, 2).map((word) => word[0]?.toUpperCase()).join('')
  return <div className="app-shell">
    <a href="#content" className="skip-link">Skip to content</a>
    {mobile && <button className="sidebar-cover" aria-label="Close navigation" onClick={() => setMobile(false)} />}
    <aside className={'sidebar' + (mobile ? ' open' : '')}>
      <div className="sidebar-brand"><Logo/><button className="sidebar-close icon-button" aria-label="Close navigation" onClick={() => setMobile(false)}><X size={20}/></button></div>
      <details className="workspace-menu">
        <summary><span className="workspace-avatar">{initials}</span><span><strong>{organization?.name ?? (session ? 'Your workspace' : 'Acme Workspace')}</strong><small>{demo ? 'Demo workspace' : organization?.role ?? 'Set up an organization'}</small></span><ChevronsUpDown size={15}/></summary>
        <div className="sidebar-popover">
          {session?.organizations.map((org) => <button key={org.id} onClick={(event) => { switchOrganization(org.id); event.currentTarget.closest('details')?.removeAttribute('open') }}>{org.name}</button>)}
          <Link to={session ? '/settings' : '/login'} onClick={() => setMobile(false)}>{session ? 'Manage organizations' : 'Sign in to your workspace'}</Link>
        </div>
      </details>
      <nav className="sidebar-nav" aria-label="Workspace navigation">
        {navigation.map((group) => <div className="nav-group" key={group.title}>
          <p>{group.title}</p>
          {group.links.map(({ name, to, icon: Icon }) => <NavLink to={to} end={to === '/overview'} key={to} onClick={() => setMobile(false)}><Icon size={17} strokeWidth={1.8}/>{name}</NavLink>)}
        </div>)}
      </nav>
      <div className="sidebar-bottom">
        <Link to="/docs" onClick={() => setMobile(false)}><CircleHelp size={17}/>Documentation</Link>
        <Link to="/status" onClick={() => setMobile(false)}><CircleDot size={16}/>System status</Link>
        <Link className="sidebar-user" to={demo ? '/login' : '/profile'} onClick={() => setMobile(false)}><span className="user-avatar">{(session?.displayName ?? 'Demo User').split(/\s+/).map((word) => word[0]).slice(0, 2).join('').toUpperCase()}</span><span><strong>{session?.displayName ?? 'Demo User'}</strong><small>{session?.email ?? 'Sign in to your workspace'}</small></span><Ellipsis size={17}/></Link>
      </div>
    </aside>
    <div className="app-pane">
      <header className="topbar">
        <button className="icon-button mobile-menu" aria-label="Open navigation" onClick={() => setMobile(true)}><Menu size={22}/></button>
        <div className="breadcrumb"><span>Workspace</span><ChevronDown size={13}/><strong>{label}</strong></div>
        <div className="top-actions">
          <button className="search-trigger" onClick={() => setSearch(true)}><Search size={15}/><span>Search anything...</span><kbd><Command size={11}/> K</kbd></button>
          <details className="top-notifications"><summary className="icon-button" aria-label="Notifications"><Bell size={19}/>{demo && <i/>}</summary><div className="notification-panel"><strong>Notifications</strong><p>{demo ? 'Explore event and retry alerts in the demonstration.' : 'Delivery changes appear in your activity feed.'}</p><Link to="/audit">View activity</Link></div></details>
        </div>
      </header>
      <motion.main id="content" className="main-content" key={pathname} initial={reduced ? false : { opacity: 0, y: 3 }} animate={{ opacity: 1, y: 0 }} transition={{ duration: .17 }}>
        <Suspense fallback={<Loading/>}><Outlet/></Suspense>
      </motion.main>
      <footer className="app-footer"><span>HookRelay <span className="footer-dot">·</span> Webhook delivery infrastructure</span><Link to="/welcome">About HookRelay</Link></footer>
    </div>
    <Modal title="Search HookRelay" description="Find workspace pages and developer resources." open={search} onOpenChange={(value) => { setSearch(value); if (!value) setTerm('') }}>
      <div className="input with-icon"><Search size={17}/><input autoFocus value={term} onChange={(event) => setTerm(event.target.value)} aria-label="Search workspace" placeholder="Search workspace…"/></div>
      <div className="search-results">{[...navItems, ...supplemental].filter((item) => item.name.toLowerCase().includes(term.toLowerCase())).map(({ name, to, icon: Icon }) => <button key={to} onClick={() => { navigate(to); setSearch(false); setTerm('') }}><Icon size={17}/>{name}</button>)}</div>
    </Modal>
  </div>
}

export function PageHeader({ title, description, children }: { title: string; description: string; children?: ReactNode }) {
  return <div className="page-header"><div><h1>{title}</h1><p>{description}</p></div>{children && <div className="page-actions">{children}</div>}</div>
}

export function App() {
  return <WorkspaceProvider><Suspense fallback={<Loading/>}><Routes>
    <Route path="/welcome" element={<Landing/>}/>
    <Route path="/features" element={<Landing mode="features"/>}/>
    <Route path="/how-it-works" element={<Landing mode="workflow"/>}/>
    <Route path="/login" element={<AuthPage mode="login"/>}/>
    <Route path="/register" element={<AuthPage mode="register"/>}/>
    <Route path="/forgot-password" element={<AuthPage mode="forgot"/>}/>
    <Route path="/reset-password" element={<AuthPage mode="reset"/>}/>
    <Route path="/verify-email" element={<AuthPage mode="verify"/>}/>
    <Route path="/invite" element={<AuthPage mode="invite"/>}/>
    <Route path="/accept-invitation" element={<AuthPage mode="invite"/>}/>
    <Route element={<Shell/>}>
      <Route index element={<Navigate to="/overview" replace/>}/>
      <Route path="overview" element={<Overview/>}/>
      <Route path="analytics" element={<Overview analytics/>}/>
      <Route path="applications" element={<InventoryPage type="applications"/>}/>
      <Route path="environments" element={<InventoryPage type="environments"/>}/>
      <Route path="endpoints" element={<InventoryPage type="endpoints"/>}/>
      <Route path="events" element={<EventsPage/>}/>
      <Route path="events/:id" element={<EventDetail/>}/>
      <Route path="deliveries" element={<DeliveriesPage/>}/>
      <Route path="deliveries/:id" element={<DeliveryDetail/>}/>
      <Route path="deliveries/:id/attempts/:attemptId" element={<AttemptDetail/>}/>
      <Route path="failed-deliveries" element={<DeliveriesPage failed/>}/>
      <Route path="api-keys" element={<InventoryPage type="api-keys"/>}/>
      <Route path="audit" element={<InventoryPage type="audit"/>}/>
      <Route path="team" element={<TeamPage/>}/>
      <Route path="settings" element={<OrganizationPage/>}/>
      <Route path="profile" element={<AccountPage/>}/>
      <Route path="docs" element={<DocsPage/>}/>
      <Route path="api-reference" element={<DocsPage reference/>}/>
      <Route path="status" element={<StatusPage/>}/>
      <Route path="demo" element={<DemoPage/>}/>
      <Route path="*" element={<div className="empty"><h1>Page not found</h1><Link className="button primary" to="/overview">Return to overview</Link></div>}/>
    </Route>
  </Routes></Suspense></WorkspaceProvider>
}
