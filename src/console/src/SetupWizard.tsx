import { useEffect, useState } from 'react'
import { api } from './api'
import { Step, Text, WizardPages } from './ui'

interface Check { name: string; status: string; detail: string; fix: string }
const Checks = ({ items }: { items: Check[] }) => (
  <ul className="checks">{items.map(c => <li key={c.name} className={c.status.toLowerCase()}><b>{c.status}</b><div><strong>{c.name}</strong><p>{c.detail}</p>{c.fix && <p className="fix">{c.fix}</p>}</div></li>)}</ul>
)

export function SetupWizard({ version, onDone }: { version: string; onDone: () => void }) {
  const [token, setToken] = useState(() => new URLSearchParams(location.hash.slice(1)).get('setup') ?? '')
  const [begin, setBegin] = useState<{ checks: Check[]; platform: string } | null>(null)
  const [f, setF] = useState({ siteCode: '', siteName: '', hostName: '', contentPath: '', dbHost: 'localhost', dbPort: '5432', dbName: 'opensite', dbUser: 'opensite', dbPassword: '', userName: 'admin', password: '', again: '' })
  const [errors, setErrors] = useState<Record<string, string>>({}), [fail, setFail] = useState(''), [check, setCheck] = useState<Check | null>(null)
  const set = (k: keyof typeof f) => (v: string) => { setF(x => ({ ...x, [k]: v })); setErrors({}); setFail(''); setCheck(null) }
  useEffect(() => { if (location.hash) history.replaceState(null, '', location.pathname) }, [])
  const call = (method: string, path: string, body?: unknown) => api(method, '/setup' + path, body, { 'X-Setup-Token': token.trim() })
  const database = () => ({ host: f.dbHost.trim(), port: Number(f.dbPort) || 0, name: f.dbName.trim(), user: f.dbUser.trim(), password: f.dbPassword })
  const request = () => ({ siteCode: f.siteCode.trim().toUpperCase(), siteName: f.siteName.trim(), hostName: f.hostName.trim(), contentPath: f.contentPath.trim(), database: database(), admin: { userName: f.userName.trim(), password: f.password } })
  const guard = (fn: () => Promise<boolean>) => async () => { setFail(''); try { return await fn() } catch (e: any) { setFail(e.message); return false } }
  const valid = async (...keys: string[]) => {
    const all = await call('POST', '/validate', request()), mine = Object.fromEntries(Object.entries(all).filter(([k]) => keys.includes(k))) as Record<string, string>
    setErrors(mine); return !Object.keys(mine).length
  }
  const problem = fail && <p className="banner error" role="alert">{fail}</p>

  const steps: Step[] = [
    { title: 'Welcome', leave: guard(async () => { const b = await call('GET', '/begin'); setBegin(b); setF(x => ({ ...x, hostName: x.hostName || b.hostName, contentPath: x.contentPath || b.contentPath })); return true }),
      body: <><p>This wizard sets up a new OpenSite site on this server. You need a PostgreSQL server and a login that can create a database.</p>
        <Text label="Setup code" value={token} onChange={v => { setToken(v); setFail('') }} autoFocus autoComplete="off" hint="Shown by the installer, and stored in setup-token.txt in the server's data folder. It proves that you have access to this server." />{problem}</> },
    { title: 'Prerequisites', leave: () => !begin?.checks.some(c => c.status === 'Fail'),
      body: <>{begin && <Checks items={begin.checks} />}{begin?.checks.some(c => c.status === 'Fail') && <p className="banner error">Fix the failed items, then go back one page and forward again.</p>}</> },
    { title: 'Site', leave: guard(async () => { if (!(await valid('siteCode', 'siteName', 'hostName', 'contentPath'))) return false; const c = await call('POST', '/check-content', { path: f.contentPath }); setCheck(c); return c.status !== 'Fail' }),
      body: <><p>The site code identifies this site everywhere and cannot be changed later.</p>
        <Text label="Site code" value={f.siteCode} onChange={v => set('siteCode')(v.toUpperCase())} maxLength={3} error={errors.siteCode} hint="Three letters or digits, for example LAB." />
        <Text label="Site name" value={f.siteName} onChange={set('siteName')} error={errors.siteName} />
        <Text label="Server address" value={f.hostName} onChange={set('hostName')} error={errors.hostName} hint="The name clients use to reach this server. The certificate is issued for it." />
        <Text label="Content folder" value={f.contentPath} onChange={set('contentPath')} error={errors.contentPath} hint="Holds applications, drivers and images. Choose a drive with plenty of space." />{check?.status === 'Fail' && <Checks items={[check]} />}{problem}</> },
    { title: 'Database', leave: guard(async () => { if (!(await valid('database', 'databaseName'))) return false; const c = await call('POST', '/check-database', database()); setCheck(c); return c.status !== 'Fail' }),
      body: <><Text label="PostgreSQL server" value={f.dbHost} onChange={set('dbHost')} error={errors.database} /><Text label="Port" value={f.dbPort} onChange={set('dbPort')} />
        <Text label="Database name" value={f.dbName} onChange={set('dbName')} error={errors.databaseName} hint="Created if it does not exist." /><Text label="Login" value={f.dbUser} onChange={set('dbUser')} autoComplete="off" />
        <Text label="Password" type="password" value={f.dbPassword} onChange={set('dbPassword')} autoComplete="off" />{check?.status === 'Fail' && <Checks items={[check]} />}{problem}</> },
    { title: 'Administrator', leave: guard(async () => { const ok = await valid('userName', 'password'); if (ok && f.password !== f.again) { setErrors({ again: 'The passwords do not match.' }); return false } return ok }),
      body: <><p>This account gets the Full Administrator role.</p><Text label="User name" value={f.userName} onChange={set('userName')} error={errors.userName} autoComplete="username" />
        <Text label="Password" type="password" value={f.password} onChange={set('password')} error={errors.password} hint="At least 12 characters. A few unrelated words work well." autoComplete="new-password" />
        <Text label="Confirm password" type="password" value={f.again} onChange={set('again')} error={errors.again} autoComplete="new-password" /></> },
    { title: 'Summary', next: 'Install', leave: guard(async () => { await call('POST', '/install', request()); return true }),
      body: <><p>Check these settings, then select Install.</p><dl className="props"><dt>Site</dt><dd>{f.siteCode} - {f.siteName}</dd><dt>Server address</dt><dd>{f.hostName}</dd><dt>Content folder</dt><dd>{f.contentPath}</dd><dt>Database</dt><dd>{f.dbName} on {f.dbHost}:{f.dbPort}</dd><dt>Administrator</dt><dd>{f.userName}</dd><dt>Roles</dt><dd>Site server, Management point</dd></dl>
        {check && <Checks items={[check]} />}{problem}</> },
    { title: 'Finished', final: true, next: 'Open the console', body: <><p className="banner ok">Site {f.siteCode} is installed and running.</p><p>Sign in as {f.userName} to continue. Back up the server's data folder: it holds the site's certificate authority and database login.</p></> },
  ]
  return <div className="center"><div className="card setup"><header><img src="/icon.svg" alt="" width="28" height="28" /><h1>OpenSite Setup</h1><span>{version}</span></header><WizardPages steps={steps} onFinish={onDone} busyText="Please wait…" /></div></div>
}
