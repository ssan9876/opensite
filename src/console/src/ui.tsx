import { ReactNode, useEffect, useId, useLayoutEffect, useRef, useState } from 'react'

const paths: Record<string, string> = {
  devices: 'M2 3h12v8H2zM6 14h4M8 11v3', users: 'M8 8a3 3 0 1 0 0-6 3 3 0 0 0 0 6zM2.5 14c.5-3 2.500-4 5.500-4s5 1 5.500 4', library: 'M2 3h4v11H2zM6 3h4v11H6zM10.500 4l3-1 2 10.500-3 .5z',
  monitor: 'M1.500 9h3l2-5 3 9 2-4h3', admin: 'M8 10.500a2.500 2.500 0 1 0 0-5 2.500 2.500 0 0 0 0 5zM8 1v3M8 12v3M1 8h3M12 8h3M3 3l2 2M11 11l2 2M13 3l-2 2M5 11l-2 2',
  collection: 'M5.500 2h8.500v8.500H5.500zM2 5.500V14h8.500', search: 'M7 12a5 5 0 1 0 0-10 5 5 0 0 0 0 10zM10.600 10.600L14 14', deploy: 'M8 10V2M5 5l3-3 3 3M2.500 9.500v4h11v-4', distribute: 'M6.300 1.500h3.400v3.200H6.300zM1.500 11.300h3.400v3.200H1.500zM11.100 11.300h3.400v3.200h-3.400zM8 4.700V8M3.200 11.300V8h9.600v3.300',
  check: 'M3 8.500l3.500 3.500L13 4.500', block: 'M8 14A6 6 0 1 0 8 2a6 6 0 0 0 0 12zM3.800 3.800l8.400 8.400', variable: 'M5.500 2.500C2.500 2.500 4.500 7 2 8c2.500 1 .5 5.500 3.500 5.500M10.500 2.500c3 0 1 4.500 3.500 5.500-2.500 1-.5 5.500-3.500 5.500', clock: 'M8 14A6 6 0 1 0 8 2a6 6 0 0 0 0 12zM8 4.500V8l2.500 1.500',
  download: 'M8 2v8M5 7l3 3 3-3M2.500 13.500h11', columns: 'M2 3h12v10H2zM6 3v10M10 3v10', panel: 'M2 3h12v10H2zM2 8.500h12', side: 'M2 3h12v10H2zM9.500 3v10', more: 'M3 8h.01M8 8h.01M13 8h.01', menu: 'M2 4h12M2 8h12M2 12h12', close: 'M4 4l8 8M12 4l-8 8', down: 'M4 6l4 4 4-4', right: 'M6 4l4 4-4 4',
  copy: 'M5.500 5.500H14V14H5.500zM10.500 5.500V2H2v8.500h3.500', steps: 'M2 2.500h3.500V6H2zM2 10h3.500v3.500H2zM8 4.200h6M8 11.700h6M3.700 6v4', sync: 'M2.500 7A5.500 5.500 0 0 1 13 5.500M13.500 9A5.500 5.500 0 0 1 3 10.500M13.200 2.500v3h-3M2.800 13.500v-3h3', out: 'M6.500 2.500h-4v11h4M6.500 8h7.500M11 5l3 3-3 3', sun: 'M8 11a3 3 0 1 0 0-6 3 3 0 0 0 0 6zM8 1.500V3M8 13v1.500M1.500 8H3M13 8h1.500M3.400 3.400l1 1M11.600 11.600l1 1M12.600 3.400l-1 1M4.400 11.600l-1 1',
  folder: 'M1.500 4V3h5l1.500 2h6.500v8h-13z', server: 'M2 2h12v5H2zM2 9h12v5H2zM4.500 4.500h1M4.500 11.500h1', shield: 'M8 1.500l5.500 2v4c0 3.500-2.500 6-5.500 7-3-1-5.500-3.500-5.500-7v-4z',
  key: 'M5.500 10.500a3 3 0 1 0 0-6 3 3 0 0 0 0 6zM8.500 7.500h6M12 7.500v3', log: 'M3 1.500h10v13H3zM5.500 5h5M5.500 8h5M5.500 11h3', refresh: 'M13.500 8A5.500 5.500 0 1 1 12 4.200M12.500 1.500v3h-3',
  add: 'M8 2.500v11M2.500 8h11', edit: 'M2.500 13.500l1-3.500 7.500-7.500 2.500 2.500-7.500 7.500z', trash: 'M2.500 4h11M6 4V2.500h4V4M4 4l.7 9.500h6.600L12 4', disk: 'M8 14A6 6 0 1 0 8 2a6 6 0 0 0 0 12zM8 9.500a1.500 1.500 0 1 0 0-3 1.500 1.500 0 0 0 0 3z',
  list: 'M5.500 4h8.500M5.500 8h8.500M5.500 12h8.500M2 4h1M2 8h1M2 12h1', box: 'M8 1.500l6 3v7l-6 3-6-3v-7zM2 4.500l6 3 6-3M8 7.500v7', home: 'M2 7.500L8 2l6 5.500V14H2z', globe: 'M8 14.500a6.500 6.500 0 1 0 0-13 6.500 6.500 0 0 0 0 13zM1.500 8h13M8 1.500c-4 4-4 9 0 13 4-4 4-9 0-13z',
}
export const Icon = ({ name, size = 16 }: { name: string; size?: number }) => (
  <svg className="icon" width={size} height={size} viewBox="0 0 16 16" fill="none" stroke="currentColor" strokeWidth={name === 'more' ? 2 : size > 20 ? 1.1 : 1.3} strokeLinecap="round" strokeLinejoin="round" aria-hidden="true"><path d={paths[name] ?? paths.folder} /></svg>
)

export function Field({ label, error, hint, children }: { label: string; error?: string; hint?: string; children: (id: string) => ReactNode }) {
  const id = useId()
  return <div className="field"><label htmlFor={id}>{label}</label><div>{children(id)}{error ? <p className="err" role="alert">{error}</p> : hint && <p className="hint">{hint}</p>}</div></div>
}
export const Text = ({ label, value, onChange, error, hint, type = 'text', ...rest }: { label: string; value: string; onChange: (v: string) => void; error?: string; hint?: string; type?: string; autoFocus?: boolean; autoComplete?: string; maxLength?: number; disabled?: boolean }) => (
  <Field label={label} error={error} hint={hint}>{id => <input id={id} type={type} value={value} onChange={e => onChange(e.target.value)} aria-invalid={!!error} spellCheck={false} {...rest} />}</Field>
)

/** A list to choose one item from. A browser list shows its first item as chosen when nothing is, and then a click on it does nothing; this one shows no choice until there is one. */
export function ListBox({ label, value, onChange, options, size = 7 }: { label: string; value: string; onChange: (v: string) => void; options: [string, string][]; size?: number }) {
  const list = useRef<HTMLSelectElement>(null)
  useLayoutEffect(() => { if (list.current && !options.some(o => o[0] === value)) list.current.selectedIndex = -1 })
  return <Field label={label}>{id => <select id={id} ref={list} size={size} value={value} onChange={e => onChange(e.target.value)}>{options.map(([v, text]) => <option key={v} value={v}>{text}</option>)}</select>}</Field>
}

export const Select = ({ label, value, onChange, options, error, hint }: { label: string; value: string; onChange: (v: string) => void; options: [string, string][]; error?: string; hint?: string }) => (
  <Field label={label} error={error} hint={hint}>{id => <select id={id} value={value} onChange={e => onChange(e.target.value)}>{options.map(([v, l]) => <option key={v} value={v}>{l}</option>)}</select>}</Field>
)

export function Dialog({ title, onClose, children, footer, wide, full, busy }: { full?: boolean; title: string; onClose: () => void; children: ReactNode; footer: ReactNode; wide?: boolean; busy?: boolean }) {
  const ref = useRef<HTMLDialogElement>(null)
  useEffect(() => { const d = ref.current!; if (!d.open) d.showModal(); return () => d.close() }, [])
  return (
    <dialog ref={ref} className={full ? 'full' : wide ? 'wide' : ''} aria-label={title} onCancel={e => { e.preventDefault(); if (!busy) onClose() }}>
      <header><h2>{title}</h2><button type="button" className="x" aria-label="Close" disabled={busy} onClick={onClose}><Icon name="close" /></button></header>
      {children}
      <footer>{footer}</footer>
    </dialog>
  )
}

/** Form dialog: runs onSubmit, shows its error, closes on success. */
export function FormDialog({ title, submit = 'OK', danger, onClose, onSubmit, children }: { title: string; submit?: string; danger?: boolean; onClose: () => void; onSubmit: () => Promise<void>; children: ReactNode }) {
  const [error, setError] = useState(''), [busy, setBusy] = useState(false), id = useId()
  const go = async () => { setBusy(true); setError(''); try { await onSubmit(); onClose() } catch (e: any) { setError(e.message); setBusy(false) } }
  return (
    <Dialog title={title} onClose={onClose} busy={busy} footer={<><button type="submit" form={id} className={danger ? 'danger' : 'primary'} disabled={busy}>{busy ? 'Working…' : submit}</button><button type="button" disabled={busy} onClick={onClose}>Cancel</button></>}>
      <form id={id} className="body" onSubmit={e => { e.preventDefault(); go() }}>{children}{error && <p className="banner error" role="alert">{error}</p>}</form>
    </Dialog>
  )
}

export interface Step { title: string; body: ReactNode; next?: string; /** Return false to stay on the page. */ leave?: () => Promise<boolean> | boolean; final?: boolean }
/** Page list on the left, page on the right, Previous/Next: the layout every wizard in the product uses. */
export function WizardPages({ steps, onCancel, onFinish, busyText = 'Checking…' }: { steps: Step[]; onCancel?: () => void; onFinish: () => void; busyText?: string }) {
  const [i, setI] = useState(0), [busy, setBusy] = useState(false)
  const s = steps[i], h = useRef<HTMLHeadingElement>(null)
  useEffect(() => { h.current?.focus() }, [i])
  const next = async () => {
    if (s.final) return onFinish()
    setBusy(true)
    try { if (!s.leave || (await s.leave())) setI(i + 1) } finally { setBusy(false) }
  }
  return (
    <form className="wizard" onSubmit={e => { e.preventDefault(); next() }}>
      <ol>{steps.map((x, n) => <li key={x.title} aria-current={n === i ? 'step' : undefined} className={n < i ? 'done' : ''}><i aria-hidden="true">{n < i ? <Icon name="check" size={12} /> : n + 1}</i>{x.title}</li>)}</ol>
      <section><h2 ref={h} tabIndex={-1}>{s.title}</h2>{s.body}</section>
      <footer>
        {!s.final && i > 0 && <button type="button" disabled={busy} onClick={() => setI(i - 1)}>&lt; Previous</button>}
        <button type="submit" className="primary" disabled={busy}>{busy ? busyText : s.next ?? 'Next >'}</button>
        {onCancel && !s.final && <button type="button" disabled={busy} onClick={onCancel}>Cancel</button>}
      </footer>
    </form>
  )
}

export interface MenuItem { label: string; icon?: string; run?: () => void; disabled?: string | false; danger?: boolean; /** A line above this item. */ line?: boolean; checked?: boolean }
export function ContextMenu({ x, y, items, head, onClose }: { x: number; y: number; items: MenuItem[]; head?: ReactNode; onClose: () => void }) {
  const ref = useRef<HTMLDivElement>(null)
  const [pos, setPos] = useState({ left: x, top: y })
  useLayoutEffect(() => {
    const m = ref.current!, b = m.getBoundingClientRect()
    setPos({ left: Math.max(4, Math.min(x, innerWidth - b.width - 4)), top: Math.max(4, Math.min(y, innerHeight - b.height - 4)) })
    m.querySelector<HTMLButtonElement>('button:not(:disabled)')?.focus()
    const away = (e: Event) => { if (!m.contains(e.target as Node)) onClose() }
    addEventListener('pointerdown', away); addEventListener('blur', onClose)
    return () => { removeEventListener('pointerdown', away); removeEventListener('blur', onClose) }
  }, [])
  const key = (e: React.KeyboardEvent) => {
    if (e.key === 'Escape' || e.key === 'Tab') { e.preventDefault(); onClose() }
    if (e.key !== 'ArrowDown' && e.key !== 'ArrowUp') return
    e.preventDefault()
    const b = [...ref.current!.querySelectorAll<HTMLButtonElement>('button:not(:disabled)')], n = b.indexOf(document.activeElement as HTMLButtonElement)
    b[(n + (e.key === 'ArrowDown' ? 1 : -1) + b.length) % b.length]?.focus()
  }
  return <div ref={ref} className="menu" role="menu" style={pos} onKeyDown={key}>{head}{items.map(i => <button key={i.label} type="button" role={i.checked === undefined ? 'menuitem' : 'menuitemcheckbox'} aria-checked={i.checked} className={(i.line ? 'above' : '') + (i.danger ? ' danger' : '')} disabled={!!i.disabled} title={i.disabled || undefined} onClick={() => { onClose(); i.run?.() }}>{i.checked || i.icon ? <Icon name={i.checked ? 'check' : i.icon!} /> : <span className="icon" />}{i.label}</button>)}</div>
}
