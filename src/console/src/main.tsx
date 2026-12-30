import { useCallback, useEffect, useState } from 'react'
import { createRoot } from 'react-dom/client'
import { api, Me, setSignedOutHandler } from './api'
import { command, menuInPage } from './desktop'
import { SetupWizard } from './SetupWizard'
import { applyTheme, fetchSite, Shell } from './Shell'
import { ChangePassword, SignIn } from './SignIn'
import './styles.css'

function App() {
  const [state, setState] = useState<{ configured: boolean; version: string } | null>(null), [me, setMe] = useState<Me | null>(null), [ready, setReady] = useState(false), [site, setSite] = useState<any>(null), [error, setError] = useState('')
  const start = useCallback(async () => {
    setError('')
    try {
      const s = await api('GET', '/setup/state'); setState(s)
      if (s.configured) { fetchSite().then(setSite).catch(() => {}); try { setMe(await api<Me>('GET', '/me')) } catch (e: any) { if (e.status !== 401) throw e } }
      setReady(true)
    } catch (e: any) { setError(e.message) }
  }, [])
  // From here on the pages offer what the app's own menu has
  useEffect(() => {
    if (!state?.configured || !menuInPage()) return
    command('menu')
    const k = (e: KeyboardEvent) => { if (e.ctrlKey && e.key === 'o') { e.preventDefault(); command('connect') } }
    addEventListener('keydown', k); return () => removeEventListener('keydown', k)
  }, [state?.configured])
  useEffect(() => { setSignedOutHandler(() => setMe(null)); start() }, [start])
  const signOut = async () => { try { await api('POST', '/logout') } catch { /* the session has already ended */ } setMe(null) }
  if (error) return <div className="center"><div className="card notice"><header><img src="/icon.svg" alt="" width="28" height="28" /><h1>OpenSite Console</h1></header><p className="banner error" role="alert">{error}</p><footer><button className="primary" onClick={start}>Try again</button></footer></div></div>
  if (!ready || !state) return <div className="center splash" role="status"><div><img src="/icon.svg" alt="" width="56" height="56" /><p>Connecting…</p></div></div>
  if (!state.configured) return <SetupWizard version={state.version} onDone={start} />
  if (!me) return <SignIn onSignedIn={m => { setMe(m); fetchSite().then(setSite).catch(() => {}) }} />
  if (me.mustChangePassword) return <div className="center"><ChangePassword forced onClose={() => { if (me.mustChangePassword) api('GET', '/me').then(m => m.mustChangePassword ? signOut() : setMe(m)).catch(() => setMe(null)) }} onChanged={() => {}} /></div>
  return <Shell key={me.id} me={me} site={site} signOut={signOut} reloadSite={() => fetchSite().then(setSite)} />
}
applyTheme()
createRoot(document.getElementById('root')!).render(<App />)
