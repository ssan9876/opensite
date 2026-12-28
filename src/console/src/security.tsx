import { useEffect, useState } from 'react'
import { api } from './api'
import { Dialog, Field, FormDialog, Select, Step, Text, WizardPages } from './ui'

interface Role { id: number; name: string; description: string }
export const useRoles = () => { const [r, set] = useState<Role[]>([]); useEffect(() => { api('GET', '/roles').then(set).catch(() => {}) }, []); return r }

export function RolePicker({ roles, value, onChange }: { roles: Role[]; value: number[]; onChange: (v: number[]) => void }) {
  return <fieldset className="pick"><legend>Security roles</legend>{roles.map(r => <label key={r.id}><input type="checkbox" checked={value.includes(r.id)} onChange={e => onChange(e.target.checked ? [...value, r.id] : value.filter(x => x !== r.id))} /><span><strong>{r.name}</strong><small>{r.description}</small></span></label>)}</fieldset>
}

const useCollections = () => { const [c, set] = useState<any[]>([]); useEffect(() => { api('GET', '/collections').then((r: any[]) => set(r.filter(x => !x.users && !x.unknown))).catch(() => {}) }, []); return c }
/** Null as value means no limit. */
export function LimitPicker({ value, onChange }: { value: number[] | null; onChange: (v: number[] | null) => void }) {
  const all = useCollections()
  return <><Select label="May work with" value={value ? 'some' : 'all'} onChange={v => onChange(v === 'some' ? [] : null)} options={[['all', 'The whole site'], ['some', 'Only certain collections']]} />
    {value && <><fieldset className="pick"><legend>Collections</legend>{all.map(c => <label key={c.id}><input type="checkbox" checked={value.includes(c.id)} onChange={e => onChange(e.target.checked ? [...value, c.id] : value.filter(x => x !== c.id))} /><span>{c.name}</span></label>)}</fieldset><p className="hint">The user sees and manages only the computers in these collections, and can deploy existing software to them. Whatever the roles say, a limited user cannot change software, images, servers, settings or other users.</p></>}</>
}
export function AddUserWizard({ onClose, onDone }: { onClose: () => void; onDone: () => void }) {
  const roles = useRoles(), [f, setF] = useState({ userName: '', displayName: '', password: '' }), [ids, setIds] = useState<number[]>([]), [limits, setLimits] = useState<number[] | null>(null), [error, setError] = useState('')
  const [people, setPeople] = useState<any[]>([]), [source, setSource] = useState('local'), [person, setPerson] = useState(''), [find, setFind] = useState('')
  useEffect(() => { api('GET', '/users').then(setPeople).catch(() => {}) }, [])
  const set = (k: keyof typeof f) => (v: string) => { setF({ ...f, [k]: v }); setError('') }
  const domain = source === 'domain', who = people.find(p => String(p.id) === person), matches = people.filter(p => `${p.userName} ${p.displayName}`.toLowerCase().includes(find.trim().toLowerCase())).slice(0, 200)
  const err = error && <p className="banner error" role="alert">{error}</p>
  const steps: Step[] = [
    { title: 'General', leave: () => { if (domain) { setError(who ? '' : 'Choose a user.'); return !!who } const ok = !!f.userName.trim() && f.password.length >= 12; setError(ok ? '' : 'Enter a user name and a password of at least 12 characters.'); return ok },
      body: <>{people.length > 0 && <Select label="Account" value={source} onChange={v => { setSource(v); setError('') }} options={[['local', 'New local account'], ['domain', 'Active Directory user']]} />}{domain ? <><Text label="Find" type="search" value={find} onChange={setFind} /><Field label="User">{id => <select id={id} size={8} value={person} onChange={e => { setPerson(e.target.value); setError('') }}>{matches.map(p => <option key={p.id} value={p.id}>{p.userName}{p.displayName && ` (${p.displayName})`}</option>)}</select>}</Field></> : <><Text label="User name" value={f.userName} onChange={set('userName')} autoComplete="off" /><Text label="Display name" value={f.displayName} onChange={set('displayName')} /><Text label="Temporary password" type="password" value={f.password} onChange={set('password')} autoComplete="new-password" hint="At least 12 characters. The user must change it at first sign-in." /></>}{err}</> },
    { title: 'Security roles', leave: () => { setError(ids.length ? '' : 'Select at least one security role.'); return !!ids.length }, body: <><RolePicker roles={roles} value={ids} onChange={v => { setIds(v); setError('') }} />{err}</> },
    { title: 'Limits', leave: () => { const ok = !limits || limits.length > 0; setError(ok ? '' : 'Choose at least one collection.'); return ok }, body: <><LimitPicker value={limits} onChange={v => { setLimits(v); setError('') }} />{err}</> },
    { title: 'Summary', next: 'Create', leave: async () => { try { await api('POST', '/admin-users', { ...(domain ? { directoryUserId: who.id } : f), enabled: true, roleIds: ids, collectionIds: limits ?? [] }); onDone(); return true } catch (e: any) { setError(e.message); return false } },
      body: <><dl className="props"><dt>User name</dt><dd>{domain ? who?.userName : f.userName}</dd><dt>Display name</dt><dd>{domain ? who?.displayName : f.displayName || f.userName}</dd><dt>Security roles</dt><dd>{roles.filter(r => ids.includes(r.id)).map(r => r.name).join(', ')}</dd></dl>{err}</> },
    { title: 'Completion', final: true, next: 'Close', body: <p className="banner ok">User {domain ? who?.userName : f.userName} was created.</p> },
  ]
  return <Dialog title="Add Administrative User Wizard" wide onClose={onClose} footer={null}><WizardPages steps={steps} onCancel={onClose} onFinish={onClose} busyText="Creating…" /></Dialog>
}

export function UserProperties({ user, onClose, onDone }: { user: any; onClose: () => void; onDone: () => void }) {
  const roles = useRoles(), [name, setName] = useState(user.displayName), [enabled, setEnabled] = useState<boolean>(user.enabled), [ids, setIds] = useState<number[]>(user.roleIds), [limits, setLimits] = useState<number[] | null>(user.collectionIds.length ? user.collectionIds : null)
  return (
    <FormDialog title={`${user.userName} Properties`} onClose={onClose} onSubmit={async () => { if (limits && !limits.length) throw new Error('Choose at least one collection, or the whole site.'); await api('PUT', `/admin-users/${user.id}`, { displayName: name, enabled, roleIds: ids, collectionIds: limits ?? [] }); onDone() }}>
      <Text label="Display name" value={name} onChange={setName} /><Field label="Account">{id => <label className="tick"><input id={id} type="checkbox" checked={enabled} onChange={e => setEnabled(e.target.checked)} /> Enabled</label>}</Field><RolePicker roles={roles} value={ids} onChange={setIds} /><br /><LimitPicker value={limits} onChange={setLimits} />
    </FormDialog>
  )
}
export function ResetPassword({ user, onClose, onDone }: { user: any; onClose: () => void; onDone: () => void }) {
  const [p, setP] = useState('')
  return <FormDialog title={`Reset password for ${user.userName}`} submit="Reset password" onClose={onClose} onSubmit={async () => { await api('POST', `/admin-users/${user.id}/password`, { password: p }); onDone() }}><Text label="Temporary password" type="password" value={p} onChange={setP} autoComplete="new-password" hint="The user is signed out and must change it at the next sign-in." /></FormDialog>
}
export function RoleEditor({ role, copy, onClose, onDone }: { role?: any; copy?: boolean; onClose: () => void; onDone: () => void }) {
  const [catalog, setCatalog] = useState<{ id: string; area: string; description: string }[]>([])
  const [name, setName] = useState(role ? (copy ? `Copy of ${role.name}` : role.name) : ''), [desc, setDesc] = useState(role?.description ?? ''), [p, setP] = useState<string[]>(role?.permissions ?? [])
  useEffect(() => { api('GET', '/permissions').then(c => { setCatalog(c); if (role?.permissions.includes('*')) setP(c.map((x: any) => x.id)) }) }, [])
  const readOnly = role?.builtIn && !copy, edit = role && !copy
  return (
    <FormDialog title={edit ? `${role.name} Properties` : 'Create Security Role'} submit={readOnly ? 'Close' : edit ? 'OK' : 'Create'} onClose={onClose} onSubmit={async () => { if (readOnly) return; await api(edit ? 'PUT' : 'POST', edit ? `/roles/${role.id}` : '/roles', { name, description: desc, permissions: p }); onDone() }}>
      {readOnly && <p className="banner">Built-in roles cannot be changed. Copy this role to make your own version.</p>}
      <Text label="Name" value={name} onChange={setName} disabled={readOnly} /><Text label="Description" value={desc} onChange={setDesc} disabled={readOnly} />
      <fieldset className="pick" disabled={readOnly}><legend>Permissions</legend>{[...new Set(catalog.map(c => c.area))].map(a => <div key={a}><h3>{a}</h3>{catalog.filter(c => c.area === a).map(c => <label key={c.id}><input type="checkbox" checked={p.includes(c.id)} onChange={e => setP(e.target.checked ? [...p, c.id] : p.filter(x => x !== c.id))} /><span>{c.description}</span></label>)}</div>)}</fieldset>
    </FormDialog>
  )
}
export function RenameSite({ site, onClose, onDone }: { site: any; onClose: () => void; onDone: () => void }) {
  const [n, setN] = useState(site.name)
  return <FormDialog title={`${site.code} Properties`} onClose={onClose} onSubmit={async () => { await api('PUT', '/site', { name: n }); onDone() }}><Text label="Site name" value={n} onChange={setN} autoFocus /></FormDialog>
}
export function Confirm({ title, text, action, run, plain, onClose, onDone }: { plain?: boolean; title: string; text: string; action: string; run: () => Promise<any>; onClose: () => void; onDone: () => void }) {
  return <FormDialog title={title} submit={action} danger={!plain} onClose={onClose} onSubmit={async () => { await run(); onDone() }}><p>{text}</p></FormDialog>
}
export function BackupSettings({ settings: s, onClose, onDone }: { settings: any; onClose: () => void; onDone: () => void }) {
  const [folder, setFolder] = useState(s.folder), [hour, setHour] = useState(String(s.hour)), [keep, setKeep] = useState(String(s.keep)), [p, setP] = useState(''), [again, setAgain] = useState('')
  return <FormDialog title="Site Backup Properties" onClose={onClose} onSubmit={async () => { if (p !== again) throw new Error('The two passwords are not the same.'); await api('PUT', '/backup', { folder, hour: Number(hour), keep: Number(keep), password: p || null }); onDone() }}>
    <Text label="Folder on the site server" value={folder} onChange={setFolder} autoFocus hint="A full path that the server can write to, best on another disk or a mounted network share. Leave empty to switch the daily backup off." />
    <Select label="Every day at" value={hour} onChange={setHour} options={Array.from({ length: 24 }, (_, h) => [String(h), `${String(h).padStart(2, '0')}:00`])} /><Text label="Keep (backups)" type="number" value={keep} onChange={setKeep} />
    <Text label="Password" type="password" value={p} onChange={setP} autoComplete="new-password" hint={s.hasPassword ? 'Leave empty to keep the current one. Earlier backups keep the password they were made with.' : 'At least 12 characters.'} /><Text label="Password again" type="password" value={again} onChange={setAgain} autoComplete="new-password" />
    <p className="banner">Keep this password somewhere else as well. A backup cannot be restored without it.</p></FormDialog>
}
