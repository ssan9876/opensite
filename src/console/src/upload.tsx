import { DragEvent, useEffect, useRef, useState } from 'react'
import { api } from './api'
import { size } from './content'

/** What a page can take. Images are one file; drivers are a folder or a .zip file. */
export type Accepts = 'os' | 'boot' | 'drivers'
interface Item { path: string; file: File }
interface Job { items: Item[]; base: string; at: string; offset: number; done: Set<string>; unpack: boolean }

const partSize = 16 * 1048576, junk = /(^|\/)(\.DS_Store|Thumbs\.db|desktop\.ini|__MACOSX\/.*)$/i
const stem = (name: string) => name.replace(/\.[^.]+$/, '')
/** Trying again would not help. */
class Refused extends Error {}

function put(path: string, item: Item, from: number, to: number, onBytes: (n: number) => void, signal: AbortSignal) {
  return new Promise<number>((ok, bad) => {
    const x = new XMLHttpRequest(), { size, lastModified } = item.file
    x.open('PUT', '/api/uploads?' + new URLSearchParams({ path, offset: String(from), size: String(size), modified: String(Math.max(0, lastModified)) })); x.setRequestHeader('X-OpenSite', '1'); x.setRequestHeader('Content-Type', 'application/octet-stream')
    x.upload.onprogress = e => onBytes(e.loaded)
    x.onload = () => {
      let d: any = null; try { d = JSON.parse(x.responseText) } catch { /* not JSON */ }
      if (x.status < 300 && typeof d?.offset === 'number') return ok(d.offset)
      const text = d?.error ?? (x.status === 413 ? 'A proxy between this computer and the site server does not allow parts of 16 MB.' : `The server answered with error ${x.status}.`)
      bad(x.status === 409 || x.status === 429 || x.status >= 500 ? new Error(text) : new Refused(text))
    }
    x.onerror = () => bad(new Error('The connection to the site server was lost.')); x.onabort = () => bad(new Refused('The upload was stopped.'))
    if (signal.aborted) return bad(new Refused('The upload was stopped.'))
    const stop = () => x.abort(); signal.addEventListener('abort', stop); x.onloadend = () => signal.removeEventListener('abort', stop)
    x.send(item.file.slice(from, to))
  })
}

const pause = (ms: number, signal: AbortSignal) => new Promise<void>(ok => { const t = setTimeout(ok, ms); signal.addEventListener('abort', () => { clearTimeout(t); ok() }, { once: true }) })

/** Sends one file in parts. After an interruption it asks the server how much has arrived and goes on from there. */
async function sendFile(path: string, item: Item, start: number, onBytes: (n: number) => void, onWait: (why: string) => void, signal: AbortSignal) {
  const total = item.file.size
  let at = start, fails = 0, ask = false
  if (at === total && total > 0) return
  for (;;) try {
    const now = await put(path, item, at, ask ? at : Math.min(total, at + partSize), n => onBytes(at + n), signal)
    if (now > at) fails = 0
    else if (!ask && now < total) throw new Error('The site server did not accept a part of the file.')
    at = now; ask = false; onBytes(at); onWait('')
    if (at >= total) return
  } catch (e: any) {
    if (e instanceof Refused || signal.aborted || ++fails > 9) throw e
    onWait(e.message); onBytes(at); ask = true
    await pause(Math.min(15, 2 ** (fails - 1)) * 1000, signal)
  }
}

/** Finds out about a wrong file before gigabytes have been sent. */
async function problemWith(items: Item[], accepts?: Accepts) {
  const one = items.length === 1 ? items[0].file : null, name = one?.name.toLowerCase() ?? ''
  if (accepts === 'drivers') {
    if (items.some(i => /\.inf$/i.test(i.path)) || name.endsWith('.zip')) return ''
    if (/\.(exe|cab|msi)$/.test(name)) return `${one!.name} has to be unpacked first. Run it and choose "extract", or open it, then send the folder that has the .inf files.`
    return 'There are no drivers (.inf files) in this selection. Choose the unpacked folder, or one .zip file.'
  }
  if (!accepts) return ''
  if (!one) return 'Choose one image file.'
  if (accepts === 'boot' && name.endsWith('.esd')) return 'A boot image must be a .wim file, or a Windows ISO file.'
  if (!/\.(wim|esd|iso)$/.test(name)) return 'Choose a .wim, .esd or .iso file.'
  const text = async (from: number, to: number) => new TextDecoder('latin1').decode(await one.slice(from, to).arrayBuffer())
  try {
    if (name.endsWith('.iso') ? !['CD001', 'BEA01'].includes(await text(32769, 32774)) : (await text(0, 5)) !== 'MSWIM') return `${one.name} is not a Windows image. It may be damaged or not completely downloaded.`
  } catch { return `${one.name} cannot be read on this computer.` }
  return ''
}

/** All files in what was dropped. Folders are only reachable this way, and only if asked for before the event is over. */
async function dropped(e: DragEvent): Promise<{ items: Item[]; name: string }> {
  const roots = [...e.dataTransfer.items].map(i => i.webkitGetAsEntry()).filter(x => x !== null), items: Item[] = []
  const walk = async (x: FileSystemEntry, path: string): Promise<void> => {
    if (x.isFile) { items.push({ path, file: await new Promise((ok, bad) => (x as FileSystemFileEntry).file(ok, bad)) }); return }
    const reader = (x as FileSystemDirectoryEntry).createReader()
    for (;;) { const some = await new Promise<FileSystemEntry[]>((ok, bad) => reader.readEntries(ok, bad)); if (!some.length) return; for (const y of some) await walk(y, path ? `${path}/${y.name}` : y.name) }
  }
  const only = roots.length === 1 && roots[0].isDirectory
  for (const r of roots) await walk(r, only ? '' : r.name)
  return { items, name: roots.length === 1 ? only ? roots[0].name : stem(roots[0].name) : '' }
}

const words = { os: 'a Windows ISO, install.wim or install.esd', boot: 'winpe.wim, boot.wim or a Windows ISO', drivers: 'a .zip file or a folder with unpacked drivers', any: 'files or a folder' }
const left = (s: number) => s < 60 ? 'less than a minute left' : s < 5400 ? `about ${Math.round(s / 60)} min left` : `about ${Math.round(s / 360) / 10} hours left`

/** Sends files from this computer to the site server, or picks a folder that is there already. */
export function SourcePicker({ value, suggested, accepts, onChange, onBusy, onOpen }: { value: string; suggested: string; accepts?: Accepts; onChange: (path: string) => void; onBusy: (busy: boolean) => void; onOpen?: (at: any) => void }) {
  const [at, setAt] = useState<any>(null), [error, setError] = useState(''), [over, setOver] = useState(false), [sent, setSent] = useState(''), [remove, setRemove] = useState('')
  const [progress, setProgress] = useState<{ done: number; total: number; speed: number; wait: string; unpacking?: boolean } | null>(null), [stopped, setStopped] = useState<Job | null>(null)
  const stop = useRef<AbortController | null>(null), folder = useRef<HTMLInputElement>(null), files = useRef<HTMLInputElement>(null), image = accepts === 'os' || accepts === 'boot'
  const open = (path: string) => api('GET', '/sources?path=' + encodeURIComponent(path)).then(r => { setAt(r); setError(''); setSent(''); setRemove(''); onChange(r.path); onOpen?.(r) }, e => setError(e.message))
  useEffect(() => { if (value) open(value); folder.current?.setAttribute('webkitdirectory', ''); return () => stop.current?.abort() }, [])
  // The browser asks before it closes the page
  const running = !!progress
  useEffect(() => { if (!running) return; const ask = (e: BeforeUnloadEvent) => e.preventDefault(); addEventListener('beforeunload', ask); return () => removeEventListener('beforeunload', ask) }, [running])

  const run = async (job: Job) => {
    const total = job.items.reduce((s, i) => s + i.file.size, 0), now = new Map(job.items.map(i => [i.path, job.done.has(i.path) ? i.file.size : 0])), abort = new AbortController(), queue = job.items.filter(i => !job.done.has(i.path)), waits = new Map<string, string>()
    if (job.items.length === 1) now.set(job.items[0].path, job.offset)
    const sum = () => [...now.values()].reduce((s, n) => s + n, 0), first = sum(), began = Date.now(); let shown = 0
    const show = (force = false) => { const t = Date.now(); if (!force && t - shown < 200) return; shown = t; const done = sum(); setProgress({ done, total, speed: t - began > 2000 ? (done - first) / (t - began) * 1000 : 0, wait: [...waits.values()][0] ?? '' }) }
    stop.current = abort; setError(''); setSent(''); setStopped(null); show(true); onBusy(true)
    const worker = async () => {
      for (let i = queue.shift(); i && !abort.signal.aborted; i = queue.shift()) {
        const item = i
        await sendFile(`${job.base}/${item.path}`, item, job.items.length === 1 ? job.offset : 0, n => { now.set(item.path, n); if (job.items.length === 1) job.offset = n; show() }, why => { why ? waits.set(item.path, why) : waits.delete(item.path); show(!!why) }, abort.signal)
        now.set(item.path, item.file.size); job.done.add(item.path)
      }
    }
    try {
      // Drivers are thousands of small files, so a few are sent at the same time
      const all = await Promise.allSettled(Array.from({ length: Math.min(4, queue.length) }, () => worker().catch(e => { if (!abort.signal.aborted) abort.abort(e); throw e })))
      const bad = all.find(r => r.status === 'rejected'); if (bad) throw abort.signal.reason instanceof Error && abort.signal.reason.name !== 'AbortError' ? abort.signal.reason : bad.reason
      if (job.unpack) { setProgress({ done: total, total, speed: 0, wait: '', unpacking: true }); await api('POST', '/uploads/unpack', { path: `${job.base}/${job.items[0].path}` }) }
      await open(job.at)
      setSent(`${job.items.length === 1 ? job.items[0].path : `${job.items.length} files`} (${size(total)}) ${job.unpack ? 'was sent and unpacked' : job.items.length === 1 ? 'was sent' : 'were sent'}.`)
    } catch (e: any) { setError(e.message); setStopped(job) } finally { setProgress(null); onBusy(false) }
  }
  const begin = async (items: Item[], name: string) => {
    items = items.filter(i => !junk.test(i.path)); setStopped(null); setSent(''); setError('')
    if (!items.length) return setError('There are no files in this selection.')
    onBusy(true)
    try {
      const wrong = await problemWith(items, accepts); if (wrong) throw new Error(wrong)
      const one = items.length === 1 ? items[0] : null
      const r = await api('POST', '/uploads', { name: (!image && suggested) || name || suggested || 'Upload', file: one?.path, size: items.reduce((s, i) => s + i.file.size, 0), modified: one ? Math.max(0, one.file.lastModified) : 0 })
      await run({ items, base: r.folder, at: r.path, offset: r.offset, done: new Set(), unpack: accepts === 'drivers' && !!one && /\.zip$/i.test(one.path) })
    } catch (e: any) { setError(e.message) } finally { onBusy(false) }
  }
  const chosen = (input: HTMLInputElement, whole: boolean) => {
    const list = [...input.files ?? []]; input.value = ''; if (!list.length) return
    begin(list.map(file => ({ file, path: whole ? file.webkitRelativePath.split('/').slice(1).join('/') || file.name : file.name })), whole ? list[0].webkitRelativePath.split('/')[0] : stem(list[0].name))
  }
  const drop = async (e: DragEvent) => { e.preventDefault(); setOver(false); if (progress) return; try { const d = await dropped(e); await begin(d.items, d.name) } catch { setError('The dropped files cannot be read. Use the buttons instead.') } }
  const erase = async (path: string) => { try { await api('DELETE', '/uploads?path=' + encodeURIComponent(path)); await open(at.path) } catch (e: any) { setError(e.message); setRemove('') } }
  const bin = (name: string) => { const path = at.path + (at.path.includes('\\') ? '\\' : '/') + name; return at.own && (remove === path ? <><button type="button" className="small danger" onClick={() => erase(path)}>Delete for good</button><button type="button" className="small" onClick={() => setRemove('')}>Keep</button></> : <button type="button" className="small" aria-label={`Delete ${name}`} onClick={() => setRemove(path)}>Delete</button>) }

  return <>
    <div className={over ? 'drop over' : 'drop'} role="group" aria-label="Send from this computer" onDragOver={e => { e.preventDefault(); setOver(!progress) }} onDragLeave={e => { if (!e.currentTarget.contains(e.relatedTarget as Node)) setOver(false) }} onDrop={drop}>
      {progress ? <><p><strong>{progress.unpacking ? 'Unpacking on the site server…' : progress.wait ? 'Trying again…' : 'Sending to the site server…'}</strong></p>
        <progress max={progress.total || 1} value={progress.unpacking ? undefined : progress.done} aria-label="Upload" />
        <p role="status">{progress.wait || `${size(progress.done)} of ${size(progress.total)}${progress.speed > 0 ? `, ${size(progress.speed)}/s, ${left((progress.total - progress.done) / progress.speed)}` : ''}`}</p>
        {!progress.unpacking && <button type="button" className="small" onClick={() => stop.current?.abort()}>Stop upload</button>}<small>Keep this window open until everything has been sent.</small></>
        : <><p><strong>Drag {words[accepts ?? 'any']} here</strong></p>
          <p>{<button type="button" onClick={() => files.current?.click()}>{image ? 'Choose file…' : accepts === 'drivers' ? 'Choose .zip file…' : 'Choose files…'}</button>} {!image && <button type="button" onClick={() => folder.current?.click()}>Choose folder…</button>}</p>
          <small>From this computer. An interrupted upload goes on where it stopped{image || accepts === 'drivers' ? ', also if you choose the same file again later' : ''}.</small></>}
    </div>
    <input ref={folder} type="file" multiple hidden aria-label="Upload folder" onChange={e => chosen(e.target, true)} /><input ref={files} type="file" multiple={!image} accept={image ? accepts === 'boot' ? '.wim,.iso' : '.wim,.esd,.iso' : undefined} hidden aria-label="Upload files" onChange={e => chosen(e.target, false)} />
    {sent && <p className="banner ok" role="status">{sent}</p>}
    {error && <p className="banner error" role="alert">{error}{stopped && <> <button type="button" className="small" onClick={() => run(stopped)}>Continue upload</button></>}</p>}
    {!at && !progress && !value && <p><button type="button" className="link" onClick={() => open('')}>Or use files that are already on the site server</button></p>}
    {at && !progress && <><p className="line"><strong>{at.path || 'Folders on the site server'}</strong></p>
      <div className="picker" role="group" aria-label="Source folder">{at.path && <div><button type="button" onClick={() => open(at.parent ?? '')}>↑ Up</button></div>}
        {at.folders.map((f: any) => <div key={f.path}><button type="button" onClick={() => open(f.path)}>▸ {f.name}</button>{at.path && bin(f.name)}</div>)}{at.files.map((f: any) => <div key={f.name}><span>{f.name}</span><small>{size(f.size)}</small>{bin(f.name)}</div>)}{at.path && !at.folders.length && !at.files.length && <p>This folder is empty.</p>}</div></>}
  </>
}
