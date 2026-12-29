import { useState } from 'react'
import { api, when } from './api'
import { useList } from './content'
import { Loaded } from './devices'
import { Dialog, Select, Step, Text, WizardPages } from './ui'

type Done = { onClose: () => void; onDone: () => void }
const problem = (e: string) => e && <p className="banner error" role="alert">{e}</p>
const Tick = ({ label, on, onChange }: { label: string; on: boolean; onChange: (v: boolean) => void }) => <label className="tick"><input type="checkbox" checked={on} onChange={e => onChange(e.target.checked)} /> {label}</label>

export const updateKinds: Record<string, string> = { security: 'Security updates', critical: 'Critical updates', update: 'Updates', rollup: 'Update rollups', definition: 'Virus definitions', tool: 'Tools', servicepack: 'Service packs', feature: 'New versions and features', driver: 'Drivers', other: 'Other' }
/** Windows gives a date without a time, which must not shift with the time zone. */
export const day = (at: string) => new Date(at).toLocaleDateString(undefined, { timeZone: 'UTC' })
const usual = ['security', 'critical', 'definition', 'update', 'rollup', 'tool']
export const decisions: Record<string, string> = { Approved: 'Approved', Urgent: 'Urgent', Declined: 'Declined' }
const plural = (n: number, what: string) => `${n} ${what}${n === 1 ? '' : 's'}`
const code = (n?: number) => n === null || n === undefined ? '' : n < 0 || n > 65535 ? '0x' + (n >>> 0).toString(16).toUpperCase().padStart(8, '0') : String(n)

export const UpdateDevices = ({ id }: { id: number }) => <Loaded<any[]> path={`/updates/${id}/devices`} poll={10}>{rows => rows.length ? <table className="plain" aria-label="Devices"><thead><tr><th>Device</th><th>Status</th><th>Code</th><th>Last change</th><th>Message</th></tr></thead><tbody>
  {rows.map(r => <tr key={r.id}><td>{r.name}</td><td>{r.state}</td><td>{code(r.code)}</td><td>{when(r.changedAt)}</td><td>{r.message}</td></tr>)}</tbody></table> : <p className="empty">No device needs this update.</p>}</Loaded>

export const RingDevices = ({ id }: { id: number }) => <Loaded<any[]> path={`/update-rings/${id}/devices`} poll={10}>{rows => rows.length ? <table className="plain" aria-label="Devices"><thead><tr><th>Device</th><th>Status</th><th>Needed</th><th>Failed</th><th>Installed</th><th>Last search</th><th>Problem</th></tr></thead><tbody>
  {rows.map(r => <tr key={r.id}><td>{r.name}</td><td>{r.status}</td><td>{r.waiting}</td><td>{r.failed}</td><td>{r.installed}</td><td>{r.scannedAt ? when(r.scannedAt) : 'Never'}</td><td>{r.error}</td></tr>)}</tbody></table> : <p className="empty">No device follows this ring. A device that is in several rings follows the first one.</p>}</Loaded>

export const DeviceUpdates = ({ id }: { id: number }) => <Loaded<any> path={`/devices/${id}/updates`} poll={10}>{r => <>
  <dl className="props"><div><dt>Update ring</dt><dd>{r.ring ?? 'None. Updates are listed, but OpenSite installs none.'}</dd></div><div><dt>Last search</dt><dd>{r.scannedAt ? when(r.scannedAt) : 'Never'}</dd></div></dl>{r.error && <p className="banner error">Windows Update could not be searched: {r.error}</p>}
  {r.items.length ? <table className="plain" aria-label="Windows updates"><thead><tr><th>Update</th><th>Kind</th><th>Released</th><th>Status</th><th>Code</th><th>Message</th></tr></thead><tbody>{r.items.map((u: any) => <tr key={u.id}><td>{u.title}</td><td>{updateKinds[u.kind] ?? u.kind}</td><td>{day(u.released)}</td><td>{u.state}{u.decision === 'Declined' && ' (declined)'}</td><td>{code(u.code)}</td><td>{u.message}</td></tr>)}</tbody></table>
    : <p className="empty">{r.scannedAt ? 'Windows Update offers nothing for this device.' : 'This device has not searched for updates yet.'}</p>}</>}</Loaded>

export const NewRing = (p: Done) => <Loaded<any[]> path="/update-rings">{l => <RingWizard count={l.length} {...p} />}</Loaded>

export function RingWizard({ ring: r, count, onClose, onDone }: { ring?: any; count: number } & Done) {
  const [collections] = useList('/collections'), [error, setError] = useState('')
  const [f, setF] = useState({ name: r?.name ?? '', description: r?.description ?? '', collection: r ? String(r.collectionId) : '', position: String(r?.position ?? count + 1), delay: String(r?.delayDays ?? 3), deadline: String(r?.deadlineDays ?? 3), minutes: String(r?.minutes ?? 60) }), set = (k: keyof typeof f) => (v: string) => { setF(o => ({ ...o, [k]: v })); setError('') }
  const [o, setO] = useState({ enabled: r?.enabled ?? true, approvedOnly: r?.approvedOnly ?? false, anyTime: r?.anyTime ?? false, restart: r?.restart ?? true, quiet: r?.quiet ?? false, control: r?.control ?? true }), opt = (k: keyof typeof o) => (v: boolean) => setO({ ...o, [k]: v })
  const [kinds, setKinds] = useState<string[]>(r?.kinds ?? usual), target = collections.find(c => String(c.id) === f.collection), places = r ? count : count + 1
  const whole = (v: string, max: number) => /^\d+$/.test(v) && Number(v) <= max
  const steps: Step[] = [
    { title: 'General', leave: () => { const bad = !f.name.trim() ? 'Enter a name.' : !f.collection ? 'Choose a collection.' : ''; setError(bad); return !bad }, body: <><p>An update ring decides when the computers of a collection install Windows updates. Start with a small ring for test computers, and let the others follow some days later.</p>
      <Text label="Name" value={f.name} onChange={set('name')} autoFocus /><Text label="Description" value={f.description} onChange={set('description')} /><Select label="Collection" value={f.collection} onChange={set('collection')} options={[['', 'Choose…'], ...collections.filter(c => !c.unknown).map(c => [String(c.id), `${c.name} (${c.members}${c.users ? ' users' : ''})`] as [string, string])]} />
      {places > 1 && <Select label="Order" value={f.position} onChange={set('position')} options={Array.from({ length: places }, (_, i) => [String(i + 1), i === 0 ? '1 (first)' : i === places - 1 ? `${i + 1} (last)` : String(i + 1)])} hint="A computer that is in several rings follows the first one." />}{problem(error)}</> },
    { title: 'Updates', leave: () => { const bad = !o.approvedOnly && !kinds.length ? 'Choose at least one kind of update.' : !whole(f.delay, 365) ? 'Wait 0 to 365 days.' : ''; setError(bad); return !bad }, body: <><Select label="Install" value={o.approvedOnly ? 'approved' : 'auto'} onChange={v => opt('approvedOnly')(v === 'approved')} options={[['auto', 'These kinds of update by themselves'], ['approved', 'Only updates that someone approved']]} />
      {!o.approvedOnly && <><fieldset className="pick"><legend>Kinds</legend>{Object.entries(updateKinds).filter(([k]) => k !== 'other').map(([k, label]) => <Tick key={k} label={label} on={kinds.includes(k)} onChange={on => setKinds(on ? [...kinds, k] : kinds.filter(x => x !== k))} />)}</fieldset>
        <Text label="Days after the release" type="number" value={f.delay} onChange={set('delay')} hint="Time for a bad update to be noticed elsewhere, or in an earlier ring." /></>}<p className="hint">Approving an update installs it in every ring without that wait. Declining one stops it everywhere. Previews are only installed when approved.</p>{problem(error)}</> },
    { title: 'Installation', leave: () => { const bad = !whole(f.deadline, 90) ? 'Give people 0 to 90 days.' : !whole(f.minutes, 720) || Number(f.minutes) < 15 ? 'Installing takes 15 to 720 minutes.' : ''; setError(bad); return !bad }, body: <><Text label="Deadline (days)" type="number" value={f.deadline} onChange={set('deadline')} hint="People can install the updates from Software Center until then. After that they install by themselves. 0 means at once." />
      <Tick label="May install outside maintenance windows" on={o.anyTime} onChange={opt('anyTime')} />{!o.anyTime && <Text label="Time needed (minutes)" type="number" value={f.minutes} onChange={set('minutes')} hint="Installing starts only if the maintenance window stays open at least this long. Without any window, it can start at any time." />}
      <Tick label="Restart the computer if an update needs it" on={o.restart} onChange={opt('restart')} /><p className="hint">People see a countdown first. Its length is in the client settings.</p><Tick label="No notifications" on={o.quiet} onChange={opt('quiet')} />
      <Tick label="Switch off the automatic updates of Windows on these computers" on={o.control} onChange={opt('control')} /><p className="hint">Otherwise Windows also installs updates by itself, whatever the ring says. OpenSite switches them on again when a computer leaves the ring, when the agent is removed, or when the site was away for 14 days.</p><Tick label="This ring is active" on={o.enabled} onChange={opt('enabled')} />{problem(error)}</> },
    { title: 'Summary', next: r ? 'Save' : 'Create', leave: async () => { try { await api(r ? 'PUT' : 'POST', `/update-rings${r ? `/${r.id}` : ''}`, { name: f.name, description: f.description, collectionId: Number(f.collection), position: Number(f.position), kinds, delayDays: Number(f.delay), deadlineDays: Number(f.deadline), minutes: Number(f.minutes), ...o }); onDone(); return true } catch (e: any) { setError(e.message); return false } },
      body: <><dl className="props"><dt>Name</dt><dd>{f.name}</dd><dt>Collection</dt><dd>{target?.name}, <strong>{plural(target?.members ?? 0, target?.users ? 'user' : 'computer')} now</strong></dd><dt>Installs</dt><dd>{o.approvedOnly ? 'Only approved updates' : `${kinds.map(k => updateKinds[k]).join(', ')}, ${f.delay === '0' ? 'as soon as they are released' : `${plural(Number(f.delay), 'day')} after the release`}`}</dd><dt>Deadline</dt><dd>{f.deadline === '0' ? 'At once' : `${plural(Number(f.deadline), 'day')} later`}{o.anyTime ? ', at any time' : ', in maintenance windows'}</dd><dt>Restart</dt><dd>{o.restart ? 'By itself, after a countdown' : 'Left to people'}</dd></dl>{!o.enabled && <p className="banner">This ring is not active, so nothing happens yet.</p>}{problem(error)}</> },
    { title: 'Completion', final: true, next: 'Close', body: <p className="banner ok">{r ? 'The update ring was saved.' : 'The update ring was created. Its computers report what they need, and install it when the time has come.'}</p> },
  ]
  return <Dialog title={r ? `${r.name} Properties` : 'Create Update Ring Wizard'} wide onClose={onClose} footer={null}><WizardPages steps={steps} onCancel={onClose} onFinish={onClose} busyText="Working…" /></Dialog>
}
