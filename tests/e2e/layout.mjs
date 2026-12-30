// Does the console fit? Opens its pages in several window sizes with a pretend server, checks that nothing is cut off, and takes pictures: SHOTS=<folder> node layout.mjs
import { chromium } from 'playwright-core'
import assert from 'node:assert/strict'
import { mkdirSync } from 'node:fs'
import { pretend } from './pretend.mjs'

const SHOTS = process.env.SHOTS ?? 'shots'; mkdirSync(SHOTS, { recursive: true })
const now = '2026-12-29T17:05:00Z', states = ['Online', 'Online', 'Offline', 'No agent', 'Online', 'Blocked']
const devices = Array.from({ length: 40 }, (_, i) => { const s = states[i % 6], none = s === 'No agent'; return { id: i + 1, uid: '7c1f0a52-' + (1000 + i), name: `${['PC', 'LAPTOP', 'KIOSK'][i % 3]}-${String(101 + i)}`, status: s, blocked: s === 'Blocked', userName: none ? '' : `LAB\\user${i + 1}`, osName: none ? '' : 'Windows 11 Pro', osVersion: none ? '' : '10.0.26200.7462', model: none ? '' : ['OptiPlex 7020', 'Latitude 5450', 'ThinkCentre M75q'][i % 3], manufacturer: none ? '' : 'Example', domain: 'lab.test', lastSeen: none ? null : now, addresses: ['192.0.2.' + (i + 10)], serialNumber: 'SN' + (4400 + i), hardwareId: 'a81f-' + i, agentVersion: none ? '' : '0.10.0', architecture: 'x64', enrolledAt: now, lastInventory: now } })
const step = (id, type, name, settings = {}, children) => ({ id, type, name, settings, children })
const fields = (...n) => n.map(x => ({ id: x.toLowerCase().replaceAll(' ', ''), label: x, type: 'text' }))
const { url, close } = await pretend({
  '/devices': devices, '/devices/1/collections': [{ id: 1, name: 'All Systems', addedAt: now }], '/devices/1/inventory': [
    { id: 'system', label: 'Computer', fields: fields('Name', 'Manufacturer', 'Model'), rows: [{ name: 'PC-101', manufacturer: 'Example', model: 'OptiPlex 7020' }] },
    { id: 'soft', label: 'Installed software', fields: fields('Name', 'Version', 'Publisher'), rows: Array.from({ length: 30 }, (_, i) => ({ name: 'Program ' + i, version: '1.' + i, publisher: 'Example' })) }],
  '/collections': [{ id: 1, name: 'All Systems', members: 40, rules: 1, status: 'OK', builtIn: true, changedAt: now, evaluatedAt: now, description: 'Every device' }, { id: 2, name: 'Office computers', members: 12, limitingName: 'All Systems', rules: 2, status: 'OK', changedAt: now, evaluatedAt: now, description: 'By name' }],
  '/task-sequences': [{ id: 1, name: 'Windows 11 Pro, office', images: ['Windows 11 25H2: Pro'], bootImage: 'Windows PE x64', deployments: 1, changedAt: now, createdAt: now, createdBy: 'admin', description: 'Standard computer', revision: 4, erases: true }],
  '/task-sequences/1': { id: 1, name: 'Windows 11 Pro, office', description: '', bootImageId: 1, secrets: [], missing: [], steps: [step('a', 'group', 'Install Operating System', {}, [step('b', 'partition-disk', 'Partition Disk'), step('c', 'apply-image', 'Apply Operating System'), step('d', 'apply-drivers', 'Auto Apply Drivers'), step('e', 'windows-settings', 'Apply Windows Settings')]), step('f', 'group', 'Configure', {}, [step('g', 'enable-bitlocker', 'Enable BitLocker')])] },
  '/images/boot': [{ id: 1, name: 'Windows PE x64', status: 'Ready', editions: [], sequences: [] }], '/images/os': [{ id: 2, name: 'Windows 11 25H2', status: 'Ready', editions: [{ index: 1, name: 'Windows 11 Pro' }], sequences: [], versions: 1, version: 1 }],
  '/site': { code: 'LAB', name: 'Home lab', hostName: 'site01.lab.test', version: '0.10.0', platform: 'Linux X64', created: now, contentPath: '/var/lib/opensite/content' },
  '/roles': [{ id: 1, name: 'Full Administrator', description: 'All permissions, including security.' }, { id: 2, name: 'Read-only Analyst', description: 'Views everything, changes nothing.' }],
})
const browser = await chromium.launch({ channel: process.env.CHANNEL ?? 'msedge' }), problems = []
/** Text or controls that stick out of the window, or a page that scrolls sideways. */
const check = async (page, what) => {
  const bad = await page.evaluate(() => {
    const out = [], w = document.documentElement.clientWidth, h = document.documentElement.clientHeight
    if (document.documentElement.scrollWidth > w) out.push('the page is wider than the window')
    if (document.documentElement.scrollHeight > h) out.push('the page is higher than the window')
    for (const e of document.querySelectorAll('.top button, .ribbon button, .bar button, .bar input, dialog, dialog button, .menu, .detail, .list, .scroll')) { const b = e.getBoundingClientRect(); if (b.width && (b.right > w + 1 || b.left < -1 || b.bottom > h + 1 && !e.closest('.body, section'))) out.push(`${e.className || e.tagName} "${(e.textContent || e.ariaLabel).slice(0, 30)}" ${Math.round(b.left)}-${Math.round(b.right)} x ${Math.round(b.top)}-${Math.round(b.bottom)}`) }
    const s = document.querySelector('main .scroll'); if (s && s.scrollWidth > s.clientWidth + 1) out.push('the list scrolls sideways')
    return out
  })
  for (const b of bad) problems.push(`${what}: ${b}`)
}
// The first is a 1920x1200 laptop at 150 %, less the taskbar and title bar.
const sizes = [['laptop', 1264, 690, 'dark'], ['laptop-light', 1264, 690, 'light'], ['desktop', 1920, 1000, 'light'], ['large', 2560, 1330, 'dark'], ['small', 1000, 640, 'light'], ['half', 760, 690, 'dark'], ['phone', 400, 800, 'light']]
try {
  for (const [name, width, height, colorScheme] of sizes) {
    const page = await browser.newPage({ viewport: { width, height }, colorScheme }); page.setDefaultTimeout(8000); page.on('pageerror', e => problems.push(`${name}: ${e.message}`))
    const dialog = page.locator('dialog'), button = (n, r = page) => r.getByRole('button', { name: n, exact: true }), look = async what => { await check(page, `${name}, ${what}`); await page.screenshot({ path: `${SHOTS}/${name}-${what}.png` }) }
    const act = async n => { const r = page.locator('.ribbon'); if (await button(n, r).isVisible()) return button(n, r).click(); await button('More', r).click(); await page.getByRole('menuitem', { name: n, exact: true }).click() }
    await page.goto(url + '#/devices'); await page.getByRole('row', { name: /PC-101/ }).waitFor(); await look('list')
    await page.getByRole('row', { name: /PC-101/ }).click(); await page.getByRole('tab', { name: 'Agent', exact: true }).waitFor(); await look('details')
    const more = button('More', page.locator('.ribbon')); if (await more.isVisible()) { await more.click(); await look('more'); await page.keyboard.press('Escape') }
    await page.locator('.account').click(); await page.getByRole('menuitem', { name: 'Sign out' }).waitFor(); await look('account'); await page.keyboard.press('Escape')
    await act('Resource Explorer'); await dialog.getByRole('button', { name: /Installed software/ }).click(); await look('explorer'); await dialog.locator('.x').click()
    await act('Delete'); await look('question'); await button('Cancel', dialog).click()
    await page.goto(url + '#/task-sequences'); await page.getByRole('row', { name: /office/ }).click(); await act('Edit'); await dialog.getByRole('treeitem', { name: 'Apply Windows Settings' }).click(); await look('editor'); await dialog.locator('.x').click()
    await act('Create Task Sequence'); await look('wizard'); await dialog.locator('.x').click()
    await page.goto(url + '#/admin-users'); await act('Add User'); await dialog.getByLabel('User name').fill('someone'); await dialog.getByLabel('Temporary password').fill('some words here'); await button('Next >', dialog).click(); await look('roles'); await dialog.locator('.x').click()
    await page.goto(url + '#/administration'); await look('overview')
    if (width < 860) { await page.goto(url + '#/devices'); await button('Navigation').click(); await look('navigation'); await page.getByRole('navigation', { name: 'Console' }).getByRole('button', { name: 'Device Collections' }).click(); await page.getByRole('row', { name: /Office computers/ }).waitFor(); assert(!(await page.locator('.nav').isVisible())) }
    if (name === 'laptop') {
      // Columns: hide one, make one wider, and go back to automatic. All of it survives a reload.
      await page.goto(url + '#/devices'); const head = n => page.getByRole('columnheader', { name: n }), columns = async n => { await button('Choose columns').click(); await page.locator('.menu').getByText(n, { exact: true }).click() }
      await head('Name').waitFor(); await columns('Signed-in user'); await head('Signed-in user').waitFor({ state: 'detached' })
      const g = await head('Name').locator('.grip').boundingBox(), before = (await head('Name').boundingBox()).width; await page.mouse.move(g.x + 4, g.y + 8); await page.mouse.down(); await page.mouse.move(g.x + 104, g.y + 8); await page.mouse.up()
      assert((await head('Name').boundingBox()).width > before + 60, 'dragging makes a column wider')
      await page.reload(); await head('Name').waitFor(); assert.equal(await head('Signed-in user').count(), 0); await columns('Automatic'); await head('Signed-in user').waitFor()
      // Another theme than Windows
      await page.locator('.account').click(); await page.getByRole('menuitemcheckbox', { name: 'Light' }).click(); assert.equal(await page.evaluate(() => getComputedStyle(document.querySelector('.list')).backgroundColor), 'rgb(255, 255, 255)')
    }
    await page.close()
  }
  const out = await pretend({ '/me': null }); for (const [n, w, h, c] of [sizes[0], sizes[6]]) { const p = await browser.newPage({ viewport: { width: w, height: h }, colorScheme: c }); await p.goto(out.url); await p.getByRole('heading', { name: 'Sign in' }).waitFor(); await check(p, n + ', sign-in'); await p.screenshot({ path: `${SHOTS}/${n}-sign-in.png` }); await p.close() } out.close()
  assert.deepEqual(problems, []); console.log('Layout: passed')
} catch (e) { console.log(problems.join('\n')); throw e } finally { await browser.close(); close() }
