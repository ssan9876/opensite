// Part of the console test: Active Directory (if AD is set) and a real agent on this Windows computer (if AGENT is set).
// The agent runs as the current user from a temporary folder. Nothing is installed.
import { pipe } from './software.mjs'
import assert from 'node:assert/strict'
import { execFileSync, spawn } from 'node:child_process'
import { mkdirSync, readFileSync } from 'node:fs'
import { hostname } from 'node:os'

export async function devices({ page, tree, ribbon, dialog, fill, click, shot, work }) {
  const node = name => tree.getByRole('button', { name, exact: true }).click(), row = name => page.getByRole('row', { name })
  const wizard = dialog.locator('.wizard'), pick = (label, v, root = dialog) => root.getByLabel(label, { exact: true }).selectOption(v)
  if (process.env.AD) {
    await node('Administration'); await node('Active Directory Domains'); await click('Connect Domain', ribbon)
    await fill('Domain controller', 'localhost', dialog); await fill('Account', 'svc-opensite@lab.test', dialog); await fill('Password', 'Lab-only-Passw0rd', dialog); await click('Next >', dialog)
    await dialog.getByText(/not from an authority/).waitFor(); await shot('ad-certificate'); await click('Trust this certificate', dialog); await click('Next >', dialog)
    await dialog.getByText('Connected to lab.test (LABTEST).').waitFor(); await dialog.getByLabel(/Allow users of this domain/).check(); await shot('ad-discovery'); await click('Connect', dialog); await click('Close', wizard)
    await row(/lab\.test OK/).click(); await shot('ad')
    await node('Administrative Users'); await click('Add User', ribbon); await pick('Account', 'domain'); await fill('Find', 'alice', dialog); await dialog.getByLabel('User', { exact: true }).selectOption({ index: 0 }); await shot('add-ad-user')
    await click('Next >', dialog); await dialog.getByLabel(/Read-only Analyst/).check(); await click('Next >', dialog); await click('Next >', dialog); await click('Create', dialog); await click('Close', wizard); await row(/LABTEST\\alice.*Active Directory/).waitFor()
    await node('Assets and Compliance'); await node('Users'); await row(/LABTEST\\bob/).click(); await shot('users')
  }
  if (!process.env.AGENT) return
  await node('Assets and Compliance'); await node('Devices'); await click('Install Agent', ribbon); await fill('Maximum computers', '1', dialog); await shot('install-agent'); await click('Create', dialog)
  const command = await dialog.getByLabel('Install command').inputValue(); await shot('install-command'); await click('Close', wizard)
  // Runs the real download and hash check, but stops short of installing
  const ps = c => execFileSync('powershell.exe', ['-NoProfile', '-Command', c], { encoding: 'utf8', timeout: 60000 }) // hangs if Windows asks for an administrator
  assert.match(ps(command.replace(/ install --server.*/, ' version')), /^\d+\.\d+\.\d+/)
  assert.throws(() => ps(command.replace(/'[0-9A-F]{64}'/g, "'" + '0'.repeat(64) + "'").replace(/ install --server.*/, ' version')), 'a changed download must be refused')
  const env = { ...process.env, OPENSITE_AGENT_DATA: `${work}/agent`, OPENSITE_AGENT_PIPE: pipe, OPENSITE_AGENT_NO_RESTART: '1' }, args = command.match(/--server.*/)[0].split(' ')
  mkdirSync(env.OPENSITE_AGENT_DATA, { recursive: true })
  console.log(execFileSync(process.env.AGENT, ['enroll', ...args], { env, encoding: 'utf8' }).trim().replace(/as .*/, 'as (device)'))
  assert.throws(() => execFileSync(process.env.AGENT, ['enroll', ...args], { env, stdio: 'pipe' }), 'a used-up token must be refused')
  const agent = spawn(process.env.AGENT, ['run'], { env, stdio: 'ignore' }), me = new RegExp(`^${hostname()} Online`, 'i'), name = new RegExp(hostname(), 'i')
  const stop = () => {
    agent.kill()
    const key = JSON.parse(readFileSync(`${env.OPENSITE_AGENT_DATA}/agent.json`, 'utf8')).KeyName
    execFileSync('certutil.exe', ['-user', '-csp', 'Microsoft Software Key Storage Provider', '-delkey', key], { stdio: 'ignore' })
  }
  try {
    await page.waitForTimeout(6000); await click('Refresh', ribbon); await row(me).first().click(); await page.getByText('Online').first().waitFor(); await page.getByRole('cell', { name: /Windows 1/ }).first().waitFor(); await shot('devices')
    await click('Resource Explorer', ribbon); await dialog.getByText('BIOS version').waitFor(); await shot('explorer'); await dialog.getByRole('button', { name: /Windows service/ }).click(); await fill('Search Windows service', 'spool', dialog); await dialog.getByRole('cell', { name: 'Print Spooler' }).waitFor(); await shot('explorer-services'); await click('Close', dialog.locator('footer'))
    const before = readFileSync(`${env.OPENSITE_AGENT_DATA}/agent.log`, 'utf8').split('Inventory sent').length
    await click('Collect Inventory', ribbon); await click('Send request', dialog)
    for (let i = 0; i < 20 && readFileSync(`${env.OPENSITE_AGENT_DATA}/agent.log`, 'utf8').split('Inventory sent').length === before; i++) await page.waitForTimeout(500)
    assert(readFileSync(`${env.OPENSITE_AGENT_DATA}/agent.log`, 'utf8').split('Inventory sent').length > before, 'run-now must reach the agent within seconds')

    await node('Device Collections'); await row(/All Systems/).waitFor(); await click('Create Collection', ribbon); await fill('Name', 'Windows 11 with Spooler', dialog); await shot('collection-general'); await click('Next >', dialog)
    await click('Query', dialog); await fill('Rule name', 'Spooler running', dialog); await fill('Value', 'Windows 11', dialog); await click('Add condition', dialog)
    const second = dialog.getByRole('group', { name: 'Condition 2' }); await pick('Inventory class', 'service', second); await pick('Field', 'displayName', second); await second.getByLabel('Value').fill('Print Spooler')
    await click('And, on the same item…', second); await second.getByLabel('Field').nth(1).selectOption('startType'); await second.getByLabel('Value').nth(1).fill('Automatic')
    await click('Test query', dialog); await dialog.getByText(/1 device matches/).waitFor(); await shot('query'); await click('Next >', wizard); await dialog.getByText('Save or discard the rule').waitFor(); await click('Save rule', dialog); await shot('rules')
    await click('Next >', dialog); await click('Create', dialog); await dialog.getByText(/was created/).waitFor(); await click('Close', wizard)
    await row(/Windows 11 with Spooler/).click(); await page.getByRole('tab', { name: 'Members' }).click(); await page.getByRole('table', { name: 'Members' }).getByRole('cell', { name }).waitFor(); await shot('members')
    await row(/Windows 11 with Spooler/).dblclick(); await click('Next >', dialog); await click('Edit', dialog); assert.equal(await dialog.getByLabel('Value').nth(1).inputValue(), 'Print Spooler'); await click('Discard', dialog); await click('Cancel', dialog)
    // Windows updates: what this computer needs, a ring that installs nothing by itself, and decisions about several updates at once
    await node('Software Library'); await node('Windows Updates'); await node('Update Rings'); await click('Create Update Ring', ribbon); await fill('Name', 'Test computers', dialog)
    await dialog.getByLabel('Collection', { exact: true }).selectOption({ label: 'Windows 11 with Spooler (1)' }); await shot('ring-general'); await click('Next >', dialog); await shot('ring-updates'); await pick('Install', 'approved'); await click('Next >', dialog)
    await dialog.getByLabel(/Switch off the automatic updates/).uncheck(); await shot('ring-installation'); await click('Next >', dialog); await shot('ring-summary'); await click('Create', dialog); await click('Close', wizard)
    await row(/Test computers/).click(); await page.getByRole('tab', { name: 'Devices' }).click(); await page.getByRole('table', { name: 'Devices' }).getByRole('cell', { name }).waitFor()
    await page.getByRole('table', { name: 'Devices' }).getByText('Up to date').waitFor({ timeout: 180000 }); await shot('ring-devices') // the first search starts a minute or so after the agent
    await node('All Updates'); await page.getByRole('row', { name: /Needed/ }).first().click(); const rows = page.getByRole('row', { name: /By ring/ }), all = await rows.count()
    if (all > 1) { await rows.nth(1).click({ modifiers: ['Control'] }); await shot('updates-several') }
    await click('Decline', ribbon); await shot('updates-decline'); await click('Decline', dialog.locator('footer')); await page.getByRole('row', { name: /Declined/ }).first().waitFor(); await page.getByRole('row', { name: /Declined/ }).first().click(); await shot('updates')
    await node('Assets and Compliance'); await node('Devices'); await row(me).first().click(); await page.getByRole('tab', { name: 'Windows Updates' }).click(); await page.getByRole('table', { name: 'Windows updates' }).waitFor(); await shot('device-updates')
    await node('BitLocker Recovery Keys'); await page.getByText('There are no items to show.').waitFor()
    return { stop, block: async () => { await node('Assets and Compliance'); await node('Devices'); await row(me).first().click(); await click('Block', ribbon); await click('Block', dialog.locator('footer')); await row(/Blocked/).waitFor() } }
  } catch (e) { stop(); throw e }
}
