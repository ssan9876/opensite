import { useEffect, useState } from 'react'
import { api, can, Me, when } from './api'
import { Checks, SourcePicker, Targets, useList } from './content'
import { Loaded } from './devices'
import { Dialog, Field, FormDialog, Select, Step, Text, WizardPages } from './ui'

type Done = { onClose: () => void; onDone: () => void }
const problem = (e: string) => e && <p className="banner error" role="alert">{e}</p>
const num = (s: string) => s.trim() ? Number(s) : null
const Tick = ({ label, on, onChange }: { label: string; on: boolean; onChange: (v: boolean) => void }) => <label className="tick"><input type="checkbox" checked={on} onChange={e => onChange(e.target.checked)} /> {label}</label>
const Area = ({ label, value, onChange, rows = 2, hint }: { label: string; value: string; onChange: (v: string) => void; rows?: number; hint?: string }) => <Field label={label} hint={hint}>{id => <textarea id={id} className="command" rows={rows} value={value} spellCheck={false} onChange={e => onChange(e.target.value)} />}</Field>
const codes = (s: string) => s.split(/[\s,;]+/).filter(Boolean).map(Number)
const oneLine = (s: string) => s.replace(/\s*\n\s*/g, ' ')

// ---- Applications ----

interface Detect { kind: string; path: string; name: string | null; test: string; value: string | null; wow64: boolean }
interface Needs { minBuild: number | null; architectures: string[] | null; edition: string | null; minMemoryMb: number | null; minDiskMb: number | null }
interface Type { id?: number; name: string; source: string | null; install: string; uninstall: string | null; timeoutMinutes: number; successCodes: number[]; restartCodes: number[]; detection: Detect[]; needs: Needs; error?: string }
const newType = (n: number): Type => ({ name: `Deployment type ${n}`, source: null, install: '', uninstall: '', timeoutMinutes: 60, successCodes: [0, 1707], restartCodes: [3010, 1641], detection: [], needs: { minBuild: null, architectures: null, edition: null, minMemoryMb: null, minDiskMb: null } })
export const newRule = (): Detect => ({ kind: 'file', path: '', name: null, test: 'exists', value: null, wow64: false })
const describe = (d: Detect) => d.kind === 'script' ? 'PowerShell script finds it' : `${{ file: 'File or folder', registry: 'Registry', msi: 'Product code' }[d.kind]} ${d.path}${d.name ? ` value ${d.name}` : ''} ${d.test === 'exists' ? 'exists' : d.test === 'version' ? `has version ${d.value} or later` : `is "${d.value}"`}`

export function RuleEditor({ rule: r, onChange, onRemove, name }: { rule: Detect; onChange: (r: Detect) => void; onRemove: () => void; name: string }) {
  const set = (x: Partial<Detect>) => onChange({ ...r, ...x })
  return <fieldset className="pick"><legend>{name}</legend>
    <Select label="Look for" value={r.kind} onChange={kind => onChange({ ...newRule(), kind, path: '' })} options={[['file', 'A file or folder'], ['registry', 'A registry key or value'], ['msi', 'A Windows Installer product'], ['script', 'A PowerShell script']]} />
    {r.kind === 'script' ? <Area label="Script" rows={6} value={r.path} onChange={path => set({ path })} hint="Write any text to the output if the application is installed. Write nothing if it is not. It runs as SYSTEM." />
      : <Text label={{ file: 'Path', registry: 'Key', msi: 'Product code' }[r.kind]!} value={r.path} onChange={path => set({ path })} hint={{ file: 'For example %ProgramFiles%\\Contoso\\tool.exe', registry: 'For example HKLM\\SOFTWARE\\Contoso\\Tool', msi: 'For example {12345678-1234-1234-1234-123456789ABC}' }[r.kind]} />}
    {r.kind === 'registry' && <Text label="Value name" value={r.name ?? ''} onChange={name => set({ name })} hint="Leave empty to check only that the key exists." />}
    {r.kind !== 'script' && <Select label="Condition" value={r.test} onChange={test => set({ test, value: test === 'exists' ? null : r.value ?? '' })} options={[['exists', 'It exists'], ['version', 'Its version is at least'], ...(r.kind === 'registry' ? [['equals', 'It is equal to'] as [string, string]] : [])]} />}
    {r.test !== 'exists' && <Text label="Compare with" value={r.value ?? ''} onChange={value => set({ value })} />}
    {r.kind === 'registry' && <Tick label="Look in the 32-bit registry" on={r.wow64} onChange={wow64 => set({ wow64 })} />}
    <p className="line end"><button type="button" className="small" onClick={onRemove}>Remove {name.toLowerCase()}</button></p></fieldset>
}

function TypeEditor({ type, app, onInfo, onClose, onSave }: { type: Type; app: string; onInfo: (i: any) => void; onClose: () => void; onSave: (t: Type) => void }) {
  const [t, setT] = useState<Type>({ ...type, detection: type.detection.length ? type.detection : [newRule()] }), [files, setFiles] = useState(!!type.source || !type.install), [msi, setMsi] = useState<any>(null), [found, setFound] = useState<string[]>([]), [busy, setBusy] = useState(false), [error, setError] = useState('')
  const [ok, setOk] = useState(type.successCodes.join(', ')), [restart, setRestart] = useState(type.restartCodes.join(', ')), set = (x: Partial<Type>) => setT(o => ({ ...o, ...x })), needs = (x: Partial<Needs>) => set({ needs: { ...t.needs, ...x } })
  const rule = (i: number, d: Detect | null) => { setError(''); set({ detection: d ? t.detection.map((x, n) => n === i ? d : x) : t.detection.filter((_, n) => n !== i) }) }
  const use = async (path: string) => {
    try {
      const m = await api('GET', '/sources/msi?path=' + encodeURIComponent(path)); setMsi(m); setError(''); onInfo(m)
      set({ install: `msiexec /i "${m.file}" /qn /norestart`, uninstall: `msiexec /x ${m.productCode} /qn /norestart`, detection: [{ kind: 'msi', path: m.productCode, name: null, test: 'version', value: m.version, wow64: false }] })
    } catch (e: any) { setError(e.message) }
  }
  const steps: Step[] = [
    { title: 'Content', leave: () => { const bad = busy ? 'Wait until the upload has finished, or cancel it.' : !t.name.trim() ? 'Enter a name.' : files && !t.source ? 'Open the folder that holds the files, or send files from this computer.' : ''; setError(bad); return !bad }, body: <><Text label="Name" value={t.name} onChange={name => set({ name })} hint="For example the installer type or language." />
      <Tick label="This installation has files" on={files} onChange={on => { setFiles(on); if (!on) { set({ source: null }); setFound([]) } }} />
      {files && <SourcePicker value={t.source ?? ''} suggested={app || 'Application'} onChange={source => { set({ source }); setError('') }} onBusy={setBusy} onOpen={at => setFound(at.files.map((f: any) => f.name).filter((n: string) => /\.msi$/i.test(n)).map((n: string) => at.path + (at.path.includes('\\') ? '\\' : '/') + n))} />}
      {files && found.slice(0, 5).map(p => <p key={p} className="line">{p.split(/[\\/]/).pop()} can fill in the commands and detection. <button type="button" onClick={() => use(p)}>Use its details</button></p>)}
      {msi && <p className="banner ok" role="status">{msi.name} {msi.version} by {msi.publisher}: the commands and the detection rule were filled in.</p>}{problem(error)}</> },
    { title: 'Commands', leave: () => { setError(t.install.trim() ? '' : 'Enter the installation command.'); return !!t.install.trim() }, body: <><p>Commands run as SYSTEM in the content folder, without a window. They must not ask questions, so use the installer's silent options.</p>
      <Area label="Install" value={t.install} onChange={v => set({ install: oneLine(v) })} hint={'For example setup.exe /S. Put paths with spaces in quotation marks.'} /><Area label="Uninstall" value={t.uninstall ?? ''} onChange={v => set({ uninstall: oneLine(v) })} hint="Optional." />
      <Text label="Longest run time (minutes)" type="number" value={String(t.timeoutMinutes)} onChange={v => set({ timeoutMinutes: Number(v) })} hint="It is stopped after this time. A maintenance window must be at least this long." /><Text label="Success codes" value={ok} onChange={setOk} /><Text label="Restart codes" value={restart} onChange={setRestart} hint="Success, but the computer must restart." />{problem(error)}</> },
    { title: 'Detection', leave: () => { const bad = t.detection.length === 0 || t.detection.some(d => !d.path.trim() || (d.test !== 'exists' && !d.value)); setError(bad ? 'Add at least one rule and fill in every field.' : ''); return !bad }, body: <><p>The agent uses these rules to tell whether the application is installed, before and after running the command. All rules must match.</p>{t.detection.map((d, i) => <RuleEditor key={i} name={`Rule ${i + 1}`} rule={d} onChange={x => rule(i, x)} onRemove={() => rule(i, null)} />)}<p className="line"><button type="button" onClick={() => set({ detection: [...t.detection, newRule()] })}>Add rule</button></p>{problem(error)}</> },
    { title: 'Requirements', next: 'OK', leave: () => { onSave({ ...t, source: files ? t.source : null, successCodes: codes(ok), restartCodes: codes(restart) }); return false }, body: <><p>A computer uses the first deployment type whose requirements it meets. Empty fields do not matter.</p>
      <Select label="Processor" value={t.needs.architectures?.[0] ?? ''} onChange={v => needs({ architectures: v ? [v] : null })} options={[['', 'Any'], ['x64', 'x64'], ['Arm64', 'Arm64']]} /><Select label="Windows" value={t.needs.edition ?? ''} onChange={v => needs({ edition: v || null })} options={[['', 'Any'], ['workstation', 'Windows 10 and 11'], ['server', 'Windows Server']]} />
      <Text label="Earliest Windows build" type="number" value={String(t.needs.minBuild ?? '')} onChange={v => needs({ minBuild: num(v) })} hint="For example 22631 for Windows 11 23H2." /><Text label="Memory (MB)" type="number" value={String(t.needs.minMemoryMb ?? '')} onChange={v => needs({ minMemoryMb: num(v) })} /><Text label="Free disk space (MB)" type="number" value={String(t.needs.minDiskMb ?? '')} onChange={v => needs({ minDiskMb: num(v) })} /></> },
  ]
  return <Dialog title={type.install ? `Deployment Type: ${type.name}` : 'Add Deployment Type'} wide onClose={onClose} footer={null}><WizardPages steps={steps} onCancel={onClose} onFinish={onClose} /></Dialog>
}

export const AppProperties = ({ app, me, onClose, onDone }: { app: any; me: Me } & Done) => {
  const [full, setFull] = useState<any>(null), [error, setError] = useState('')
  useEffect(() => { api('GET', `/applications/${app.id}`).then(setFull, e => setError(e.message)) }, [])
  return full ? <AppWizard app={full} me={me} onClose={onClose} onDone={onDone} /> : <Dialog title={`${app.name} Properties`} onClose={onClose} footer={<button type="button" onClick={onClose}>Cancel</button>}><div className="body">{error ? problem(error) : <p role="status">Loading…</p>}</div></Dialog>
}

export function AppWizard({ app, me, onClose, onDone }: { app?: any; me: Me } & Done) {
  const [f, setF] = useState({ name: app?.name ?? '', publisher: app?.publisher ?? '', version: app?.version ?? '', description: app?.description ?? '' }), set = (k: keyof typeof f) => (v: string) => setF(o => ({ ...o, [k]: v }))
  const [types, setTypes] = useState<Type[]>(app?.types ?? []), [needs, setNeeds] = useState<number[]>(app?.needs ?? []), [old, setOld] = useState<{ app: number; uninstall: boolean }[]>(app?.supersedes ?? []), [dps, setDps] = useState<number[]>([]), [groups, setGroups] = useState<number[]>([])
  const [edit, setEdit] = useState<number | null>(null), [error, setError] = useState(''), [all] = useList('/applications'), others = all.filter(a => a.id !== app?.id).map(a => ({ id: a.id, label: `${a.name} ${a.version}`.trim() }))
  const move = (i: number) => setTypes(types.map((t, n) => n === i - 1 ? types[i] : n === i ? types[i - 1] : t)), spread = !app && can(me, 'content.manage') && types.some(t => t.source)
  const steps: Step[] = [
    { title: 'General', leave: () => { setError(f.name.trim() ? '' : 'Enter a name.'); return !!f.name.trim() }, body: <>{!app && <p>With an .msi file, you can leave this as it is except for the name; the next page can fill it in.</p>}<Text label="Name" value={f.name} onChange={set('name')} autoFocus /><Text label="Publisher" value={f.publisher} onChange={set('publisher')} /><Text label="Version" value={f.version} onChange={set('version')} /><Text label="Description" value={f.description} onChange={set('description')} hint="Shown in Software Center." />{problem(error)}</> },
    { title: 'Deployment types', leave: () => { setError(types.length ? '' : 'Add at least one deployment type.'); return !!types.length }, body: <><p>A deployment type is one way to install the application. With several, a computer uses the first one that fits.</p>
      {types.length > 0 && <table className="plain" aria-label="Deployment types"><thead><tr><th>Name</th><th>Install command</th><th>Detection</th><th /></tr></thead><tbody>{types.map((t, i) => <tr key={i}><td>{t.name}</td><td title={t.install}>{t.install}</td><td title={t.detection.map(describe).join('\n')}>{describe(t.detection[0])}</td><td className="line"><button type="button" className="small" onClick={() => setEdit(i)}>Edit</button>{i > 0 && <button type="button" className="small" aria-label={`Move ${t.name} up`} onClick={() => move(i)}>↑</button>}<button type="button" className="small" onClick={() => setTypes(types.filter((_, n) => n !== i))}>Remove</button></td></tr>)}</tbody></table>}
      <p className="line"><button type="button" onClick={() => { setError(''); setEdit(types.length) }}>Add deployment type…</button></p>{problem(error)}</> },
    { title: 'Relations', body: <><Checks legend="Dependencies: installed first if they are missing" items={others} chosen={needs} onChange={setNeeds} none="There are no other applications." /><br /><Checks legend="Supersedes: older applications that this one replaces" items={others} chosen={old.map(o => o.app)} onChange={ids => setOld(ids.map(id => old.find(o => o.app === id) ?? { app: id, uninstall: false }))} none="There are no other applications." />
      {old.map(o => <Tick key={o.app} label={`Uninstall ${others.find(a => a.id === o.app)?.label ?? 'it'} first`} on={o.uninstall} onChange={uninstall => setOld(old.map(x => x.app === o.app ? { ...x, uninstall } : x))} />)}</> },
    ...(spread ? [{ title: 'Distribution', body: <><p>Computers can only download the files from a distribution point that has them.</p><Targets dps={dps} groups={groups} setDps={setDps} setGroups={setGroups} /></> } as Step] : []),
    { title: 'Summary', next: app ? 'Save' : 'Create', leave: async () => { try { await api(app ? 'PUT' : 'POST', app ? `/applications/${app.id}` : '/applications', { ...f, types, needs, supersedes: old, dpIds: dps, groupIds: groups }); onDone(); return true } catch (e: any) { setError(e.message); return false } },
      body: <><dl className="props"><dt>Application</dt><dd>{[f.publisher, f.name, f.version].filter(Boolean).join(' ')}</dd><dt>Deployment types</dt><dd>{types.map(t => t.name).join(', ')}</dd><dt>Needs</dt><dd>{needs.length || 'Nothing'}</dd><dt>Replaces</dt><dd>{old.length || 'Nothing'}</dd></dl>{app?.usedBy.length > 0 && <p className="banner">Also used by: {app.usedBy.join(', ')}.</p>}{app && <p>Computers with a deployment of this application get the change with their next policy.</p>}{problem(error)}</> },
    { title: 'Completion', final: true, next: 'Close', body: <p className="banner ok">{app ? 'The application was saved.' : 'The application was created. Choose Deploy to send it to a collection.'}</p> },
  ]
  return <><Dialog title={app ? `${app.name} Properties` : 'Create Application Wizard'} wide onClose={onClose} footer={null}><WizardPages steps={steps} onCancel={onClose} onFinish={onClose} busyText="Working…" /></Dialog>
    {edit !== null && <TypeEditor type={types[edit] ?? newType(types.length + 1)} app={[f.name, f.version].filter(Boolean).join(' ')} onInfo={i => setF(o => ({ ...o, name: app ? o.name : i.name ?? o.name, version: i.version ?? o.version, publisher: i.publisher ?? o.publisher }))} onClose={() => setEdit(null)} onSave={t => { setTypes(edit < types.length ? types.map((x, n) => n === edit ? t : x) : [...types, t]); setEdit(null) }} />}</>
}

export const AppTypes = ({ id }: { id: number }) => <Loaded<any> path={`/applications/${id}`}>{a => <>{a.types.map((t: any) => <dl className="props" key={t.id}>{([['Deployment type', t.name], ['Source folder', t.source ?? 'No files'], ['Install', t.install], ['Uninstall', t.uninstall ?? 'None'], ['Detection', t.detection.map(describe).join('; ')], ['Longest run time', `${t.timeoutMinutes} minutes`]] as [string, string][]).map(([k, v]) => <div key={k}><dt>{k}</dt><dd>{v}</dd></div>)}</dl>)}</>}</Loaded>

// ---- Programs of a package ----

export function Programs({ pack, onClose, onDone }: { pack: any } & Done) {
  const [list, setList] = useState<any[] | null>(null), [error, setError] = useState('')
  useEffect(() => { api('GET', `/packages/${pack.id}/programs`).then(r => setList(r.length ? r : [{ name: '', command: '', timeoutMinutes: 60 }]), e => setError(e.message)) }, [])
  const set = (i: number, x: any) => setList(list!.map((p, n) => n === i ? { ...p, ...x } : p))
  return <FormDialog title={`Programs in ${pack.name}`} onClose={onClose} onSubmit={async () => { if (!list) throw new Error('Still loading.'); await api('PUT', `/packages/${pack.id}/programs`, { programs: list }); onDone() }}><p>A program is a command that runs once on each computer, as SYSTEM, in the package's folder. For software that should stay installed, create an application instead.</p>
    {list?.map((p, i) => <fieldset className="pick" key={i}><legend>Program {i + 1}</legend><Text label="Name" value={p.name} onChange={name => set(i, { name })} /><Area label="Command" value={p.command} onChange={v => set(i, { command: oneLine(v) })} /><Text label="Longest run time (minutes)" type="number" value={String(p.timeoutMinutes)} onChange={v => set(i, { timeoutMinutes: Number(v) })} /><p className="line end">{p.deployments > 0 && `Deployed to ${p.deployments} collections. `}<button type="button" className="small" onClick={() => setList(list.filter((_, n) => n !== i))}>Remove</button></p></fieldset>)}
    <p className="line"><button type="button" disabled={!list} onClick={() => setList([...list!, { name: '', command: '', timeoutMinutes: 60 }])}>Add program</button></p>{problem(error)}</FormDialog>
}

// ---- Deployments ----

const local = (d: Date) => new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16)
const Time = ({ label, value, onChange, hint }: { label: string; value: string; onChange: (v: string) => void; hint?: string }) => <Field label={label} hint={hint}>{id => <input id={id} type="datetime-local" value={value} onChange={e => onChange(e.target.value)} />}</Field>

/** Deploys an application or a program, or changes an existing deployment. */
export function DeployWizard({ app, pack, deployment: d, onClose, onDone }: { app?: any; pack?: any; deployment?: any } & Done) {
  const [collections] = useList('/collections'), [programs, setPrograms] = useState<any[]>([]), [program, setProgram] = useState(''), [collection, setCollection] = useState(d ? String(d.collectionId) : ''), [error, setError] = useState('')
  const [uninstall, setUninstall] = useState<boolean>(d?.uninstall ?? false), [required, setRequired] = useState<boolean>(d?.required ?? false), [available, setAvailable] = useState(local(d ? new Date(d.availableAt) : new Date())), [when0, setWhen] = useState(d?.deadline ? 'at' : 'now'), [deadline, setDeadline] = useState(local(d?.deadline ? new Date(d.deadline) : new Date(Date.now() + 86400000)))
  const [o, setO] = useState({ anyTime: d?.anyTime ?? false, restart: d?.restart ?? false, quiet: d?.quiet ?? false, enabled: d?.enabled ?? true }), opt = (k: keyof typeof o) => (v: boolean) => setO({ ...o, [k]: v })
  useEffect(() => { if (pack) api('GET', `/packages/${pack.id}/programs`).then(r => { setPrograms(r); if (r.length === 1) setProgram(String(r[0].id)) }, e => setError(e.message)) }, [])
  const target = collections.find(c => String(c.id) === collection), name = d?.name ?? (app ? `${app.name} ${app.version}`.trim() : `${pack.name}: ${programs.find(p => String(p.id) === program)?.name ?? ''}`), files = app ? app.packages > 0 && !app.targets : pack && !pack.targets
  const start = () => new Date(available), end = () => when0 === 'now' ? new Date(Math.max(Date.now(), start().getTime())) : new Date(deadline)
  const steps: Step[] = [
    ...(d ? [] : [{ title: 'General', leave: () => { const bad = pack && !program ? 'Choose a program. Add one with Programs if the list is empty.' : !collection ? 'Choose a collection.' : ''; setError(bad); return !bad }, body: <><p>Deploys <strong>{app ? `${app.name} ${app.version}` : pack.name}</strong> to every computer in a collection, also to those that join it later.</p>{pack && <Select label="Program" value={program} onChange={setProgram} options={[['', 'Choose…'], ...programs.map(p => [String(p.id), p.name] as [string, string])]} />}
      <Select label="Collection" value={collection} onChange={setCollection} options={[['', 'Choose…'], ...collections.map(c => [String(c.id), `${c.name} (${c.members})`] as [string, string])]} />{files && <p className="banner">The files are not on any distribution point yet. Computers wait until you distribute the content.</p>}{problem(error)}</> } as Step,
      ...(app ? [{ title: 'Purpose', body: <><Select label="Action" value={uninstall ? 'uninstall' : 'install'} onChange={v => { setUninstall(v === 'uninstall'); if (v === 'uninstall') setRequired(true) }} options={[['install', 'Install'], ['uninstall', 'Uninstall']]} />{!uninstall && <Select label="Purpose" value={required ? 'required' : 'available'} onChange={v => setRequired(v === 'required')} options={[['available', 'Available: people install it from Software Center'], ['required', 'Required: installs by itself at the deadline']]} />}</> } as Step]
        : [{ title: 'Purpose', body: <Select label="Purpose" value={required ? 'required' : 'available'} onChange={v => setRequired(v === 'required')} options={[['available', 'Available: people run it from Software Center'], ['required', 'Required: runs by itself at the deadline']]} /> } as Step])]),
    { title: 'Schedule', leave: () => { const bad = isNaN(start().getTime()) || (required && isNaN(end().getTime())) ? 'Enter a date and time.' : required && end() < start() ? 'The deadline cannot be before the time it becomes available.' : ''; setError(bad); return !bad }, body: <>{d && !uninstall && <Select label="Purpose" value={required ? 'required' : 'available'} onChange={v => setRequired(v === 'required')} options={[['available', 'Available'], ['required', 'Required']]} />}
      <Time label="Available from" value={available} onChange={setAvailable} hint="Times are in this browser's time zone." />{required && <><Select label="Deadline" value={when0} onChange={setWhen} options={[['now', 'As soon as possible'], ['at', 'At a certain time']]} />{when0 === 'at' && <Time label="Installs at" value={deadline} onChange={setDeadline} />}</>}{problem(error)}</> },
    { title: 'Experience', body: <>{required && <><Tick label="May run outside maintenance windows" on={o.anyTime} onChange={opt('anyTime')} /><Tick label="Restart the computer if the software needs it" on={o.restart} onChange={opt('restart')} /><p className="hint">People see a countdown before the restart. Its length is in Client Settings. Without this option, they are only asked to restart.</p></>}<Tick label="Show no notifications" on={o.quiet} onChange={opt('quiet')} />{d && <Tick label="This deployment is active" on={o.enabled} onChange={opt('enabled')} />}</> },
    { title: 'Summary', next: d ? 'Save' : 'Deploy', leave: async () => { try { await api(d ? 'PUT' : 'POST', d ? `/deployments/${d.id}` : '/deployments', { appId: app?.id, programId: num(program), collectionId: Number(collection), uninstall, required, availableAt: start(), deadline: required ? end() : null, ...o }); onDone(); return true } catch (e: any) { setError(e.message); return false } },
      body: <><dl className="props"><dt>Software</dt><dd>{name}</dd><dt>Collection</dt><dd>{target?.name}, <strong>{target?.members === 1 ? '1 computer' : `${target?.members} computers`} now</strong></dd><dt>Action</dt><dd>{uninstall ? 'Uninstall' : pack ? 'Run' : 'Install'}, {required ? 'required' : 'available'}</dd><dt>Available from</dt><dd>{when(start().toISOString())}</dd>{required && <><dt>Deadline</dt><dd>{when0 === 'now' ? 'As soon as possible' : when(end().toISOString())}</dd></>}</dl>{required && o.enabled && <p className="banner">This runs on these computers without asking anyone.</p>}{problem(error)}</> },
    { title: 'Completion', final: true, next: 'Close', body: <p className="banner ok">{d ? 'The deployment was saved.' : 'The deployment was created. Connected computers get it now, others at their next check-in. Follow it under Monitoring > Deployments.'}</p> },
  ]
  return <Dialog title={d ? `${d.name} Deployment` : 'Deploy Software Wizard'} wide onClose={onClose} footer={null}><WizardPages steps={steps} onCancel={onClose} onFinish={onClose} busyText="Working…" /></Dialog>
}

const Results = ({ path, label, none }: { path: string; label: string; none: string }) => <Loaded<any[]> path={path} poll={3}>{rows => rows.length ? <table className="plain" aria-label={label}><thead><tr><th>{label}</th><th>Status</th><th>Code</th><th>Last change</th><th>Message</th></tr></thead><tbody>{rows.map(r => <tr key={r.id}><td>{r.name}</td><td>{r.state}</td><td>{r.code}</td><td>{r.changedAt ? when(r.changedAt) : ''}</td><td title={r.message}>{r.message}</td></tr>)}</tbody></table> : <p className="empty">{none}</p>}</Loaded>
export const DeploymentDevices = ({ id }: { id: number }) => <Results path={`/deployments/${id}/devices`} label="Device" none="The collection has no members." />
export const DeviceDeployments = ({ id }: { id: number }) => <Results path={`/devices/${id}/deployments`} label="Deployment" none="Nothing is deployed to this device." />

// ---- Maintenance windows ----

const days = ['Sunday', 'Monday', 'Tuesday', 'Wednesday', 'Thursday', 'Friday', 'Saturday'], clock = (m: number) => `${String(Math.floor(m / 60)).padStart(2, '0')}:${String(m % 60).padStart(2, '0')}`
export const WindowList = ({ id }: { id: number }) => <Loaded<any[]> path={`/collections/${id}/windows`}>{rows => rows.length ? <dl className="props">{rows.map(w => <div key={w.id}><dt>{w.name}</dt><dd>{w.days === 127 ? 'Every day' : days.filter((_, n) => w.days & 1 << n).join(', ')} at {clock(w.startMinute)} for {w.minutes} minutes</dd></div>)}</dl> : <p className="empty">No maintenance windows. Required software runs at its deadline, whatever the time.</p>}</Loaded>
export function WindowsEditor({ collection, onClose, onDone }: { collection: any } & Done) {
  const [list, setList] = useState<any[] | null>(null), [error, setError] = useState(''), set = (i: number, x: any) => setList(list!.map((w, n) => n === i ? { ...w, ...x } : w)), fresh = { name: 'Night', days: 127, startMinute: 1320, minutes: 360 }
  useEffect(() => { api('GET', `/collections/${collection.id}/windows`).then(setList, e => setError(e.message)) }, [])
  return <FormDialog title={`Maintenance Windows of ${collection.name}`} onClose={onClose} onSubmit={async () => { if (!list) throw new Error('Still loading.'); await api('PUT', `/collections/${collection.id}/windows`, { windows: list }); onDone() }}><p>If a computer has any maintenance window, required software and restarts wait for one that is long enough. A computer uses the windows of all its collections. Times are the computer's own.</p>
    {list?.map((w, i) => <fieldset className="pick" key={i}><legend>Window {i + 1}</legend><Text label="Name" value={w.name} onChange={name => set(i, { name })} /><Field label="Starts at">{id => <input id={id} type="time" value={clock(w.startMinute)} onChange={e => { const [h, m] = e.target.value.split(':').map(Number); if (!isNaN(h + m)) set(i, { startMinute: h * 60 + m }) }} />}</Field><Text label="Length (minutes)" type="number" value={String(w.minutes)} onChange={v => set(i, { minutes: Number(v) })} />
      <div className="line">{days.map((d, n) => <Tick key={d} label={d.slice(0, 3)} on={!!(w.days & 1 << n)} onChange={() => set(i, { days: w.days ^ 1 << n })} />)}</div><p className="line end"><button type="button" className="small" onClick={() => setList(list.filter((_, n) => n !== i))}>Remove</button></p></fieldset>)}
    <p className="line"><button type="button" disabled={!list} onClick={() => setList([...list!, fresh])}>Add window</button></p>{problem(error)}</FormDialog>
}
