// Serves the built console with made-up answers, for tests of the page itself. No site and no database.
import { createServer } from 'node:http'
import { createServer as createSecure } from 'node:https'
import { readFileSync } from 'node:fs'
import { extname, join } from 'node:path'

const types = { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.svg': 'image/svg+xml' }
export const base = {
  '/setup/state': { configured: true, version: '0.0.0' }, '/ping': { siteCode: 'LAB', siteName: 'Home lab', version: '0.0.0' },
  '/me': { id: 1, userName: 'admin', displayName: 'admin', mustChangePassword: false, permissions: ['*'], roles: ['Full Administrator'], limits: null },
}
/** Answers: what each path returns, or a function of the query. Everything else is an empty list. */
export async function pretend(answers, { root = process.env.WWW ?? join(import.meta.dirname, '../../src/OpenSite.Server/wwwroot'), tls, port = 0 } = {}) {
  const sent = [], all = { ...base, ...answers }
  const server = (tls ? (f => createSecure(tls, f)) : createServer)((q, s) => {
    const u = new URL(q.url, 'http://x')
    if (!u.pathname.startsWith('/api/')) { const f = u.pathname === '/' ? '/index.html' : u.pathname; try { const b = readFileSync(join(root, f)); s.setHeader('Content-Type', types[extname(f)] ?? 'application/octet-stream'); s.end(b) } catch { s.statusCode = 404; s.end() } return }
    const p = u.pathname.slice(4), a = all[p]; let body = ''
    q.on('data', d => body += d).on('end', () => {
      if (q.method !== 'GET') sent.push([p, JSON.parse(body || 'null')])
      s.setHeader('Content-Type', 'application/json')
      if (a === null) { s.statusCode = 401; return s.end('{}') }
      s.end(JSON.stringify(typeof a === 'function' ? a(u.searchParams) : a ?? []))
    })
  }).listen(port, '127.0.0.1')
  await new Promise(r => server.once('listening', r))
  return { url: `http${tls ? 's' : ''}://127.0.0.1:${server.address().port}/`, sent, close: () => server.close() }
}
