import { useEffect, useState } from 'react'
import { api, Me } from './api'
import { FormDialog, Text } from './ui'

export function SignIn({ onSignedIn }: { onSignedIn: (me: Me) => void }) {
  const [u, setU] = useState(''), [p, setP] = useState(''), [error, setError] = useState(''), [busy, setBusy] = useState(false), [site, setSite] = useState<any>(null)
  useEffect(() => { api('GET', '/ping').then(setSite).catch(e => setError(e.message)) }, [])
  const go = async () => { setBusy(true); setError(''); try { onSignedIn(await api<Me>('POST', '/login', { userName: u, password: p })) } catch (e: any) { setError(e.message); setP('') } finally { setBusy(false) } }
  return (
    <div className="center"><form className="card signin" onSubmit={e => { e.preventDefault(); go() }}>
      <header><img src="/icon.svg" alt="" width="28" height="28" /><h1>OpenSite Console</h1></header>
      <p>{site ? `${site.siteCode} - ${site.siteName}` : '\u00a0'}</p>
      <Text label="User name" value={u} onChange={setU} autoFocus autoComplete="username" /><Text label="Password" type="password" value={p} onChange={setP} autoComplete="current-password" />
      {error && <p className="banner error" role="alert">{error}</p>}
      <footer><button className="primary" disabled={busy || !u || !p}>{busy ? 'Signing in…' : 'Sign in'}</button></footer>
    </form></div>
  )
}

export function ChangePassword({ forced, onClose, onChanged }: { forced?: boolean; onClose: () => void; onChanged: () => void }) {
  const [cur, setCur] = useState(''), [p, setP] = useState(''), [again, setAgain] = useState('')
  return (
    <FormDialog title="Change password" submit="Change password" onClose={onClose} onSubmit={async () => { if (p !== again) throw new Error('The new passwords do not match.'); await api('POST', '/me/password', { current: cur, new: p }); onChanged() }}>
      {forced && <p>Your password is temporary. Choose a new one to continue.</p>}
      <Text label="Current password" type="password" value={cur} onChange={setCur} autoComplete="current-password" /><Text label="New password" type="password" value={p} onChange={setP} autoComplete="new-password" hint="At least 12 characters." />
      <Text label="Confirm new password" type="password" value={again} onChange={setAgain} autoComplete="new-password" />
    </FormDialog>
  )
}
