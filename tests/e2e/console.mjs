// Drives setup and the console in a real browser against a freshly started, not yet configured server.
// env: URL, SETUP_TOKEN, DB (host;port;user;password), SHOTS (folder), CHANNEL (msedge or chrome)
import { chromium } from 'playwright-core'
import assert from 'node:assert/strict'
import { mkdirSync } from 'node:fs'
import { devices } from './devices.mjs'
import { distribution } from './distribution.mjs'
import { osd } from './osd.mjs'
import { hardening, limited } from './hardening.mjs'
import { access } from './access.mjs'

const { URL: url = 'https://localhost:8643', SETUP_TOKEN, DB = 'localhost;5441;opensite_test;lab-only-password', SHOTS = 'shots', CHANNEL = 'msedge', SITE_HOST = 'localhost', CONTENT } = process.env
mkdirSync(SHOTS, { recursive: true })
const [host, port, user, pass] = DB.split(';'), password = 'correct horse battery 9'
const browser = await chromium.launch({ channel: CHANNEL })
const ctx = await browser.newContext({ ignoreHTTPSErrors: true, viewport: { width: 1280, height: 800 } })
const page = await ctx.newPage(), problems = []
page.on('pageerror', e => problems.push('page error: ' + e.message))
page.on('console', m => { if (m.type() === 'error' && !/status of 4\d\d|ERR_CONNECTION_RESET/.test(m.text())) problems.push('console: ' + m.text()) })
page.setDefaultTimeout(15000)
let n = 0
process.on('uncaughtException', async e => { console.error(e, problems); await page.screenshot({ path: `${SHOTS}/failed.png` }).catch(() => {}); process.exit(1) })
const shot = name => page.screenshot({ path: `${SHOTS}/${String(++n).padStart(2, '0')}-${name}.png` })
const fill = (label, v, root = page) => root.getByLabel(label, { exact: true }).fill(v)
const ribbon = page.getByRole('toolbar', { name: 'Actions' })
// An action that does not fit in the row is in the menu at its end
const click = async (name, root = page) => { const b = root.getByRole('button', { name, exact: true }); if (root === ribbon && !(await b.isVisible()) && await ribbon.getByRole('button', { name: 'More', exact: true }).isVisible()) { await ribbon.getByRole('button', { name: 'More', exact: true }).click(); return page.getByRole('menuitem', { name, exact: true }).click() } await b.click(); if (name === 'Next >') await page.waitForTimeout(200) } // a second click on the same page of a wizard would be lost
const heading = name => page.getByRole('heading', { name, exact: true }).waitFor()

await page.goto(url)
await heading('Welcome')
await fill('Setup code', 'wrong'); await click('Next >')
await page.getByText('The setup code is not correct.').waitFor()
await page.goto('about:blank'); await page.goto(`${url}/#setup=${SETUP_TOKEN}`)
await heading('Welcome'); assert(!page.url().includes(SETUP_TOKEN), 'the setup code must not stay in the address bar')
await click('Next >'); await heading('Prerequisites'); await shot('prerequisites'); await click('Next >')
await heading('Site'); await fill('Site code', 'a'); await click('Next >'); await page.getByText('Use exactly three letters or digits.').waitFor()
await fill('Site code', 'lab'); await fill('Site name', 'Home lab'); await fill('Server address', SITE_HOST); if (CONTENT) await fill('Content folder', CONTENT)
await shot('site'); await click('Next >')
await heading('Database'); await fill('PostgreSQL server', host); await fill('Port', port); await fill('Database name', process.env.DBNAME ?? 'e2e_' + Date.now()); await fill('Login', user); await fill('Password', 'not the password'); await click('Next >')
await page.getByText('Fail', { exact: true }).waitFor(); await shot('database-error')
await fill('Password', pass); await click('Next >')
await heading('Administrator'); await fill('Password', password); await fill('Confirm password', password + 'x'); await click('Next >'); await page.getByText('The passwords do not match.').waitFor()
await fill('Confirm password', password); await click('Next >')
await heading('Summary'); await shot('summary'); await click('Install')
await heading('Finished'); await shot('finished'); await click('Open the console')

await fill('User name', 'admin'); await fill('Password', 'wrong password!'); await click('Sign in'); await page.getByText(/not correct/).waitFor()
await fill('Password', password); await shot('sign-in'); await click('Sign in')
await page.getByRole('row', { name: /LAB/ }).click(); await page.getByRole('tab', { name: 'Certificate' }).click(); await shot('sites')

const tree = page.getByRole('navigation'), dialog = page.getByRole('dialog')
await tree.getByRole('button', { name: 'Servers and Site System Roles' }).click(); await page.getByRole('row', { name: /Site server/ }).click(); await page.getByText('OK', { exact: true }).first().waitFor(); await shot('servers')
await tree.getByRole('button', { name: 'Administrative Users' }).click(); await page.getByRole('row', { name: /admin/ }).waitFor()
await click('Add User', ribbon); await fill('User name', 'viewer', dialog); await fill('Display name', 'Vic Viewer', dialog); await fill('Temporary password', 'temporary pass 12', dialog); await shot('add-user')
await click('Next >', dialog); await dialog.getByLabel(/Read-only Analyst/).check(); await shot('add-user-roles'); await click('Next >', dialog); await click('Next >', dialog); await click('Create', dialog); await dialog.getByText('User viewer was created.').waitFor(); await click('Close', dialog.locator('.wizard'))
await page.getByRole('row', { name: /viewer/ }).click({ button: 'right' }); await page.getByRole('menu').waitFor(); await shot('context-menu'); await page.keyboard.press('Escape')
await page.getByRole('row', { name: /viewer/ }).dblclick(); await dialog.getByLabel('Display name').fill('Vic the Viewer'); await click('OK', dialog); await page.getByRole('cell', { name: 'Vic the Viewer' }).waitFor()
await page.getByRole('row', { name: /^admin admin/ }).click(); assert(await ribbon.getByRole('button', { name: 'Delete' }).isDisabled(), 'own account must not be deletable')
await tree.getByRole('button', { name: 'Security Roles' }).click(); await click('Create Role', ribbon); await fill('Name', 'Helpdesk', dialog); await dialog.getByLabel('View site settings and servers').check(); await click('Create', dialog); await page.getByRole('row', { name: /Helpdesk/ }).waitFor(); await shot('roles')
await tree.getByRole('button', { name: 'Software Library' }).click(); await shot('library')
await tree.getByRole('button', { name: 'Operating Systems' }).click(); await tree.getByRole('button', { name: 'Driver Packages' }).click(); await page.getByText('There are no items to show.').waitFor()
await tree.getByRole('button', { name: 'Monitoring' }).click(); await tree.getByRole('button', { name: 'System Status' }).click()
if (!(await tree.getByRole('button', { name: 'Audit Log' }).isVisible())) await tree.getByRole('button', { name: 'System Status' }).click()
await tree.getByRole('button', { name: 'Audit Log' }).click(); await page.getByRole('row', { name: /Create role/ }).first().click(); await shot('audit')
const agent = await devices({ page, tree, ribbon, dialog, fill, click, shot, work: process.env.WORK ?? SHOTS })
try { await distribution({ page, tree, ribbon, dialog, fill, click, shot, work: process.env.WORK ?? SHOTS, agent: !!agent }); await osd({ page, tree, ribbon, dialog, fill, click, shot }); if (agent) await hardening({ page, tree, ribbon, dialog, fill, click, shot, work: process.env.WORK ?? SHOTS, collection: 'Windows 11 with Spooler' }); await agent?.block() } finally { agent?.stop() }

await page.locator('.account').click(); await page.getByRole('menuitem', { name: 'Sign out' }).click()
await fill('User name', 'viewer'); await fill('Password', 'temporary pass 12'); await click('Sign in')
await fill('Current password', 'temporary pass 12', dialog); await fill('New password', 'quiet river passage 7', dialog); await fill('Confirm new password', 'quiet river passage 7', dialog); await shot('forced-change'); await click('Change password', dialog)
await tree.getByRole('button', { name: 'Administration' }).click(); await tree.getByRole('button', { name: 'Administrative Users' }).click(); await page.getByRole('row', { name: /viewer/ }).waitFor()
assert(await ribbon.getByRole('button', { name: 'Add User' }).isDisabled(), 'a read-only user must not be able to add users'); await shot('viewer')
if (agent) { await page.locator('.account').click(); await page.getByRole('menuitem', { name: 'Sign out' }).click(); await limited({ page, tree, ribbon, dialog, fill, click, shot, collection: 'Windows 11 with Spooler' }) }
await page.emulateMedia({ colorScheme: 'dark' }); await shot('dark')
assert.deepEqual(problems, [])
await access({ browser, url, password, shots: SHOTS })
await browser.close()
console.log(`Console test passed, ${n} screenshots in ${SHOTS}`)
