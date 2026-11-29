import * as Dialog from '@radix-ui/react-dialog'
import { Activity, AlertCircle, Check, ChevronLeft, ChevronRight, CircleDashed, CircleOff, Clock3, LoaderCircle, X, Zap } from 'lucide-react'
import type { ReactNode } from 'react'
import { Link } from 'react-router-dom'
import { clsx } from 'clsx'
import { twMerge } from 'tailwind-merge'

export const cn = (...classes: Parameters<typeof clsx>) => twMerge(clsx(classes))
export const number = new Intl.NumberFormat('en-US')
export const compact = new Intl.NumberFormat('en-US', { notation: 'compact', maximumFractionDigits: 1 })
export const datetime = (value?: string) => value ? new Date(value).toLocaleString([], { dateStyle: 'medium', timeStyle: 'short' }) : '—'

export function relative(value?: string) {
  if (!value) return '—'
  const seconds = Math.max(0, Math.round((Date.now() - new Date(value).getTime()) / 1000))
  if (seconds < 60) return 'Just now'
  if (seconds < 3600) return Math.floor(seconds / 60) + ' min ago'
  if (seconds < 86400) return Math.floor(seconds / 3600) + ' hr ago'
  return datetime(value)
}

export function Logo({ link = '/overview' }: { link?: string }) {
  return <Link to={link} className="brand" aria-label="HookRelay home"><span className="brand-icon"><Zap size={18} strokeWidth={2.7} fill="currentColor" /></span><span>HookRelay<i>.</i></span></Link>
}

export function Badge({ status }: { status: string }) {
  const value = String(status || 'Pending').replace(/([a-z])([A-Z])/g, '$1 $2')
  const key = value.toLowerCase()
  let theme = 'neutral'
  let Icon = CircleDashed
  if (['delivered','healthy','enabled','active','succeeded','success'].includes(key)) { theme = 'green'; Icon = Check }
  if (['retry scheduled','retrying','degraded','pending','queued','processing','accepted'].includes(key)) { theme = 'amber'; Icon = Clock3 }
  if (['dead lettered','failed','offline','revoked','expired'].includes(key)) { theme = 'red'; Icon = AlertCircle }
  if (['disabled','cancelled'].includes(key)) Icon = CircleOff
  const label = key === 'retry scheduled' ? 'Retrying' : key === 'dead lettered' ? 'Failed' : value.charAt(0).toUpperCase() + value.slice(1)
  return <span className={cn('status-badge', theme)}><Icon size={13} />{label}</span>
}

export function Modal({ title, description, children, open, onOpenChange }: { title: string; description: string; children: ReactNode; open: boolean; onOpenChange: (value: boolean) => void }) {
  return <Dialog.Root open={open} onOpenChange={onOpenChange}><Dialog.Portal>
    <Dialog.Overlay className="dialog-overlay" />
    <Dialog.Content className="dialog-content">
      <Dialog.Close className="icon-button dialog-close" aria-label="Close dialog"><X size={20} /></Dialog.Close>
      <Dialog.Title className="dialog-title">{title}</Dialog.Title>
      <Dialog.Description className="dialog-description">{description}</Dialog.Description>
      {children}
    </Dialog.Content>
  </Dialog.Portal></Dialog.Root>
}

export function Empty({ title = 'Nothing to show', children }: { title?: string; children?: ReactNode }) {
  return <div className="empty"><span className="empty-icon"><Activity size={21}/></span><strong>{title}</strong>{children && <p>{children}</p>}</div>
}

export function Loading() {
  return <div className="loading" role="status"><LoaderCircle size={20}/> Loading records…</div>
}

export function ErrorState({ error, retry }: { error: unknown; retry?: () => void }) {
  return <div className="notice error" role="alert"><AlertCircle size={17}/><span>{error instanceof Error ? error.message : 'The request could not be completed.'}</span>{retry && <button className="button secondary small" onClick={retry}>Try again</button>}</div>
}

export function Pagination({ page, pages, total, onChange }: { page: number; pages: number; total: number; onChange: (page: number) => void }) {
  return <div className="pagination"><span>{number.format(total)} {total === 1 ? 'record' : 'records'}</span><div><button className="icon-button" aria-label="Previous page" onClick={() => onChange(page - 1)} disabled={page <= 1}><ChevronLeft size={17}/></button><span>Page {page} of {Math.max(1, pages)}</span><button className="icon-button" aria-label="Next page" onClick={() => onChange(page + 1)} disabled={page >= pages}><ChevronRight size={17}/></button></div></div>
}
