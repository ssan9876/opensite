import { useEffect, useState } from 'react'
import { api, can, Me, when } from './api'
import { Checks, Log, size, Targets, useBuiltIn, useList } from './content'
import { Loaded } from './devices'
import { kinds, OsdStep } from './editor'
import { Dialog, Field, FormDialog, Select, Step, Text, WizardPages } from './ui'
import { SourcePicker } from './upload'

type Done = { onClose: () => void; onDone: () => void }
const problem = (e: string) => e && <p className="banner error" role="alert">{e}</p>
const Tick = ({ label, on, onChange }: { label: string; on: boolean; onChange: (v: boolean) => void }) => <label className="tick"><input type="checkbox" checked={on} onChange={e => onChange(e.target.checked)} /> {label}</label>
const computers = (n?: number) => n === 1 ? '1 computer' : `${n ?? 0} computers`

// ---- Images ----

export const Editions = ({ list }: { list: any[] }) => list.length ? <table className="plain" aria-label="Editions"><thead><tr><th>Number</th><th>Name</th><th>Edition</th><th>Version</th><th>Architecture</th><th>Languages</th><th>Size on disk</th></tr></thead><tbody>
  {list.map(e => <tr key={e.index}><td>{e.index}</td><td>{e.name}</td><td>{e.edition}</td><td>{e.version}</td><td>{e.architecture}</td><td>{e.languages.join(', ')}</td><td>{size(e.size)}</td></tr>)}</tbody></table> : <p className="empty">The file has not been read yet.</p>

/** Lists the versions of an image that the site still has, and switches between them. */
export function ImageVersions({ kind, image, onClose, onDone }: { kind: 'os' | 'boot'; image: any } & Done) {
  const [list, setList] = useState<any[] | null>(null), [error, setError] = useState(''), [busy, setBusy] = useState(false), [notes, setNotes] = useState<Record<number, string>>({}), at = `/images/${kind}/${image.id}/versions`
  const load = () => api('GET', at).then(setList, e => setError(e.message))
  useEffect(() => { load() }, [])
  const run = async (work: () => Promise<any>) => { setBusy(true); setError(''); try { await work(); await load(); onDone() } catch (e: any) { setError(e.message) } setBusy(false) }
  return <Dialog title={`Versions of ${image.name}`} wide onClose={onClose} footer={<button type="button" onClick={onClose}>Close</button>}><div className="body">
    <p>A new version is made each time the content is updated and the file has changed. Task sequences and new installations always use the current one. The newest {image.keep} are kept; change that in Properties.</p>{problem(error)}
    {!list ? <p role="status">Loading…</p> : <table className="plain" aria-label="Versions"><thead><tr><th>Version</th><th>Read</th><th>Size</th><th>Contains</th><th>Note</th><th>Always keep</th><th></th></tr></thead><tbody>
      {list.map(v => <tr key={v.number}><td>{v.number}{v.current && <b> (current)</b>}</td><td title={v.source}>{when(v.createdAt)}</td><td>{size(v.size)}</td><td>{[...new Set(v.editions.map((e: any) => e.version))].join(', ') || 'Unknown'}</td>
        <td><input aria-label={`Note for version ${v.number}`} maxLength={500} value={notes[v.number] ?? v.note} onChange={e => setNotes({ ...notes, [v.number]: e.target.value })} onBlur={() => { const note = notes[v.number]; if (note !== undefined && note !== v.note) run(() => api('PUT', `${at}/${v.number}`, { note })) }} /></td>
        <td><input type="checkbox" aria-label={`Always keep version ${v.number}`} checked={v.pinned} onChange={e => run(() => api('PUT', `${at}/${v.number}`, { pinned: e.target.checked }))} /></td>
        <td>{!v.current && <><button type="button" className="small" disabled={busy} onClick={() => run(() => api('POST', `${at}/${v.number}/use`))}>Use this version</button> <button type="button" className="small" disabled={busy || v.pinned} title={v.pinned ? 'This version is always kept' : ''} onClick={() => run(() => api('DELETE', `${at}/${v.number}`))}>Delete</button></>}</td></tr>)}</tbody></table>}</div></Dialog>
}

const slash = (p: string) => p.includes('\\') ? '\\' : '/'
/** Imports a .wim, .esd or Windows ISO file, or points an existing image to another file. */
export function ImageWizard({ kind, image, me, onClose, onDone }: { kind: 'os' | 'boot'; image?: any; me: Me } & Done) {
  const [name, setName] = useState<string>(image?.name ?? ''), [description, setDescription] = useState<string>(image?.description ?? ''), [folder, setFolder] = useState<string>(image ? image.source.slice(0, image.source.lastIndexOf(slash(image.source))) : ''), [files, setFiles] = useState<string[]>([]), [file, setFile] = useState<string>(image?.source.split(/[\\/]/).pop() ?? '')
  const [inside, setInside] = useState<any[]>([]), [inner, setInner] = useState<string>(image?.inner ?? ''), [keep, setKeep] = useState(String(image?.keep ?? 3)), [index, setIndex] = useState(String(image?.bootIndex ?? 1)), [busy, setBusy] = useState(false), [error, setError] = useState(''), [dps, setDps] = useState<number[]>([]), [groups, setGroups] = useState<number[]>([])
  const path = folder + slash(folder) + file, spread = !image && can(me, 'content.manage'), chosen = inside.find(i => i.inner === inner) ?? inside[0], boot = kind === 'boot'
  const pe = !image && !boot && inside.find(i => i.inner.endsWith('boot.wim')), [both, setBoth] = useState(false), [note, setNote] = useState('')
  useBuiltIn(spread, setDps)
  const look = async () => {
    if (!file || !files.includes(file)) { setError(files.length ? 'Choose the image file.' : 'Send an image file first, or open its folder on the site server.'); return false }
    try {
      const r: any[] = await api('GET', '/image-source?path=' + encodeURIComponent(path)); setInside(r); setError('')
      const best = r.find(i => i.inner === inner) ?? r.find(i => i.inner.endsWith('boot.wim') === boot) ?? r[0]; setInner(best.inner)
      if (!image) setIndex(String(boot ? best.editions[0]?.index ?? 1 : 1))
      if (!image && !name.trim()) setName(boot ? `Windows PE ${best.editions[0]?.version ?? ''}`.trim() : best.editions.length === 1 && best.editions[0].name || file.replace(/\.[^.]+$/, ''))
      return true
    } catch (e: any) { setError(e.message); return false }
  }
  const steps: Step[] = [
    { title: 'File', leave: () => busy ? (setError('Wait until the upload has finished, or stop it.'), false) : look(), body: <><p>{boot ? 'A boot image is a Windows PE that computers start from the network. Use a Windows ISO, its boot.wim, or winpe.wim from the Windows ADK. OpenSite adds its own part when a computer starts, so the file is never changed.' : 'Use a Windows ISO from Microsoft, or its install.wim. OpenSite contains no Windows; you need your own media and licenses.'}</p><SourcePicker value={folder} suggested="" accepts={kind} onBusy={b => { setBusy(b); setError('') }} onChange={setFolder} onOpen={at => { const l = at.files.map((f: any) => f.name).filter((n: string) => /\.(wim|esd|iso)$/i.test(n)); setFiles(l); setError(''); setFile(old => l.includes(old) ? old : l.length === 1 ? l[0] : '') }} />{files.length > 1 && <Select label="Image file" value={file} onChange={v => { setFile(v); setError('') }} options={[['', 'Choose…'], ...files.map(f => [f, f] as [string, string])]} />}{problem(error)}</> },
    { title: 'Image', body: <>{inside.length > 1 && <Select label="File in the ISO" value={inner} onChange={v => { setInner(v); setIndex('1') }} options={inside.map(i => [i.inner, `${i.inner} (${size(i.size)})`])} />}{boot && chosen && <Select label="Start this image" value={index} onChange={setIndex} options={chosen.editions.map((e: any) => [String(e.index), `${e.index}: ${e.name}`])} hint="In boot.wim from a Windows ISO, number 1 is plain Windows PE. That is the right one." />}{chosen && <Editions list={chosen.editions} />}{!boot && chosen && <p className="hint">All of these are kept. A task sequence chooses one.</p>}{pe && <Tick label="Also add Windows PE from this ISO as a boot image" on={both} onChange={setBoth} />}</> },
    { title: 'General', leave: () => { setError(name.trim() ? '' : 'Enter a name.'); return !!name.trim() }, body: <><Text label="Name" value={name} onChange={setName} autoFocus /><Text label="Description" value={description} onChange={setDescription} /><Text label="Versions to keep" type="number" value={keep} onChange={setKeep} hint="When the file changes, earlier versions stay available, so you can go back. They only use space for the parts that differ." />{problem(error)}</> },
    ...(spread ? [{ title: 'Distribution', body: <><p>{boot ? 'A distribution point can only start computers with boot images that it has.' : 'Computers download the image from a distribution point that has it.'}</p><Targets dps={dps} groups={groups} setDps={setDps} setGroups={setGroups} /></> } as Step] : []),
    { title: 'Summary', next: image ? 'Save' : 'Import', leave: async () => { try { await api(image ? 'PUT' : 'POST', `/images/${kind}${image ? `/${image.id}` : ''}`, { name, description, source: path, inner, bootIndex: boot ? Number(index) : null, keep: Number(keep) || null, dpIds: dps, groupIds: groups }); 
      if (pe && both) try { await api('POST', '/images/boot', { name: `${name.trim()} - Windows PE`, source: path, inner: pe.inner, bootIndex: pe.editions[0]?.index ?? 1, dpIds: dps, groupIds: groups }) } catch (e: any) { setNote(e.message) }
      onDone(); return true } catch (e: any) { setError(e.message); return false } },
      body: <><dl className="props"><dt>Name</dt><dd>{name}</dd><dt>File</dt><dd>{path}{inner && ` > ${inner}`}</dd><dt>Size</dt><dd>{size(chosen?.size)}</dd>{pe && both && <><dt>Boot image</dt><dd>{name.trim()} - Windows PE</dd></>}</dl>{problem(error)}</> },
    { title: 'Completion', final: true, next: 'Close', body: <><p className="banner ok">{image ? 'The image was saved.' : 'The image was added. It is now being copied into the content library; follow the progress in the list.'}</p>{problem(note && `The boot image was not added: ${note} Add it under Boot Images; the ISO file is already on the site server.`)}</> },
  ]
  return <Dialog title={image ? `${image.name} Properties` : boot ? 'Add Boot Image Wizard' : 'Add Operating System Image Wizard'} wide onClose={onClose} footer={null}><WizardPages steps={steps} onCancel={onClose} onFinish={onClose} busyText="Working…" /></Dialog>
}

// ---- Task sequences ----

/** Makes the usual sequences. The editor changes them afterwards. */
export function SequenceWizard({ onClose, onDone }: Done) {
  const [boots] = useList('/images/boot'), [images] = useList('/images/os'), [apps] = useList('/applications'), [error, setError] = useState('')
  const [f, setF] = useState({
    kind: 'install', name: '', description: '', boot: '', image: '', index: '', disk: '', computerName: 'PC-%SerialNumber%', organization: '', timeZone: 'UTC', language: 'en-US', keyboard: '', key: '', password: '',
    join: 'workgroup', domain: '', ou: '', user: '', domainPassword: '', drivers: true, capture: ''
  }), set = (k: keyof typeof f) => (v: any) => { setF(o => ({ ...o, [k]: v })); setError('') }
  const [chosen, setChosen] = useState<number[]>([])
  const image = images.find(i => String(i.id) === f.image), check = (bad: string) => { setError(bad); return !bad }, installs = f.kind !== 'capture', captures = f.kind !== 'install', domain = f.join === 'domain' && !captures
  const move = (i: number) => setChosen(chosen.map((a, n) => n === i - 1 ? chosen[i] : n === i ? chosen[i - 1] : a))
  const build = (): OsdStep[] => {
    const some = (o: Record<string, string>) => Object.fromEntries(Object.entries(o).filter(([, v]) => v.trim()).map(([k, v]) => [k, v.trim()]))
    const capture: OsdStep[] = captures ? [{ id: 'capture', type: 'group', name: 'Capture', children: [{ id: 'prepare', type: 'prepare-capture', name: 'Prepare for Capture' }, { id: 'image-out', type: 'capture-image', name: 'Capture Operating System Image', settings: { name: f.capture.trim() } }] }] : []
    if (!installs) return capture
    const later: OsdStep[] = [...(domain ? [{ id: 'domain', type: 'join-domain', name: 'Join Domain', settings: some({ domain: f.domain, ou: f.ou, user: f.user }) }] : []), ...(chosen.length ? [{ id: 'apps', type: 'install-application', name: 'Install Applications', settings: { apps: chosen.join(',') } }] : [])]
    return [{ id: 'install', type: 'group', name: 'Install Operating System', children: [
      { id: 'disk', type: 'partition-disk', name: 'Partition Disk', settings: some({ disk: f.disk }) }, { id: 'image', type: 'apply-image', name: 'Apply Operating System', settings: { image: f.image, index: f.index } }, ...(f.drivers ? [{ id: 'drivers', type: 'auto-apply-drivers', name: 'Auto Apply Drivers' }] : []),
      { id: 'windows', type: 'windows-settings', name: 'Apply Windows Settings', settings: some({ computerName: f.computerName, organization: f.organization, timeZone: f.timeZone, language: f.language, keyboard: f.keyboard }) }, { id: 'agent', type: 'setup-agent', name: 'Setup Windows and Agent' }] },
      ...(later.length ? [{ id: 'configure', type: 'group', name: 'Configure', children: later }] : []), ...capture]
  }
  const save = async () => {
    const secrets: Record<string, string> = {}
    if (installs && f.password) secrets['windows/adminPassword'] = f.password
    if (installs && f.key.trim()) secrets['windows/productKey'] = f.key.trim().toUpperCase()
    if (domain) secrets['domain/password'] = f.domainPassword
    try { await api('POST', '/task-sequences', { name: f.name, description: f.description, bootImageId: Number(f.boot), steps: build(), secrets }); onDone(); return true } catch (e: any) { return check(e.message) }
  }
  const steps: Step[] = [
    { title: 'General', leave: () => check(!f.name.trim() ? 'Enter a name.' : !f.boot ? 'Choose a boot image. Add one under Boot Images if the list is empty.' : ''), body: <><Select label="Make" value={f.kind} onChange={set('kind')} options={[['install', 'Install Windows from an image'], ['build', 'Build a reference computer and capture it'], ['capture', 'Capture a computer that is already set up']]} /><Text label="Name" value={f.name} onChange={set('name')} autoFocus hint="Shown on the computer when it chooses what to run." /><Text label="Description" value={f.description} onChange={set('description')} /><Select label="Boot image" value={f.boot} onChange={set('boot')} options={[['', 'Choose…'], ...boots.map(b => [String(b.id), b.name] as [string, string])]} />{problem(error)}</> },
    ...(installs ? [{ title: 'Install Windows', leave: () => check(!f.image || !f.index ? 'Choose an image and an edition.' : ''), body: <><Select label="Image" value={f.image} onChange={v => { const i = images.find(x => String(x.id) === v); setF({ ...f, image: v, index: i?.editions.length === 1 ? String(i.editions[0].index) : '' }); setError('') }} options={[['', 'Choose…'], ...images.map(i => [String(i.id), i.name] as [string, string])]} />
      <Select label="Edition" value={f.index} onChange={set('index')} options={[['', image && !image.editions.length ? 'The image is still being read' : 'Choose…'], ...(image?.editions ?? []).map((e: any) => [String(e.index), `${e.index}: ${e.name}`] as [string, string])]} />
      <Text label="Product key" value={f.key} onChange={set('key')} autoComplete="off" hint="Leave empty for evaluation media, volume activation, or a key in the firmware." />
      <Text label="Disk number" value={f.disk} onChange={set('disk')} hint="Leave empty for the first internal disk of at least 30 GB. Everything on it is erased." /><Tick label="Add drivers for the computer model" on={f.drivers} onChange={set('drivers')} /><p className="hint">Uses your driver packages. Without any, the step does nothing.</p>{problem(error)}</> },
    { title: 'Windows settings', leave: () => check(!f.password ? 'Enter an administrator password. Without one, nobody could sign in if joining a domain fails.' : ''), body: <><Text label="Computer name" value={f.computerName} onChange={set('computerName')} hint="May contain %SerialNumber%, %MacAddress%, %Model% or %ComputerName%, the name the site knows. Shortened to 15 characters. Empty keeps the known name." />
      <Text label="Administrator password" type="password" value={f.password} onChange={set('password')} autoComplete="new-password" hint="For the built-in local administrator. At least 8 characters. Stored encrypted." />
      <Text label="Organization" value={f.organization} onChange={set('organization')} /><Text label="Time zone" value={f.timeZone} onChange={set('timeZone')} hint="Windows' own name, such as UTC or Pacific Standard Time. Run tzutil /l to see them all." /><Text label="Region" value={f.language} onChange={set('language')} hint="Such as en-US. Formats and, unless you enter one, the keyboard." /><Text label="Keyboard" value={f.keyboard} onChange={set('keyboard')} hint="Optional, such as de-DE." />{problem(error)}</> },
    ...(captures ? [] : [{ title: 'Network', leave: () => check(domain && (!f.domain.trim() || !f.user.trim() || !f.domainPassword) ? 'Enter the domain, an account and its password.' : ''), body: <><Select label="Join" value={f.join} onChange={set('join')} options={[['workgroup', 'No domain'], ['domain', 'An Active Directory domain']]} />{domain && <><Text label="Domain" value={f.domain} onChange={set('domain')} hint="Its DNS name, such as corp.example.com." /><Text label="Organizational unit" value={f.ou} onChange={set('ou')} hint="Optional, such as OU=Clients,DC=corp,DC=example,DC=com." /><Text label="Account" value={f.user} onChange={set('user')} autoComplete="off" hint="Use an account that may do nothing but join computers. The computer being installed gets to see its password." /><Text label="Password" type="password" value={f.domainPassword} onChange={set('domainPassword')} autoComplete="new-password" /></>}{problem(error)}</> }]),
    { title: 'Applications', body: <><Checks legend="Install these applications" items={apps.map(a => ({ id: a.id, label: `${a.name} ${a.version}`.trim(), hint: a.packages && !a.targets ? 'Its files are not on a distribution point yet.' : undefined }))} chosen={chosen} onChange={setChosen} none="There are no applications yet." />{chosen.length > 1 && <><p>They are installed in this order:</p><ol>{chosen.map((id, i) => <li key={id} className="line">{i + 1}. {apps.find(a => a.id === id)?.name}{i > 0 && <button type="button" className="small" aria-label={`Move ${apps.find(a => a.id === id)?.name} up`} onClick={() => move(i)}>↑</button>}</li>)}</ol></>}</> }] : []),
    ...(captures ? [{ title: 'Capture', leave: () => check(!f.capture.trim() ? 'Enter a name for the new image.' : ''), body: <><p>At the end, Sysprep removes what belongs to this one computer, and Windows PE makes an image of it. {!installs && 'Deploy this only to a computer that you prepared for this: afterwards its Windows starts like a new one, without the agent. '}The computer must not be in a domain.</p><Text label="New image" value={f.capture} onChange={set('capture')} hint="Appears under Operating System Images. May contain variables such as %Model%." />{problem(error)}</> }] : []),
    { title: 'Summary', next: 'Create', leave: save, body: <><StepList steps={build()} />{problem(error)}</> },
    { title: 'Completion', final: true, next: 'Close', body: <p className="banner ok">The task sequence was created. Choose Edit to add steps, or Deploy to offer it to computers.</p> },
  ]
  return <Dialog title="Create Task Sequence Wizard" wide onClose={onClose} footer={null}><WizardPages steps={steps} onCancel={onClose} onFinish={onClose} busyText="Working…" /></Dialog>
}

const rows = (s: OsdStep[], depth = 0): { s: OsdStep; depth: number }[] => s.flatMap(x => [{ s: x, depth }, ...rows(x.children ?? [], depth + 1)])
const StepList = ({ steps }: { steps: OsdStep[] }) => <table className="plain" aria-label="Steps"><thead><tr><th>Step</th><th>Type</th><th>Options</th></tr></thead><tbody>{rows(steps).map(({ s, depth }) => <tr key={s.id}><td style={{ paddingLeft: 8 + depth * 18 }}>{s.type === 'group' ? <strong>{s.name}</strong> : s.name}</td><td>{kinds[s.type]?.[0] ?? s.type}</td><td>{[s.disabled && 'Off', s.condition && 'Has a condition', s.continueOnError && 'Continues on error'].filter(Boolean).join(', ')}</td></tr>)}</tbody></table>
export const SequenceSteps = ({ id }: { id: number }) => <Loaded<any> path={`/task-sequences/${id}`}>{q => <>{q.missing.length > 0 && <p className="banner">Not on any distribution point yet: {q.missing.join(', ')}. Computers cannot finish this sequence until you distribute them.</p>}<StepList steps={q.steps} /></>}</Loaded>

// ---- Deployment ----

const local = (d: Date) => new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16)

/** The last stop before computers are erased, so a required deployment has to be confirmed with the number of computers. */
export function DeploySequence({ sequence, deployment: d, onClose, onDone }: { sequence?: any; deployment?: any } & Done) {
  const [every] = useList('/collections'), collections = every.filter(c => !c.users), [collection, setCollection] = useState(d ? String(d.collectionId) : ''), [required, setRequired] = useState<boolean>(d?.required ?? false), [available, setAvailable] = useState(local(d ? new Date(d.availableAt) : new Date())), [enabled, setEnabled] = useState<boolean>(d?.enabled ?? true), [start, setStart] = useState<string>(d?.start ?? (sequence?.inWindows ? 'windows' : 'network')), [anyTime, setAnyTime] = useState<boolean>(d?.anyTime ?? false)
  const [impact, setImpact] = useState<any>(null), [typed, setTyped] = useState(''), [error, setError] = useState('')
  const load = async () => { try { setImpact(await api('GET', `/osd-impact/${collection}`)); setTyped(''); setError(''); return true } catch (e: any) { setError(e.message); return false } }
  const name = d?.name ?? sequence.name, target = collections.find(c => String(c.id) === collection), { erases, inWindows, captures } = d ?? sequence, risky = required && enabled && (erases || captures), fromWindows = start !== 'network' && !impact?.unknown
  const steps: Step[] = [
    { title: 'General', leave: () => collection ? load() : (setError('Choose a collection.'), false), body: <><p>Offers <strong>{name}</strong> to computers in a collection. {erases ? <>It <strong>erases the disk</strong> of every computer that runs it.</> : captures ? <>It does not erase the disk, but it <strong>resets and captures</strong> every computer that runs it: Windows starts like a new one afterwards, without the agent.</> : 'It does not erase the disk.'}</p>
      {d ? <p>Collection: <strong>{d.collection}</strong></p> : <Select label="Collection" value={collection} onChange={v => { setCollection(v); setError('') }} options={[['', 'Choose…'], ...collections.map(c => [String(c.id), c.unknown ? c.name : `${c.name} (${c.members})`] as [string, string])]} />}{problem(error)}</> },
    { title: 'Settings', leave: () => { const bad = isNaN(new Date(available).getTime()) ? 'Enter a date and time.' : ''; setError(bad); return !bad }, body: <>{impact?.unknown ? <p className="banner">Computers that the site does not know can choose this. That also needs "Offer to unknown computers" in the deployment settings, where you can set a password.</p>
      : <Select label="Purpose" value={required ? 'required' : 'available'} onChange={v => setRequired(v === 'required')} options={[['available', 'Available: somebody at the computer chooses it'], ['required', 'Required: starts without asking, once per computer']]} />}
      {!impact?.unknown && (inWindows ? <p>Starts in Windows, through the agent. Its first steps need the installed Windows.</p> : <Select label="Start from" value={start} onChange={setStart} options={[['network', 'Network or boot media only'], ['both', 'Network, boot media, or the installed Windows'], ['windows', 'The installed Windows only']]} hint="From Windows, the agent downloads the boot image and restarts into it. That needs no network boot." />)}
      {fromWindows && required && <Tick label="Ignore maintenance windows" on={anyTime} onChange={setAnyTime} />}
      <Text label="Available from" type="datetime-local" value={available} onChange={setAvailable} />{d && <Tick label="This deployment is active" on={enabled} onChange={setEnabled} />}{problem(error)}</> },
    { title: 'Summary', next: d ? 'Save' : 'Deploy', leave: async () => {
      if (risky && Number(typed) !== impact.devices) { setError(`Enter ${impact.devices} to confirm.`); return false }
      try { await api(d ? 'PUT' : 'POST', d ? `/osd-deployments/${d.id}` : '/osd-deployments', { sequenceId: sequence?.id, collectionId: Number(collection), required, availableAt: new Date(available), enabled, start: impact.unknown ? 'network' : start, anyTime, confirmDevices: risky ? Number(typed) : null }); onDone(); return true }
      catch (e: any) { if (e.status === 409 && e.body?.devices !== undefined) await load(); setError(e.message); return false }
    }, body: <><dl className="props"><dt>Task sequence</dt><dd>{name}</dd><dt>Collection</dt><dd>{d?.collection ?? target?.name}{impact && !impact.unknown && <>, <strong>{computers(impact.devices)} now</strong></>}</dd><dt>Purpose</dt><dd>{required ? 'Required' : 'Available'}{!enabled && ', switched off'}</dd><dt>Starts from</dt><dd>{!fromWindows ? 'Network or boot media' : start === 'both' ? 'Network, boot media or Windows' : 'Windows'}</dd><dt>Available from</dt><dd>{when(new Date(available).toISOString())}</dd></dl>
      {impact?.isProtected > 0 && <p>{computers(impact.isProtected)} in this collection {impact.isProtected === 1 ? 'is' : 'are'} protected and will never be offered this.</p>}
      {impact?.names.length > 0 && <p className="line">{impact.names.join(', ')}{impact.devices > impact.names.length && ` and ${impact.devices - impact.names.length} more`}</p>}
      {risky && impact && <><p className="banner error"><strong>{computers(impact.devices)} will be {erases ? 'erased' : 'reset and captured'}</strong> {fromWindows ? <>as soon as the agent gets the policy{anyTime ? '' : ', or in the next maintenance window'}</> : <>the next time {impact.devices === 1 ? 'it starts' : 'they start'} from the network or boot media</>}, without asking anyone. The same happens to computers that join the collection later.</p><Text label="Type the number of computers to confirm" value={typed} onChange={setTyped} autoComplete="off" /></>}{problem(error)}</> },
    { title: 'Completion', final: true, next: 'Close', body: <p className="banner ok">{d ? 'The deployment was saved.' : `The deployment was created. ${fromWindows ? 'Computers get it with their next policy' : 'Start the computers from the network'}. Follow them under Monitoring > Operating System Deployments.`}</p> },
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

export function CreateMedia({ image, onClose }: { image: any; onClose: () => void }) {
  const [ready, setReady] = useState<{ key: string; size: number } | null>(null)
  if (ready) return <Dialog title="Create Boot Media" onClose={onClose} footer={<button onClick={onClose}>Close</button>}>
    <p>The boot media is ready ({size(ready.size)}). It stays here for an hour.</p><p><a className="button primary" href={`/api/boot-media/${ready.key}`} download>Download</a></p>
    <p><b>Virtual machine or DVD:</b> use the file as an ISO image.</p><p><b>USB stick:</b> write it to the stick with a program such as Rufus, in DD mode. This erases the stick. The stick must hold at least {size(ready.size)}.</p></Dialog>
  return <FormDialog title="Create Boot Media" submit="Create" onClose={onClose} onSubmit={async () => setReady(await api('POST', `/images/boot/${image.id}/media`, {}))}>
    <p>Makes a file that starts Windows PE from {image.name} on computers that cannot start from the network. They then get the same task sequences as with network boot.</p>
    <p className="hint">The computer still needs a wired connection to the site. The file contains no passwords. Create it again after you change the boot image, update OpenSite or give the site server another name or address. This takes up to a minute.</p></FormDialog>
}

export function ImportComputer({ onClose, onDone }: Done) {
  const [f, setF] = useState({ name: '', mac: '', hardwareId: '', collectionId: '' }), set = (k: keyof typeof f) => (v: string) => setF({ ...f, [k]: v }), [every] = useList('/collections'), collections = every.filter(c => !c.users)
  return <FormDialog title="Import Computer" submit="Import" onClose={onClose} onSubmit={async () => { await api('POST', '/devices/import', { ...f, collectionId: f.collectionId ? Number(f.collectionId) : null }); onDone() }}><p>Makes a new or blank computer known to the site, so that you can deploy an operating system to it. Enter at least one of the two IDs.</p>
    <Text label="Computer name" value={f.name} onChange={set('name')} autoFocus maxLength={15} /><Text label="Network address (MAC)" value={f.mac} onChange={set('mac')} hint="Of the network port that it starts from. Do not use the address of a dock or adapter that is shared." /><Text label="Hardware ID" value={f.hardwareId} onChange={set('hardwareId')} hint="The SMBIOS UUID, shown in the firmware or on the network boot screen." />
    <Select label="Add to collection" value={f.collectionId} onChange={set('collectionId')} options={[['', 'None'], ...collections.filter(c => !c.builtIn).map(c => [String(c.id), c.name] as [string, string])]} /></FormDialog>
}

export const RunLog = ({ id }: { id: string }) => <Loaded<any> path={`/osd-runs/${id}/log`} poll={3}>{r => <Log text={r.log} />}</Loaded>

// ---- Variables and drivers ----

/** Variables that a device or collection brings into every task sequence. */
export function Variables({ kind, target, onClose }: { kind: 'devices' | 'collections'; target: any; onClose: () => void }) {
  const [items, setItems] = useState<{ name: string; value: string | null; hidden: boolean; saved?: boolean }[] | null>(null), [error, setError] = useState(''), path = `/${kind}/${target.id}/variables`
  useEffect(() => { api('GET', path).then(r => setItems(r.map((v: any) => ({ ...v, saved: v.hidden }))), e => setError(e.message)) }, [])
  const set = (i: number, x: object) => setItems(items!.map((v, n) => n === i ? { ...v, ...x } : v))
  return <FormDialog title={`Variables of ${target.name}`} onClose={onClose} onSubmit={async () => { if (!items) throw new Error('Still loading.'); await api('PUT', path, { items: items.map(({ name, value, hidden }) => ({ name: name.trim(), value, hidden })) }) }}>
    <p>Every task sequence on {kind === 'devices' ? 'this device' : 'the devices in this collection'} starts with these, for conditions and settings. {kind === 'devices' ? 'They win over variables of collections.' : 'Variables of the device itself win. If two collections set the same one, the collection of the deployment wins, then the first one by name.'}</p>
    {items?.map((v, i) => <div className="line" key={i}><input aria-label={`Name ${i + 1}`} placeholder="Name" value={v.name} spellCheck={false} onChange={e => set(i, { name: e.target.value })} /><input aria-label={`Value ${i + 1}`} type={v.hidden ? 'password' : 'text'} autoComplete="new-password" placeholder={v.saved && v.value === null ? 'Saved; leave empty to keep it' : 'Value'} value={v.value ?? ''} onChange={e => set(i, { value: e.target.value || (v.saved ? null : '') })} />
      <label><input type="checkbox" checked={v.hidden} onChange={e => set(i, { hidden: e.target.checked, value: v.value ?? (e.target.checked ? null : ''), saved: v.saved && e.target.checked })} /> Hidden</label><button type="button" className="small" aria-label={`Remove ${v.name || 'variable'}`} onClick={() => setItems(items.filter((_, n) => n !== i))}>Remove</button></div>)}
    <p><button type="button" disabled={!items} onClick={() => setItems([...items!, { name: '', value: '', hidden: false }])}>Add variable</button></p><p className="hint">Hidden values are stored encrypted and never shown in logs. The computer that runs the sequence does see them.</p>{problem(error)}</FormDialog>
}

export function DriverPackageWizard({ pack, me, onClose, onDone }: { pack?: any; me: Me } & Done) {
  const [f, setF] = useState({ name: pack?.name ?? '', manufacturer: pack?.manufacturer ?? '', version: pack?.version ?? '', description: pack?.description ?? '', models: (pack?.models ?? []).join('\n') }), [source, setSource] = useState<string>(pack?.source ?? ''), [error, setError] = useState(''), [busy, setBusy] = useState(false)
  const [dps, setDps] = useState<number[]>([]), [groups, setGroups] = useState<number[]>([]), set = (k: keyof typeof f) => (v: string) => { setF({ ...f, [k]: v }); setError('') }, spread = !pack && can(me, 'content.manage'), models = f.models.split('\n').map((m: string) => m.trim()).filter(Boolean)
  useBuiltIn(spread, setDps)
  const steps: Step[] = [
    { title: 'Drivers', leave: () => { setError(busy ? 'Wait until the upload has finished, or stop it.' : source ? '' : 'Send the drivers from this computer, or open their folder on the site server.'); if (busy || !source) return false; if (!f.name.trim()) setF({ ...f, name: source.split(/[\\/]/).pop()!.replace(/ \(\d+\)$/, '') }); return true }, body: <><p>Unpacked drivers: .inf files and what belongs to them, in any folder structure. A .zip file is unpacked for you. Programs that install drivers do not work here; most makers also offer their drivers as a package for administrators.</p><SourcePicker value={source} suggested="" accepts="drivers" onChange={p => { setSource(p); setError('') }} onBusy={setBusy} />{problem(error)}</> },
    { title: 'General', leave: () => { setError(f.name.trim() ? '' : 'Enter a name.'); return !!f.name.trim() }, body: <><Text label="Name" value={f.name} onChange={set('name')} autoFocus /><Text label="Manufacturer" value={f.manufacturer} onChange={set('manufacturer')} /><Text label="Version" value={f.version} onChange={set('version')} /><Text label="Description" value={f.description} onChange={set('description')} />{problem(error)}</> },
    { title: 'Models', body: <><p>Computers of these models get the whole package from the step Auto Apply Drivers. Without models, the step only takes the drivers that match a device in the computer.</p><Field label="Computer models" hint="One per line, as Windows reports them in System Information. A star stands for any text, such as Latitude 54*.">{id => <textarea id={id} className="command" rows={6} value={f.models} spellCheck={false} onChange={e => set('models')(e.target.value)} />}</Field></> },
    ...(spread ? [{ title: 'Distribution', body: <Targets dps={dps} groups={groups} setDps={setDps} setGroups={setGroups} /> } as Step] : []),
    { title: 'Summary', next: pack ? 'Save' : 'Create', leave: async () => { try { await api(pack ? 'PUT' : 'POST', pack ? `/driver-packages/${pack.id}` : '/driver-packages', { name: f.name, manufacturer: f.manufacturer, version: f.version, description: f.description, models, source, dpIds: dps, groupIds: groups }); onDone(); return true } catch (e: any) { setError(e.message); return false } },
      body: <><dl className="props"><dt>Name</dt><dd>{[f.manufacturer, f.name, f.version].filter(Boolean).join(' ')}</dd><dt>Models</dt><dd>{models.join(', ') || 'None'}</dd><dt>Source folder</dt><dd>{source}</dd></dl>{problem(error)}</> },
    { title: 'Completion', final: true, next: 'Close', body: <p className="banner ok">{pack ? 'The driver package was saved.' : 'The driver package was created. Its drivers appear under Drivers when the files have been read.'}</p> },
  ]
  return <Dialog title={pack ? `${pack.name} Properties` : 'Create Driver Package Wizard'} wide onClose={onClose} footer={null}><WizardPages steps={steps} onCancel={onClose} onFinish={onClose} busyText="Working…" /></Dialog>
}

/** Drivers that Windows PE itself needs. */
export function BootDrivers({ image, onClose, onDone }: { image: any } & Done) {
  const [now, e1] = useList(`/images/boot/${image.id}/drivers`), [packs, e2] = useList('/driver-packages'), [chosen, setChosen] = useState<number[] | null>(null), ids = chosen ?? now.map(p => p.id), missing = [...new Set(now.filter(p => ids.includes(p.id)).flatMap(p => p.missing as string[]))]
  return <FormDialog title={`Drivers for ${image.name}`} onClose={onClose} onSubmit={async () => { if (e1) throw new Error(e1); await api('PUT', `/images/boot/${image.id}/drivers`, { packageIds: ids }); onDone() }}>
    <p>Windows PE needs a driver for the network, and sometimes one for the disk. From these packages it gets the network and storage drivers for x64. The image itself is not changed.</p>
    <Checks legend="Driver packages" items={packs.map(p => ({ id: p.id, label: `${p.name} ${p.version}`.trim(), hint: `${p.drivers} ${p.drivers === 1 ? 'driver' : 'drivers'}${p.models.length ? `, for ${p.models.join(', ')}` : ''}` }))} chosen={ids} onChange={setChosen} none="There are no driver packages yet." />
    {missing.length > 0 && <p className="banner">These distribution points start computers but do not have all of the packages: {missing.join(', ')}. Distribute them there.</p>}<p className="hint">Existing boot media keeps its old drivers until you create it again.</p>{problem(e1 || e2)}</FormDialog>
}
