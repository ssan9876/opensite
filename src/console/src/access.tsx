import { useEffect, useState } from 'react'
import { api } from './api'
import { LimitPicker, RolePicker, useRoles } from './security'
import { Dialog, Field, FormDialog, Select, Step, Text, WizardPages } from './ui'

export function AddGroupWizard({ onClose, onDone }: { onClose: () => void; onDone: () => void }) {
  const roles = useRoles(), [domains, setDomains] = useState<any[] | null>(null), [domain, setDomain] = useState(''), [find, setFind] = useState(''), [found, setFound] = useState<any[] | null>(null), [guid, setGuid] = useState(''), [busy, setBusy] = useState(false)
  const [ids, setIds] = useState<number[]>([]), [limits, setLimits] = useState<number[] | null>(null), [error, setError] = useState('')
  useEffect(() => { api('GET', '/directories').then((d: any[]) => { const on = d.filter(x => x.signIn); setDomains(on); if (on[0]) setDomain(String(on[0].id)) }).catch(e => setError(e.message)) }, [])
  const search = async () => { setBusy(true); setError(''); setGuid(''); try { setFound(await api('GET', `/directories/${domain}/groups?find=${encodeURIComponent(find.trim())}`)) } catch (e: any) { setFound(null); setError(e.message) } finally { setBusy(false) } }
  const group = found?.find(g => g.guid === guid), err = error && <p className="banner error" role="alert">{error}</p>
  const steps: Step[] = [
    { title: 'Group', leave: () => { setError(group ? '' : 'Find and choose a group.'); return !!group }, body: domains && !domains.length ? <><p className="banner">No domain allows console sign-in yet. Connect one under Active Directory Domains, and turn on console sign-in in its properties.</p>{err}</> : <>
      {domains && domains.length > 1 && <Select label="Domain" value={domain} onChange={v => { setDomain(v); setFound(null); setGuid('') }} options={domains.map(d => [String(d.id), d.dnsName])} />}
      <Text label="Group name" type="search" value={find} onChange={setFind} hint="Part of the name is enough." autoFocus /><div className="line end"><button type="button" disabled={busy || find.trim().length < 2} onClick={search}>{busy ? 'Searching…' : 'Find groups'}</button></div>
      {found && (found.length ? <Field label="Group">{id => <select id={id} size={7} value={guid} onChange={e => { setGuid(e.target.value); setError('') }}>{found.map(g => <option key={g.guid} value={g.guid}>{g.name}{g.description && ` (${g.description})`}</option>)}</select>}</Field> : <p className="hint">No security group has this in its name.</p>)}{err}</> },
    { title: 'Security roles', leave: () => { setError(ids.length ? '' : 'Select at least one security role.'); return !!ids.length }, body: <><RolePicker roles={roles} value={ids} onChange={v => { setIds(v); setError('') }} />{err}</> },
    { title: 'Limits', leave: () => { const ok = !limits || limits.length > 0; setError(ok ? '' : 'Choose at least one collection.'); return ok }, body: <><LimitPicker value={limits} onChange={v => { setLimits(v); setError('') }} />{err}</> },
    { title: 'Summary', next: 'Create', leave: async () => { try { await api('POST', '/admin-groups', { directoryId: Number(domain), guid, roleIds: ids, collectionIds: limits ?? [] }); onDone(); return true } catch (e: any) { setError(e.message); return false } },
      body: <><dl className="props"><dt>Group</dt><dd>{group?.name}</dd><dt>Security roles</dt><dd>{roles.filter(r => ids.includes(r.id)).map(r => r.name).join(', ')}</dd></dl><p className="banner">Everyone in this group, and in the groups inside it, can sign in with these roles.</p>{err}</> },
    { title: 'Completion', final: true, next: 'Close', body: <p className="banner ok">Members of {group?.name} can sign in now.</p> },
  ]
  return <Dialog title="Add Administrative Group Wizard" wide onClose={onClose} footer={null}><WizardPages steps={steps} onCancel={onClose} onFinish={onClose} busyText="Creating…" /></Dialog>
}

export function GroupProperties({ group, onClose, onDone }: { group: any; onClose: () => void; onDone: () => void }) {
  const roles = useRoles(), [ids, setIds] = useState<number[]>(group.roleIds), [limits, setLimits] = useState<number[] | null>(group.collectionIds.length ? group.collectionIds : null)
  return <FormDialog title={`${group.name} Properties`} onClose={onClose} onSubmit={async () => { if (limits && !limits.length) throw new Error('Choose at least one collection, or the whole site.'); await api('PUT', `/admin-groups/${group.id}`, { roleIds: ids, collectionIds: limits ?? [] }); onDone() }}>
    <RolePicker roles={roles} value={ids} onChange={setIds} /><br /><LimitPicker value={limits} onChange={setLimits} /></FormDialog>
}

export function ConsoleAccess({ onClose, onDone }: { onClose: () => void; onDone: () => void }) {
  const [s, setS] = useState<any>(null), [only, setOnly] = useState(false), [list, setList] = useState(''), [error, setError] = useState('')
  useEffect(() => { api('GET', '/console-access').then(r => { setS(r); setOnly(r.approvedOnly); setList(r.networks.join('\n')) }).catch(e => setError(e.message)) }, [])
  if (!s) return <Dialog title="Console Access" onClose={onClose} footer={null}>{error ? <p className="banner error" role="alert">{error}</p> : <p role="status">Loading…</p>}</Dialog>
  const locked = !s.thisConsole && !s.approvedOnly
  return <FormDialog title="Console Access" onClose={onClose} onSubmit={async () => { await api('PUT', '/console-access', { approvedOnly: only, networks: list.split(/[\s,;]+/).filter(Boolean) }); onDone() }}>
    <Field label="Programs">{id => <><label className="tick"><input id={id} type="checkbox" checked={only} disabled={locked} onChange={e => setOnly(e.target.checked)} /> Only allow approved consoles</label>
      <p className="hint">{locked ? 'To turn this on, open this page in an OpenSite Console app that is approved in the list of consoles.' : 'Web browsers, and consoles that are not approved, can no longer sign in. Whoever is signed in with one is signed out.'}</p></>}</Field>
    <Field label="Allowed addresses">{id => <><textarea id={id} rows={5} value={list} onChange={e => setList(e.target.value)} placeholder={'192.168.1.20\n192.168.1.0/24'} spellCheck={false} /><p className="hint">One address or network per line. Leave empty to allow any address. Yours is {s.address}. The site server itself is always allowed. Agents and distribution points are not affected.</p></>}</Field>
    {only && <p className="banner">If no approved console is left, run <code>opensite-server reset-console-access</code> on the site server.</p>}</FormDialog>
}
