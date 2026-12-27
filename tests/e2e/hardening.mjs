// Part of the console test: user collections, agent upgrades, the site backup, and administrators with a limit.
import assert from 'node:assert/strict'
import { readdirSync } from 'node:fs'

const temporary = 'temporary pass 12', final = 'narrow bridge lantern 5'

export async function hardening({ page, tree, ribbon, dialog, fill, click, shot, work, collection }) {
  const node = name => tree.getByRole('button', { name, exact: true }).click(), row = name => page.getByRole('row', { name }), tab = name => page.getByRole('tab', { name }).click(), wizard = dialog.locator('.wizard').first(), next = () => click('Next >', dialog)
  await node('Assets and Compliance'); await node('User Collections'); await row(/^All Users/).waitFor(); await click('Create Collection', ribbon); await fill('Name', 'Editors', dialog); await next(); await click('Query', dialog)
  await dialog.getByLabel('Value', { exact: true }).fill('Editors'); await click('Test query', dialog); await dialog.getByText(/users match|user matches/).waitFor(); await shot('user-query'); await click('Save rule', dialog); await dialog.getByRole('cell', { name: 'Query 1', exact: true }).waitFor(); await next(); await click('Create', dialog); await click('Close', wizard)
  await row(/^Editors/).click(); await tab('Members'); await page.getByText('This collection has no members.').waitFor(); await shot('user-collections')
  await node('Device Collections'); await row(/^All Systems/).waitFor(); assert.equal(await row(/^Editors/).count(), 0)

  await node('Administration'); await node('Client Configuration'); if (!(await tree.getByRole('button', { name: 'Client Settings' }).isVisible())) await node('Client Configuration')
  await node('Client Settings'); await row(/Default Client/).click(); await click('Properties', ribbon); const pick = dialog.getByLabel('Upgrade agents in'); await pick.locator('option', { hasText: 'All Systems' }).waitFor({ state: 'attached' }); await pick.selectOption({ label: (await pick.locator('option').allTextContents()).find(t => t.startsWith('All Systems')) }); await shot('client-settings'); await click('OK', dialog); await dialog.waitFor({ state: 'hidden' }); await page.getByRole('region', { name: 'Details' }).getByText('All Systems').waitFor()

  await node('Site Backup'); await row(/Not set up/).click(); await click('Properties', ribbon)
  const folder = process.env.BACKUP ?? `${work}/backup`
  await fill('Folder on the site server', folder, dialog); await fill('Password', 'a long backup password', dialog); await fill('Password again', 'something else entirely', dialog); await click('OK', dialog); await dialog.getByText(/not the same/).waitFor(); await fill('Password again', 'a long backup password', dialog); await shot('backup-settings'); await click('OK', dialog); await dialog.waitFor({ state: 'hidden' })
  await row(/OK/).click(); await click('Back Up Now', ribbon); await click('Back up', dialog); await dialog.waitFor({ state: 'hidden' }); await page.getByText(/opensite-LAB-\d{8}-\d{6}\.osbackup/).first().waitFor(); await shot('backup'); if (!process.env.BACKUP) assert.equal(readdirSync(folder).length, 1)

  await node('Security'); if (!(await tree.getByRole('button', { name: 'Administrative Users' }).isVisible())) await node('Security')
  await node('Administrative Users'); await click('Add User', ribbon); await fill('User name', 'branch', dialog); await fill('Temporary password', temporary, dialog); await next(); await dialog.getByLabel(/Full Administrator/).check(); await next()
  await dialog.getByLabel('May work with').selectOption('some'); await next(); await dialog.getByText('Choose at least one collection.').waitFor(); await dialog.getByLabel(collection, { exact: true }).check(); await shot('add-user-limit'); await next(); await click('Create', dialog); await click('Close', wizard)
  await row(/^branch/).click(); await page.getByText(`Only: ${collection}`).waitFor()
}

/** Signs in as the limited user, right after another one has signed out. */
export async function limited({ page, tree, ribbon, dialog, fill, click, shot, collection }) {
  const node = name => tree.getByRole('button', { name, exact: true }), row = name => page.getByRole('row', { name })
  await fill('User name', 'branch'); await fill('Password', temporary); await click('Sign in')
  await fill('Current password', temporary, dialog); await fill('New password', final, dialog); await fill('Confirm new password', final, dialog); await click('Change password', dialog)
  await page.getByText(`limited to ${collection}`).waitFor()
  await node('Assets and Compliance').click(); await node('Device Collections').click(); await row(new RegExp('^' + collection)).click(); assert.equal(await row(/^All Systems/).count(), 0); assert.equal(await node('Users').count(), 0); assert.equal(await node('User Collections').count(), 0)
  for (const name of ['Properties', 'Maintenance Windows', 'Delete']) assert(await ribbon.getByRole('button', { name, exact: true }).isDisabled(), `${name} must be off for the collection that is the limit`)
  await shot('limited'); await node('Devices').click(); await row(/Windows 11/).first().waitFor(); assert(await ribbon.getByRole('button', { name: 'Install Agent' }).isDisabled())
  await node('Software Library').click(); await node('Applications').click(); await page.getByText('There are no items to show.').waitFor(); assert(await ribbon.getByRole('button', { name: 'Create Application' }).isDisabled()); await node('Task Sequences').click(); await row(/Install Windows 11/).click(); assert(await ribbon.getByRole('button', { name: 'Edit', exact: true }).isDisabled()); assert(!(await ribbon.getByRole('button', { name: 'Deploy', exact: true }).isDisabled()))
  await click('Deploy', ribbon); await dialog.getByLabel('Collection').locator('option', { hasText: collection }).waitFor({ state: 'attached' }); const options = await dialog.getByLabel('Collection').locator('option').allTextContents(); assert(options.length === 2 && options[1].startsWith(collection), options.join()); await click('Cancel', dialog)
}
