import { ReactNode, useCallback, useEffect, useLayoutEffect, useRef, useState } from 'react'
import { api, can, Me } from './api'
import { command, menuInPage } from './desktop'
import { ListView } from './ListView'
import { Action, Node, trail, visible, workspaces } from './nodes'
import { ChangePassword, Wordmark } from './SignIn'
import { ContextMenu, Icon, MenuItem } from './ui'

const stored = (k: string, d: number) => Number(localStorage.getItem(k)) || d
function useSplit(key: string, initial: number, axis: 'x' | 'y', min: number, max: number, dir = 1) {
  const [size, setSize] = useState(() => stored(key, initial))
  const clamp = (v: number) => Math.min(max, Math.max(min, v))
  const save = (v: number) => { setSize(v); localStorage.setItem(key, String(v)) }
  const props = {
    role: 'separator', tabIndex: 0, 'aria-orientation': (axis === 'x' ? 'vertical' : 'horizontal') as 'vertical' | 'horizontal', 'aria-valuenow': size, 'aria-valuemin': min, 'aria-valuemax': max,
    onPointerDown: (e: React.PointerEvent) => {
      const el = e.currentTarget as HTMLElement, at = axis === 'x' ? e.clientX : e.clientY; el.setPointerCapture(e.pointerId)
      const move = (m: PointerEvent) => save(clamp(size + ((axis === 'x' ? m.clientX : m.clientY) - at) * dir))
      el.addEventListener('pointermove', move); el.addEventListener('pointerup', () => el.removeEventListener('pointermove', move), { once: true })
    },
    onKeyDown: (e: React.KeyboardEvent) => { const d = { ArrowRight: 16, ArrowDown: 16, ArrowLeft: -16, ArrowUp: -16 }[e.key]; if (d) { e.preventDefault(); save(clamp(size + d * dir)) } },
  }
  return [size, props] as const
}

function Tree({ nodes, me, current, open, toggle, go, depth = 0 }: { nodes: Node[]; me: Me; current: string; open: Set<string>; toggle: (id: string) => void; go: (id: string) => void; depth?: number }) {
  return <ul role={depth ? 'group' : 'tree'}>{nodes.filter(n => visible(n, me)).map(n => {
    const kids = n.children, isOpen = open.has(n.id)
    return <li key={n.id} role="treeitem" aria-expanded={kids ? isOpen : undefined} aria-selected={n.id === current}>
      <button type="button" className={'node' + (n.id === current ? ' on' : '')} title={n.label} style={{ paddingLeft: 4 + depth * 16 }} onClick={() => { go(n.id); if (kids && (!isOpen || n.id === current)) toggle(n.id) }}
        onKeyDown={e => {
          if (kids && ((e.key === 'ArrowRight' && !isOpen) || (e.key === 'ArrowLeft' && isOpen))) toggle(n.id)
          if (e.key === 'ArrowDown' || e.key === 'ArrowUp') { e.preventDefault(); const all = [...document.querySelectorAll<HTMLElement>('.nav .node')]; all[all.indexOf(e.currentTarget) + (e.key === 'ArrowDown' ? 1 : -1)]?.focus() }
        }}>
        <span className="twist" aria-hidden="true">{kids && <Icon name={isOpen ? 'down' : 'right'} size={12} />}</span><Icon name={n.icon} /><span>{n.label}</span></button>
      {kids && isOpen && <Tree nodes={kids} me={me} current={current} open={open} toggle={toggle} go={go} depth={depth + 1} />}
    </li>
  })}</ul>
}

function Details({ node, row, onClose }: { node: Node; row: any; onClose: () => void }) {
  const tabs = node.details!(row), names = Object.keys(tabs), [tab, setTab] = useState(names[0]), on = names.includes(tab) ? tab : names[0], shown = tabs[on]
  return <>
    <header><h2 title={node.title!(row)}>{node.title!(row)}</h2>
      <div className="tabs" role="tablist">{names.map(n => <button key={n} type="button" role="tab" aria-selected={n === on} onClick={() => setTab(n)}>{n}</button>)}</div><HideDetails onClose={onClose} /></header>
    <div className="panel" role="tabpanel">{Array.isArray(shown) ? <dl className="props">{shown.map(([k, v], i) => <div key={i}><dt>{k}</dt><dd>{v}</dd></div>)}</dl> : shown}</div>
  </>
}
const HideDetails = ({ onClose }: { onClose: () => void }) => <button type="button" className="tool" title="Hide details" aria-label="Hide details" onClick={onClose}><Icon name="close" /></button>

interface Command { label: string; icon: string; group: string; reason: string | false; run: () => void }
/** The actions of a page in one row. Those that do not fit move into a menu at the end. */
function Ribbon({ commands, refresh, onMenu }: { commands: Command[]; refresh: () => void; onMenu: (x: number, y: number, items: MenuItem[]) => void }) {
  const row = useRef<HTMLDivElement>(null), probe = useRef<HTMLDivElement>(null), [count, setCount] = useState(commands.length), names = commands.map(c => c.label).join('|')
  useLayoutEffect(() => {
    const measure = () => {
      const widths = [...probe.current!.children].map(e => (e as HTMLElement).getBoundingClientRect().width), space = row.current!.clientWidth, all = widths.reduce((a, b) => a + b, 0)
      let n = widths.length, used = all; if (all > space) while (n > 0 && used > space - 84) used -= widths[--n]
      setCount(n)
    }
    measure(); const o = new ResizeObserver(measure); o.observe(row.current!); return () => o.disconnect()
  }, [names])
  const starts = (i: number) => i > 0 && commands[i].group !== commands[i - 1].group, rest = commands.slice(count)
  return <div className="ribbon" role="toolbar" aria-label="Actions">
    <div className="commands" ref={row}>
      {commands.slice(0, count).map((c, i) => <button key={c.label} type="button" className={starts(i) ? 'starts' : ''} disabled={!!c.reason} title={c.reason || c.label} onClick={c.run}><Icon name={c.icon} />{c.label}</button>)}
      {rest.length > 0 && <button type="button" className="starts" aria-haspopup="menu" onClick={e => { const b = e.currentTarget.getBoundingClientRect(); onMenu(b.left, b.bottom + 4, rest.map((c, i) => ({ label: c.label, icon: c.icon, disabled: c.reason, line: i > 0 && c.group !== rest[i - 1].group, run: c.run }))) }}><Icon name="more" />More</button>}
      <div className="probe" ref={probe} aria-hidden="true">{commands.map((c, i) => <span key={c.label} className={starts(i) ? 'starts' : ''}><Icon name={c.icon} />{c.label}</span>)}</div>
    </div>
    <button type="button" className="tool" title="Refresh (F5)" aria-label="Refresh" onClick={refresh}><Icon name="refresh" /></button>
  </div>
}

const useWidth = () => { const ref = useRef<HTMLElement>(null), [w, set] = useState(0); useLayoutEffect(() => { const o = new ResizeObserver(([e]) => set(e.contentRect.width)); o.observe(ref.current!); return () => o.disconnect() }, []); return [ref, w] as const }
const themes = [['', 'Same as Windows'], ['light', 'Light'], ['dark', 'Dark']] as const
export const applyTheme = (t = localStorage.getItem('theme') ?? '') => { if (t) document.documentElement.dataset.theme = t; else delete document.documentElement.dataset.theme }

const initials = (n: string) => { const w = n.split('\\').pop()!.split(/[\s._-]+/).filter(Boolean); return ((w[0]?.[0] ?? '?') + (w.length > 1 ? w[w.length - 1][0] : '')).toUpperCase() }
const wait = (label: string) => <p className="empty" role="status">{label}</p>

export function Shell({ me, site, signOut, reloadSite }: { me: Me; site: any; signOut: () => void; reloadSite: () => void }) {
  const [at, setAt] = useState(() => { const h = location.hash.slice(2); return trail(h).length ? h : can(me, 'site.read') ? 'sites' : 'assets' })
  const path = trail(at), node = path[path.length - 1], ws = path[0]
  const [open, setOpen] = useState(() => new Set(['site-config', 'client-install', 'security', 'system-status', 'osd', 'appmgmt']))
  const [rows, setRows] = useState<any[] | null>(null), [error, setError] = useState(''), [sel, setSel] = useState<any>(null)
  const [picked, setPicked] = useState<Set<any>>(new Set())
  const [menu, setMenu] = useState<{ x: number; y: number; items: MenuItem[]; head?: ReactNode } | null>(null), [dialog, setDialog] = useState<ReactNode>(null)
  const [navW, navSplit] = useSplit('nav', 236, 'x', 170, 480), [detH, detSplit] = useSplit('detail', 236, 'y', 120, 900, -1), [detW, sideSplit] = useSplit('detail-side', 400, 'x', 280, 900, -1)
  const [frame, width] = useWidth(), [area, areaWidth] = useWidth(), [drawer, setDrawer] = useState(false), [showDetails, setShow] = useState(() => localStorage.getItem('details') !== 'off')
  const narrow = width > 0 && width < 860, side = areaWidth >= 1180, details = (v: boolean) => { setShow(v); localStorage.setItem('details', v ? 'on' : 'off') }
  const go = (id: string) => { if (!trail(id)[trail(id).length - 1].children) setDrawer(false); if (id !== at) { setRows(null); setSel(null); setPicked(new Set()); setError(''); setAt(id); location.hash = '/' + id } }
  const load = useCallback(async () => {
    if (!node.load || !visible(node, me)) return
    try { const r = await node.load(); setRows(r); setPicked(o => { const n = r.filter(x => o.has(x.id)).map(x => x.id); return n.length === o.size ? o : new Set(n) }); setSel((s: any) => (s && r.find(x => x.id === s.id)) ?? null); setError('') } catch (e: any) { setError(e.message) }
  }, [at])
  useEffect(() => { let live = true; if (live) load(); return () => { live = false } }, [load])
  useEffect(() => { if (!node.poll) return; const t = setInterval(() => { if (!document.hidden) load() }, node.poll * 1000); return () => clearInterval(t) }, [load])
  useEffect(() => { const f = () => { const h = location.hash.slice(2); if (trail(h).length) go(h) }; addEventListener('hashchange', f); return () => removeEventListener('hashchange', f) })
  useEffect(() => {
    const k = (e: KeyboardEvent) => { if (e.key === 'F5' && !e.ctrlKey) { e.preventDefault(); load() } }
    addEventListener('keydown', k)
    // The Windows desktop app forwards its native menu commands this way
    const host = (window as any).chrome?.webview, m = (e: any) => { if (e.data === 'refresh') load(); if (e.data === 'password') password(); if (e.data === 'signout') signOut() }
    host?.addEventListener('message', m)
    return () => { removeEventListener('keydown', k); host?.removeEventListener('message', m) }
  }, [load])
  const close = () => setDialog(null)
  const password = () => setDialog(<ChangePassword onClose={close} onChanged={() => {}} />)
  const after = () => { load(); if (at === 'sites') reloadSite() }
  const several = !!node.actions?.some(a => a.many), many = rows?.filter(r => picked.has(r.id)) ?? []
  const pick = (r: any) => { setSel(r); setPicked(new Set(r ? [r.id] : [])) }
  const reason = (a: Action): string | false => a.onRow && !sel ? 'Select an item first' : a.onRow && many.length > 1 && !a.many ? 'Works on one item at a time' : !can(me, a.needs) ? 'You do not have permission' : (many.length > 1 && a.many ? many.map(r => a.blocked?.(r, me) || false).every(Boolean) && a.blocked!(sel, me) : a.blocked?.(sel, me) || false)
  const run = (a: Action) => { if (!reason(a)) setDialog(a.onRow && a.many && many.length > 1 ? a.many(many.filter(r => !a.blocked?.(r, me)), close, after) : a.dialog(sel, close, after, me)) }
  const actions = node.actions ?? [], groups = [...new Set(actions.map(a => a.group))], commands = groups.flatMap(g => actions.filter(a => a.group === g)).map(a => ({ label: a.label, icon: a.icon, group: a.group, reason: reason(a), run: () => run(a) }))
  const main = actions.find(a => a.primary)
  const rowMenu = (): MenuItem[] => [...actions.filter(a => a.onRow).map(a => ({ label: a.label, icon: a.icon, disabled: reason(a), run: () => run(a) })), { label: 'Refresh', icon: 'refresh', line: true, run: load }]
  const theme = localStorage.getItem('theme') ?? ''
  const account = (): MenuItem[] => [{ label: 'Change password', icon: 'key', line: true, run: password }, { label: 'Sign out', icon: 'out', run: signOut },
    ...themes.map(([v, l], i) => ({ label: l, checked: theme === v, line: !i, run: () => { v ? localStorage.setItem('theme', v) : localStorage.removeItem('theme'); applyTheme() } })),
    ...(menuInPage() ? [{ label: 'Connect to another site…', icon: 'globe', line: true, run: () => command('connect') }, { label: 'Zoom in', icon: 'add', run: () => command('zoom-in') }, { label: 'Zoom out', run: () => command('zoom-out') }, { label: 'Actual size', run: () => command('zoom-reset') }, { label: 'About OpenSite Console', icon: 'home', run: () => command('about') }] : [])]
  const crumbs = <div className="crumbs" role="group" aria-label="Location">{path.map((p, i) => <span key={p.id}>{i > 0 && <Icon name="right" size={12} />}<button type="button" aria-current={i === path.length - 1 ? 'page' : undefined} onClick={() => go(p.id)}>{p.label}</button></span>)}</div>
  const plain = <div className="bar">{crumbs}</div>, allowed = !node.load || visible(node, me), open2 = showDetails && !!node.load && allowed && !error && !!sel
  return (
    <div className={'shell' + (narrow ? ' narrow' : '') + (drawer ? ' drawer' : '')} ref={frame as React.RefObject<HTMLDivElement>} style={{ gridTemplateColumns: narrow ? 'minmax(0, 1fr)' : `${navW}px 8px minmax(0, 1fr)` }}>
      <header className="top">{narrow && <button type="button" aria-label="Navigation" aria-expanded={drawer} onClick={() => setDrawer(!drawer)}><Icon name="menu" size={18} /></button>}<img src="/icon.svg" alt="" width="24" height="24" /><Wordmark />
        <nav className="spaces" aria-label="Workspaces">{workspaces.map(w => <button key={w.id} type="button" aria-label={w.label} title={w.label} aria-current={w.id === ws.id || undefined} onClick={() => go(w.id)}><Icon name={w.icon} size={18} /><span>{w.label}</span></button>)}</nav>
        {site && <span className="site" title={site.siteName}><span className="code">{site.siteCode}</span><span>{site.siteName}</span></span>}
        <button type="button" className="account" aria-haspopup="menu" onClick={e => { const b = e.currentTarget.getBoundingClientRect(); setMenu({ x: b.right - 250, y: b.bottom + 4, items: account(), head: <div className="who"><strong>{me.displayName}</strong><p>{me.roles.join(', ')}{me.limits && `, limited to ${me.limits.join(', ')}`}</p><p>{site?.siteName}, version {site?.version}</p></div> }) }}><span className="avatar" aria-hidden="true">{initials(me.displayName)}</span><span>{me.displayName}</span><Icon name="down" size={12} /></button></header>
      {node.load && allowed && <Ribbon commands={commands} refresh={load} onMenu={(x, y, items) => setMenu({ x, y, items })} />}
      <nav className="nav" aria-label="Console"><h2>{ws.label}</h2><div className="tree"><Tree nodes={ws.children!} me={me} current={at} open={open} toggle={id => setOpen(o => { const n = new Set(o); n.has(id) ? n.delete(id) : n.add(id); return n })} go={go} /></div></nav>
      {narrow ? drawer && <div className="shade" onClick={() => setDrawer(false)} /> : <div className="split v" aria-label="Resize navigation" {...navSplit} />}
      <main ref={area} style={open2 ? side ? { gridTemplateColumns: `minmax(0, 1fr) 8px min(${detW}px, 55%)` } : { gridTemplateRows: `minmax(0, 1fr) 8px min(${detH}px, 60%)` } : undefined}>
        {node.load ? !allowed ? <div className="list">{plain}{wait('You do not have permission to view this.')}</div> : <>
          {error ? <div className="list">{plain}<p className="banner error" role="alert">{error}</p><button type="button" onClick={load}>Try again</button></div> : !rows ? <div className="list">{plain}{wait('Loading…')}</div>
            : <ListView key={at} id={at} heading={crumbs} label={node.label} columns={node.columns!} rows={rows} selected={sel} picked={several ? picked : undefined} onPick={several ? (ids, active) => { setPicked(new Set(ids)); setSel(active) } : undefined} onSelect={pick} onOpen={main && (() => run(main))} onMenu={(x, y) => setMenu({ x, y, items: rowMenu() })} empty="There are no items to show."
              tools={<button type="button" className="tool" aria-pressed={showDetails} aria-label="Details" title={showDetails ? 'Hide the details of the selected item' : 'Show the details of the selected item'} onClick={() => details(!showDetails)}><Icon name={side ? 'side' : 'panel'} /></button>} />}
          {open2 && <><div className={side ? 'split v' : 'split h'} aria-label="Resize details" {...(side ? sideSplit : detSplit)} />
            <section className="detail" aria-label="Details">{many.length > 1 ? <><header><h2>{many.length} items selected</h2><HideDetails onClose={() => details(false)} /></header><div className="panel"><p>{many.slice(0, 50).map(r => node.title!(r)).join(', ')}{many.length > 50 && ' and more'}</p></div></> : <Details node={node} row={sel} onClose={() => details(false)} />}</section></>}
        </> : <div className="overview">{path.length > 1 && crumbs}<h1><Icon name={node.icon} size={26} />{node.label}</h1><ul>{node.children!.filter(n => visible(n, me)).map(n => <li key={n.id}><button type="button" onClick={() => { setOpen(o => new Set(o).add(n.id)); go(n.id) }}><Icon name={n.icon} size={26} /><span><strong>{n.label}</strong>{n.children && <small>{n.children.filter(x => visible(x, me)).map(x => x.label).join(', ')}</small>}</span></button></li>)}</ul></div>}
      </main>
      {menu && <ContextMenu {...menu} onClose={() => setMenu(null)} />}
      {dialog}
    </div>
  )
}
export const fetchSite = () => api('GET', '/ping')
