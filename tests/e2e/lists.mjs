// Choosing a domain group or user, in the built console with a pretend server. Needs no site and no database: node lists.mjs
import { chromium } from 'playwright-core'
import assert from 'node:assert/strict'
import { createServer } from 'node:http'
import { readFileSync } from 'node:fs'
import { extname, join } from 'node:path'

const root = process.env.WWW ?? join(import.meta.dirname, '../../src/OpenSite.Server/wwwroot'), sent = []
const groups = [{ guid: 'g1', name: 'LAB\\OpenSite Admin', description: '' }, { guid: 'g2', name: 'LAB\\OpenSite Helpdesk', description: 'Help' }]
const answers = {
  '/setup/state': { configured: true, version: '0.0.0' }, '/ping': { siteCode: 'LAB', siteName: 'Lab', version: '0.0.0' },
  '/me': { id: 1, userName: 'admin', displayName: 'admin', mustChangePassword: false, permissions: ['*'], roles: ['Full Administrator'], limits: null },
  '/directories': [{ id: 1, dnsName: 'lab.test', signIn: true }], '/roles': [{ id: 1, name: 'Full Administrator', description: 'All' }],
  '/users': [{ id: 7, userName: 'LAB\\anna', displayName: 'Anna' }, { id: 8, userName: 'LAB\\bert', displayName: 'Bert' }],
}
const server = createServer((q, s) => {
  const u = new URL(q.url, 'http://x')
  if (!u.pathname.startsWith('/api/')) { const f = u.pathname === '/' ? '/index.html' : u.pathname; try { const b = readFileSync(join(root, f)); s.setHeader('Content-Type', { '.html': 'text/html', '.js': 'text/javascript', '.css': 'text/css', '.svg': 'image/svg+xml' }[extname(f)] ?? 'application/octet-stream'); s.end(b) } catch { s.statusCode = 404; s.end() } return }
  const p = u.pathname.slice(4); let body = ''
  q.on('data', d => body += d).on('end', () => {
    if (q.method !== 'GET') sent.push([p, JSON.parse(body || 'null')])
    const find = (u.searchParams.get('find') ?? '').toLowerCase()
    s.setHeader('Content-Type', 'application/json'); s.end(JSON.stringify(p === '/directories/1/groups' ? groups.filter(g => g.name.toLowerCase().includes(find)) : answers[p] ?? []))
  })
}).listen(0, '127.0.0.1')
await new Promise(r => server.once('listening', r))
const browser = await chromium.launch({ channel: process.env.CHANNEL ?? 'msedge' })
try {
  const page = await browser.newPage({ viewport: { width: 1280, height: 800 } }); page.setDefaultTimeout(10000); await page.goto(`http://127.0.0.1:${server.address().port}/`)
  const tree = page.locator('.nav'), ribbon = page.locator('.ribbon'), dialog = page.locator('dialog'), click = (n, r = page) => r.getByRole('button', { name: n, exact: true }).click()
  const chosen = l => l.evaluate(e => e.selectedIndex)
  await click('Administration', tree); if (!(await tree.getByRole('button', { name: 'Administrative Groups', exact: true }).isVisible())) await click('Security', tree)

  // The only result must not look chosen before it is, and one click must choose it.
  await click('Administrative Groups', tree); await click('Add Group', ribbon)
  await dialog.getByLabel('Group name').fill('OpenSite Admin'); await click('Find groups', dialog)
  const group = dialog.getByLabel('Group', { exact: true }); await group.waitFor(); assert.equal(await chosen(group), -1)
  await click('Next >', dialog); await dialog.getByText('Find and choose a group.').waitFor()
  await group.getByRole('option', { name: /OpenSite Admin/ }).click(); await click('Next >', dialog)
  await dialog.getByLabel(/Full Administrator/).check(); await click('Next >', dialog); await click('Next >', dialog); await click('Create', dialog); await click('Close', dialog)
  assert.equal(sent.find(x => x[0] === '/admin-groups')[1].guid, 'g1')

  // A chosen user that a new search hides is no longer chosen.
  await click('Administrative Users', tree); await ribbon.getByRole('button', { name: /^(Add|Create) .*User$/ }).first().click()
  await dialog.getByLabel('Account', { exact: true }).selectOption('domain'); const user = dialog.getByLabel('User', { exact: true }); assert.equal(await chosen(user), -1)
  await user.getByRole('option', { name: /anna/ }).click(); await dialog.getByLabel('Find', { exact: true }).fill('bert'); assert.equal(await chosen(user), -1)
  await click('Next >', dialog); await dialog.getByText('Choose a user.').waitFor()
  await user.getByRole('option', { name: /bert/ }).click(); await click('Next >', dialog); await dialog.getByLabel(/Full Administrator/).waitFor()
  console.log('Lists: passed')
} finally { await browser.close(); server.close() }
