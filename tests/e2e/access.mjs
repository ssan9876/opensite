// Part of the console test: approving a desktop console and turning web browsers off. The desktop app's part, signing, is played by the page itself.
import assert from 'node:assert/strict'

const desktop = () => {
  const listeners = new Set(), b64 = b => btoa(String.fromCharCode(...new Uint8Array(b)))
  const pair = crypto.subtle.generateKey({ name: 'ECDSA', namedCurve: 'P-256' }, true, ['sign'])
  window.chrome = { ...window.chrome, webview: {
    addEventListener: (_, f) => listeners.add(f), removeEventListener: (_, f) => listeners.delete(f),
    postMessage: async m => {
      const { privateKey, publicKey } = await pair
      const data = { type: 'proof', challenge: m.challenge, name: 'ADMIN-PC (admin)', key: b64(await crypto.subtle.exportKey('spki', publicKey)), signature: b64(await crypto.subtle.sign({ name: 'ECDSA', hash: 'SHA-256' }, privateKey, new TextEncoder().encode('OpenSite console sign-in\n' + m.challenge))) }
      for (const f of [...listeners]) f({ data })
    } } }
}

export async function access({ browser, url, password, shots }) {
  const open = async app => { const c = await browser.newContext({ ignoreHTTPSErrors: true, viewport: { width: 1280, height: 800 } }); if (app) await c.addInitScript(desktop); const p = await c.newPage(); p.setDefaultTimeout(15000); await p.goto(url); return p }
  const page = await open(true), tree = page.getByRole('navigation'), ribbon = page.locator('.ribbon'), dialog = page.locator('dialog'), shot = (p, n) => p.screenshot({ path: `${shots}/access-${n}.png` })
  const click = (n, r = page) => r.getByRole('button', { name: n, exact: true }).click()
  await page.getByLabel('User name', { exact: true }).fill('admin'); await page.getByLabel('Password', { exact: true }).fill(password); await click('Sign in')
  await click('Administration', tree); if (!(await tree.getByRole('button', { name: 'Consoles', exact: true }).isVisible())) await click('Security', tree)
  await click('Administrative Groups', tree); await click('Add Group', ribbon); if (!process.env.AD) await dialog.getByText('No domain allows console sign-in yet').waitFor(); await shot(page, 'groups'); await click('Cancel', dialog)
  await click('Consoles', tree); await page.getByRole('row', { name: /ADMIN-PC \(admin\) \(this one\).*Waiting/ }).waitFor()
  await click('Console Access', ribbon); assert(await dialog.getByLabel('Only allow approved consoles').first().isDisabled()); await click('Cancel', dialog)
  await page.getByRole('row', { name: /ADMIN-PC/ }).click(); await click('Approve', ribbon); await shot(page, 'approve'); await click('Approve', dialog); await page.getByRole('row', { name: /ADMIN-PC.*Approved/ }).waitFor(); await shot(page, 'consoles')
  await click('Console Access', ribbon); await dialog.getByLabel('Only allow approved consoles').first().check(); await dialog.getByLabel('Allowed addresses').fill('somewhere'); await click('OK', dialog); await dialog.getByText(/is not an address or network/).waitFor()
  await dialog.getByLabel('Allowed addresses').fill('10.1.2.3/24'); await shot(page, 'settings'); await click('OK', dialog); await dialog.waitFor({ state: 'hidden' })
  const other = await open(false); await other.getByRole('heading', { name: 'Use the desktop app' }).waitFor(); await shot(other, 'refused'); await other.context().close()
  await click('Console Access', ribbon); assert.equal(await dialog.getByLabel('Allowed addresses').inputValue(), '10.1.2.0/24'); await dialog.getByLabel('Only allow approved consoles').first().uncheck(); await dialog.getByLabel('Allowed addresses').fill(''); await click('OK', dialog); await dialog.waitFor({ state: 'hidden' })
  await click('Administration', tree); await click('Administration', page.locator('.crumbs')); await shot(page, 'overview')
  await page.context().close()
}
