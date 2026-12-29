// Part of the console test: a real agent on this computer installs real (harmless) software. "installed" means one file in the work folder.
import assert from 'node:assert/strict'
import { copyFileSync, existsSync, mkdirSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { connect } from 'node:net'
import { hostname, networkInterfaces } from 'node:os'

export const pipe = 'OpenSiteAgentTest'
export const center = (command, id = 0) => new Promise((ok, bad) => { let text = ''; const c = connect('\\\\.\\pipe\\' + pipe, () => c.write(JSON.stringify({ command, id }) + '\n')); c.on('data', d => { text += d; if (text.endsWith('\n')) { ok(JSON.parse(text)); c.end() } }); c.on('error', bad) })

/** dp: name of a distribution point that must be the one used, or undefined for the site server */
export async function software({ page, tree, ribbon, dialog, fill, click, shot, work, dp }) {
  const node = name => tree.getByRole('button', { name, exact: true }).click(), row = name => page.getByRole('row', { name }), tab = name => page.getByRole('tab', { name }).click(), wizard = dialog.locator('.wizard').first(), long = { timeout: 90000 }
  const next = (d = dialog) => click('Next >', d), log = () => readFileSync(`${work}/agent/agent.log`, 'utf8'), source = `${work}/app-source`, target = `${work}/installed`.replaceAll('/', '\\'), type = page.getByRole('dialog', { name: /Deployment Type/ })
  const until = async (what, f) => { for (let i = 0; i < 240; i++) { if (await f()) return; await page.waitForTimeout(250) } throw new Error('Timed out: ' + what + '\n' + log().slice(-1500)) }
  rmSync(source, { recursive: true, force: true }); rmSync(target, { recursive: true, force: true }); mkdirSync(`${source}/payload`, { recursive: true })
  writeFileSync(`${source}/setup.cmd`, `@echo off\r\nmkdir "${target}" 2>nul\r\ncopy /y "%~dp0payload\\tool.txt" "${target}\\tool.txt" >nul || exit /b 5\r\nexit /b 0\r\n`); writeFileSync(`${source}/payload/tool.txt`, 'version one')
  copyFileSync(new URL('../OpenSite.Server.Tests/data/sample.msi', import.meta.url), `${source}/sample.msi`)
  if (dp) {
    const ip = Object.values(networkInterfaces()).flat().filter(a => a.family === 'IPv4' && !a.internal).map(a => a.address)
    await node('Administration'); await node('Boundary Groups'); await click('Create Boundary Group', ribbon); await fill('Name', 'This computer', dialog); await fill('IP addresses', ip.map(a => a + '/32').join('\n'), dialog); await dialog.getByLabel(dp, { exact: true }).check(); await dialog.getByLabel(/also use the default/).uncheck(); await click('Create', dialog); await row(/This computer/).waitFor()
  }

  await node('Software Library'); await node('Applications'); await click('Create Application', ribbon); await fill('Name', 'Tool', dialog); await next()
  await click('Add deployment type…', dialog); await type.getByLabel('Upload folder').setInputFiles(source); await type.getByRole('button', { name: 'Use its details' }).click(long); await type.getByText(/Lab Tool 2\.5\.1 by Contoso GmbH/).waitFor(); await shot('app-content'); await next(type)
  assert.match(await type.getByLabel('Uninstall').inputValue(), /msiexec \/x \{0F6A2B52-/); await shot('app-commands')
  await fill('Install', 'setup.cmd', type); await fill('Uninstall', `cmd.exe /c del "${target}\\tool.txt"`, type); await next(type)
  await type.getByLabel('Look for').selectOption('file'); await next(type); await type.getByText(/fill in every field/).waitFor(); await fill('Path', `${target}\\tool.txt`, type); await shot('app-detection'); await next(type); await shot('app-requirements'); await click('OK', type)
  await dialog.getByRole('cell', { name: 'setup.cmd' }).waitFor(); await shot('app-types'); await next(); await next(); await (dp ? dialog.getByLabel(dp, { exact: true }) : dialog.getByLabel(/The site server itself/)).check(); await next(); await click('Create', dialog); await click('Close', wizard)
  await row(/Lab Tool.*2\.5\.1.*Ready.*1 of 1/).click(long); await tab('Deployment Types'); await page.getByText(/File or folder .*tool\.txt exists/).waitFor(); await shot('applications')

  const collection = 'Windows 11 with Spooler (1)'
  await click('Deploy', ribbon); await dialog.getByLabel('Collection').selectOption(collection); await next(); await dialog.getByLabel('Purpose').selectOption('required'); await shot('deploy-purpose'); await next(); await next(); await shot('deploy-experience'); await next(); await dialog.getByText('1 computer now').waitFor(); await shot('deploy-summary'); await click('Deploy', dialog); await click('Close', wizard)
  await until('installed', () => existsSync(`${target}\\tool.txt`)); assert.equal(readFileSync(`${target}\\tool.txt`, 'utf8'), 'version one')
  await node('Monitoring'); await node('Deployments'); await row(/Lab Tool.*Required.*Complete/).click(long); await page.getByRole('cell', { name: 'Succeeded' }).waitFor(long); await shot('deployments')
  await until('download line', () => /Downloaded Lab Tool/.test(log())); const from = log().match(/Downloaded Lab Tool .* from (\S+):(\d+)/); console.log(`Application downloaded from ${from[1] === hostname() ? 'the Windows distribution point' : from[1]}, port ${from[2]}`)
  if (dp) { assert.equal(from[1], dp); assert.equal(from[2], '8645') }

  // A package program that fails, seen by the administrator with its code
  await node('Software Library'); await node('Packages'); const pack = row(/Lab Tool/); await pack.click(); await click('Programs', ribbon); await fill('Name', 'Broken', dialog); await fill('Command', 'cmd.exe /c exit 1603', dialog); await click('OK', dialog); await dialog.waitFor({ state: 'hidden' })
  await page.waitForTimeout(500); await click('Refresh', ribbon); await until('program counted', async () => !(await ribbon.getByRole('button', { name: 'Deploy', exact: true }).isDisabled()))
  await click('Deploy', ribbon); await dialog.getByLabel('Program').selectOption('Broken'); await dialog.getByLabel('Collection').selectOption(collection); await next(); await dialog.getByLabel('Purpose').selectOption('required'); await next(); await dialog.getByLabel('Repeat').selectOption('weeks'); await fill('Every (weeks)', '2', dialog); await shot('deploy-repeat'); await next(); await next(); await dialog.getByText('Every 2 weeks').waitFor(); await click('Deploy', dialog); await click('Close', wizard)
  await node('Monitoring'); await node('Deployments'); await row(/Broken.*Error/).click(long); await page.getByText(/ended with code 1603/).waitFor(); await tab('Summary'); await page.getByText('Every 2 weeks').waitFor(); await shot('deployment-failed')
  await click('Delete', ribbon); await click('Delete', dialog.locator('footer')); await row(/Broken/).waitFor({ state: 'detached' })

  // Offered instead of required: Software Center shows it, removes it and installs it again
  await row(/Lab Tool/).click(); await click('Properties', ribbon); await dialog.getByLabel('Purpose').selectOption('available'); await next(); await next(); await click('Save', dialog); await click('Close', wizard)
  const item = async () => (await center('list')).items.find(i => i.name === 'Lab Tool')
  await until('offered', async () => (await item())?.canUninstall); const { id } = await item()
  assert.equal((await center('uninstall', id)).error, null); await until('removed', () => !existsSync(`${target}\\tool.txt`)); await until('available again', async () => (await item()).canInstall)
  assert.equal((await center('install', id)).error, null); await until('installed again', () => existsSync(`${target}\\tool.txt`))
  assert((await center('install', 4711)).error); assert((await center('format c:', 1)).error)
  await until('settled', async () => (await item()).canUninstall)
  if (process.env.CENTER) await process.env.CENTER && (await import('node:child_process')).execFileSync('powershell.exe', ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', new URL('../lab/center-window.ps1', import.meta.url).pathname.slice(1), process.env.CENTER, `${work}/software-center.png`, 'Uninstall'], { env: { ...process.env, OPENSITE_AGENT_PIPE: pipe }, stdio: 'inherit' })

  await node('Assets and Compliance'); await node('Device Collections'); await row(/Windows 11 with Spooler/).click(); await click('Maintenance Windows', ribbon); await click('Add window', dialog); await shot('maintenance-window'); await click('OK', dialog); await tab('Maintenance Windows'); await page.getByText('Every day at 22:00 for 360 minutes').waitFor()
  await node('Devices'); await row(new RegExp(`^${hostname()} O(n|ff)line`, 'i')).first().click(); await tab('Deployments'); await page.getByRole('table', { name: 'Deployment' }).getByRole('cell', { name: 'Succeeded' }).waitFor(); await shot('device-deployments')
}
