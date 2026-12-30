import { ReactNode, useEffect, useMemo, useRef, useState } from 'react'
import { ContextMenu, Icon } from './ui'

export interface Column { key: string; label: string; width?: number; /** Never narrower than this by itself. */ least?: number; render?: (row: any) => ReactNode; text?: (row: any) => string }
export const cellText = (c: Column, r: any): string => c.text ? c.text(r) : Array.isArray(r[c.key]) ? r[c.key].join(', ') : String(r[c.key] ?? '')

/** Which columns the user hides and how wide they made others, remembered per list. Without a choice, the last ones are left out when there is no room. */
interface Layout { hidden?: string[]; widths: Record<string, number> }
const saved = (id: string): Layout => { try { const v = JSON.parse(localStorage.getItem('columns ' + id) ?? ''); if (v?.widths) return v } catch { /* none yet */ } return { widths: {} } }

/** The columns that fit in the given space, and their widths. */
export function fit(columns: Column[], space: number, layout: Layout): { shown: Column[]; widths: number[]; least: number } {
  const wish = (c: Column) => layout.widths[c.key] ?? c.width ?? 200, least = (c: Column) => layout.widths[c.key] ?? c.least ?? Math.min(wish(c), Math.max(70, wish(c) * 0.7)), sum = (l: Column[], f: (c: Column) => number) => l.reduce((n, c) => n + f(c), 0)
  let shown = columns.filter(c => !layout.hidden?.includes(c.key)); if (!shown.length) shown = columns.slice(0, 1)
  if (!layout.hidden && space) while (shown.length > 2 && sum(shown, least) > space) shown = shown.slice(0, -1)
  const all = sum(shown, wish), low = sum(shown, least), part = all <= space || all === low ? 1 : Math.max(0, (space - low) / (all - low))
  return { shown, widths: shown.map(c => Math.floor(least(c) + (wish(c) - least(c)) * part)), least: low }
}

/** With onPick several rows can be chosen: Ctrl and Shift with the mouse or the arrow keys, Ctrl+A for all that are shown. */
export function ListView({ id, heading, tools, columns, rows, selected, picked, onPick, onSelect, onOpen, onMenu, empty, label }: {
  id: string; heading: ReactNode; tools?: ReactNode; columns: Column[]; rows: any[]; selected: any; picked?: Set<any>; onPick?: (ids: any[], active: any) => void; onSelect: (r: any) => void; onOpen?: () => void; onMenu: (x: number, y: number) => void; empty: string; label: string
}) {
  const [sort, setSort] = useState<{ key: string; down: boolean } | null>(null), [find, setFind] = useState('')
  const [layout, setLayout] = useState(() => saved(id)), [space, setSpace] = useState(0), [menu, setMenu] = useState<{ x: number; y: number } | null>(null)
  const body = useRef<HTMLTableSectionElement>(null), mouse = useRef(false), anchor = useRef<any>(null), box = useRef<HTMLDivElement>(null)
  useEffect(() => { const o = new ResizeObserver(([e]) => setSpace(e.contentRect.width)); o.observe(box.current!); return () => o.disconnect() }, [])
  const change = (l: Layout) => { setLayout(l); localStorage.setItem('columns ' + id, JSON.stringify(l)) }
  const view = useMemo(() => fit(columns, space, layout), [columns, space, layout]), left = columns.length - view.shown.length
  const show = (k: string) => { const off = new Set(columns.filter(c => !view.shown.includes(c)).map(c => c.key)); off.has(k) ? off.delete(k) : off.add(k); if (off.size < columns.length) change({ ...layout, hidden: [...off] }) }
  const resize = (c: Column, from: number) => (e: React.PointerEvent) => {
    e.preventDefault(); const el = e.currentTarget as HTMLElement, x = e.clientX; let last = layout; el.setPointerCapture(e.pointerId)
    const move = (m: PointerEvent) => { last = { ...layout, widths: { ...layout.widths, [c.key]: Math.max(50, Math.round(from + m.clientX - x)) } }; setLayout(last) }
    el.addEventListener('pointermove', move); el.addEventListener('pointerup', () => { el.removeEventListener('pointermove', move); if (last !== layout) change(last) }, { once: true })
  }
  const shown = useMemo(() => {
    const q = find.trim().toLowerCase()
    let r = q ? rows.filter(x => columns.some(c => cellText(c, x).toLowerCase().includes(q))) : rows
    if (sort) {
      const v = (x: any) => typeof x[sort.key] === 'number' ? x[sort.key] : Array.isArray(x[sort.key]) ? x[sort.key].join() : String(x[sort.key] ?? '')
      r = [...r].sort((a, b) => { const p = v(a), q = v(b); return (typeof p === 'number' && typeof q === 'number' ? p - q : String(p).localeCompare(String(q), undefined, { numeric: true })) * (sort.down ? -1 : 1) })
    }
    return r
  }, [rows, columns, find, sort])
  const range = (to: any) => { const a = Math.max(0, shown.findIndex(r => r.id === (anchor.current ?? selected?.id))), b = shown.findIndex(r => r.id === to.id); return shown.slice(Math.min(a, b), Math.max(a, b) + 1).map(r => r.id) }
  const choose = (r: any, e: { ctrlKey: boolean; metaKey: boolean; shiftKey: boolean }) => {
    if (onPick && e.shiftKey) return onPick(range(r), r)
    anchor.current = r.id
    if (!onPick || !(e.ctrlKey || e.metaKey)) return onSelect(r)
    const n = new Set(picked); n.has(r.id) ? n.delete(r.id) : n.add(r.id)
    onPick([...n], n.has(r.id) ? r : rows.find(x => n.has(x.id)) ?? null)
  }
  const key = (e: React.KeyboardEvent) => {
    if (onPick && e.key === 'a' && (e.ctrlKey || e.metaKey)) { e.preventDefault(); return onPick(shown.map(r => r.id), selected ?? shown[0]) }
    const i = shown.findIndex(r => r.id === selected?.id)
    const to = { ArrowDown: i + 1, ArrowUp: i - 1, Home: 0, End: shown.length - 1 }[e.key]
    if (to !== undefined && shown[to]) { e.preventDefault(); mouse.current = true; choose(shown[to], { ctrlKey: false, metaKey: false, shiftKey: e.shiftKey }); (body.current?.children[to] as HTMLElement)?.focus(); mouse.current = false }
    if (e.key === 'Enter' && selected) onOpen?.()
    if ((e.key === 'F10' && e.shiftKey) || e.key === 'ContextMenu') { e.preventDefault(); const b = (e.target as HTMLElement).getBoundingClientRect(); onMenu(b.left + 40, b.bottom) }
  }
  return (
    <div className="list">
      <div className="bar">{heading}
        <span className="count" role="status">{picked && picked.size > 1 && `${picked.size} selected, `}{shown.length === rows.length ? `${rows.length} ${rows.length === 1 ? 'item' : 'items'}` : `${shown.length} of ${rows.length} items`}</span>
        <div className="search"><Icon name="search" /><input type="search" placeholder="Search" aria-label={`Search ${label}`} value={find} onChange={e => setFind(e.target.value)} /></div>
        <button type="button" className="tool" aria-haspopup="menu" title={left ? `Choose columns. ${left} not shown` : 'Choose columns'} aria-label="Choose columns" onClick={e => { const b = e.currentTarget.getBoundingClientRect(); setMenu({ x: b.right - 220, y: b.bottom + 4 }) }}><Icon name="columns" />{left > 0 && <small>+{left}</small>}</button>{tools}</div>
      <div className="scroll" ref={box}>
        <table aria-label={label} style={{ minWidth: Math.min(view.least, layout.hidden || Object.keys(layout.widths).length ? 1e5 : space || 1e5) }}>
          <colgroup>{view.shown.map((c, i) => <col key={c.key} style={{ width: view.widths[i] }} />)}</colgroup>
          <thead><tr onContextMenu={e => { e.preventDefault(); setMenu({ x: e.clientX, y: e.clientY }) }}>{view.shown.map(c => <th key={c.key} aria-sort={sort?.key === c.key ? (sort.down ? 'descending' : 'ascending') : undefined}><button type="button" title={c.label} onClick={() => setSort({ key: c.key, down: sort?.key === c.key && !sort.down })}>{c.label}{sort?.key === c.key && <span aria-hidden="true">{sort.down ? ' ▾' : ' ▴'}</span>}</button><span className="grip" aria-hidden="true" onPointerDown={e => resize(c, (e.currentTarget.parentElement as HTMLElement).offsetWidth)(e)} onDoubleClick={() => { const { [c.key]: _, ...widths } = layout.widths; change({ ...layout, widths }) }} /></th>)}</tr></thead>
          <tbody ref={body} onKeyDown={key}>
            {shown.map((r, n) => (
              <tr key={r.id} tabIndex={r.id === selected?.id || (!selected && n === 0) ? 0 : -1} aria-selected={picked ? picked.has(r.id) : r.id === selected?.id} onMouseDown={e => { mouse.current = true; if (onPick && e.shiftKey) e.preventDefault() }} onClick={e => { mouse.current = false; choose(r, e) }} onFocus={() => { if (!mouse.current && r.id !== selected?.id) { anchor.current = r.id; onSelect(r) } }} onDoubleClick={onOpen}
                onContextMenu={e => { e.preventDefault(); mouse.current = false; if (!picked?.has(r.id)) { anchor.current = r.id; onSelect(r) } onMenu(e.clientX, e.clientY) }}>
                {view.shown.map(c => <td key={c.key} title={cellText(c, r)}>{c.render ? c.render(r) : cellText(c, r)}</td>)}
              </tr>
            ))}
          </tbody>
        </table>
        {!shown.length && <p className="empty">{rows.length ? 'Nothing matches your search.' : empty}</p>}
      </div>
      {menu && <ContextMenu {...menu} onClose={() => setMenu(null)} items={[...columns.map(c => ({ label: c.label, checked: view.shown.includes(c), run: () => show(c.key) })), { label: 'Automatic', icon: 'refresh', line: true, disabled: !layout.hidden && !Object.keys(layout.widths).length && 'The columns already follow the window', run: () => change({ widths: {} }) }]} />}
    </div>
  )
}
