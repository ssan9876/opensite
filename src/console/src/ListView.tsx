import { ReactNode, useMemo, useRef, useState } from 'react'

export interface Column { key: string; label: string; width?: number; render?: (row: any) => ReactNode; text?: (row: any) => string }
export const cellText = (c: Column, r: any): string => c.text ? c.text(r) : Array.isArray(r[c.key]) ? r[c.key].join(', ') : String(r[c.key] ?? '')

export function ListView({ columns, rows, selected, onSelect, onOpen, onMenu, empty, label }: {
  columns: Column[]; rows: any[]; selected: any; onSelect: (r: any) => void; onOpen?: () => void; onMenu: (x: number, y: number) => void; empty: string; label: string
}) {
  const [sort, setSort] = useState<{ key: string; down: boolean } | null>(null), [find, setFind] = useState('')
  const body = useRef<HTMLTableSectionElement>(null)
  const shown = useMemo(() => {
    const q = find.trim().toLowerCase()
    let r = q ? rows.filter(x => columns.some(c => cellText(c, x).toLowerCase().includes(q))) : rows
    if (sort) {
      const v = (x: any) => typeof x[sort.key] === 'number' ? x[sort.key] : Array.isArray(x[sort.key]) ? x[sort.key].join() : String(x[sort.key] ?? '')
      r = [...r].sort((a, b) => { const p = v(a), q = v(b); return (typeof p === 'number' && typeof q === 'number' ? p - q : String(p).localeCompare(String(q), undefined, { numeric: true })) * (sort.down ? -1 : 1) })
    }
    return r
  }, [rows, columns, find, sort])
  const key = (e: React.KeyboardEvent) => {
    const i = shown.findIndex(r => r.id === selected?.id)
    const to = { ArrowDown: i + 1, ArrowUp: i - 1, Home: 0, End: shown.length - 1 }[e.key]
    if (to !== undefined && shown[to]) { e.preventDefault(); onSelect(shown[to]); (body.current?.children[to] as HTMLElement)?.focus() }
    if (e.key === 'Enter' && selected) onOpen?.()
    if ((e.key === 'F10' && e.shiftKey) || e.key === 'ContextMenu') { e.preventDefault(); const b = (e.target as HTMLElement).getBoundingClientRect(); onMenu(b.left + 40, b.bottom) }
  }
  return (
    <div className="list">
      <div className="search"><input type="search" placeholder="Search" aria-label={`Search ${label}`} value={find} onChange={e => setFind(e.target.value)} /><span role="status">{shown.length === rows.length ? `${rows.length} ${rows.length === 1 ? 'item' : 'items'}` : `${shown.length} of ${rows.length} items`}</span></div>
      <div className="scroll">
        <table aria-label={label}>
          <colgroup>{columns.map(c => <col key={c.key} style={{ width: c.width }} />)}</colgroup>
          <thead><tr>{columns.map(c => <th key={c.key} aria-sort={sort?.key === c.key ? (sort.down ? 'descending' : 'ascending') : undefined}><button type="button" onClick={() => setSort({ key: c.key, down: sort?.key === c.key && !sort.down })}>{c.label}{sort?.key === c.key && <span aria-hidden="true">{sort.down ? ' ▾' : ' ▴'}</span>}</button></th>)}</tr></thead>
          <tbody ref={body} onKeyDown={key}>
            {shown.map((r, n) => (
              <tr key={r.id} tabIndex={r.id === selected?.id || (!selected && n === 0) ? 0 : -1} aria-selected={r.id === selected?.id} onClick={() => onSelect(r)} onFocus={() => r.id !== selected?.id && onSelect(r)} onDoubleClick={onOpen}
                onContextMenu={e => { e.preventDefault(); onSelect(r); onMenu(e.clientX, e.clientY) }}>
                {columns.map(c => <td key={c.key} title={cellText(c, r)}>{c.render ? c.render(r) : cellText(c, r)}</td>)}
              </tr>
            ))}
          </tbody>
        </table>
        {!shown.length && <p className="empty">{rows.length ? 'Nothing matches your search.' : empty}</p>}
      </div>
    </div>
  )
}
