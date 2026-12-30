import { useEffect, useState } from 'react'
import { api, Me } from './api'
import { command, inApp, menuInPage, proof } from './desktop'
import { FormDialog, Text } from './ui'

export const Wordmark = () => <span className="wordmark"><b>Open</b>Site</span>

export function SignIn({ onSignedIn }: { onSignedIn: (me: Me) => void }) {
  const [u, setU] = useState(''), [p, setP] = useState(''), [error, setError] = useState(''), [busy, setBusy] = useState(false), [site, setSite] = useState<any>(null), [refused, setRefused] = useState(false)
  useEffect(() => { api('GET', '/ping').then(setSite).catch(e => setError(e.message)); if (!inApp()) api('GET', '/console/challenge').then(r => setRefused(r.approvedOnly)).catch(() => {}) }, [])
  const go = async () => { setBusy(true); setError(''); try { onSignedIn(await api<Me>('POST', '/login', { userName: u, password: p, console: await proof() })) } catch (e: any) { setError(e.message); setP('') } finally { setBusy(false) } }
  return (
    <div className="welcome"><aside><div className="brand"><img src="/icon.svg" alt="" width="44" height="44" /><Wordmark /></div><p>Install, manage and update your Windows computers from one place.</p><small>{site ? `Version ${site.version}` : '\u00a0'}</small></aside>
    {refused ? <section className="signin"><h1>Use the desktop app</h1><p>Web browsers cannot sign in to {site?.siteName ?? 'this site'}. Open <strong>OpenSite Console</strong> on your computer instead.</p></section> : <form className="signin" onSubmit={e => { e.preventDefault(); go() }}>
      <h1>Sign in</h1>
      <p>{site ? <><span className="code">{site.siteCode}</span> {site.siteName}</> : '\u00a0'}</p>
      <Text label="User name" value={u} onChange={setU} autoFocus autoComplete="username" /><Text label="Password" type="password" value={p} onChange={setP} autoComplete="current-password" />
      {error && <p className="banner error" role="alert">{error}</p>}
      <footer><button className="primary" disabled={busy || !u || !p}>{busy ? 'Signing in…' : 'Sign in'}</button></footer>
      {menuInPage() && <button type="button" className="link" onClick={() => command('connect')}>Connect to another site…</button>}
    </form>}</div>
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
