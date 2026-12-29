import { ReactNode, useCallback, useEffect, useState } from 'react'
import { api, can, Me } from './api'
import { ListView } from './ListView'
import { Action, Node, trail, visible, workspaces } from './nodes'
import { ChangePassword, Wordmark } from './SignIn'
import { ContextMenu, Icon, MenuItem } from './ui'

const stored = (k: string, d: number) => Number(localStorage.getItem(k)) || d
function useSplit(key: string, initial: number, axis: 'x' | 'y', min: number, max: number) {
  const [size, setSize] = useState(() => stored(key, initial))
  const clamp = (v: number) => Math.min(max, Math.max(min, v)), dir = axis === 'x' ? 1 : -1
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
      <button type="button" className={'node' + (n.id === current ? ' on' : '')} style={{ paddingLeft: 8 + depth * 16 }} onClick={() => { go(n.id); if (kids && (!isOpen || n.id === current)) toggle(n.id) }}
        onKeyDown={e => {
          if (kids && ((e.key === 'ArrowRight' && !isOpen) || (e.key === 'ArrowLeft' && isOpen))) toggle(n.id)
          if (e.key === 'ArrowDown' || e.key === 'ArrowUp') { e.preventDefault(); const all = [...document.querySelectorAll<HTMLElement>('.nav .node')]; all[all.indexOf(e.currentTarget) + (e.key === 'ArrowDown' ? 1 : -1)]?.focus() }
        }}>
        <span className="twist" aria-hidden="true">{kids ? (isOpen ? '▾' : '▸') : ''}</span><Icon name={n.icon} />{n.label}</button>
      {kids && isOpen && <Tree nodes={kids} me={me} current={current} open={open} toggle={toggle} go={go} depth={depth + 1} />}
    </li>
  })}</ul>
}

function Details({ node, row }: { node: Node; row: any }) {
  const tabs = node.details!(row), names = Object.keys(tabs), [tab, setTab] = useState(names[0]), on = names.includes(tab) ? tab : names[0], shown = tabs[on]
  return <>
    <h2>{node.title!(row)}</h2>
    <div className="panel" role="tabpanel">{Array.isArray(shown) ? <dl className="props">{shown.map(([k, v], i) => <div key={i}><dt>{k}</dt><dd>{v}</dd></div>)}</dl> : shown}</div>
    <div className="tabs" role="tablist">{names.map(n => <button key={n} type="button" role="tab" aria-selected={n === on} onClick={() => setTab(n)}>{n}</button>)}</div>
  </>
}

const initials = (n: string) => { const w = n.split('\\').pop()!.split(/[\s._-]+/).filter(Boolean); return ((w[0]?.[0] ?? '?') + (w.length > 1 ? w[w.length - 1][0] : '')).toUpperCase() }
const wait = (label: string) => <p className="empty" role="status">{label}</p>

export function Shell({ me, site, signOut, reloadSite }: { me: Me; site: any; signOut: () => void; reloadSite: () => void }) {
  const [at, setAt] = useState(() => { const h = location.hash.slice(2); return trail(h).length ? h : can(me, 'site.read') ? 'sites' : 'assets' })
  const path = trail(at), node = path[path.length - 1], ws = path[0]
  const [open, setOpen] = useState(() => new Set(['site-config', 'client-install', 'security', 'system-status', 'osd', 'appmgmt']))
  const [rows, setRows] = useState<any[] | null>(null), [error, setError] = useState(''), [sel, setSel] = useState<any>(null)
  const [picked, setPicked] = useState<Set<any>>(new Set())
  const [menu, setMenu] = useState<{ x: number; y: number; items: MenuItem[] } | null>(null), [dialog, setDialog] = useState<ReactNode>(null)
  const [navW, navSplit] = useSplit('nav', 270, 'x', 180, 480), [detH, detSplit] = useSplit('detail', 230, 'y', 110, 520)
  const go = (id: string) => { if (id !== at) { setRows(null); setSel(null); setPicked(new Set()); setError(''); setAt(id); location.hash = '/' + id } }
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
  const actions = node.actions ?? [], groups = [...new Set(actions.map(a => a.group))]
  const main = actions.find(a => a.primary)
  const rowMenu = (): MenuItem[] => [...actions.filter(a => a.onRow).map(a => ({ label: a.label, icon: a.icon, disabled: reason(a), run: () => run(a) })), { label: 'Refresh', icon: 'refresh', run: load }]
  return (
    <div className="shell" style={{ gridTemplateColumns: `${navW}px 5px 1fr` }}>
      <header className="top"><img src="/icon.svg" alt="" width="26" height="26" /><Wordmark />{site && <span className="site"><span className="code">{site.siteCode}</span>{site.siteName}</span>}
        <button type="button" className="account" aria-haspopup="menu" onClick={e => { const b = e.currentTarget.getBoundingClientRect(); setMenu({ x: b.right - 190, y: b.bottom, items: [{ label: 'Change password', icon: 'key', run: password }, { label: 'Sign out', icon: 'users', run: signOut }] }) }}><span className="avatar" aria-hidden="true">{initials(me.displayName)}</span>{me.displayName} ▾</button></header>
      <div className="ribbon" role="toolbar" aria-label="Actions">
        {groups.map(g => <div className="group" key={g}><div>{actions.filter(a => a.group === g).map(a => { const r = reason(a); return <button key={a.label} type="button" disabled={!!r} title={r || a.label} onClick={() => run(a)}><Icon name={a.icon} size={26} />{a.label}</button> })}</div><span>{g}</span></div>)}
        <div className="group"><div><button type="button" disabled={!node.load} title="Refresh (F5)" onClick={load}><Icon name="refresh" size={26} />Refresh</button></div><span>View</span></div>
      </div>
      <nav className="nav" aria-label="Console"><h2>{ws.label}</h2><div className="tree"><Tree nodes={ws.children!} me={me} current={at} open={open} toggle={id => setOpen(o => { const n = new Set(o); n.has(id) ? n.delete(id) : n.add(id); return n })} go={go} /></div>
        <div className="spaces">{workspaces.map(w => <button key={w.id} type="button" aria-current={w.id === ws.id || undefined} onClick={() => go(w.id)}><Icon name={w.icon} size={20} />{w.label}</button>)}</div></nav>
      <div className="split v" aria-label="Resize navigation" {...navSplit} />
      <main style={{ gridTemplateRows: node.load ? `auto 1fr 5px ${detH}px` : 'auto 1fr' }}>
        <div className="crumbs" aria-label="Location">{path.map((p, i) => <span key={p.id}>{i > 0 && <i aria-hidden="true">▸</i>}<button type="button" onClick={() => go(p.id)}>{p.label}</button></span>)}</div>
        {node.load ? !visible(node, me) ? wait('You do not have permission to view this.') : <>
          {error ? <div className="list"><p className="banner error" role="alert">{error}</p><button type="button" onClick={load}>Try again</button></div> : !rows ? wait('Loading…')
            : <ListView key={at} label={node.label} columns={node.columns!} rows={rows} selected={sel} picked={several ? picked : undefined} onPick={several ? (ids, active) => { setPicked(new Set(ids)); setSel(active) } : undefined} onSelect={pick} onOpen={main && (() => run(main))} onMenu={(x, y) => setMenu({ x, y, items: rowMenu() })} empty="There are no items to show." />}
          <div className="split h" aria-label="Resize details" {...detSplit} />
          <section className="detail" aria-label="Details">{many.length > 1 ? <><h2>{many.length} items selected</h2><div className="panel"><p>{many.slice(0, 50).map(r => node.title!(r)).join(', ')}{many.length > 50 && ' and more'}</p></div></> : sel ? <Details node={node} row={sel} /> : wait('Select an item to see its details.')}</section>
        </> : <div className="overview"><h1><Icon name={node.icon} size={26} />{node.label}</h1><ul>{node.children!.filter(n => visible(n, me)).map(n => <li key={n.id}><button type="button" onClick={() => { setOpen(o => new Set(o).add(n.id)); go(n.id) }}><Icon name={n.icon} size={26} /><span><strong>{n.label}</strong>{n.children && <small>{n.children.filter(x => visible(x, me)).map(x => x.label).join(', ')}</small>}</span></button></li>)}</ul></div>}
      </main>
      <footer className="status"><span>{error ? 'Not connected' : 'Ready'}</span><span>{me.roles.join(', ')}{me.limits && `, limited to ${me.limits.join(', ')}`}</span><span>Version {site?.version}</span></footer>
      {menu && <ContextMenu {...menu} onClose={() => setMenu(null)} />}
      {dialog}
    </div>
  )
}
export const fetchSite = () => api('GET', '/ping')
