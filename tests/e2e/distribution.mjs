// Part of the console test: packages, boundary groups and distribution points.
// LINUX_DP=<user;password;ssh port> installs one over SSH on 127.0.0.1 as seen from the site server (tests/lab/linux-site.sh).
// WINDOWS_DP=<user;password;winrm port> does the same over WinRM (tests/lab/fake-winrm.py <port> as-admin), and runs the program from here.
import assert from 'node:assert/strict'
import { software } from './software.mjs'
import { spawn } from 'node:child_process'
import { createHash, randomBytes } from 'node:crypto'
import { appendFileSync, existsSync, mkdirSync, readdirSync, readFileSync, rmSync, statSync, writeFileSync } from 'node:fs'
import { hostname, tmpdir } from 'node:os'

const wait = ms => new Promise(r => setTimeout(r, ms))
export async function distribution({ page, tree, ribbon, dialog, fill, click, shot, work, agent }) {
  const node = name => tree.getByRole('button', { name, exact: true }).click(), row = name => page.getByRole('row', { name }), tab = name => page.getByRole('tab', { name }).click()
  const wizard = dialog.locator('.wizard'), pick = (label, v) => dialog.getByLabel(label, { exact: true }).selectOption(v), next = () => click('Next >', wizard), long = { timeout: 120000 }
  const source = `${work}/package`; rmSync(source, { recursive: true, force: true }); mkdirSync(`${source}/files`, { recursive: true })
  writeFileSync(`${source}/install.cmd`, 'echo hello'); writeFileSync(`${source}/files/data.bin`, randomBytes(24 * 1048576))

  await node('Administration'); await node('Distribution Points'); await row(/Online/).first().click(); await page.getByText(/\(the site server\)/).waitFor()
  assert(await ribbon.getByRole('button', { name: 'Delete' }).isDisabled(), 'the site server must stay a distribution point')
  await node('Distribution Point Groups'); await click('Create Group', ribbon); await fill('Name', 'All servers', dialog); await click('Create', dialog); await row(/All servers/).waitFor()

  if (process.env.LINUX_DP) {
    const [user, password, port] = process.env.LINUX_DP.split(';')
    await node('Distribution Points'); await click('Add Distribution Point', ribbon); await fill('Server name', '127.0.0.1', dialog); await pick('Operating system', 'linux'); await shot('dp-server'); await next()
    await fill('User name', user, dialog); await fill('Password', 'wrong', dialog); await fill('Port', port, dialog); await click('Check and continue', dialog)
    await dialog.getByText(/SSH key is not known yet/).waitFor(); await shot('dp-host-key'); await click('Trust this key', dialog)
    await click('Check and continue', dialog); await dialog.getByText('The user name, password or key was not accepted.').waitFor()
    await fill('Password', password, dialog); await click('Check and continue', dialog); await dialog.getByText(/Signed in to Ubuntu/).waitFor(); await fill('Speed limit (Mbit/s)', '40', dialog); await shot('dp-transfers'); await next()
    await dialog.getByLabel(/All servers/).check(); await shot('dp-groups'); await next(); await click('Install', dialog)
    await dialog.getByText('Online', { exact: true }).waitFor(long); await dialog.getByText(/content port can be reached/).waitFor(long); await shot('dp-installed'); await click('Close', wizard)
  }
  let dp
  const folder = `${tmpdir()}/opensite-dp-e2e`.replaceAll('\\', '/')
  if (process.env.WINDOWS_DP) {
    const [user, password, port] = process.env.WINDOWS_DP.split(';'), content = `${folder}/content`.replaceAll('/', '\\')
    rmSync(folder, { recursive: true, force: true })
    await node('Distribution Points'); await click('Add Distribution Point', ribbon); await fill('Server name', hostname(), dialog); await fill('Content folder', content, dialog); await fill('Content port', '8645', dialog); await next()
    await fill('User name', user, dialog); await fill('Password', password, dialog); await fill('Port', port, dialog); await click('Check and continue', dialog)
    await dialog.getByText(/Signed in to Microsoft Windows 11/).waitFor(long); await shot('dp-windows'); await next(); await dialog.getByLabel(/All servers/).check(); await next(); await click('Install', dialog)
    // The stand-in enrols instead of installing a service, so the test starts the program itself
    const exe = `${process.env.WINDOWS_DP_DATA}`
    for (let i = 0; i < 120 && !existsSync(`${exe}/dp.json`); i++) await wait(1000)
    dp = spawn(process.env.WINDOWS_DP_EXE, ['run'], { env: { ...process.env, OPENSITE_DP_DATA: exe }, stdio: 'ignore' })
    await dialog.getByText('Online', { exact: true }).waitFor(long); await click('Close', wizard)
  }
  try {
    await node('Software Library'); await node('Packages'); await click('Create Package', ribbon); await fill('Name', 'Lab Tool', dialog); await fill('Manufacturer', 'Contoso', dialog); await fill('Version', '1.0', dialog); await next()
    await click('Or use files that are already on the site server', dialog); await dialog.getByRole('button', { name: /source$/ }).waitFor(); await dialog.getByLabel('Upload folder').setInputFiles(source); await dialog.getByText('install.cmd').waitFor(long); await shot('package-source'); await next()
    await dialog.getByLabel(/The site server itself/).check(); await dialog.getByLabel(/All servers/).check(); await shot('package-distribution'); await next(); await shot('package-summary'); await click('Create', dialog); await click('Close', wizard)
    await row(/Lab Tool.*Ready/).click(long); await tab('Files'); await page.getByRole('cell', { name: 'files/data.bin' }).waitFor(); await tab('Content Status')
    if (process.env.LINUX_DP) { await page.getByRole('cell', { name: 'Downloading' }).first().waitFor(); await shot('package-progress') }
    const total = 1 + !!process.env.LINUX_DP + !!process.env.WINDOWS_DP
    await row(new RegExp(`Lab Tool.*Ready.*${total} of ${total}`)).waitFor(long); await shot('package-complete')
    if (dp) {
      const store = `${folder}/content/store`, files = readdirSync(store, { recursive: true }).map(f => `${store}/${f}`).filter(f => statSync(f).isFile())
      for (const f of files) assert.equal(createHash('sha256').update(readFileSync(f)).digest('hex'), f.slice(-64))
      const big = files.sort((a, b) => statSync(b).size - statSync(a).size)[0]
      writeFileSync(big, Buffer.alloc(statSync(big).size)) // damage it, then let the console find and repair it
      await node('Administration'); await node('Distribution Points'); await row(new RegExp(hostname(), 'i')).click(); await click('Validate', ribbon); await click('Validate', dialog.locator('footer')); await tab('Content')
      await page.getByText(/1 damaged part was found and replaced/).waitFor(long); await shot('dp-repaired'); assert.equal(createHash('sha256').update(readFileSync(big)).digest('hex'), big.slice(-64))
      // Stops halfway through an update and picks up again
      await click('Properties', ribbon); await fill('Speed limit (Mbit/s)', '16', dialog); await click('OK', dialog); await dialog.waitFor({ state: 'hidden' })
      writeFileSync(`${source}/files/more.bin`, randomBytes(30 * 1048576)); appendFileSync(`${source}/install.cmd`, ' again')
      await node('Software Library'); await node('Packages'); await row(/Lab Tool/).dblclick(); await next(); await dialog.getByLabel('Upload folder').setInputFiles(source); await next(); await dialog.getByText(/Wait until the upload/).waitFor(); await dialog.getByText('Stop upload').waitFor({ state: 'hidden', ...long }); await next(); await click('Save', dialog); await click('Close', wizard)
      await row(/Lab Tool/).click(); await click('Update Content', ribbon); await click('Update', dialog.locator('footer'))
      const count = () => readdirSync(store, { recursive: true }).filter(f => !f.endsWith('.tmp') && statSync(`${store}/${f}`).isFile()).length, before = files.length
      for (let i = 0; i < 240 && count() < before + 3; i++) await wait(250)
      dp.kill(); await wait(1000); const partial = count(); assert(partial > before && partial < before + 9, `interrupted at ${partial} of about ${before + 9} files`)
      console.log(`Windows distribution point stopped during an update: ${before} parts before, ${partial} when it stopped`)
      dp = spawn(process.env.WINDOWS_DP_EXE, ['run'], { env: { ...process.env, OPENSITE_DP_DATA: process.env.WINDOWS_DP_DATA }, stdio: 'ignore' })
      await tab('Summary'); await page.getByText(/^2, /).waitFor(long); await tab('Content Status'); await row(new RegExp(`Lab Tool.*${total} of ${total}`)).waitFor(long); await shot('package-updated')
    }
    if (agent) await software({ page, tree, ribbon, dialog, fill, click, shot, work, dp: dp && hostname() })
    await node('Administration'); await node('Boundary Groups'); await click('Create Boundary Group', ribbon); await fill('Name', 'Branch office', dialog); await fill('IP addresses', '10.9.0.0/33', dialog); await click('Create', dialog); await dialog.getByText(/is not a subnet like/).waitFor()
    await fill('IP addresses', '10.9.0.0/24\n10.9.1.5-10.9.1.20', dialog); if (process.env.LINUX_DP) await dialog.getByLabel('127.0.0.1').check(); await dialog.getByLabel(/also use the default/).uncheck(); await shot('boundary-group'); await click('Create', dialog); await row(/Branch office/).waitFor()
    await click('Find for Computer', ribbon); await fill("Computer's IP address", '10.9.1.7', dialog); await dialog.getByLabel('For package').selectOption({ index: 1 }); await click('Find', dialog)
    await dialog.getByText(process.env.LINUX_DP ? /127\.0\.0\.1.*from Branch office/ : /None\. No distribution point/).waitFor(); await shot('locate'); await click('Close', dialog.locator('footer'))
    await node('Sites'); await click('Content Sources', ribbon); await dialog.getByText(/Always allowed/).waitFor(); await fill('More folders', '/no/such/folder', dialog); await click('OK', dialog); await dialog.getByRole('alert').waitFor(); await shot('content-sources'); await click('Cancel', dialog)
    await node('Monitoring'); await node('Distribution Status'); await row(/Lab Tool.*Complete/).first().click(); await page.getByRole('table', { name: 'Distribution point' }).waitFor(); await shot('distribution-status')
    await node('Remote Installations'); if (process.env.LINUX_DP) { await row(/127\.0\.0\.1.*Succeeded/).click(); assert(!/token [0-9a-f]{20}/.test(await page.locator('pre.log').innerText())); await shot('remote-installs') }
    if (process.env.WINDOWS_DP) {
      const [user, , port] = process.env.WINDOWS_DP.split(';')
      await node('Assets and Compliance'); await node('Devices'); await click('Install Remotely', ribbon); await fill('Computers', '127.0.0.1', dialog); await fill('User name', user, dialog); await fill('Password', 'wrong', dialog); await fill('Port', port, dialog); await shot('push-agent'); await click('Install', dialog)
      await node('Monitoring'); await node('Remote Installations'); await row(/127\.0\.0\.1 Agent Failed/).click(long); await page.getByText(/password was not accepted/).waitFor()
    }
    await node('Software Library'); await node('Packages'); await row(/Lab Tool/).click(); await click('Delete', ribbon); await click('Delete', dialog.locator('footer')); await row(/Lab Tool/).waitFor({ state: 'detached' })
    if (agent) {
      const drop = async () => { await click('Delete', ribbon); await click('Delete', dialog.locator('footer')) }
      await node('Applications'); await row(/Lab Tool/).click(); await drop(); await dialog.getByRole('alert').waitFor(); await click('Cancel', dialog) // still deployed
      await node('Monitoring'); await node('Deployments'); await row(/Lab Tool/).click(); await drop(); await row(/Lab Tool/).waitFor({ state: 'detached' })
      await node('Software Library'); await node('Applications'); await row(/Lab Tool/).click(); await drop(); await row(/Lab Tool/).waitFor({ state: 'detached' })
    }
    if (dp) { for (let i = 0; i < 60 && readdirSync(`${folder}/content/store`, { recursive: true }).some(f => /[0-9a-f]{64}/.test(f)); i++) await wait(500); assert(!readdirSync(`${folder}/content/store`, { recursive: true }).some(f => /[0-9a-f]{64}/.test(f)), 'deleted content must leave the distribution point') }
  } finally { dp?.kill(); if (dp) rmSync(folder, { recursive: true, force: true, maxRetries: 5, retryDelay: 500 }) }
}
