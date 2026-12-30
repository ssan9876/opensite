import { ReactNode, useEffect, useState } from 'react'
import { api, when } from './api'
import { Dialog, Field, FormDialog, Select, Step, Text, WizardPages, Icon } from './ui'

type Done = { onClose: () => void; onDone: () => void }
const problem = (e: string) => e && <p className="banner error" role="alert">{e}</p>

/** Loads data for a tab or dialog and shows progress or the error in its place. */
export function Loaded<T>({ path, poll, children }: { path: string; poll?: number; children: (data: T) => ReactNode }) {
  const [data, setData] = useState<T | null>(null), [error, setError] = useState('')
  useEffect(() => { let live = true; setData(null); setError(''); api('GET', path).then(d => live && setData(d), e => live && setError(e.message)); const t = poll && setInterval(() => { if (!document.hidden) api('GET', path).then(d => { if (live) { setData(d); setError('') } }, () => {}) }, poll * 1000); return () => { live = false; clearInterval(t || undefined) } }, [path])
  return error ? problem(error) : data === null ? <p className="empty" role="status">Loading…</p> : children(data)
}

export const Members = ({ id }: { id: number }) => <Loaded<any[]> path={`/collections/${id}/members`}>{rows => rows.length ? <table className="plain" aria-label="Members"><thead><tr><th>Name</th><th>Status</th><th>Operating system</th><th>Model</th></tr></thead><tbody>{rows.map(r => <tr key={r.id}><td>{r.name}</td><td>{r.status}</td><td>{r.osName}</td><td>{r.model}</td></tr>)}</tbody></table> : <p className="empty">This collection has no members.</p>}</Loaded>
export const UserMembers = ({ id }: { id: number }) => <Loaded<any[]> path={`/collections/${id}/users`}>{rows => rows.length ? <table className="plain" aria-label="Members"><thead><tr><th>Name</th><th>Display name</th><th>Status</th><th>Signed in on</th></tr></thead><tbody>{rows.map(r => <tr key={r.id}><td>{r.userName}</td><td>{r.displayName}</td><td>{r.status}</td><td>{r.devices ?? 'No known computer'}</td></tr>)}</tbody></table> : <p className="empty">This collection has no members.</p>}</Loaded>
export const DeviceCollections = ({ id }: { id: number }) => <Loaded<any[]> path={`/devices/${id}/collections`}>{rows => <dl className="props">{rows.map(r => <div key={r.id}><dt>{r.name}</dt><dd>Since {when(r.addedAt)}</dd></div>)}</dl>}</Loaded>

const show = (type: string, v: any) => v === undefined || v === null ? '' : type === 'date' ? when(v) : type === 'bool' ? (v ? 'Yes' : 'No') : String(v)
export function ResourceExplorer({ device, onClose }: { device: any; onClose: () => void }) {
  const [on, setOn] = useState('system'), [find, setFind] = useState('')
  return (
    <Dialog title={`${device.name} - Resource Explorer`} full onClose={onClose} footer={<button type="button" onClick={onClose}>Close</button>}>
      <Loaded<any[]> path={`/devices/${device.id}/inventory`}>{classes => {
        const c = classes.find(x => x.id === on)!, q = find.toLowerCase(), rows = c.rows.filter((r: any) => !q || c.fields.some((f: any) => show(f.type, r[f.id]).toLowerCase().includes(q)))
        return <div className="explorer">
          <ul>{classes.map(x => <li key={x.id}><button type="button" className={'node' + (x.id === on ? ' on' : '')} aria-current={x.id === on || undefined} onClick={() => { setOn(x.id); setFind('') }}><span>{x.label}</span><small>{x.rows.length}</small></button></li>)}</ul>
          <section aria-label={c.label}>{!c.rows.length ? <p className="empty">{device.lastInventory ? 'Nothing was reported for this item.' : 'This device has not sent inventory yet.'}</p>
            : c.rows.length === 1 ? <dl className="props">{c.fields.map((f: any) => <div key={f.id}><dt>{f.label}</dt><dd>{show(f.type, c.rows[0][f.id]) || <i>Not reported</i>}</dd></div>)}</dl>
              : <><div className="bar"><div className="search"><Icon name="search" /><input type="search" placeholder="Search" aria-label={`Search ${c.label}`} value={find} onChange={e => setFind(e.target.value)} /></div><span className="count" role="status">{rows.length} {rows.length === 1 ? 'item' : 'items'}</span></div>
                <div className="scroll"><table className="plain"><thead><tr>{c.fields.map((f: any) => <th key={f.id}>{f.label}</th>)}</tr></thead><tbody>{rows.map((r: any, i: number) => <tr key={i}>{c.fields.map((f: any) => <td key={f.id}>{show(f.type, r[f.id])}</td>)}</tr>)}</tbody></table></div></>}</section>
        </div>
      }}</Loaded>
    </Dialog>
  )
}

export function AddToCollection({ devices, onClose, onDone }: { devices: any[] } & Done) {
  const [all, setAll] = useState<any[]>([]), [id, setId] = useState('')
  useEffect(() => { api('GET', '/collections').then((c: any[]) => { const own = c.filter(x => !x.builtIn && !x.users && !x.isLimit); setAll(own); setId(String(own[0]?.id ?? '')) }).catch(() => {}) }, [])
  return <FormDialog title={`Add ${devices.length === 1 ? devices[0].name : `${devices.length} devices`} to a collection`} submit="Add" onClose={onClose} onSubmit={async () => {
    if (!id) throw new Error('Create a device collection first.')
    const r = await api('POST', `/collections/${id}/devices`, { ids: devices.map(d => d.id) }); onDone()
    if (r.outside) throw new Error(devices.length === 1 ? 'The rule was added, but the device is not in the limiting collection, so it is not a member yet.' : `The rules were added, but ${r.outside} of the devices are not in the limiting collection, so they are not members yet.`)
  }}><Select label="Collection" value={id} onChange={setId} options={all.map(c => [String(c.id), c.name])} hint={devices.length === 1 ? 'Adds a direct membership rule.' : 'Adds a direct membership rule for each device.'} /></FormDialog>
}

/** Asks first, because every look at a password is written to the audit log. */
export function RecoveryPassword({ entry, onClose }: { entry: any; onClose: () => void }) {
  const [password, setPassword] = useState(''), [error, setError] = useState('')
  return <Dialog title={`Recovery password of ${entry.device}`} onClose={onClose} footer={<>{!password && <button type="button" className="primary" onClick={() => api('POST', `/recovery-keys/${entry.id}/read`).then(r => setPassword(r.password), e => setError(e.message))}>Show password</button>}<button type="button" onClick={onClose}>Close</button></>}>
    <div className="body"><p>It unlocks drive {entry.drive}. Compare this key ID with the one that the computer shows:</p><p><code>{entry.keyId}</code></p>{password ? <p className="recovery" aria-label="Recovery password"><code>{password}</code></p> : <p className="banner">Showing the password is written to the audit log.</p>}{problem(error)}</div></Dialog>
}

export function InstallCommand({ onClose, onDone }: Done) {
  const [f, setF] = useState({ name: 'Lab computers', days: '7', max: '', replace: false }), [error, setError] = useState(''), [command, setCommand] = useState(''), [copied, setCopied] = useState(false)
  const set = (k: keyof typeof f) => (v: any) => setF({ ...f, [k]: v })
  const steps: Step[] = [
    { title: 'Settings', next: 'Create', leave: async () => { try { const r = await api('POST', '/install-commands', { name: f.name, validDays: Number(f.days), maxUses: f.max ? Number(f.max) : null, allowReplace: f.replace }); setCommand(r.command); onDone(); return true } catch (e: any) { setError(e.message); return false } },
      body: <><p>Creates a command that installs the agent and enrols a computer in this site. Use it by hand, or in a Group Policy startup script.</p><Text label="Name" value={f.name} onChange={set('name')} /><Text label="Valid for (days)" type="number" value={f.days} onChange={set('days')} /><Text label="Maximum computers" type="number" value={f.max} onChange={set('max')} hint="Leave empty for no limit." />
        <Field label="Reinstalled computers" hint="Anyone holding this command could then take the place of an existing device, so keep it private and short-lived.">{id => <label className="tick"><input id={id} type="checkbox" checked={f.replace} onChange={e => set('replace')(e.target.checked)} /> May replace a device that is already enrolled</label>}</Field>{problem(error)}</> },
    { title: 'Install command', final: true, next: 'Close', body: <><p>On each Windows 10, 11 or Server computer, open PowerShell <strong>as administrator</strong> and run:</p><textarea className="command" readOnly rows={9} aria-label="Install command" value={command} onFocus={e => e.target.select()} />
      <p><button type="button" onClick={async () => { await navigator.clipboard.writeText(command); setCopied(true) }}>{copied ? 'Copied' : 'Copy command'}</button></p><p className="banner">This is shown only once. It contains a secret that lets computers join this site{f.max ? `, up to ${f.max} in total,` : ''} for {f.days} days.</p></> },
  ]
  return <Dialog title="Create Agent Install Command" wide onClose={onClose} footer={null}><WizardPages steps={steps} onCancel={onClose} onFinish={onClose} busyText="Creating…" /></Dialog>
}

export function ClientSettings({ settings, onClose, onDone }: { settings: any } & Done) {
  const [m, setM] = useState(String(settings.checkInMinutes)), [h, setH] = useState(String(settings.inventoryHours)), [r, setR] = useState(String(settings.restartMinutes)), [up, setUp] = useState(String(settings.upgradeCollection ?? '')), [all, setAll] = useState<any[]>([])
  useEffect(() => { api('GET', '/collections').then((c: any[]) => setAll(c.filter(x => !x.users && !x.unknown))).catch(() => {}) }, [])
  return <FormDialog title="Default Client Settings" onClose={onClose} onSubmit={async () => { await api('PUT', '/client-settings', { checkInMinutes: Number(m), inventoryHours: Number(h), restartMinutes: Number(r), upgradeCollection: up ? Number(up) : null }); onDone() }}><Text label="Check in every (minutes)" type="number" value={m} onChange={setM} hint="Run-now requests reach connected devices straight away, whatever you choose here." /><Text label="Inventory every (hours)" type="number" value={h} onChange={setH} /><Text label="Announce restarts (minutes)" type="number" value={r} onChange={setR} hint="How long people have to save their work before software restarts the computer." /><Select label="Upgrade agents in" value={up} onChange={setUp} options={[['', 'No collection (off)'], ...(up && !all.some(c => String(c.id) === up) ? [[up, settings.upgradeName] as [string, string]] : []), ...all.map(c => [String(c.id), `${c.name} (${c.members})`] as [string, string])]} hint="After the site server is upgraded, agents there replace themselves with its version. Try a small collection first; choose All Systems for every computer." /></FormDialog>
}

interface Test { field: string; op: string; value: string }
interface Criterion { class: string; not: boolean; tests: Test[] }
interface Rule { kind: 'direct' | 'query' | 'include' | 'exclude'; name: string; deviceId?: number; userId?: number; otherId?: number; query?: { match: string; criteria: Criterion[] } }
const compare: [string, string][] = [['equals', 'is'], ['notEquals', 'is not'], ['less', 'is less than'], ['atMost', 'is at most'], ['greater', 'is greater than'], ['atLeast', 'is at least']]
const ops: Record<string, [string, string][]> = {
  text: [['equals', 'is'], ['notEquals', 'is not'], ['contains', 'contains'], ['notContains', 'does not contain'], ['startsWith', 'starts with'], ['endsWith', 'ends with']],
  number: compare, version: [...compare, ['startsWith', 'starts with']], bool: [['isTrue', 'is yes'], ['isFalse', 'is no']],
  date: [['withinDays', 'in the last (days)'], ['olderThanDays', 'more than (days) ago'], ['before', 'is before'], ['after', 'is after']],
}

function QueryEditor({ initial, users, onSave, onCancel }: { initial: Rule; users: boolean; onSave: (r: Rule) => void; onCancel: () => void }) {
  const [classes, setClasses] = useState<any[]>([]), [name, setName] = useState(initial.name), [match, setMatch] = useState(initial.query!.match), [list, setList] = useState(initial.query!.criteria)
  const [result, setResult] = useState(''), [error, setError] = useState('')
  useEffect(() => { api('GET', `/inventory-classes?users=${users}`).then(setClasses, e => setError(e.message)) }, [])
  if (!classes.length) return error ? problem(error) : <p className="empty" role="status">Loading…</p>
  const fresh = (cls: string): Test => { const f = classes.find(c => c.id === cls).fields[0]; return { field: f.id, op: ops[f.type][0][0], value: '' } }
  const change = (i: number, c: Partial<Criterion>) => { setList(list.map((x, n) => n === i ? { ...x, ...c } : x)); setResult('') }
  const run = async (then: (r: any) => void) => { setError(''); try { then(await api('POST', `/collections/test-query?users=${users}`, { match, criteria: list })) } catch (e: any) { setError(e.message) } }
  return <div className="query">
    <Text label="Rule name" value={name} onChange={setName} autoFocus />
    <Select label={users ? 'Users must match' : 'Devices must match'} value={match} onChange={v => { setMatch(v); setResult('') }} options={[['all', 'All of these conditions'], ['any', 'Any of these conditions']]} />
    {list.map((c, i) => {
      const cls = classes.find(x => x.id === c.class), setTest = (n: number, t: Partial<Test>) => change(i, { tests: c.tests.map((x, k) => k === n ? { ...x, ...t } : x) })
      return <fieldset key={i} className="pick"><legend>Condition {i + 1}</legend>
        <div className="line"><select aria-label="Has or does not have" value={c.not ? 'not' : 'has'} onChange={e => change(i, { not: e.target.value === 'not' })}><option value="has">Has</option><option value="not">Does not have</option></select>
          <select aria-label="Inventory class" value={c.class} onChange={e => change(i, { class: e.target.value, tests: [fresh(e.target.value)] })}>{classes.map(x => <option key={x.id} value={x.id}>{x.label}</option>)}</select><span>where</span>
          {list.length > 1 && <button type="button" className="small" onClick={() => { setList(list.filter((_, n) => n !== i)); setResult('') }}>Remove condition</button>}</div>
        {c.tests.map((t, n) => { const type = cls.fields.find((f: any) => f.id === t.field).type; return <div className="line" key={n}>
          <select aria-label="Field" value={t.field} onChange={e => { const f = cls.fields.find((x: any) => x.id === e.target.value); setTest(n, { field: f.id, op: f.type === type ? t.op : ops[f.type][0][0], value: f.type === type ? t.value : '' }) }}>{cls.fields.map((f: any) => <option key={f.id} value={f.id}>{f.label}</option>)}</select>
          <select aria-label="Comparison" value={t.op} onChange={e => setTest(n, { op: e.target.value })}>{ops[type].map(([v, l]) => <option key={v} value={v}>{l}</option>)}</select>
          {type !== 'bool' && <input aria-label="Value" type={t.op === 'before' || t.op === 'after' ? 'date' : 'text'} value={t.value} onChange={e => setTest(n, { value: e.target.value })} />}
          {c.tests.length > 1 && <button type="button" className="small" aria-label="Remove test" onClick={() => change(i, { tests: c.tests.filter((_, k) => k !== n) })}>×</button>}</div> })}
        <button type="button" className="small" onClick={() => change(i, { tests: [...c.tests, fresh(c.class)] })}>And, on the same item…</button>
      </fieldset>
    })}
    <p className="line"><button type="button" onClick={() => { setList([...list, { class: users ? 'user' : 'os', not: false, tests: [fresh(users ? 'user' : 'os')] }]); setResult('') }}>Add condition</button><button type="button" onClick={() => run(r => setResult(`${r.count} ${r.count === 1 ? `${users ? 'user' : 'device'} matches` : `${users ? 'users' : 'devices'} match`}${r.count ? ': ' + r.names.join(', ') + (r.count > r.names.length ? '…' : '') : ''}`))}>Test query</button><span role="status">{result}</span></p>
    {problem(error)}
    <p className="line end"><button type="button" className="primary" onClick={() => run(() => onSave({ kind: 'query', name: name.trim() || 'Query', query: { match, criteria: list } }))}>Save rule</button><button type="button" onClick={onCancel}>Discard</button></p>
  </div>
}

const kinds = { direct: 'Direct', query: 'Query', include: 'Include', exclude: 'Exclude' }
export function CollectionWizard({ collection, people, onClose, onDone }: { collection?: any; people?: boolean } & Done) {
  const users: boolean = collection?.users ?? people ?? false
  const [f, setF] = useState({ name: collection?.name ?? '', description: collection?.description ?? '', limiting: String(collection?.limitingId ?? '') }), [rules, setRules] = useState<Rule[] | null>(collection ? null : [])
  const [all, setAll] = useState<any[]>([]), [devices, setDevices] = useState<any[]>([]), [error, setError] = useState(''), [edit, setEdit] = useState<{ at: number; rule: Rule } | null>(null), [pick, setPick] = useState('')
  useEffect(() => {
    api('GET', '/collections').then((found: any[]) => { const c = found.filter(x => x.users === users); setAll(c); if (!collection) setF(x => ({ ...x, limiting: String((c.find(y => y.builtIn) ?? c[0])?.id ?? '') })) }, e => setError(e.message))
    api('GET', users ? '/users' : '/devices').then((r: any[]) => setDevices(users ? r.map(u => ({ id: u.id, name: u.userName })) : r), e => setError(e.message))
    if (collection) api('GET', `/collections/${collection.id}/rules`).then(setRules, e => setError(e.message))
  }, [])
  const others = all.filter(c => c.id !== collection?.id), limitName = all.find(c => String(c.id) === f.limiting)?.name
  const put = (r: Rule) => { setRules(edit!.at < 0 ? [...rules!, r] : rules!.map((x, i) => i === edit!.at ? r : x)); setEdit(null); setPick('') }
  const start = (kind: Rule['kind']) => { setError(''); setPick(''); setEdit({ at: -1, rule: { kind, name: kind === 'query' ? `Query ${rules!.filter(r => r.kind === 'query').length + 1}` : '', query: kind === 'query' ? { match: 'all', criteria: [users ? { class: 'userGroup', not: false, tests: [{ field: 'name', op: 'equals', value: '' }] } : { class: 'os', not: false, tests: [{ field: 'name', op: 'contains', value: '' }] }] } : undefined } }) }
  const add = () => { const id = Number(pick); if (!id) return; const k = edit!.rule.kind; put(k === 'direct' ? { kind: k, name: devices.find(d => d.id === id).name, [users ? 'userId' : 'deviceId']: id } : { kind: k, name: all.find(c => c.id === id).name, otherId: id }) }
  const picker = edit && (edit.rule.kind === 'query' ? <QueryEditor users={users} initial={edit.rule} onSave={put} onCancel={() => setEdit(null)} /> : <>
    <Select label={edit.rule.kind === 'direct' ? users ? 'User' : 'Device' : 'Collection'} value={pick} onChange={setPick} options={[['', 'Choose…'], ...(edit.rule.kind === 'direct' ? devices : others).map(x => [String(x.id), x.name] as [string, string])]} />
    <p className="line end"><button type="button" className="primary" disabled={!pick} onClick={add}>Add rule</button><button type="button" onClick={() => setEdit(null)}>Discard</button></p></>)
  const steps: Step[] = [
    { title: 'General', leave: () => { const ok = !!f.name.trim() && !!f.limiting; setError(ok ? '' : 'Enter a name and choose a limiting collection.'); return ok }, body: <><Text label="Name" value={f.name} onChange={v => setF({ ...f, name: v })} autoFocus /><Text label="Description" value={f.description} onChange={v => setF({ ...f, description: v })} />
      <Select label="Limiting collection" value={f.limiting} onChange={v => setF({ ...f, limiting: v })} options={others.map(c => [String(c.id), c.name])} hint="Only members of this collection can ever become members here." />{problem(error)}</> },
    { title: 'Membership Rules', leave: () => { setError(edit ? 'Save or discard the rule you are editing first.' : ''); return !edit && !!rules }, body: !rules ? problem(error) || <p className="empty">Loading…</p> : edit ? <>{picker}{problem(error)}</> : <>
      <p className="line">Add rule: {(Object.keys(kinds) as Rule['kind'][]).map(k => <button key={k} type="button" onClick={() => start(k)}>{kinds[k]}</button>)}</p>
      {rules.length ? <table className="plain" aria-label="Rules"><thead><tr><th>Type</th><th>Name</th><th></th></tr></thead><tbody>{rules.map((r, i) => <tr key={i}><td>{kinds[r.kind]}</td><td>{r.name}</td><td className="line end">{r.kind === 'query' && <button type="button" className="small" onClick={() => setEdit({ at: i, rule: r })}>Edit</button>}<button type="button" className="small" aria-label={`Remove rule ${r.name}`} onClick={() => setRules(rules.filter((_, n) => n !== i))}>Remove</button></td></tr>)}</tbody></table> : <p className="empty">No rules yet. Without rules the collection stays empty.</p>}{problem(error)}</> },
    { title: 'Summary', next: collection ? 'Save' : 'Create', leave: async () => { try { await api(collection ? 'PUT' : 'POST', collection ? `/collections/${collection.id}` : '/collections', { name: f.name, description: f.description, limitingId: Number(f.limiting), rules, users }); onDone(); return true } catch (e: any) { setError(e.message); return false } },
      body: <><dl className="props"><dt>Name</dt><dd>{f.name}</dd><dt>Limiting collection</dt><dd>{limitName}</dd><dt>Rules</dt><dd>{rules?.map(r => `${kinds[r.kind]}: ${r.name}`).join('; ') || 'None'}</dd></dl>{problem(error)}</> },
    { title: 'Completion', final: true, next: 'Close', body: <p className="banner ok">Collection {f.name} was {collection ? 'saved' : 'created'} and its members were updated.</p> },
  ]
  return <Dialog title={collection ? `${collection.name} Properties` : `Create ${users ? 'User' : 'Device'} Collection Wizard`} wide onClose={onClose} footer={null}><WizardPages steps={steps} onCancel={onClose} onFinish={onClose} busyText="Working…" /></Dialog>
}

export function DirectoryEditor({ directory: d, onClose, onDone }: { directory?: any } & Done) {
  const [f, setF] = useState({ server: d?.server ?? '', port: String(d?.port ?? 636), security: d?.security ?? 'ldaps', fingerprint: d?.fingerprint ?? '', bindUser: d?.bindUser ?? '', bindPassword: '', findComputers: d?.findComputers ?? true, findUsers: d?.findUsers ?? true, signIn: d?.signIn ?? false, syncMinutes: String(d?.syncMinutes ?? 60) })
  const [cert, setCert] = useState<any>(null), [domain, setDomain] = useState<any>(null), [error, setError] = useState('')
  const set = (k: keyof typeof f) => (v: any) => { setF({ ...f, [k]: v, ...(k === 'server' || k === 'port' ? { fingerprint: '' } : {}), ...(k === 'security' ? { port: v === 'ldaps' ? '636' : '389' } : {}) }); setError(''); if (k !== 'bindPassword') setCert(null) }
  const body = (x = f) => ({ ...x, port: Number(x.port), syncMinutes: Number(x.syncMinutes) })
  const fail = (e: any) => { if (e.body?.untrusted) { setCert(e.body.untrusted); setError('') } else setError(e.message); return false }
  const tick = (k: 'findComputers' | 'findUsers' | 'signIn', label: string) => <label className="tick"><input type="checkbox" checked={f[k]} onChange={e => set(k)(e.target.checked)} /> {label}</label>
  const test = async (x = f) => { try { setDomain(await api('POST', '/directories/test', body(x))); setCert(null); setError(''); return true } catch (e) { return fail(e) } }
  const steps: Step[] = [
    { title: 'Connection', leave: () => (d && !f.bindPassword ? true : test()), body: <><Text label="Domain controller" value={f.server} onChange={set('server')} autoFocus hint="A name such as dc1.lab.example" /><Select label="Encryption" value={f.security} onChange={set('security')} options={[['ldaps', 'LDAPS (port 636)'], ['starttls', 'StartTLS (port 389)']]} hint="An unencrypted connection is not offered, because passwords pass through it." /><Text label="Port" type="number" value={f.port} onChange={set('port')} />
      <Text label="Account" value={f.bindUser} onChange={set('bindUser')} autoComplete="off" hint="An ordinary domain user that can read the directory, as name@domain." /><Text label="Password" type="password" value={f.bindPassword} onChange={set('bindPassword')} autoComplete="new-password" hint={d ? 'Leave empty to keep the saved password.' : undefined} />
      {cert && <div className="banner error" role="alert"><p>The domain controller's certificate is not from an authority this server trusts. Compare the fingerprint with the certificate on the domain controller before you trust it.</p><p><strong>{cert.subject}</strong>, expires {when(cert.expires)}</p><code>{cert.fingerprint.match(/.{2}/g).join(':')}</code><p><button type="button" onClick={() => { setF({ ...f, fingerprint: cert.fingerprint }); setCert(null) }}>Trust this certificate</button></p></div>}
      {f.fingerprint && !cert && <p className="banner">Only the certificate starting {f.fingerprint.slice(0, 16)}… is accepted.</p>}{problem(error)}</> },
    { title: 'Discovery', next: d ? 'Save' : 'Connect', leave: async () => { try { await api(d ? 'PUT' : 'POST', d ? `/directories/${d.id}` : '/directories', body()); onDone(); return true } catch (e: any) { if (e.body?.untrusted) setError('The certificate changed. Go back and check it.'); else setError(e.message); return false } },
      body: <><p>{domain ? `Connected to ${domain.dnsName} (${domain.netbiosName}).` : d?.dnsName}</p><fieldset className="pick"><legend>Discover</legend>{tick('findComputers', 'Computers')}{tick('findUsers', 'Users')}</fieldset><br /><Text label="Run every (minutes)" type="number" value={f.syncMinutes} onChange={set('syncMinutes')} /><fieldset className="pick"><legend>Console</legend>{tick('signIn', 'Allow users of this domain to sign in to the console, once you add them as administrative users')}</fieldset>{problem(error)}</> },
    { title: 'Completion', final: true, next: 'Close', body: <p className="banner ok">The domain is connected. Discovery has run; see its status in the list.</p> },
  ]
  return <Dialog title={d ? `${d.dnsName} Properties` : 'Connect Active Directory Domain'} wide onClose={onClose} footer={null}><WizardPages steps={steps} onCancel={onClose} onFinish={onClose} busyText="Connecting…" /></Dialog>
}
