// Part of the console test: images, a task sequence and its deployment with all safeguards. No computer is started and network boot stays off.
import assert from 'node:assert/strict'
import { randomBytes } from 'node:crypto'

/** A file with a real .wim header and description, but no Windows in it. */
function fakeWim(...names) {
  const xml = Buffer.from('\uFEFF<WIM>' + names.map((n, i) => `<IMAGE INDEX="${i + 1}"><NAME>${n}</NAME><TOTALBYTES>15000000000</TOTALBYTES><WINDOWS><ARCH>9</ARCH><EDITIONID>Enterprise</EDITIONID><VERSION><MAJOR>10</MAJOR><MINOR>0</MINOR><BUILD>26100</BUILD><SPBUILD>1</SPBUILD></VERSION><LANGUAGES><LANGUAGE>en-US</LANGUAGE></LANGUAGES></WINDOWS></IMAGE>`).join('') + '</WIM>', 'utf16le')
  const head = Buffer.alloc(208), body = randomBytes(2_000_000)
  head.write('MSWIM\0\0\0', 'latin1'); head.writeUInt16LE(1, 40); head.writeUInt16LE(1, 42); head.writeBigInt64LE(BigInt(xml.length), 72); head.writeBigInt64LE(BigInt(208 + body.length), 80)
  return Buffer.concat([head, body, xml])
}

export async function osd({ page, tree, ribbon, dialog, fill, click, shot }) {
  const node = name => tree.getByRole('button', { name, exact: true }).click(), row = name => page.getByRole('row', { name }), wizard = dialog.locator('.wizard').first(), next = () => click('Next >', dialog), long = { timeout: 60000 }
  await node('Software Library'); if (!(await tree.getByRole('button', { name: 'Boot Images' }).isVisible())) await node('Operating Systems')
  const add = async (list, button, name, file, buffer, page3) => {
    await node(list); await click(button, ribbon); await fill('Name', name, dialog); await next()
    await dialog.getByLabel('Upload files').setInputFiles({ name: file, mimeType: 'application/octet-stream', buffer }); await dialog.getByLabel('Image file').locator(`option[value="${file}"]`).waitFor({ state: 'attached', ...long })
    await dialog.getByLabel('Image file').selectOption(file); await next(); await dialog.getByRole('table', { name: 'Editions' }).waitFor(); await page3?.(); await shot(list.toLowerCase().replaceAll(' ', '-') + '-wizard'); await next()
    await dialog.getByLabel(/The site server itself/).check(); await next(); await click('Import', dialog); await click('Close', wizard); await row(new RegExp(`${name}.*Ready.*1 of 1`)).click(long)
  }
  await add('Boot Images', 'Add Boot Image', 'WinPE x64', 'winpe.wim', fakeWim('Windows PE'), async () => assert.equal(await dialog.getByLabel('Start this image').inputValue(), '1'))
  await add('Operating System Images', 'Add Operating System Image', 'Windows 11', 'install.wim', fakeWim('Windows 11 Pro', 'Windows 11 Enterprise')); await page.getByRole('tab', { name: 'Editions' }).click(); await page.getByRole('cell', { name: 'Windows 11 Enterprise' }).waitFor(); await shot('os-images')

  // A wrong file is refused with an explanation
  await click('Add Operating System Image', ribbon); await fill('Name', 'Broken', dialog); await next(); await dialog.getByLabel('Upload files').setInputFiles({ name: 'broken.wim', mimeType: 'application/octet-stream', buffer: Buffer.from('not an image') })
  await dialog.getByLabel('Image file').locator('option[value="broken.wim"]').waitFor({ state: 'attached' }); await dialog.getByLabel('Image file').selectOption('broken.wim'); await next(); await dialog.getByText(/not a Windows image/).waitFor(); await click('Cancel', dialog)

  await node('Task Sequences'); await click('Create Task Sequence', ribbon); await fill('Name', 'Install Windows 11', dialog); await dialog.getByLabel('Boot image').selectOption('WinPE x64'); await shot('sequence-general'); await next()
  await dialog.getByLabel('Image', { exact: true }).selectOption('Windows 11'); await dialog.getByLabel('Edition').selectOption('2: Windows 11 Enterprise'); await shot('sequence-image'); await next()
  await next(); await dialog.getByText(/Enter an administrator password/).waitFor(); await fill('Administrator password', 'lab password 1', dialog); await shot('sequence-settings'); await next()
  await dialog.getByLabel('Join').selectOption('domain'); await next(); await dialog.getByText(/Enter the domain/).waitFor(); await fill('Domain', 'corp.example.com', dialog); await fill('Account', 'joiner', dialog); await fill('Password', 'join password 1', dialog); await shot('sequence-network'); await next()
  const app = dialog.getByRole('group', { name: 'Install these applications' }).getByRole('checkbox'); if (await app.count()) await app.first().check()
  await next(); await dialog.getByRole('cell', { name: 'Join Domain', exact: true }).first().waitFor(); await shot('sequence-summary'); await click('Create', dialog); await click('Close', wizard)
  await row(/Install Windows 11/).click(); await page.getByRole('cell', { name: 'Format and Partition Disk' }).waitFor(); await shot('task-sequences')
  // Opening it again keeps the passwords and never shows them
  await click('Properties', ribbon); await dialog.getByLabel('Boot image').waitFor(); await next(); await next(); await dialog.getByText(/A password is saved/).waitFor(); assert.equal(await dialog.getByLabel('Administrator password').inputValue(), ''); await fill('Organization', 'Home lab', dialog); await next(); await next(); await next(); await click('Save', dialog); await click('Close', wizard)

  await node('Assets and Compliance'); await node('Device Collections'); await click('Create Collection', ribbon); await fill('Name', 'Reinstall', dialog); await next(); await next(); await click('Create', dialog).catch(() => {}); await click('Close', wizard)
  await node('Devices'); await click('Import Computer', ribbon); await fill('Computer name', 'new-pc-1', dialog); await fill('Network address (MAC)', '02:00:00:AA:BB:01', dialog); await dialog.getByLabel('Add to collection').selectOption('Reinstall'); await shot('import-computer'); await click('Import', dialog); await row(/NEW-PC-1.*No agent/).waitFor()

  await node('Software Library'); await node('Task Sequences'); await row(/Install Windows 11/).click(); await click('Deploy', ribbon); await dialog.getByLabel('Collection').selectOption('Reinstall (1)'); await next()
  await dialog.getByLabel('Purpose').selectOption('required'); await next(); await dialog.getByText('1 computer will be erased').waitFor(); await dialog.getByText('NEW-PC-1').waitFor(); await shot('deploy-sequence')
  await click('Deploy', dialog); await dialog.getByText('Enter 1 to confirm.').waitFor(); await fill('Type the number of computers to confirm', '1', dialog); await click('Deploy', dialog); await click('Close', wizard)
  await click('Deployment Settings', ribbon); await dialog.getByLabel('Offer to unknown computers').check(); await dialog.getByText(/anyone on the network/).waitFor(); await fill('Password', 'boot password', dialog); await shot('osd-settings'); await click('OK', dialog); await dialog.waitFor({ state: 'hidden' })

  await node('Assets and Compliance'); await node('Device Collections'); await row(/^Reinstall/).click(); await click('Protect', ribbon); await dialog.getByText(/never offered an operating system/).waitFor(); await click('Protect', dialog); await dialog.waitFor({ state: 'hidden' }); await page.getByText('Protected from operating system deployment').waitFor(); await shot('protected-collection')
  await node('Monitoring'); await node('Deployments'); await row(/Install Windows 11.*Reinstall.*Required/).click(); assert(await ribbon.getByRole('button', { name: 'Run Again' }).isDisabled(), 'a task sequence must not run again for a whole collection')
  await click('Properties', ribbon); await next(); await dialog.getByLabel('This deployment is active').uncheck(); await next(); await click('Save', dialog); await click('Close', wizard); await row(/Install Windows 11.*Not active/).waitFor()
  await click('Delete', ribbon); await click('Delete', dialog); await row(/Install Windows 11/).waitFor({ state: 'detached' }); await node('Operating System Deployments'); await shot('osd-runs')
  await node('Administration'); await node('Distribution Points'); await row(/site server|Online/i).first().click(); await click('Properties', ribbon); await dialog.getByLabel(/Start computers from the network/).check(); await dialog.getByLabel('Answer after (seconds)').waitFor(); await shot('pxe'); await click('Cancel', dialog)
}
