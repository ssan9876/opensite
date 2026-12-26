import { useEffect, useState } from 'react'
import { api, can, Me, when } from './api'
import { Checks, Log, size, SourcePicker, Targets, useList } from './content'
import { Loaded } from './devices'
import { Dialog, FormDialog, Select, Step, Text, WizardPages } from './ui'

type Done = { onClose: () => void; onDone: () => void }
const problem = (e: string) => e && <p className="banner error" role="alert">{e}</p>
const Tick = ({ label, on, onChange }: { label: string; on: boolean; onChange: (v: boolean) => void }) => <label className="tick"><input type="checkbox" checked={on} onChange={e => onChange(e.target.checked)} /> {label}</label>
const computers = (n?: number) => n === 1 ? '1 computer' : `${n ?? 0} computers`

// ---- Images ----

export const Editions = ({ list }: { list: any[] }) => list.length ? <table className="plain" aria-label="Editions"><thead><tr><th>Number</th><th>Name</th><th>Edition</th><th>Version</th><th>Architecture</th><th>Languages</th><th>Size on disk</th></tr></thead><tbody>
  {list.map(e => <tr key={e.index}><td>{e.index}</td><td>{e.name}</td><td>{e.edition}</td><td>{e.version}</td><td>{e.architecture}</td><td>{e.languages.join(', ')}</td><td>{size(e.size)}</td></tr>)}</tbody></table> : <p className="empty">The file has not been read yet.</p>

const slash = (p: string) => p.includes('\\') ? '\\' : '/'
/** Imports a .wim, .esd or Windows ISO file, or points an existing image to another file. */
export function ImageWizard({ kind, image, me, onClose, onDone }: { kind: 'os' | 'boot'; image?: any; me: Me } & Done) {
  const [name, setName] = useState<string>(image?.name ?? ''), [description, setDescription] = useState<string>(image?.description ?? ''), [folder, setFolder] = useState<string>(image ? image.source.slice(0, image.source.lastIndexOf(slash(image.source))) : ''), [files, setFiles] = useState<string[]>([]), [file, setFile] = useState<string>(image?.source.split(/[\\/]/).pop() ?? '')
  const [inside, setInside] = useState<any[]>([]), [inner, setInner] = useState<string>(image?.inner ?? ''), [index, setIndex] = useState(String(image?.bootIndex ?? 1)), [busy, setBusy] = useState(false), [error, setError] = useState(''), [dps, setDps] = useState<number[]>([]), [groups, setGroups] = useState<number[]>([])
  const path = folder + slash(folder) + file, spread = !image && can(me, 'content.manage'), chosen = inside.find(i => i.inner === inner) ?? inside[0], boot = kind === 'boot'
  const look = async () => {
    if (!file || !files.includes(file)) { setError('Open the folder that holds the image file and choose it.'); return false }
    try {
      const r: any[] = await api('GET', '/image-source?path=' + encodeURIComponent(path)); setInside(r); setError('')
      const best = r.find(i => i.inner === inner) ?? r.find(i => i.inner.endsWith('boot.wim') === boot) ?? r[0]; setInner(best.inner)
      if (!image) setIndex(String(boot ? best.editions[0]?.index ?? 1 : 1))
      return true
    } catch (e: any) { setError(e.message); return false }
  }
  const steps: Step[] = [
    { title: 'General', leave: () => { setError(name.trim() ? '' : 'Enter a name.'); return !!name.trim() }, body: <><p>{boot ? 'A boot image is a Windows PE that computers start from the network. Use winpe.wim from the Windows ADK, or boot.wim from a Windows ISO. OpenSite adds its own part when a computer starts, so the file is never changed.' : 'Import install.wim or an ISO file from Microsoft. OpenSite contains no Windows; you need your own media and licenses.'}</p><Text label="Name" value={name} onChange={setName} autoFocus /><Text label="Description" value={description} onChange={setDescription} />{problem(error)}</> },
    { title: 'Source', leave: () => busy ? (setError('Wait until the upload has finished, or cancel it.'), false) : look(), body: <><SourcePicker value={folder} suggested={name.trim()} onBusy={setBusy} onChange={setFolder} onOpen={at => { const l = at.files.map((f: any) => f.name).filter((n: string) => /\.(wim|esd|iso)$/i.test(n)); setFiles(l); setError(''); setFile(old => l.includes(old) ? old : l.length === 1 ? l[0] : '') }} /><Select label="Image file" value={file} onChange={v => { setFile(v); setError('') }} options={[['', files.length ? 'Choose…' : 'No .wim, .esd or .iso file here'], ...files.map(f => [f, f] as [string, string])]} />{problem(error)}</> },
    { title: 'Image', body: <>{inside.length > 1 && <Select label="File in the ISO" value={inner} onChange={v => { setInner(v); setIndex('1') }} options={inside.map(i => [i.inner, `${i.inner} (${size(i.size)})`])} />}{boot && chosen && <Select label="Start this image" value={index} onChange={setIndex} options={chosen.editions.map((e: any) => [String(e.index), `${e.index}: ${e.name}`])} hint="In boot.wim from a Windows ISO, number 1 is plain Windows PE. That is the right one." />}{chosen && <Editions list={chosen.editions} />}{!boot && chosen && <p className="hint">All of these are kept. A task sequence chooses one.</p>}</> },
    ...(spread ? [{ title: 'Distribution', body: <><p>{boot ? 'A distribution point can only start computers with boot images that it has.' : 'Computers download the image from a distribution point that has it.'}</p><Targets dps={dps} groups={groups} setDps={setDps} setGroups={setGroups} /></> } as Step] : []),
    { title: 'Summary', next: image ? 'Save' : 'Import', leave: async () => { try { await api(image ? 'PUT' : 'POST', `/images/${kind}${image ? `/${image.id}` : ''}`, { name, description, source: path, inner, bootIndex: boot ? Number(index) : null, dpIds: dps, groupIds: groups }); onDone(); return true } catch (e: any) { setError(e.message); return false } },
      body: <><dl className="props"><dt>Name</dt><dd>{name}</dd><dt>File</dt><dd>{path}{inner && ` > ${inner}`}</dd><dt>Size</dt><dd>{size(chosen?.size)}</dd></dl>{problem(error)}</> },
    { title: 'Completion', final: true, next: 'Close', body: <p className="banner ok">{image ? 'The image was saved.' : 'The image was added. It is now being copied into the content library; follow the progress in the list.'}</p> },
  ]
  return <Dialog title={image ? `${image.name} Properties` : boot ? 'Add Boot Image Wizard' : 'Add Operating System Image Wizard'} wide onClose={onClose} footer={null}><WizardPages steps={steps} onCancel={onClose} onFinish={onClose} busyText="Working…" /></Dialog>
}

// ---- Task sequences ----

interface OsdStep { id: string; type: string; name: string; disabled?: boolean; continueOnError?: boolean; condition?: any; settings?: Record<string, string>; children?: OsdStep[] }
const flat = (s: OsdStep[]): OsdStep[] => s.flatMap(x => [x, ...flat(x.children ?? [])])
const ids = ['install', 'disk', 'image', 'windows', 'agent', 'configure', 'domain', 'apps']
/** True if the wizard can show everything that is in the sequence. */
const simple = (steps: OsdStep[]) => flat(steps).every(s => ids.includes(s.id) && !s.condition && !s.disabled && !s.continueOnError)

export const SequenceProperties = ({ sequence, onClose, onDone }: { sequence: any } & Done) => {
  const [full, setFull] = useState<any>(null), [error, setError] = useState('')
  useEffect(() => { api('GET', `/task-sequences/${sequence.id}`).then(r => simple(r.steps) ? setFull(r) : setError('This task sequence has steps that the wizard cannot show. The full editor comes in phase 6.'), e => setError(e.message)) }, [])
  return full ? <SequenceWizard sequence={full} onClose={onClose} onDone={onDone} /> : <Dialog title={`${sequence.name} Properties`} onClose={onClose} footer={<button type="button" onClick={onClose}>Close</button>}><div className="body">{error ? problem(error) : <p role="status">Loading…</p>}</div></Dialog>
}

export function SequenceWizard({ sequence: q, onClose, onDone }: { sequence?: any } & Done) {
  const old = (id: string) => flat(q?.steps ?? []).find(s => s.id === id)?.settings ?? {}, has = (k: string) => !!q?.secrets.includes(k)
  const [boots] = useList('/images/boot'), [images] = useList('/images/os'), [apps] = useList('/applications'), [error, setError] = useState('')
  const [f, setF] = useState({
    name: q?.name ?? '', description: q?.description ?? '', boot: q ? String(q.bootImageId) : '', image: old('image').image ?? '', index: old('image').index ?? '', disk: old('disk').disk ?? '',
    computerName: old('windows').computerName ?? (q ? '' : 'PC-%SerialNumber%'), organization: old('windows').organization ?? '', timeZone: old('windows').timeZone ?? (q ? '' : 'UTC'), language: old('windows').language ?? (q ? '' : 'en-US'), keyboard: old('windows').keyboard ?? '', key: '', password: '', noKey: false,
    join: old('domain').domain ? 'domain' : 'workgroup', domain: old('domain').domain ?? '', ou: old('domain').ou ?? '', user: old('domain').user ?? '', domainPassword: ''
  }), set = (k: keyof typeof f) => (v: any) => { setF(o => ({ ...o, [k]: v })); setError('') }
  const [chosen, setChosen] = useState<number[]>((old('apps').apps ?? '').split(',').filter(Boolean).map(Number))
  const image = images.find(i => String(i.id) === f.image), check = (bad: string) => { setError(bad); return !bad }, domain = f.join === 'domain'
  const move = (i: number) => setChosen(chosen.map((a, n) => n === i - 1 ? chosen[i] : n === i ? chosen[i - 1] : a))
  const build = (): OsdStep[] => {
    const some = (o: Record<string, string>) => Object.fromEntries(Object.entries(o).filter(([, v]) => v.trim()).map(([k, v]) => [k, v.trim()]))
    const later: OsdStep[] = [...(domain ? [{ id: 'domain', type: 'join-domain', name: 'Join Domain', settings: some({ domain: f.domain, ou: f.ou, user: f.user }) }] : []), ...(chosen.length ? [{ id: 'apps', type: 'install-application', name: 'Install Applications', settings: { apps: chosen.join(',') } }] : [])]
    return [{ id: 'install', type: 'group', name: 'Install Operating System', children: [
      { id: 'disk', type: 'partition-disk', name: 'Partition Disk', settings: some({ disk: f.disk }) }, { id: 'image', type: 'apply-image', name: 'Apply Operating System', settings: { image: f.image, index: f.index } },
      { id: 'windows', type: 'windows-settings', name: 'Apply Windows Settings', settings: some({ computerName: f.computerName, organization: f.organization, timeZone: f.timeZone, language: f.language, keyboard: f.keyboard }) }, { id: 'agent', type: 'setup-agent', name: 'Setup Windows and Agent' }] },
      ...(later.length ? [{ id: 'configure', type: 'group', name: 'Configure', children: later }] : [])]
  }
  const save = async () => {
    const secrets: Record<string, string> = {}
    if (f.password) secrets['windows/adminPassword'] = f.password
    if (f.key.trim()) secrets['windows/productKey'] = f.key.trim().toUpperCase(); else if (f.noKey) secrets['windows/productKey'] = ''
    if (domain && f.domainPassword) secrets['domain/password'] = f.domainPassword
    try { await api(q ? 'PUT' : 'POST', q ? `/task-sequences/${q.id}` : '/task-sequences', { name: f.name, description: f.description, bootImageId: Number(f.boot), steps: build(), secrets }); onDone(); return true } catch (e: any) { return check(e.message) }
  }
  const steps: Step[] = [
    { title: 'General', leave: () => check(!f.name.trim() ? 'Enter a name.' : !f.boot ? 'Choose a boot image. Add one under Boot Images if the list is empty.' : ''), body: <><Text label="Name" value={f.name} onChange={set('name')} autoFocus hint="Shown on the computer when it starts from the network." /><Text label="Description" value={f.description} onChange={set('description')} /><Select label="Boot image" value={f.boot} onChange={set('boot')} options={[['', 'Choose…'], ...boots.map(b => [String(b.id), b.name] as [string, string])]} />{problem(error)}</> },
    { title: 'Install Windows', leave: () => check(!f.image || !f.index ? 'Choose an image and an edition.' : ''), body: <><Select label="Image" value={f.image} onChange={v => { const i = images.find(x => String(x.id) === v); setF({ ...f, image: v, index: i?.editions.length === 1 ? String(i.editions[0].index) : '' }); setError('') }} options={[['', 'Choose…'], ...images.map(i => [String(i.id), i.name] as [string, string])]} />
      <Select label="Edition" value={f.index} onChange={set('index')} options={[['', image && !image.editions.length ? 'The image is still being read' : 'Choose…'], ...(image?.editions ?? []).map((e: any) => [String(e.index), `${e.index}: ${e.name}`] as [string, string])]} />
      <Text label="Product key" value={f.key} onChange={set('key')} autoComplete="off" hint={has('windows/productKey') ? 'A key is saved. Leave this empty to keep it.' : 'Leave empty for evaluation media, volume activation, or a key in the firmware.'} />{has('windows/productKey') && !f.key && <Tick label="Remove the saved key" on={f.noKey} onChange={set('noKey')} />}
      <Text label="Disk number" value={f.disk} onChange={set('disk')} hint="Leave empty for the first internal disk of at least 30 GB. Everything on it is erased." />{problem(error)}</> },
    { title: 'Windows settings', leave: () => check(!f.password && !has('windows/adminPassword') && !domain ? 'Enter an administrator password. Without one, nobody can sign in unless the computer joins a domain; you can choose that on the next page, but a password is safer.' : ''), body: <><Text label="Computer name" value={f.computerName} onChange={set('computerName')} hint="May contain %SerialNumber%, %MacAddress%, %Model% or %ComputerName%, the name the site knows. Shortened to 15 characters. Empty keeps the known name." />
      <Text label="Administrator password" type="password" value={f.password} onChange={set('password')} autoComplete="new-password" hint={has('windows/adminPassword') ? 'A password is saved. Leave this empty to keep it.' : 'For the built-in local administrator. At least 8 characters. Stored encrypted.'} />
      <Text label="Organization" value={f.organization} onChange={set('organization')} /><Text label="Time zone" value={f.timeZone} onChange={set('timeZone')} hint="Windows' own name, such as UTC or Pacific Standard Time. Run tzutil /l to see them all." /><Text label="Region" value={f.language} onChange={set('language')} hint="Such as en-US. Formats and, unless you enter one, the keyboard." /><Text label="Keyboard" value={f.keyboard} onChange={set('keyboard')} hint="Optional, such as de-DE." />{problem(error)}</> },
    { title: 'Network', leave: () => check(domain && (!f.domain.trim() || !f.user.trim() || (!f.domainPassword && !has('domain/password'))) ? 'Enter the domain, an account and its password.' : ''), body: <><Select label="Join" value={f.join} onChange={set('join')} options={[['workgroup', 'No domain'], ['domain', 'An Active Directory domain']]} />{domain && <><Text label="Domain" value={f.domain} onChange={set('domain')} hint="Its DNS name, such as corp.example.com." /><Text label="Organizational unit" value={f.ou} onChange={set('ou')} hint="Optional, such as OU=Clients,DC=corp,DC=example,DC=com." /><Text label="Account" value={f.user} onChange={set('user')} autoComplete="off" hint="Use an account that may do nothing but join computers. The computer being installed gets to see its password." /><Text label="Password" type="password" value={f.domainPassword} onChange={set('domainPassword')} autoComplete="new-password" hint={has('domain/password') ? 'A password is saved. Leave this empty to keep it.' : undefined} /></>}{problem(error)}</> },
    { title: 'Applications', body: <><Checks legend="Install these applications" items={apps.map(a => ({ id: a.id, label: `${a.name} ${a.version}`.trim(), hint: a.packages && !a.targets ? 'Its files are not on a distribution point yet.' : undefined }))} chosen={chosen} onChange={setChosen} none="There are no applications yet." />{chosen.length > 1 && <><p>They are installed in this order:</p><ol>{chosen.map((id, i) => <li key={id} className="line">{i + 1}. {apps.find(a => a.id === id)?.name}{i > 0 && <button type="button" className="small" aria-label={`Move ${apps.find(a => a.id === id)?.name} up`} onClick={() => move(i)}>↑</button>}</li>)}</ol></>}</> },
    { title: 'Summary', next: q ? 'Save' : 'Create', leave: save, body: <><StepList steps={build()} />{problem(error)}</> },
    { title: 'Completion', final: true, next: 'Close', body: <p className="banner ok">{q ? 'The task sequence was saved. Computers that already started it go on with the version they have.' : 'The task sequence was created. Choose Deploy to offer it to computers.'}</p> },
  ]
  return <Dialog title={q ? `${q.name} Properties` : 'Create Task Sequence Wizard'} wide onClose={onClose} footer={null}><WizardPages steps={steps} onCancel={onClose} onFinish={onClose} busyText="Working…" /></Dialog>
}

const kinds: Record<string, string> = { group: 'Group', 'run-command': 'Run Command Line', 'run-powershell': 'Run PowerShell Script', 'set-variable': 'Set Variable', restart: 'Restart Computer', 'partition-disk': 'Format and Partition Disk', 'apply-image': 'Apply Operating System Image', 'windows-settings': 'Apply Windows Settings', 'setup-agent': 'Setup Windows and Agent', 'install-application': 'Install Application', 'install-package': 'Install Package', 'join-domain': 'Join Domain' }
const rows = (s: OsdStep[], depth = 0): { s: OsdStep; depth: number }[] => s.flatMap(x => [{ s: x, depth }, ...rows(x.children ?? [], depth + 1)])
const StepList = ({ steps }: { steps: OsdStep[] }) => <table className="plain" aria-label="Steps"><thead><tr><th>Step</th><th>Type</th><th>Options</th></tr></thead><tbody>{rows(steps).map(({ s, depth }) => <tr key={s.id}><td style={{ paddingLeft: 8 + depth * 18 }}>{s.type === 'group' ? <strong>{s.name}</strong> : s.name}</td><td>{kinds[s.type] ?? s.type}</td><td>{[s.disabled && 'Off', s.condition && 'Has a condition', s.continueOnError && 'Continues on error'].filter(Boolean).join(', ')}</td></tr>)}</tbody></table>
export const SequenceSteps = ({ id }: { id: number }) => <Loaded<any> path={`/task-sequences/${id}`}>{q => <>{q.missing.length > 0 && <p className="banner">Not on any distribution point yet: {q.missing.join(', ')}. Computers cannot finish this sequence until you distribute them.</p>}<StepList steps={q.steps} /></>}</Loaded>

// ---- Deployment ----

const local = (d: Date) => new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16)

/** The last stop before computers are erased, so a required deployment has to be confirmed with the number of computers. */
export function DeploySequence({ sequence, deployment: d, onClose, onDone }: { sequence?: any; deployment?: any } & Done) {
  const [collections] = useList('/collections'), [collection, setCollection] = useState(d ? String(d.collectionId) : ''), [required, setRequired] = useState<boolean>(d?.required ?? false), [available, setAvailable] = useState(local(d ? new Date(d.availableAt) : new Date())), [enabled, setEnabled] = useState<boolean>(d?.enabled ?? true)
  const [impact, setImpact] = useState<any>(null), [typed, setTyped] = useState(''), [error, setError] = useState('')
  const load = async () => { try { setImpact(await api('GET', `/osd-impact/${collection}`)); setTyped(''); setError(''); return true } catch (e: any) { setError(e.message); return false } }
  const name = d?.name ?? sequence.name, target = collections.find(c => String(c.id) === collection), risky = required && enabled
  const steps: Step[] = [
    { title: 'General', leave: () => collection ? load() : (setError('Choose a collection.'), false), body: <><p>Offers <strong>{name}</strong> to computers in a collection when they start from the network. It <strong>erases the disk</strong> of every computer that runs it.</p>
      {d ? <p>Collection: <strong>{d.collection}</strong></p> : <Select label="Collection" value={collection} onChange={v => { setCollection(v); setError('') }} options={[['', 'Choose…'], ...collections.map(c => [String(c.id), c.unknown ? c.name : `${c.name} (${c.members})`] as [string, string])]} />}{problem(error)}</> },
    { title: 'Settings', leave: () => { const bad = isNaN(new Date(available).getTime()) ? 'Enter a date and time.' : ''; setError(bad); return !bad }, body: <>{impact?.unknown ? <p className="banner">Computers that the site does not know can choose this. That also needs "Offer to unknown computers" in the deployment settings, where you can set a password.</p>
      : <Select label="Purpose" value={required ? 'required' : 'available'} onChange={v => setRequired(v === 'required')} options={[['available', 'Available: somebody at the computer chooses it'], ['required', 'Required: starts without asking, once per computer']]} />}
      <Text label="Available from" type="datetime-local" value={available} onChange={setAvailable} />{d && <Tick label="This deployment is active" on={enabled} onChange={setEnabled} />}{problem(error)}</> },
    { title: 'Summary', next: d ? 'Save' : 'Deploy', leave: async () => {
      if (risky && Number(typed) !== impact.devices) { setError(`Enter ${impact.devices} to confirm.`); return false }
      try { await api(d ? 'PUT' : 'POST', d ? `/osd-deployments/${d.id}` : '/osd-deployments', { sequenceId: sequence?.id, collectionId: Number(collection), required, availableAt: new Date(available), enabled, confirmDevices: risky ? Number(typed) : null }); onDone(); return true }
      catch (e: any) { if (e.status === 409 && e.body?.devices !== undefined) await load(); setError(e.message); return false }
    }, body: <><dl className="props"><dt>Task sequence</dt><dd>{name}</dd><dt>Collection</dt><dd>{d?.collection ?? target?.name}{impact && !impact.unknown && <>, <strong>{computers(impact.devices)} now</strong></>}</dd><dt>Purpose</dt><dd>{required ? 'Required' : 'Available'}{!enabled && ', switched off'}</dd><dt>Available from</dt><dd>{when(new Date(available).toISOString())}</dd></dl>
      {impact?.isProtected > 0 && <p>{computers(impact.isProtected)} in this collection {impact.isProtected === 1 ? 'is' : 'are'} protected and will never be offered this.</p>}
      {impact?.names.length > 0 && <p className="line">{impact.names.join(', ')}{impact.devices > impact.names.length && ` and ${impact.devices - impact.names.length} more`}</p>}
      {risky && impact && <><p className="banner error"><strong>{computers(impact.devices)} will be erased</strong> the next time {impact.devices === 1 ? 'it starts' : 'they start'} from the network, without asking anyone. Computers that join the collection later are erased as well.</p><Text label="Type the number of computers to confirm" value={typed} onChange={setTyped} autoComplete="off" /></>}{problem(error)}</> },
    { title: 'Completion', final: true, next: 'Close', body: <p className="banner ok">{d ? 'The deployment was saved.' : 'The deployment was created. Start the computers from the network, then follow them under Monitoring > Operating System Deployments.'}</p> },
  ]
  return <Dialog title={d ? `${d.name} Deployment` : 'Deploy Task Sequence Wizard'} wide onClose={onClose} footer={null}><WizardPages steps={steps} onCancel={onClose} onFinish={onClose} busyText="Working…" /></Dialog>
}

export function OsdSettings({ onClose, onDone }: Done) {
  const [s, setS] = useState<any>(null), [password, setPassword] = useState(''), [clear, setClear] = useState(false), [error, setError] = useState(''), set = (k: string) => (v: any) => setS({ ...s, [k]: v })
  useEffect(() => { api('GET', '/osd-settings').then(setS, e => setError(e.message)) }, [])
  return <FormDialog title="Operating System Deployment Settings" onClose={onClose} onSubmit={async () => { if (!s) throw new Error('Still loading.'); await api('PUT', '/osd-settings', { ...s, maxRequired: Number(s.maxRequired), runHours: Number(s.runHours), password: password || (clear ? '' : null) }); onDone() }}>
    {s && <><Tick label="Offer to unknown computers" on={s.unknownComputers} onChange={set('unknownComputers')} /><p className="hint">Also needs a deployment to the collection All Unknown Computers.</p>
      <Text label="Password" type="password" value={password} onChange={setPassword} autoComplete="new-password" hint={s.hasPassword ? 'A password is set. Leave this empty to keep it.' : 'Optional. Asked on every computer that starts from the network, also for required deployments, which then no longer run unattended.'} />{s.hasPassword && !password && <Tick label="Remove the password" on={clear} onChange={setClear} />}
      {s.unknownComputers && !password && (!s.hasPassword || clear) && <p className="banner">Without a password, anyone on the network can start these task sequences.</p>}
      <Text label="Most computers in a required deployment" type="number" value={String(s.maxRequired)} onChange={set('maxRequired')} hint="A guard against choosing the wrong collection." /><Text label="Longest run (hours)" type="number" value={String(s.runHours)} onChange={set('runHours')} hint="After this, a computer that stopped reporting counts as failed." />
      <Tick label="Allow a command prompt after a failure" on={s.commandPrompt} onChange={set('commandPrompt')} /><p className="hint">Useful while testing. It has full rights in Windows PE, so switch it off afterwards.</p></>}{problem(error)}</FormDialog>
}

export function ImportComputer({ onClose, onDone }: Done) {
  const [f, setF] = useState({ name: '', mac: '', hardwareId: '', collectionId: '' }), set = (k: keyof typeof f) => (v: string) => setF({ ...f, [k]: v }), [collections] = useList('/collections')
  return <FormDialog title="Import Computer" submit="Import" onClose={onClose} onSubmit={async () => { await api('POST', '/devices/import', { ...f, collectionId: f.collectionId ? Number(f.collectionId) : null }); onDone() }}><p>Makes a new or blank computer known to the site, so that you can deploy an operating system to it. Enter at least one of the two IDs.</p>
    <Text label="Computer name" value={f.name} onChange={set('name')} autoFocus maxLength={15} /><Text label="Network address (MAC)" value={f.mac} onChange={set('mac')} hint="Of the network port that it starts from. Do not use the address of a dock or adapter that is shared." /><Text label="Hardware ID" value={f.hardwareId} onChange={set('hardwareId')} hint="The SMBIOS UUID, shown in the firmware or on the network boot screen." />
    <Select label="Add to collection" value={f.collectionId} onChange={set('collectionId')} options={[['', 'None'], ...collections.filter(c => !c.builtIn).map(c => [String(c.id), c.name] as [string, string])]} /></FormDialog>
}

export const RunLog = ({ id }: { id: string }) => <Loaded<any> path={`/osd-runs/${id}/log`} poll={3}>{r => <Log text={r.log} />}</Loaded>
