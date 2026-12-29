import { KeyboardEvent, ReactNode, useEffect, useRef, useState } from 'react'
import { api } from './api'
import { useList } from './content'
import { newRule, RuleEditor } from './software'
import { updateKinds } from './updates'
import { Dialog, Field, Icon, Select, Text } from './ui'

export interface OsdStep { id: string; type: string; name: string; disabled?: boolean; continueOnError?: boolean; condition?: Condition | null; settings?: Record<string, string>; children?: OsdStep[] }
interface Condition { kind: string; items?: Condition[]; variable?: string; test?: string; value?: string | null; rule?: any }

/** All step types in menu order, with what they are for. */
export const kinds: Record<string, [name: string, about: string, menu: string]> = {
  group: ['Group', 'Keeps steps together. A condition or switch on a group counts for everything in it.', 'General'],
  'run-command': ['Run Command Line', '', 'General'], 'run-powershell': ['Run PowerShell Script', '', 'General'], 'set-variable': ['Set Variable', '', 'General'],
  restart: ['Restart Computer', 'Restarts and goes on with the next step.', 'General'], 'download-content': ['Download Package Content', 'Puts the files of a package on the computer, for later steps.', 'General'],
  'partition-disk': ['Format and Partition Disk', 'Erases a disk and creates the partitions that Windows needs.', 'Operating system'], 'apply-image': ['Apply Operating System Image', '', 'Operating system'],
  'windows-settings': ['Apply Windows Settings', '', 'Operating system'], 'setup-agent': ['Setup Windows and Agent', 'Starts the new Windows and installs the agent. Steps after this one run in Windows. It has no settings.', 'Operating system'],
  'auto-apply-drivers': ['Auto Apply Drivers', 'Finds the driver package for this computer model. If there is none, it takes the drivers that match the devices in the computer. It has no settings.', 'Drivers'], 'apply-drivers': ['Apply Driver Package', 'Adds every driver in a package. Put a condition on the Options tab if it is only for some models.', 'Drivers'],
  'network-settings': ['Apply Network Settings', 'Gives the network adapter a fixed address, or DHCP again. If the site cannot be reached afterwards, the adapter goes back to DHCP and the step fails.', 'Operating system'], 'enable-bitlocker': ['Enable BitLocker', 'Encrypts the Windows drive with the TPM of the computer. The recovery password is saved at the site first; see BitLocker Recovery Keys.', 'Operating system'],
  'install-updates': ['Install Windows Updates', 'Installs what Windows Update offers, from the internet or the update server that the computer is set to. Some updates only appear after others, so add the step twice to get them all.', 'Software'], 'install-application': ['Install Application', '', 'Software'], 'install-package': ['Install Package', 'Runs a program of a package.', 'Software'], 'join-domain': ['Join Domain', '', 'Software'],
  'prepare-capture': ['Prepare for Capture', 'Runs Sysprep, which removes what belongs to this one computer, and restarts into Windows PE. The computer has to be in a workgroup. It has no settings.', 'Capture'], 'capture-image': ['Capture Operating System Image', 'Makes an image of the installed Windows and adds it to Operating System Images.', 'Capture'],
}
const newId = () => 's' + crypto.getRandomValues(new Uint32Array(2)).reduce((t, n) => t + n.toString(36), '')

// ---- Changing the tree. Every function returns a new one. ----

export const flat = (s: OsdStep[]): OsdStep[] => s.flatMap(x => [x, ...flat(x.children ?? [])])
const without = (s: OsdStep[], id: string): OsdStep[] => s.filter(x => x.id !== id).map(x => x.children ? { ...x, children: without(x.children, id) } : x)
const change = (s: OsdStep[], id: string, to: (x: OsdStep) => OsdStep): OsdStep[] => s.map(x => x.id === id ? to(x) : x.children ? { ...x, children: change(x.children, id, to) } : x)
type Place = 'before' | 'after' | 'first' | 'last'
const put = (s: OsdStep[], at: string, place: Place, n: OsdStep): OsdStep[] => s.flatMap(x => x.id !== at ? [x.children ? { ...x, children: put(x.children, at, place, n) } : x]
  : place === 'before' ? [n, x] : place === 'after' ? [x, n] : [{ ...x, children: place === 'first' ? [n, ...x.children ?? []] : [...x.children ?? [], n] }])
const parentOf = (s: OsdStep[], id: string, parent?: OsdStep): { list: OsdStep[]; parent?: OsdStep } | undefined => {
  if (s.some(x => x.id === id)) return { list: s, parent }
  for (const x of s) { const f = parentOf(x.children ?? [], id, x); if (f) return f }
}
/** One place up or down, into and out of groups. */
const shift = (s: OsdStep[], id: string, by: -1 | 1): OsdStep[] => {
  const { list, parent } = parentOf(s, id)!, i = list.findIndex(x => x.id === id), step = list[i], next = list[i + by], rest = without(s, id)
  if (next) return next.type === 'group' ? put(rest, next.id, by < 0 ? 'last' : 'first', step) : put(rest, next.id, by < 0 ? 'before' : 'after', step)
  return parent ? put(rest, parent.id, by < 0 ? 'before' : 'after', step) : s
}
const fresh = (x: OsdStep): OsdStep => ({ ...x, id: newId(), children: x.children?.map(fresh) })

// ---- Conditions ----

const groups: [string, string][] = [['all', 'All of these are true'], ['any', 'At least one is true'], ['none', 'None of these is true']]
function ConditionEditor({ c, onChange, onRemove, top }: { c: Condition; onChange: (c: Condition) => void; onRemove?: () => void; top?: boolean }) {
  const set = (i: number, n: Condition | null) => onChange({ ...c, items: n ? c.items!.map((x, k) => k === i ? n : x) : c.items!.filter((_, k) => k !== i) }), add = (n: Condition) => onChange({ ...c, items: [...c.items ?? [], n] })
  if (c.kind === 'rule') return <RuleEditor rule={c.rule} name="Test" onChange={rule => onChange({ ...c, rule })} onRemove={onRemove!} />
  if (c.kind === 'variable') return <fieldset className="pick"><legend>Variable</legend><div className="line">
    <input aria-label="Variable" placeholder="Model" value={c.variable ?? ''} spellCheck={false} onChange={e => onChange({ ...c, variable: e.target.value })} />
    <select aria-label="Test" value={c.test} onChange={e => onChange({ ...c, test: e.target.value, value: ['exists', 'missing'].includes(e.target.value) ? null : c.value ?? '' })}><option value="equals">is</option><option value="not-equals">is not</option><option value="version">is at least version</option><option value="exists">exists</option><option value="missing">does not exist</option></select>
    {!['exists', 'missing'].includes(c.test!) && <input aria-label="Value" value={c.value ?? ''} spellCheck={false} onChange={e => onChange({ ...c, value: e.target.value })} />}
    <button type="button" className="small" onClick={onRemove}>Remove</button></div></fieldset>
  return <fieldset className="pick condition"><legend>{top ? 'Run this step only if' : 'Group'}</legend>
    <div className="line"><select aria-label="Combine" value={c.kind} onChange={e => onChange({ ...c, kind: e.target.value })}>{groups.map(([v, l]) => <option key={v} value={v}>{l}</option>)}</select>{onRemove && <button type="button" className="small" onClick={onRemove}>Remove group</button>}</div>
    {c.items?.map((x, i) => <ConditionEditor key={i} c={x} onChange={n => set(i, n)} onRemove={() => set(i, null)} />)}
    <div className="line"><button type="button" className="small" onClick={() => add({ kind: 'variable', variable: '', test: 'equals', value: '' })}>Add variable</button><button type="button" className="small" onClick={() => add({ kind: 'rule', rule: newRule() })}>Add file or registry test</button><button type="button" className="small" onClick={() => add({ kind: 'all', items: [] })}>Add group</button></div>
  </fieldset>
}

// ---- Properties of one step ----

type Lists = { images: any[]; apps: any[]; programs: any[]; drivers: any[]; packages: any[] }
function StepFields({ s, lists, saved, secrets, set, setSecret }: { s: OsdStep; lists: Lists; saved: (k: string) => boolean; secrets: Record<string, string>; set: (k: string, v: string) => void; setSecret: (k: string, v: string | undefined) => void }) {
  const get = (k: string) => s.settings?.[k] ?? '', pick = (rows: any[], label = (r: any) => `${r.name} ${r.version ?? ''}`.trim()) => [['', 'Choose…'], ...rows.map(r => [String(r.id), label(r)])] as [string, string][]
  const text = (k: string, label: string, hint?: string) => <Text key={k} label={label} value={get(k)} onChange={v => set(k, v)} hint={hint} />
  const secret = (k: string, label: string, hint: string, type = 'password') => { const id = `${s.id}/${k}`, v = secrets[id]; return <div key={k}><Text label={label} type={type} value={v ?? ''} autoComplete="new-password" onChange={x => setSecret(id, x || undefined)} hint={saved(id) && v === undefined ? 'One is saved. Leave this empty to keep it.' : hint} />
    {k === 'productKey' && saved(id) && !v && <label className="tick"><input type="checkbox" checked={v === ''} onChange={e => setSecret(id, e.target.checked ? '' : undefined)} /> Remove the saved key</label>}</div> }
  const minutes = text('timeoutMinutes', 'Longest run time (minutes)', 'Empty means 60.')
  switch (s.type) {
    case 'run-command': return <>{text('command', 'Command line', 'May contain variables such as %OSDrive%. For cmd features, start with cmd /c.')}{text('successCodes', 'Success codes', 'Separated by commas. Empty means 0.')}{minutes}</>
    case 'run-powershell': return <><Field label="Script" hint="Variables are available as environment variables, such as $env:Model.">{id => <textarea id={id} className="command" rows={12} value={get('script')} spellCheck={false} onChange={e => set('script', e.target.value)} />}</Field>{minutes}</>
    case 'set-variable': return <>{text('variable', 'Variable', 'Letters, digits and underscores.')}{text('value', 'Value', 'May contain other variables, such as PC-%SerialNumber%.')}</>
    case 'restart': return <Select label="Restart into" value={get('target') || 'windows'} onChange={v => set('target', v === 'windows' ? '' : v)} options={[['windows', 'The installed Windows'], ['winpe', 'Windows PE, from the boot image of this sequence']]} hint="Windows PE lets you work on a Windows that is not running." />
    case 'partition-disk': return text('disk', 'Disk number', 'Leave empty for the first internal disk of at least 30 GB. Everything on it is erased.')
    case 'apply-image': { const image = lists.images.find(i => String(i.id) === get('image')); return <><Select label="Image" value={get('image')} onChange={v => { set('image', v); const e = lists.images.find(i => String(i.id) === v)?.editions; set('index', e?.length === 1 ? String(e[0].index) : '') }} options={pick(lists.images, i => i.name)} />
      <Select label="Edition" value={get('index')} onChange={v => set('index', v)} options={[['', 'Choose…'], ...(image?.editions ?? []).map((e: any) => [String(e.index), `${e.index}: ${e.name}`] as [string, string])]} /></> }
    case 'windows-settings': return <>{text('computerName', 'Computer name', 'May contain %SerialNumber%, %MacAddress%, %Model% or %ComputerName%, the name the site knows. Shortened to 15 characters. Empty keeps the known name.')}{secret('adminPassword', 'Administrator password', 'For the built-in local administrator. At least 8 characters. Stored encrypted.')}{secret('productKey', 'Product key', 'Leave empty for evaluation media, volume activation, or a key in the firmware.', 'text')}
      {text('owner', 'User name')}{text('organization', 'Organization')}{text('timeZone', 'Time zone', "Windows' own name, such as UTC or Pacific Standard Time.")}{text('language', 'Region', 'Such as en-US. Leave empty for the language of the image.')}{text('keyboard', 'Keyboard', 'Such as de-DE. Leave empty for the one of the region.')}</>
    case 'install-application': { const ids = get('apps').split(',').filter(Boolean), save = (l: string[]) => set('apps', l.join(',')), name = (id: string) => { const a = lists.apps.find(a => String(a.id) === id); return a ? `${a.name} ${a.version}`.trim() : 'Unknown application' }
      return <><Select label="Add application" value="" onChange={v => v && save([...ids, v])} options={pick(lists.apps.filter(a => !ids.includes(String(a.id))))} /><p>Installed in this order:</p><ol className="order">{ids.map((id, i) => <li key={id} className="line"><span>{i + 1}. {name(id)}</span>{i > 0 && <button type="button" className="small" aria-label={`Move ${name(id)} up`} onClick={() => save(ids.map((x, n) => n === i - 1 ? id : n === i ? ids[i - 1] : x))}>↑</button>}<button type="button" className="small" aria-label={`Remove ${name(id)}`} onClick={() => save(ids.filter(x => x !== id))}>Remove</button></li>)}</ol>{!ids.length && <p className="hint">None chosen yet.</p>}</> }
    case 'install-package': return <Select label="Program" value={get('program')} onChange={v => set('program', v)} options={pick(lists.programs, p => `${p.package}: ${p.name}`)} />
    case 'join-domain': return <>{text('domain', 'Domain', 'Its DNS name, such as corp.example.com.')}{text('ou', 'Organizational unit', 'Optional, such as OU=Clients,DC=corp,DC=example,DC=com.')}{text('user', 'Account', 'Use an account that may do nothing but join computers. The computer being installed gets to see its password.')}{secret('password', 'Password', 'Stored encrypted.')}</>
    case 'network-settings': return <><Select label="Address" value={get('mode')} onChange={v => set('mode', v)} options={[['', 'Choose…'], ['static', 'Use a fixed address'], ['dhcp', 'Get one from DHCP']]} />{get('mode') === 'static' && <>{text('address', 'IPv4 address', 'May be a variable of the device, such as %FixedAddress%.')}{text('prefix', 'Prefix length', '24 means 255.255.255.0.')}{text('gateway', 'Default gateway', 'Optional.')}{text('dns', 'DNS servers', 'Separated by commas. For a computer in a domain, use its domain controllers.')}{text('suffix', 'DNS suffix', 'Optional, such as corp.example.com.')}</>}</>
    case 'install-updates': { const on = get('kinds') ? get('kinds').split(',') : ['security', 'critical', 'definition', 'update', 'rollup', 'tool']; return <fieldset className="pick"><legend>Kinds</legend>{Object.entries(updateKinds).filter(([k]) => k !== 'other').map(([k, label]) => <label key={k} className="tick"><input type="checkbox" checked={on.includes(k)} disabled={on.length === 1 && on[0] === k} onChange={e => set('kinds', (e.target.checked ? [...on, k] : on.filter(x => x !== k)).join(','))} /> {label}</label>)}</fieldset> }
    case 'enable-bitlocker': return <><Select label="Encryption" value={get('method') || 'xts-aes-256'} onChange={v => set('method', v)} options={[['xts-aes-256', 'XTS-AES 256-bit'], ['xts-aes-128', 'XTS-AES 128-bit']]} /><label className="tick"><input type="checkbox" checked={get('everything') === 'true'} onChange={e => set('everything', e.target.checked ? 'true' : '')} /> Encrypt the whole drive, also the unused part</label><p className="hint">Slower. Needed only if the disk held confidential files before.</p><label className="tick"><input type="checkbox" checked={get('directory') === 'true'} onChange={e => set('directory', e.target.checked ? 'true' : '')} /> Save the recovery password in Active Directory too</label><p className="hint">The computer must have joined the domain in an earlier step.</p></>
    case 'apply-drivers': return <Select label="Driver package" value={get('package')} onChange={v => set('package', v)} options={pick(lists.drivers)} />
    case 'download-content': return <><Select label="Package" value={get('package')} onChange={v => set('package', v)} options={pick(lists.packages)} />{text('folder', 'Folder', 'Such as C:\\Setup or %OSDrive%\\Setup. Empty uses a working folder that is removed at the end.')}{text('variable', 'Save the path in', 'Optional: a variable that later steps can use.')}</>
    case 'capture-image': return <>{text('name', 'Name of the new image', 'May contain variables, such as Windows 11 %ComputerName%.')}<label className="tick"><input type="checkbox" checked={get('force') === 'true'} onChange={e => set('force', e.target.checked ? 'true' : '')} /> Capture even if Sysprep has not run</label><p className="hint">Only for a backup of this one computer. Copies of such an image clash with each other.</p></>
    default: return null
  }
}

// ---- The editor ----

const root = ''
/** The steps on the left in the order in which they run, the settings of the chosen one on the right. */
export function SequenceEditor({ sequence, onClose, onDone }: { sequence?: any; onClose: () => void; onDone: () => void }) {
  const [general, setGeneral] = useState<{ name: string; description: string; boot: string } | null>(sequence ? null : { name: '', description: '', boot: '' }), [steps, setSteps] = useState<OsdStep[]>([]), [saved, setSaved] = useState<string[]>([]), [secrets, setSecrets] = useState<Record<string, string | undefined>>({})
  const [at, setAt] = useState(root), [tab, setTab] = useState<'Properties' | 'Options'>('Properties'), [clip, setClip] = useState<OsdStep | null>(null), [over, setOver] = useState<{ id: string; place: Place } | null>(null), [error, setError] = useState(''), [busy, setBusy] = useState(false), [dirty, setDirty] = useState(false), [leaving, setLeaving] = useState(false)
  const [images] = useList('/images/os'), [boots] = useList('/images/boot'), [apps] = useList('/applications'), [programs] = useList('/programs'), [drivers] = useList('/driver-packages'), [packages] = useList('/packages'), tree = useRef<HTMLUListElement>(null), drag = useRef('')
  useEffect(() => { if (sequence) api('GET', `/task-sequences/${sequence.id}`).then(r => { setGeneral({ name: r.name, description: r.description, boot: String(r.bootImageId) }); setSteps(r.steps); setSaved(r.secrets) }, e => setError(e.message)) }, [])
  const edit = (to: OsdStep[]) => { setSteps(to); setDirty(true); setError('') }
  const all = flat(steps), s = all.find(x => x.id === at), set = (x: Partial<OsdStep>) => edit(change(steps, at, o => ({ ...o, ...x })))
  const insert = (n: OsdStep) => { edit(!s ? [...steps, n] : put(steps, s.id, s.type === 'group' ? 'last' : 'after', n)); setAt(n.id); setTab('Properties') }
  const add = (type: string) => insert({ id: newId(), type, name: kinds[type][0], ...(type === 'group' ? { children: [] } : { settings: {} }) })
  const remove = () => { const { list, parent } = parentOf(steps, at)!, i = list.findIndex(x => x.id === at); setAt((list[i + 1] ?? list[i - 1] ?? parent)?.id ?? root); edit(without(steps, at)) }
  const ends = (by: -1 | 1) => { if (!s) return true; const p = parentOf(steps, at)!; return !p.parent && p.list[by < 0 ? 0 : p.list.length - 1].id === at }
  const allowed = (id: string) => { const d = all.find(x => x.id === drag.current); return !!d && !flat([d]).some(x => x.id === id) } // not into itself
  const drop = () => { if (over && allowed(over.id)) edit(put(without(steps, drag.current), over.id, over.place, all.find(x => x.id === drag.current)!)); setOver(null) }
  const keys = (e: KeyboardEvent) => {
    const list = [root, ...all.map(x => x.id)], go = (id?: string) => { if (id === undefined) return; setAt(id); tree.current?.querySelector<HTMLElement>(`[data-id="${id}"]`)?.focus() }, ctrl = e.ctrlKey || e.metaKey
    if (ctrl && (e.key === 'ArrowUp' || e.key === 'ArrowDown')) { const by = e.key === 'ArrowUp' ? -1 : 1; if (s && !ends(by)) edit(shift(steps, at, by)) }
    else if (e.key === 'ArrowUp') go(list[list.indexOf(at) - 1]); else if (e.key === 'ArrowDown') go(list[list.indexOf(at) + 1]); else if (e.key === 'Home') go(root); else if (e.key === 'End') go(list[list.length - 1])
    else if (e.key === 'Delete' && s) remove(); else if (ctrl && e.key === 'c' && s) setClip(s); else if (ctrl && e.key === 'v' && clip) insert(fresh(clip)); else return
    e.preventDefault()
  }
  const save = async (close: boolean) => {
    setBusy(true); setError('')
    const tidy = (x: OsdStep): OsdStep => ({ ...x, condition: x.condition?.items?.length ? x.condition : undefined, settings: Object.fromEntries(Object.entries(x.settings ?? {}).filter(([, v]) => v !== '')), children: x.children?.map(tidy) })
    try {
      if (!general!.name.trim() || !general!.boot) { setAt(root); throw new Error(general!.name.trim() ? 'Choose a boot image.' : 'Enter a name.') }
      const used = new Set(all.map(x => x.id)), keep = Object.fromEntries(Object.entries(secrets).filter(([k, v]) => v !== undefined && used.has(k.split('/')[0])))
      const r = await api(sequence ? 'PUT' : 'POST', sequence ? `/task-sequences/${sequence.id}` : '/task-sequences', { name: general!.name, description: general!.description, bootImageId: Number(general!.boot), steps: steps.map(tidy), secrets: keep })
      onDone(); if (close) return onClose()
      setSaved((await api('GET', `/task-sequences/${r.id}`)).secrets); setSecrets({}); setDirty(false)
    } catch (e: any) { setError(e.message); const bad = all.find(x => e.message.startsWith(x.name + ':')); if (bad) setAt(bad.id) }
    setBusy(false)
  }
  const item = (x: OsdStep, depth: number, off: boolean): ReactNode => { const dark = off || !!x.disabled, mark = over?.id === x.id ? ' drop-' + over.place : ''; return <li key={x.id} role="none">
    <button type="button" role="treeitem" data-id={x.id} aria-level={depth + 1} aria-selected={at === x.id} aria-expanded={x.type === 'group' ? true : undefined} tabIndex={at === x.id ? 0 : -1} className={`node${dark ? ' off' : ''}${mark}`} style={{ paddingLeft: 10 + depth * 16 }} draggable onClick={() => setAt(x.id)}
      onDragStart={e => { drag.current = x.id; e.dataTransfer.effectAllowed = 'move'; e.dataTransfer.setData('text/plain', x.name) }} onDragEnd={() => setOver(null)} onDrop={e => { e.preventDefault(); drop() }}
      onDragOver={e => { if (!allowed(x.id)) return setOver(null); e.preventDefault(); const b = e.currentTarget.getBoundingClientRect(), y = (e.clientY - b.top) / b.height, place: Place = x.type === 'group' && y > .3 ? 'last' : y < .5 ? 'before' : 'after'; if (over?.id !== x.id || over.place !== place) setOver({ id: x.id, place }) }}>
      <Icon name={x.type === 'group' ? 'folder' : 'list'} /><span>{x.name || 'No name'}</span>{x.condition?.items?.length ? <small title="Has a condition">if</small> : null}{x.disabled && <small>off</small>}</button>
    {x.children && <ul role="group">{x.children.map(c => item(c, depth + 1, dark))}</ul>}</li> }
  const menus = [...new Set(Object.values(kinds).map(k => k[2]))]
  return <Dialog title={sequence ? `${sequence.name}: Task Sequence Editor` : 'New Task Sequence: Task Sequence Editor'} full busy={busy} onClose={() => dirty && !leaving ? setLeaving(true) : onClose()} footer={leaving ? <><span className="ask" role="alert">Close without saving your changes?</span><button type="button" className="danger" onClick={onClose}>Discard changes</button><button type="button" onClick={() => setLeaving(false)}>Go on editing</button></>
    : <><button type="button" className="primary" disabled={busy || !general} onClick={() => save(true)}>{busy ? 'Saving…' : 'OK'}</button><button type="button" onClick={() => dirty ? setLeaving(true) : onClose()} disabled={busy}>Cancel</button>{sequence && <button type="button" disabled={busy || !dirty} onClick={() => save(false)}>Apply</button>}</>}>
    {!general ? <div className="body">{error ? <p className="banner error" role="alert">{error}</p> : <p role="status">Loading…</p>}</div> : <>
      <div className="tools" role="toolbar" aria-label="Steps"><select aria-label="Add step" value="" onChange={e => add(e.target.value)}><option value="">Add…</option>{menus.map(m => <optgroup key={m} label={m}>{Object.entries(kinds).filter(([, k]) => k[2] === m).map(([v, k]) => <option key={v} value={v}>{k[0]}</option>)}</optgroup>)}</select>
        <button type="button" disabled={!s} onClick={remove}>Remove</button><button type="button" disabled={!s} onClick={() => setClip(s!)}>Copy</button><button type="button" disabled={!clip} onClick={() => insert(fresh(clip!))}>Paste</button><button type="button" disabled={ends(-1)} onClick={() => edit(shift(steps, at, -1))}>Move Up</button><button type="button" disabled={ends(1)} onClick={() => edit(shift(steps, at, 1))}>Move Down</button></div>
      {error && <p className="banner error" role="alert">{error}</p>}
      <div className="editor"><ul role="tree" aria-label="Steps" ref={tree} onKeyDown={keys}>
        <li role="none"><button type="button" role="treeitem" data-id={root} aria-level={1} aria-selected={at === root} tabIndex={at === root ? 0 : -1} className="node" onClick={() => setAt(root)}><Icon name="box" /><span>{general.name || 'Task sequence'}</span></button></li>{steps.map(x => item(x, 1, false))}</ul>
        <section key={at}>{!s ? <><Text label="Name" value={general.name} onChange={name => { setGeneral({ ...general, name }); setDirty(true) }} hint="Shown on the computer when it chooses what to run." /><Text label="Description" value={general.description} onChange={description => { setGeneral({ ...general, description }); setDirty(true) }} />
          <Select label="Boot image" value={general.boot} onChange={boot => { setGeneral({ ...general, boot }); setDirty(true) }} options={[['', 'Choose…'], ...boots.map(b => [String(b.id), b.name] as [string, string])]} />{!steps.length && <p>Choose Add to put in the first step. Steps run from top to bottom. Drag them to change the order, or use Ctrl with the arrow keys.</p>}</>
          : <><div className="tabs" role="tablist">{(['Properties', 'Options'] as const).map(t => <button key={t} type="button" role="tab" aria-selected={tab === t} onClick={() => setTab(t)}>{t}</button>)}</div>
            {tab === 'Properties' ? <><Text label="Type" value={kinds[s.type]?.[0] ?? s.type} onChange={() => { }} disabled hint={kinds[s.type]?.[1]} /><Text label="Name" value={s.name} onChange={name => set({ name })} maxLength={200} />
              <StepFields s={s} lists={{ images, apps, programs, drivers, packages }} saved={k => saved.includes(k)} secrets={secrets as Record<string, string>} set={(k, v) => { setSteps(o => change(o, at, x => ({ ...x, settings: { ...x.settings, [k]: v } }))); setDirty(true); setError('') }} setSecret={(k, v) => { setSecrets(o => ({ ...o, [k]: v })); setDirty(true) }} /></>
              : <><label className="tick"><input type="checkbox" checked={!!s.disabled} onChange={e => set({ disabled: e.target.checked })} /> Disable this step</label><label className="tick"><input type="checkbox" checked={!!s.continueOnError} onChange={e => set({ continueOnError: e.target.checked })} /> Continue on error</label><br />
                <ConditionEditor top c={s.condition ? groups.some(g => g[0] === s.condition!.kind) ? s.condition : { kind: 'all', items: [s.condition] } : { kind: 'all', items: [] }} onChange={condition => set({ condition })} />
                <p className="hint">Without conditions the step always runs. Useful variables: Model, Manufacturer, SerialNumber, ComputerName, Architecture, InWinPE, and those of the device and its collections. File and registry tests look at the Windows that is running, which is Windows PE before Setup Windows and Agent.</p></>}</>}</section></div></>}
  </Dialog>
}
