import { ReactNode, useEffect, useRef, useState } from 'react'
import { api, can, Me, when } from './api'
import { Loaded } from './devices'
import { Dialog, Field, FormDialog, Select, Step, Text, WizardPages } from './ui'

type Done = { onClose: () => void; onDone: () => void }
const problem = (e: string) => e && <p className="banner error" role="alert">{e}</p>
export const size = (n?: number | null) => n === null || n === undefined ? '' : n < 1048576 ? `${Math.round(n / 102.4) / 10} KB` : n < 1073741824 ? `${Math.round(n / 104857.6) / 10} MB` : `${Math.round(n / 10737418.24) / 100} GB`
const percent = (r: any) => r.size ? Math.min(100, Math.floor(100 * r.doneBytes / r.size)) : 0
const hour = (h: number) => `${String(h).padStart(2, '0')}:00`
export const hours = (r: any) => r.hoursStart === null ? 'Any time' : `${hour(r.hoursStart)} to ${hour(r.hoursEnd)}, its local time`
const num = (s: string) => s.trim() ? Number(s) : null

/** A table of copies: one package on many distribution points, or many packages on one. */
const Copies = ({ path, label, none }: { path: string; label: string; none: string }) => <Loaded<any[]> path={path} poll={3}>{rows => rows.length ? <table className="plain" aria-label={label}><thead><tr><th>{label}</th><th>Status</th><th>Progress</th><th>Last change</th><th>Last checked</th><th>Message</th></tr></thead><tbody>
  {rows.map(r => <tr key={r.id}><td>{r.name}</td><td>{r.state}</td><td><progress max={100} value={percent(r)} aria-label={`${r.name} progress`} /> {percent(r)}%</td><td>{r.changedAt ? when(r.changedAt) : ''}</td><td>{r.validatedAt ? when(r.validatedAt) : ''}</td><td title={r.message}>{r.message}</td></tr>)}</tbody></table> : <p className="empty">{none}</p>}</Loaded>
export const PackageCopies = ({ id, kind = 'packages' }: { id: number; kind?: string }) => <Copies path={`/${kind}/${id}/status`} label="Distribution point" none="This has not been distributed." />
export const DpContent = ({ id }: { id: number }) => <Copies path={`/distribution-points/${id}/content`} label="Package" none="Nothing has been distributed here." />
export const PackageFiles = ({ id }: { id: number }) => <Loaded<any[]> path={`/packages/${id}/files`}>{rows => rows.length ? <table className="plain" aria-label="Files"><thead><tr><th>File</th><th>Size</th></tr></thead><tbody>{rows.map(f => <tr key={f.path}><td>{f.path}</td><td>{size(f.size)}</td></tr>)}</tbody></table> : <p className="empty">The source has not been read yet.</p>}</Loaded>

export function Checks({ legend, items, chosen, onChange, none }: { legend: string; items: { id: number; label: string; hint?: string }[]; chosen: number[]; onChange: (ids: number[]) => void; none: string }) {
  return <fieldset className="pick"><legend>{legend}</legend>{items.length ? items.map(i => <label key={i.id}><input type="checkbox" checked={chosen.includes(i.id)} onChange={e => onChange(e.target.checked ? [...chosen, i.id] : chosen.filter(x => x !== i.id))} /><span>{i.label}{i.hint && <small>{i.hint}</small>}</span></label>) : <p className="hint">{none}</p>}</fieldset>
}

export function useList(path: string) {
  const [rows, setRows] = useState<any[]>([]), [error, setError] = useState('')
  useEffect(() => { let live = true; api('GET', path).then(r => live && setRows(r), e => live && setError(e.message)); return () => { live = false } }, [path])
  return [rows, error] as const
}

export function Targets({ dps, groups, setDps, setGroups }: { dps: number[]; groups: number[]; setDps: (n: number[]) => void; setGroups: (n: number[]) => void }) {
  const [points, e1] = useList('/distribution-points'), [sets, e2] = useList('/dp-groups')
  return <><Checks legend="Distribution points" items={points.map(p => ({ id: p.id, label: p.hostName, hint: p.builtIn ? 'The site server itself. Uses no extra disk space.' : p.status === 'Online' ? undefined : p.status }))} chosen={dps} onChange={setDps} none="Loading…" /><br />
    <Checks legend="Distribution point groups" items={sets.map(g => ({ id: g.id, label: g.name, hint: g.members.join(', ') || 'No members' }))} chosen={groups} onChange={setGroups} none="There are no groups yet." />{problem(e1 || e2)}</>
}

export function Distribute({ pack, kind = 'packages', onClose, onDone }: { pack: any; kind?: string } & Done) {
  const [t, setT] = useState<{ dpIds: number[]; groupIds: number[] } | null>(null), [error, setError] = useState('')
  useEffect(() => { api('GET', `/${kind}/${pack.id}/targets`).then(setT, e => setError(e.message)) }, [])
  return <FormDialog title={`Distribute ${pack.name}`} submit="Save" onClose={onClose} onSubmit={async () => { if (!t) throw new Error('Still loading.'); await api('PUT', `/${kind}/${pack.id}/targets`, t); onDone() }}>
    <p>Choose where this content should be. New versions follow by themselves. Clearing a box deletes the content there.</p>{t && <Targets dps={t.dpIds} groups={t.groupIds} setDps={dpIds => setT({ ...t, dpIds })} setGroups={groupIds => setT({ ...t, groupIds })} />}{problem(error)}</FormDialog>
}

function send(path: string, file: File, onBytes: (n: number) => void, signal: AbortSignal) {
  return new Promise<{ folder: string }>((ok, bad) => {
    const x = new XMLHttpRequest()
    x.open('PUT', '/api/sources/upload?path=' + encodeURIComponent(path)); x.setRequestHeader('X-OpenSite', '1'); x.setRequestHeader('Content-Type', 'application/octet-stream')
    x.upload.onprogress = e => onBytes(e.loaded)
    x.onload = () => { let d: any = null; try { d = JSON.parse(x.responseText) } catch { /* not JSON */ } x.status < 300 ? ok(d) : bad(new Error(d?.error ?? `${path}: the server answered with error ${x.status}.`)) }
    x.onerror = () => bad(new Error('The connection was lost during the upload.')); x.onabort = () => bad(new Error('The upload was cancelled.'))
    signal.addEventListener('abort', () => x.abort()); x.send(file)
  })
}

/** Picks a folder on the site server, or sends files there first. */
export function SourcePicker({ value, suggested, onChange, onBusy, onOpen }: { onOpen?: (at: any) => void; value: string; suggested: string; onChange: (path: string) => void; onBusy: (busy: boolean) => void }) {
  const [at, setAt] = useState<any>(null), [error, setError] = useState(''), [progress, setProgress] = useState<{ done: number; total: number } | null>(null)
  const stop = useRef<AbortController | null>(null), folder = useRef<HTMLInputElement>(null), files = useRef<HTMLInputElement>(null)
  const open = (path: string) => api('GET', '/sources?path=' + encodeURIComponent(path)).then(r => { setAt(r); setError(''); onChange(r.path); onOpen?.(r) }, e => setError(e.message))
  useEffect(() => { open(value).catch(() => {}); folder.current?.setAttribute('webkitdirectory', ''); return () => stop.current?.abort() }, [])
  const upload = async (list: FileList | null, whole: boolean) => {
    if (!list?.length) return
    const all = [...list], total = all.reduce((s, f) => s + f.size, 0), base = (suggested.replace(/[<>:"|?*\\/\x00-\x1f]/g, '_').replace(/[. ]+$/, '') || 'Upload'); let done = 0
    stop.current = new AbortController(); setError(''); setProgress({ done, total }); onBusy(true)
    try {
      let top = ''
      for (const f of all) {
        const inside = whole ? f.webkitRelativePath.split('/').slice(1).join('/') : f.name
        const r = await send(`${base}/${inside}`, f, n => setProgress({ done: done + n, total }), stop.current.signal)
        done += f.size; top = r.folder.slice(0, r.folder.length - inside.split('/').slice(0, -1).reduce((s, p) => s + p.length + 1, 0))
      }
      await open(top)
    } catch (e: any) { setError(e.message) } finally { setProgress(null); onBusy(false); if (folder.current) folder.current.value = ''; if (files.current) files.current.value = '' }
  }
  return <>
    <p className="line"><strong>{at?.path || 'Folders on the site server'}</strong></p>
    <div className="picker" role="group" aria-label="Source folder">{at?.path && <button type="button" onClick={() => open(at.parent ?? '')}>↑ Up</button>}
      {at?.folders.map((f: any) => <button key={f.path} type="button" onClick={() => open(f.path)}>▸ {f.name}</button>)}{at?.files.map((f: any) => <p key={f.name}>{f.name}<small>{size(f.size)}</small></p>)}{at?.path && !at.folders.length && !at.files.length && <p>This folder is empty.</p>}</div>
    <p className="line">Or send from this computer: <button type="button" disabled={!!progress} onClick={() => folder.current?.click()}>Folder…</button><button type="button" disabled={!!progress} onClick={() => files.current?.click()}>Files…</button>
      {progress && <><progress max={progress.total || 1} value={progress.done} aria-label="Upload" /> {size(progress.done)} of {size(progress.total)} <button type="button" className="small" onClick={() => stop.current?.abort()}>Cancel upload</button></>}</p>
    <input ref={folder} type="file" multiple hidden aria-label="Upload folder" onChange={e => upload(e.target.files, true)} /><input ref={files} type="file" multiple hidden aria-label="Upload files" onChange={e => upload(e.target.files, false)} />
    {problem(error)}</>
}

export function PackageWizard({ pack, me, onClose, onDone }: { pack?: any; me: Me } & Done) {
  const [f, setF] = useState({ name: pack?.name ?? '', manufacturer: pack?.manufacturer ?? '', version: pack?.version ?? '', description: pack?.description ?? '' }), [source, setSource] = useState<string>(pack?.source ?? ''), [error, setError] = useState('')
  const [dps, setDps] = useState<number[]>([]), [groups, setGroups] = useState<number[]>([]), [busy, setBusy] = useState(false), set = (k: keyof typeof f) => (v: string) => setF({ ...f, [k]: v })
  const spread = !pack && can(me, 'content.manage')
  const steps: Step[] = [
    { title: 'General', leave: () => { setError(f.name.trim() ? '' : 'Enter a name.'); return !!f.name.trim() }, body: <><Text label="Name" value={f.name} onChange={set('name')} autoFocus /><Text label="Manufacturer" value={f.manufacturer} onChange={set('manufacturer')} /><Text label="Version" value={f.version} onChange={set('version')} /><Text label="Description" value={f.description} onChange={set('description')} />{problem(error)}</> },
    { title: 'Source', leave: () => { setError(busy ? 'Wait until the upload has finished, or cancel it.' : source ? '' : 'Open the folder that holds the files, or send files from this computer.'); return !busy && !!source }, body: <><p>The site server copies everything in this folder into its content library. Keep the folder: Update Content reads it again.</p><SourcePicker value={source} suggested={[f.name.trim(), f.version.trim()].filter(Boolean).join(' ')} onChange={p => { setSource(p); setError('') }} onBusy={setBusy} />{problem(error)}</> },
    ...(spread ? [{ title: 'Distribution', body: <><p>Computers can only download content from a distribution point that has it. You can change this later.</p><Targets dps={dps} groups={groups} setDps={setDps} setGroups={setGroups} /></> } as Step] : []),
    { title: 'Summary', next: pack ? 'Save' : 'Create', leave: async () => { try { await api(pack ? 'PUT' : 'POST', pack ? `/packages/${pack.id}` : '/packages', { ...f, source, dpIds: dps, groupIds: groups }); onDone(); return true } catch (e: any) { setError(e.message); return false } },
      body: <><dl className="props"><dt>Name</dt><dd>{[f.manufacturer, f.name, f.version].filter(Boolean).join(' ')}</dd><dt>Source folder</dt><dd>{source}</dd>{spread && <><dt>Distribute to</dt><dd>{dps.length + groups.length ? `${dps.length} distribution points and ${groups.length} groups` : 'Nowhere yet'}</dd></>}</dl>{problem(error)}</> },
    { title: 'Completion', final: true, next: 'Close', body: <p className="banner ok">{pack ? 'The package was saved.' : 'The package was created. Its files are now being read; follow the progress in the list.'}</p> },
  ]
  return <Dialog title={pack ? `${pack.name} Properties` : 'Create Package Wizard'} wide onClose={onClose} footer={null}><WizardPages steps={steps} onCancel={onClose} onFinish={onClose} busyText="Working…" /></Dialog>
}

interface Login { user: string; password: string; privateKey: string; hostKey: string; port: string; useKey: boolean }
const noLogin: Login = { user: '', password: '', privateKey: '', hostKey: '', port: '', useKey: false }
const loginBody = (l: Login) => ({ user: l.user.trim(), password: l.password, privateKey: l.useKey ? l.privateKey : null, hostKey: l.hostKey || null, port: num(l.port) })
function LoginFields({ linux, login, onChange }: { linux: boolean; login: Login; onChange: (l: Login) => void }) {
  const set = (k: keyof Login) => (v: any) => onChange({ ...login, [k]: v })
  return <>
    <Text label="User name" value={login.user} onChange={set('user')} autoComplete="off" hint={linux ? 'root, or a user that may use sudo.' : 'An administrator of that computer, as DOMAIN\\user or .\\user.'} />
    {linux && <Field label="Sign in with">{id => <select id={id} value={login.useKey ? 'key' : 'password'} onChange={e => set('useKey')(e.target.value === 'key')}><option value="password">Password</option><option value="key">Private key</option></select>}</Field>}
    {linux && login.useKey && <Field label="Private key" hint="OpenSSH or PEM format, without a passphrase.">{id => <textarea id={id} className="command" rows={5} value={login.privateKey} spellCheck={false} onChange={e => set('privateKey')(e.target.value)} />}</Field>}
    <Text label={linux && login.useKey ? 'Password for sudo' : 'Password'} type="password" value={login.password} onChange={set('password')} autoComplete="new-password" hint={linux && login.useKey ? 'Leave empty if sudo asks for none. ' : 'Used for this installation only and never stored.'} />
    <Text label="Port" type="number" value={login.port} onChange={set('port')} hint={linux ? 'Leave empty for 22.' : 'Leave empty for 5985 (Windows Remote Management).'} /></>
}

function InstallResult({ command, linux }: { command: string; linux: boolean }) {
  const [copied, setCopied] = useState(false)
  return <><p>{linux ? 'On the Linux server, run:' : <>On the Windows server, open PowerShell <strong>as administrator</strong> and run:</>}</p><textarea className="command" readOnly rows={9} aria-label="Install command" value={command} onFocus={e => e.target.select()} /><p><button type="button" onClick={async () => { await navigator.clipboard.writeText(command); setCopied(true) }}>{copied ? 'Copied' : 'Copy command'}</button></p><p className="banner">This is shown only once, works once, and expires after one day.</p></>
}

/** Adds a distribution point, or installs an existing one again when "point" is given. */
export function DpWizard({ point, onClose, onDone }: { point?: any } & Done) {
  const [f, setF] = useState({ hostName: point?.hostName ?? '', port: String(point?.port ?? 8644), platform: point?.platform?.startsWith('Linux') ? 'linux' : 'windows', how: 'push', content: '' }), [login, setLogin] = useState(noLogin), [seen, setSeen] = useState<any>(null), [system, setSystem] = useState('')
  const [rules, setRules] = useState({ limit: '', start: '', end: '', days: '30' }), [groups, setGroups] = useState<number[]>([]), [boundaries, setBoundaries] = useState<number[] | null>(null), [error, setError] = useState(''), [command, setCommand] = useState(''), made = useRef<number | null>(point?.id ?? null)
  const [sets] = useList('/dp-groups'), [areas] = useList('/boundary-groups'), linux = f.platform === 'linux', push = f.how === 'push'
  const chosen = boundaries ?? areas.filter(a => a.builtIn).map(a => a.id), set = (k: keyof typeof f) => (v: string) => { setF({ ...f, [k]: v }); if (k === 'platform' || k === 'hostName') { setLogin({ ...login, hostKey: '' }); setSeen(null) } }
  const check = async (l = login) => { setError(''); try { const r = await api('POST', '/remote/check', { platform: f.platform, host: f.hostName.trim(), login: loginBody(l) }); setSystem(r.system); setSeen(null); return true } catch (e: any) { if (e.body?.hostKey) setSeen(e.body.hostKey); else setError(e.message); return false } }
  const steps: Step[] = [
    { title: 'Server', leave: () => { const ok = !!f.hostName.trim() && Number(f.port) > 0; setError(ok ? '' : 'Enter the server name and port.'); return ok }, body: <>{!point && <p>A distribution point keeps copies of your content and hands them to nearby computers. It can be Windows or Linux.</p>}
      {point ? <p>Installs or upgrades the software on <strong>{f.hostName}</strong>. Content already there is kept.</p> : <Text label="Server name" value={f.hostName} onChange={set('hostName')} autoFocus hint="The DNS name or fixed IP address that computers will use." />}
      <Select label="Operating system" value={f.platform} onChange={set('platform')} options={[['windows', 'Windows'], ['linux', 'Linux with systemd']]} /><Select label="Installation" value={f.how} onChange={set('how')} options={[['push', 'Install from here, over the network'], ['command', 'Give me a command to run on the server']]} hint={push ? linux ? 'Uses SSH.' : 'Uses Windows Remote Management, which is on by default on Windows Server.' : undefined} />
      {!point && <Text label="Content port" type="number" value={f.port} onChange={set('port')} hint="Opened in the server's firewall. Computers download from this port." />}<Text label="Content folder" value={f.content} onChange={set('content')} hint={`Leave empty for ${linux ? '/var/lib/opensite-dp/content' : 'C:\\OpenSiteDP'}.${point ? ' Ignored if the server is still joined to this site.' : ''}`} />{problem(error)}</> },
    ...(push ? [{ title: 'Sign-in', next: 'Check and continue', leave: () => check(), body: <><LoginFields linux={linux} login={login} onChange={l => { setLogin(l); setError('') }} />
      {seen && <div className="banner error" role="alert"><p>This server's SSH key is not known yet. Compare the fingerprint with the server before you continue; your password has not been sent.</p><p>{seen.type} <code>SHA256:{seen.fingerprint}</code></p><p>On the server: <code>ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub</code></p><p><button type="button" onClick={() => { setLogin({ ...login, hostKey: seen.fingerprint }); setSeen(null) }}>Trust this key</button></p></div>}{login.hostKey && !seen && <p className="banner">The SSH key SHA256:{login.hostKey.slice(0, 16)}… is accepted for this installation.</p>}{problem(error)}</> } as Step] : []),
    ...(point ? [] : [{ title: 'Transfers', leave: () => { const ok = !rules.start === !rules.end; setError(ok ? '' : 'Choose both hours, or neither.'); return ok }, body: <>{system && push && <p className="banner ok">Signed in to {system}.</p>}<TransferFields value={rules} onChange={setRules} />{problem(error)}</> } as Step,
      { title: 'Groups', body: <><Checks legend="Boundary groups: whose computers use this server" items={areas.map(a => ({ id: a.id, label: a.name, hint: a.description }))} chosen={chosen} onChange={setBoundaries} none="Loading…" /><br /><Checks legend="Distribution point groups: whose content it gets" items={sets.map(g => ({ id: g.id, label: g.name, hint: g.packages.length ? `${g.packages.length} packages` : 'No content' }))} chosen={groups} onChange={setGroups} none="There are no groups yet." /></> } as Step]),
    { title: 'Summary', next: push ? 'Install' : 'Create command', leave: async () => {
      setError('')
      try {
        if (!made.current) made.current = (await api('POST', '/distribution-points', { hostName: f.hostName.trim(), port: Number(f.port), ...rulesBody(rules), groupIds: groups, boundaryGroupIds: chosen })).id
        const r = await api('POST', `/distribution-points/${made.current}/install`, { platform: f.platform, content: f.content, login: push ? loginBody(login) : null })
        setCommand(r.command ?? ''); setLogin(noLogin); onDone(); return true
      } catch (e: any) { setError(e.message); return false }
    }, body: <><dl className="props"><dt>Server</dt><dd>{f.hostName}</dd><dt>System</dt><dd>{push ? system : linux ? 'Linux' : 'Windows'}</dd><dt>Installation</dt><dd>{push ? `From here, as ${login.user}` : 'By hand, with a command'}</dd></dl>{problem(error)}</> },
    { title: 'Completion', final: true, next: 'Close', body: command ? <InstallResult command={command} linux={linux} /> : <InstallProgress id={made.current!} /> },
  ]
  return <Dialog title={point ? `Install ${point.hostName}` : 'Add Distribution Point Wizard'} wide onClose={onClose} footer={null}><WizardPages steps={steps} onCancel={onClose} onFinish={() => { onDone(); onClose() }} busyText="Working…" /></Dialog>
}

const InstallProgress = ({ id }: { id: number }) => <><p>The installation runs on the site server. You can close this window; the log stays on the distribution point's Installation tab.</p><Loaded<any[]> path="/distribution-points" poll={2}>{rows => { const r = rows.find(x => x.id === id); return <><p role="status" className={'banner ' + (r?.status === 'Install failed' ? 'error' : r?.status === 'Online' ? 'ok' : '')}>{r?.status}</p><pre className="log" aria-label="Installation log">{r?.installLog}</pre></> }}</Loaded></>

type Rules = { limit: string; start: string; end: string; days: string }
const rulesBody = (r: Rules) => ({ limitMbps: num(r.limit), hoursStart: num(r.start), hoursEnd: num(r.end), validateDays: Number(r.days) })
function TransferFields({ value: r, onChange }: { value: Rules; onChange: (r: Rules) => void }) {
  const set = (k: keyof Rules) => (v: string) => onChange({ ...r, [k]: v }), list: [string, string][] = Array.from({ length: 24 }, (_, h) => [String(h), hour(h)])
  return <><Text label="Speed limit (Mbit/s)" type="number" value={r.limit} onChange={set('limit')} hint="For copies from the site server. Leave empty for no limit." /><Select label="Transfer from" value={r.start} onChange={v => onChange({ ...r, start: v, end: v ? r.end : '' })} options={[['', 'Any time'], ...list]} hint="In the server's own time zone. A transfer that runs out of time continues the next day." />{r.start && <Select label="Until" value={r.end} onChange={set('end')} options={[['', 'Choose…'], ...list]} />}<Text label="Check content every (days)" type="number" value={r.days} onChange={set('days')} hint="Reads all stored files and replaces damaged parts." /></>
}

export function DpProperties({ point: p, onClose, onDone }: { point: any } & Done) {
  const [rules, setRules] = useState<Rules>({ limit: String(p.limitMbps ?? ''), start: String(p.hoursStart ?? ''), end: String(p.hoursEnd ?? ''), days: String(p.validateDays) }), [pxe, setPxe] = useState<boolean>(p.pxe), [auto, setAuto] = useState<boolean>(p.autoUpgrade), [delay, setDelay] = useState(String(p.pxeDelay)), [groups, setGroups] = useState<number[]>(p.groupIds), [boundaries, setBoundaries] = useState<number[]>(p.boundaryGroupIds), [sets] = useList('/dp-groups'), [areas] = useList('/boundary-groups')
  return <FormDialog title={`${p.hostName} Properties`} onClose={onClose} onSubmit={async () => { await api('PUT', `/distribution-points/${p.id}`, { port: p.port, ...rulesBody(rules), groupIds: groups, boundaryGroupIds: boundaries, pxe, pxeDelay: Number(delay), autoUpgrade: auto }); onDone() }}>
    {p.builtIn ? <p>The site server hands out its own content library, so there are no transfers to set up.</p> : <><TransferFields value={rules} onChange={setRules} /><label className="tick"><input type="checkbox" checked={auto} onChange={e => setAuto(e.target.checked)} /> Upgrade by itself when the site server has a newer version</label><p className="hint">It waits until nothing was downloaded from it for ten minutes, at most a day. If the new version does not start, the earlier one comes back.</p></>}
    <label className="tick"><input type="checkbox" checked={pxe} onChange={e => setPxe(e.target.checked)} /> Start computers from the network (PXE)</label><p className="hint">Works beside your DHCP server without changing it. Only computers with a task sequence deployment get an answer. In other subnets, the router must also forward DHCP requests to this server.</p>
    {pxe && <Text label="Answer after (seconds)" type="number" value={delay} onChange={setDelay} hint="Usually 0. A higher number lets another PXE server answer first." />}
    <Checks legend="Boundary groups" items={areas.map(a => ({ id: a.id, label: a.name }))} chosen={boundaries} onChange={setBoundaries} none="Loading…" /><br /><Checks legend="Distribution point groups" items={sets.map(g => ({ id: g.id, label: g.name }))} chosen={groups} onChange={setGroups} none="There are no groups yet." /></FormDialog>
}

export function DpGroupEditor({ group: g, onClose, onDone }: { group?: any } & Done) {
  const [name, setName] = useState(g?.name ?? ''), [description, setDescription] = useState(g?.description ?? ''), [dps, setDps] = useState<number[]>(g?.dpIds ?? []), [points, error] = useList('/distribution-points')
  return <FormDialog title={g ? `${g.name} Properties` : 'Create Distribution Point Group'} submit={g ? 'OK' : 'Create'} onClose={onClose} onSubmit={async () => { await api(g ? 'PUT' : 'POST', g ? `/dp-groups/${g.id}` : '/dp-groups', { name, description, dpIds: dps }); onDone() }}><Text label="Name" value={name} onChange={setName} autoFocus /><Text label="Description" value={description} onChange={setDescription} /><Checks legend="Members" items={points.map(p => ({ id: p.id, label: p.hostName }))} chosen={dps} onChange={setDps} none="Loading…" /><p className="hint">New members get everything that was distributed to the group. Removed members delete it.</p>{problem(error)}</FormDialog>
}

export function BoundaryGroupEditor({ group: g, onClose, onDone }: { group?: any } & Done) {
  const [f, setF] = useState({ name: g?.name ?? '', description: g?.description ?? '', useDefault: g?.useDefault ?? true, dpIds: (g?.dpIds ?? []) as number[] }), [points, error] = useList('/distribution-points')
  const [ranges, setRanges] = useState((g?.boundaries ?? []).filter((b: any) => b.kind === 'range').map((b: any) => b.value).join('\n')), [adSites, setAdSites] = useState((g?.boundaries ?? []).filter((b: any) => b.kind === 'site').map((b: any) => b.value).join('\n')), lines = (s: string, kind: string) => s.split('\n').map(x => x.trim()).filter(Boolean).map(value => ({ kind, value }))
  return <FormDialog title={g ? `${g.name} Properties` : 'Create Boundary Group'} submit={g ? 'OK' : 'Create'} onClose={onClose} onSubmit={async () => { await api(g ? 'PUT' : 'POST', g ? `/boundary-groups/${g.id}` : '/boundary-groups', { ...f, boundaries: [...lines(ranges, 'range'), ...lines(adSites, 'site')] }); onDone() }}>
    <Text label="Name" value={f.name} onChange={name => setF({ ...f, name })} autoFocus /><Text label="Description" value={f.description} onChange={description => setF({ ...f, description })} />
    {!g?.builtIn && <><Field label="IP addresses" hint="One per line: a subnet such as 192.168.1.0/24, or a range such as 192.168.1.10-192.168.1.99.">{id => <textarea id={id} rows={4} value={ranges} spellCheck={false} onChange={e => setRanges(e.target.value)} />}</Field><Field label="AD sites" hint="Optional. Active Directory site names, one per line.">{id => <textarea id={id} rows={2} value={adSites} spellCheck={false} onChange={e => setAdSites(e.target.value)} />}</Field></>}
    <Checks legend="Distribution points" items={points.map(p => ({ id: p.id, label: p.hostName }))} chosen={f.dpIds} onChange={dpIds => setF({ ...f, dpIds })} none="Loading…" />
    {!g?.builtIn && <label className="tick"><input type="checkbox" checked={f.useDefault} onChange={e => setF({ ...f, useDefault: e.target.checked })} /> If none of these can help, also use the default boundary group</label>}{problem(error)}</FormDialog>
}

export function Locate({ onClose }: { onClose: () => void }) {
  const [address, setAddress] = useState(''), [pack, setPack] = useState(''), [rows, setRows] = useState<any[] | null>(null), [error, setError] = useState(''), [packs] = useList('/packages')
  const go = async () => { setError(''); setRows(null); try { setRows(await api('POST', '/boundary-groups/locate', { address, packageId: num(pack) })) } catch (e: any) { setError(e.message) } }
  return <Dialog title="Which distribution point would a computer use?" onClose={onClose} footer={<button type="button" onClick={onClose}>Close</button>}><form className="body" onSubmit={e => { e.preventDefault(); go() }}><Text label="Computer's IP address" value={address} onChange={setAddress} autoFocus /><Select label="For package" value={pack} onChange={setPack} options={[['', 'Any content'], ...packs.map(p => [String(p.id), `${p.name} ${p.version}`] as [string, string])]} /><p className="line end"><button type="submit" className="primary">Find</button></p>
    {rows && (rows.length ? <ol role="status">{rows.map((r, i) => <li key={r.id}>{i + 1}. <strong>{r.host}</strong> (from {r.groups})</li>)}</ol> : <p className="banner error" role="status">None. {pack ? 'No distribution point in its boundary groups is online and has this package.' : 'No distribution point in its boundary groups is online.'}</p>)}{problem(error)}</form></Dialog>
}

export function ContentSettings({ onClose, onDone }: Done) {
  const [s, setS] = useState<any>(null), [roots, setRoots] = useState(''), [error, setError] = useState('')
  useEffect(() => { api('GET', '/content-settings').then(r => { setS(r); setRoots(r.sourceRoots.join('\n')) }, e => setError(e.message)) }, [])
  return <FormDialog title="Content Sources" onClose={onClose} onSubmit={async () => { await api('PUT', '/content-settings', { sourceRoots: roots.split('\n') }); onDone() }}><p>Packages can use files from these folders on the site server. Anyone who may create packages can read them, so add only folders meant for this.</p>
    {s && <><dl className="props"><dt>Always allowed</dt><dd><code>{s?.uploads}</code></dd></dl><br /><Field label="More folders" hint="One full path per line.">{id => <textarea id={id} rows={4} value={roots} spellCheck={false} onChange={e => setRoots(e.target.value)} />}</Field></>}{problem(error)}</FormDialog>
}

export function PushAgent({ device, onClose, onDone }: { device?: any } & Done) {
  const [hosts, setHosts] = useState<string>(device ? [device.name, device.domain].filter(Boolean).join('.') : ''), [login, setLogin] = useState(noLogin), [replace, setReplace] = useState(false)
  return <FormDialog title="Install Agent Remotely" submit="Install" onClose={onClose} onSubmit={async () => { await api('POST', '/devices/push', { hosts: hosts.split(/[\s,;]+/), allowReplace: replace, login: loginBody(login) }); onDone() }}>
    <p>Installs the agent over Windows Remote Management. Windows Server allows this by default; on Windows 10 and 11 turn it on first, for example with Group Policy. Follow the result under Monitoring &gt; Remote Installations.</p>
    <Field label="Computers" hint="Names or IP addresses, one per line.">{id => <textarea id={id} rows={4} value={hosts} spellCheck={false} onChange={e => setHosts(e.target.value)} />}</Field><LoginFields linux={false} login={login} onChange={setLogin} /><label className="tick"><input type="checkbox" checked={replace} onChange={e => setReplace(e.target.checked)} /> May replace a device that is already enrolled</label></FormDialog>
}
export const Log = ({ text }: { text: string }): ReactNode => <pre className="log">{text || 'Nothing was logged.'}</pre>
