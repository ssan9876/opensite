// Part of the console test: images, a task sequence and its deployment with all safeguards. No computer is started and network boot stays off.
import assert from 'node:assert/strict'
import { randomBytes } from 'node:crypto'
import { copyFileSync, mkdirSync, writeFileSync } from 'node:fs'
import { crc32 } from 'node:zlib'

/** A file with a real .wim header and description, but no Windows in it. */
function fakeWim(...names) {
  const xml = Buffer.from('\uFEFF<WIM>' + names.map((n, i) => `<IMAGE INDEX="${i + 1}"><NAME>${n}</NAME><TOTALBYTES>15000000000</TOTALBYTES><WINDOWS><ARCH>9</ARCH><EDITIONID>Enterprise</EDITIONID><VERSION><MAJOR>10</MAJOR><MINOR>0</MINOR><BUILD>26100</BUILD><SPBUILD>1</SPBUILD></VERSION><LANGUAGES><LANGUAGE>en-US</LANGUAGE></LANGUAGES></WINDOWS></IMAGE>`).join('') + '</WIM>', 'utf16le')
  const head = Buffer.alloc(208), body = randomBytes(2_000_000)
  head.write('MSWIM\0\0\0', 'latin1'); head.writeUInt16LE(1, 40); head.writeUInt16LE(1, 42); head.writeBigInt64LE(BigInt(xml.length), 72); head.writeBigInt64LE(BigInt(208 + body.length), 80)
  return Buffer.concat([head, body, xml])
}

/** A .zip file without compression. */
function zip(files) {
  const parts = [], list = []; let at = 0
  for (const [name, data] of Object.entries(files)) {
    const n = Buffer.from(name), h = Buffer.alloc(30), c = Buffer.alloc(46)
    h.writeUInt32LE(0x04034b50, 0); h.writeUInt16LE(20, 4); h.writeUInt32LE(crc32(data), 14); h.writeUInt32LE(data.length, 18); h.writeUInt32LE(data.length, 22); h.writeUInt16LE(n.length, 26)
    c.writeUInt32LE(0x02014b50, 0); c.writeUInt16LE(20, 4); c.writeUInt16LE(20, 6); h.copy(c, 16, 14, 28); c.writeUInt32LE(at, 42)
    parts.push(h, n, data); list.push(c, n); at += 30 + n.length + data.length
  }
  const e = Buffer.alloc(22), n = Object.keys(files).length; e.writeUInt32LE(0x06054b50, 0); e.writeUInt16LE(n, 8); e.writeUInt16LE(n, 10); e.writeUInt32LE(list.reduce((s, b) => s + b.length, 0), 12); e.writeUInt32LE(at, 16)
  return Buffer.concat([...parts, ...list, e])
}

export async function osd({ page, tree, ribbon, dialog, fill, click, shot }) {
  const node = name => tree.getByRole('button', { name, exact: true }).click(), row = name => page.getByRole('row', { name }), wizard = dialog.locator('.wizard').first(), next = () => click('Next >', dialog), long = { timeout: 60000 }
  await node('Software Library'); if (!(await tree.getByRole('button', { name: 'Boot Images' }).isVisible())) await node('Operating Systems')
  const add = async (list, button, name, file, buffer, page3) => {
    await node(list); await click(button, ribbon); await dialog.getByLabel('Upload files').setInputFiles({ name: file, mimeType: 'application/octet-stream', buffer }); await dialog.getByText(/was sent/).waitFor(long); await shot(list.toLowerCase().replaceAll(' ', '-') + '-upload'); await next()
    await dialog.getByRole('table', { name: 'Editions' }).waitFor(); await page3?.(); await shot(list.toLowerCase().replaceAll(' ', '-') + '-wizard'); await next(); assert.notEqual(await dialog.getByLabel('Name', { exact: true }).inputValue(), '', 'a name is suggested'); await fill('Name', name, dialog); await next()
    assert(await dialog.getByLabel(/The site server itself/).isChecked(), 'the site server is chosen at first')
    await dialog.getByLabel(/The site server itself/).check(); await next(); await click('Import', dialog); await click('Close', wizard); await row(new RegExp(`${name}.*Ready.*1 of 1`)).click(long)
  }
  await add('Boot Images', 'Add Boot Image', 'WinPE x64', 'winpe.wim', fakeWim('Windows PE'), async () => assert.equal(await dialog.getByLabel('Start this image').inputValue(), '1'))
  await add('Operating System Images', 'Add Operating System Image', 'Windows 11', 'install.wim', fakeWim('Windows 11 Pro', 'Windows 11 Enterprise')); await page.getByRole('tab', { name: 'Editions' }).click(); await page.getByRole('cell', { name: 'Windows 11 Enterprise' }).waitFor(); await shot('os-images')
  await click('Versions', ribbon); await dialog.getByRole('cell', { name: '1 (current)' }).waitFor(); await dialog.getByLabel('Note for version 1').fill('First release'); await dialog.getByLabel('Always keep version 1').click(); await dialog.locator('[aria-label="Always keep version 1"]:checked').waitFor(); await shot('image-versions'); await click('Close', dialog.locator('footer'))

  // A wrong file is refused with an explanation
  await click('Add Operating System Image', ribbon); await next(); await dialog.getByText(/Send an image file first/).waitFor(); await shot('upload-empty')
  await dialog.getByLabel('Upload files').setInputFiles({ name: 'broken.wim', mimeType: 'application/octet-stream', buffer: Buffer.from('not an image') }); await dialog.getByText(/not a Windows image/).waitFor()

  // The connection breaks during a large file. It goes on by itself, and nothing is sent again that has arrived
  const files = (process.env.WORK ?? 'shots') + '/files'; mkdirSync(files, { recursive: true }); writeFileSync(files + '/large.wim', Buffer.concat([fakeWim('Large'), Buffer.alloc(40 << 20)])); copyFileSync(files + '/large.wim', files + '/second.wim'); let tries = 0; const offsets = []
  await page.route(/\/api\/uploads\?/, r => { const at = Number(new URL(r.request().url()).searchParams.get('offset')); offsets.push(at); return at > 0 && tries++ < 2 ? r.abort('connectionreset') : r.continue() })
  await dialog.getByLabel('Upload files').setInputFiles(files + '/large.wim'); await dialog.getByText('Trying again…').waitFor(long); await shot('upload-retry'); await dialog.getByText(/large\.wim.*was sent/).waitFor(long)
  assert.equal(offsets.filter(o => o === 0).length, 1, 'the first part was sent once'); await page.unroute(/\/api\/uploads\?/)
  // Stopped by hand, then continued
  await page.route(/\/api\/uploads\?/, async r => { await new Promise(ok => setTimeout(ok, 1500)); return r.continue().catch(() => {}) })
  await dialog.getByLabel('Upload files').setInputFiles(files + '/second.wim'); await click('Stop upload', dialog); await dialog.getByText(/The upload was stopped/).waitFor(); await page.unroute(/\/api\/uploads\?/); await click('Continue upload', dialog); await dialog.getByText(/second\.wim.*was sent/).waitFor(long)
  // What nothing uses can be deleted; what an image uses cannot
  await click('↑ Up', dialog); await click('Delete second', dialog); await click('Delete for good', dialog); await dialog.getByRole('button', { name: '▸ second' }).waitFor({ state: 'hidden' })
  await click('Delete winpe', dialog); await click('Delete for good', dialog); await dialog.getByText(/WinPE x64 uses these files/).waitFor(); await shot('upload-delete'); await click('Cancel', dialog)

  await node('Task Sequences'); await click('Create Task Sequence', ribbon); await fill('Name', 'Install Windows 11', dialog); await dialog.getByLabel('Boot image').selectOption('WinPE x64'); await shot('sequence-general'); await next()
  await dialog.getByLabel('Image', { exact: true }).selectOption('Windows 11'); await dialog.getByLabel('Edition').selectOption('2: Windows 11 Enterprise'); await shot('sequence-image'); await next()
  await next(); await dialog.getByText(/Enter an administrator password/).waitFor(); await fill('Administrator password', 'lab password 1', dialog); await shot('sequence-settings'); await next()
  await dialog.getByLabel('Join').selectOption('domain'); await next(); await dialog.getByText(/Enter the domain/).waitFor(); await fill('Domain', 'corp.example.com', dialog); await fill('Account', 'joiner', dialog); await fill('Password', 'join password 1', dialog); await shot('sequence-network'); await next()
  const app = dialog.getByRole('group', { name: 'Install these applications' }).getByRole('checkbox'); if (await app.count()) await app.first().check()
  await next(); await dialog.getByRole('cell', { name: 'Join Domain', exact: true }).first().waitFor(); await shot('sequence-summary'); await click('Create', dialog); await click('Close', wizard)
  await row(/Install Windows 11/).click(); await page.getByRole('cell', { name: 'Format and Partition Disk' }).waitFor(); await shot('task-sequences')
  // Drivers: a package for a model, seen under Drivers, and used by Windows PE
  const inf = Buffer.from('[Version]\r\nSignature="$WINDOWS NT$"\r\nClass=Net\r\nClassGuid={4d36e972-e325-11ce-bfc1-08002be10318}\r\nProvider=%P%\r\nDriverVer=06/21/2025,1.2.3.4\r\n[Manufacturer]\r\n%P%=Models,NTamd64\r\n[Models.NTamd64]\r\n%D%=Install,PCI\\VEN_1AF4&DEV_1041\r\n[Strings]\r\nP="Contoso"\r\nD="Contoso Network Card"\r\n')
  await node('Driver Packages'); await click('Create Driver Package', ribbon)
  await dialog.getByLabel('Upload files').setInputFiles({ name: 'sp12345.exe', mimeType: 'application/octet-stream', buffer: Buffer.from('MZ') }); await dialog.getByText(/has to be unpacked first/).waitFor()
  // A folder that is dropped on the page
  await dialog.getByRole('group', { name: 'Send from this computer' }).evaluate((to, text) => {
    const file = (name, data) => ({ isFile: true, isDirectory: false, name, file: ok => ok(new File([data], name, { lastModified: 1750000000000 })) }), folder = (name, inside) => ({ isFile: false, isDirectory: true, name, createReader: () => { let given = false; return { readEntries: ok => { ok(given ? [] : inside); given = true } } } })
    const e = new Event('drop', { bubbles: true, cancelable: true }); e.dataTransfer = { items: [{ webkitGetAsEntry: () => folder('Dropped', [folder('net', [file('a.inf', text), file('a.sys', 'x'), file('Thumbs.db', 'x')])]) }] }; to.dispatchEvent(e)
  }, inf.toString()); await dialog.getByText(/2 files .*were sent/).waitFor(long)
  await dialog.getByLabel('Upload files').setInputFiles({ name: 'Contoso.zip', mimeType: 'application/zip', buffer: zip({ 'net/contoso.inf': inf, 'net/contoso.sys': Buffer.from('driver') }) }); await dialog.getByText(/sent and unpacked/).waitFor(long); await shot('driver-upload'); await next()
  assert.equal(await dialog.getByLabel('Name', { exact: true }).inputValue(), 'Contoso'); await fill('Name', 'Contoso Model 7', dialog); await next(); await fill('Computer models', 'Model 7*', dialog); await shot('driver-package'); await next(); await dialog.getByLabel(/The site server itself/).check(); await next(); await click('Create', dialog); await click('Close', wizard)
  await row(/Contoso Model 7.*Ready.*1 of 1/).click(long); await node('Drivers'); await row(/contoso\.inf.*Net.*Contoso.*1\.2\.3\.4/).click(); await page.getByRole('tab', { name: 'Hardware IDs' }).click(); await page.getByText(/VEN_1AF4&DEV_1041/).waitFor(); await shot('drivers')
  await node('Boot Images'); await row(/WinPE x64/).click(); await click('Drivers', ribbon); await dialog.getByLabel(/Contoso Model 7/).check(); await shot('boot-image-drivers'); await click('OK', dialog); await dialog.waitFor({ state: 'hidden' })

  // The editor keeps the passwords and never shows them
  const step = name => dialog.getByRole('treeitem', { name }), names = () => dialog.getByRole('treeitem').allInnerTexts().then(l => l.map(x => x.split('\n')[0]))
  await node('Task Sequences'); await row(/Install Windows 11/).click(); await click('Edit', ribbon); await step('Apply Windows Settings').click(); await dialog.getByText(/One is saved/).waitFor(); assert.equal(await dialog.getByLabel('Administrator password').inputValue(), ''); await fill('Organization', 'Home lab', dialog); await shot('editor')
  await step('Setup Windows and Agent').click(); await dialog.getByLabel('Add step').selectOption('Run Command Line'); await fill('Name', 'Greet', dialog); await click('OK', dialog); await dialog.getByText(/Greet: enter a command/).waitFor(); await fill('Command line', 'cmd /c echo hello', dialog)
  await dialog.getByRole('tab', { name: 'Options' }).click(); await dialog.getByLabel('Continue on error').check(); await click('Add variable', dialog); await fill('Variable', 'Model', dialog); await fill('Value', 'Model 7', dialog)
  await click('Add file or registry test', dialog); await fill('Path', 'C:\\Tools\\old.exe', dialog); await dialog.getByLabel('Combine').selectOption('At least one is true'); await shot('editor-options')
  // Order: by button, by keyboard, by mouse
  const order = async (...want) => { const got = await names(), found = got.filter(n => want.includes(n)); assert.deepEqual(found, want, got.join(' | ')) }
  await order('Setup Windows and Agent', 'Greet', 'Configure', 'Join Domain'); await click('Move Down', dialog); assert.equal(await step('Greet').getAttribute('aria-level'), '2'); await click('Move Down', dialog); await order('Setup Windows and Agent', 'Configure', 'Greet', 'Join Domain'); assert.equal(await step('Greet').getAttribute('aria-level'), '3')
  await step('Greet').press('Control+ArrowUp'); await order('Greet', 'Configure', 'Join Domain'); await step('Greet').press('Control+c'); await step('Join Domain').click(); await step('Join Domain').press('Control+v'); assert.equal((await names()).filter(n => n === 'Greet').length, 2)
  await fill('Name', 'Greet again', dialog); await step('Greet again').dragTo(step('Join Domain'), { targetPosition: { x: 40, y: 3 } }); await order('Greet', 'Configure', 'Greet again', 'Join Domain'); await shot('editor-moved')
  await step('Greet again').press('Delete'); assert(!(await names()).includes('Greet again')); await click('Cancel', dialog); await dialog.getByText('Close without saving your changes?').waitFor(); await click('Go on editing', dialog)
  await click('Apply', dialog); await dialog.getByRole('button', { name: 'Apply', exact: true, disabled: true }).waitFor(); await click('OK', dialog); await dialog.waitFor({ state: 'hidden' })
  await click('Edit', ribbon); await step(/^Greet/).click(); await dialog.getByRole('tab', { name: 'Options' }).click(); assert.equal(await dialog.getByLabel('Path').inputValue(), 'C:\\Tools\\old.exe'); assert(await dialog.getByLabel('Continue on error').isChecked()); await click('Cancel', dialog); await dialog.waitFor({ state: 'hidden' })

  // Capturing a computer that is already set up resets it, so that has to be confirmed too
  await click('Create Task Sequence', ribbon); await dialog.getByLabel('Make').selectOption('Capture a computer that is already set up'); await fill('Name', 'Capture reference', dialog); await dialog.getByLabel('Boot image').selectOption('WinPE x64'); await next(); await fill('New image', 'Windows 11 with tools', dialog); await shot('capture-wizard'); await next(); await click('Create', dialog); await click('Close', wizard)

  await node('Assets and Compliance'); await node('Device Collections'); await click('Create Collection', ribbon); await fill('Name', 'Reinstall', dialog); await next(); await next(); await click('Create', dialog).catch(() => {}); await click('Close', wizard)
  await node('Devices'); await click('Import Computer', ribbon); await fill('Computer name', 'new-pc-1', dialog); await fill('Network address (MAC)', '02:00:00:AA:BB:01', dialog); await dialog.getByLabel('Add to collection').selectOption('Reinstall'); await shot('import-computer'); await click('Import', dialog); await row(/NEW-PC-1.*No agent/).waitFor()

  await node('Software Library'); await node('Task Sequences'); await row(/Install Windows 11/).click(); await click('Deploy', ribbon); await dialog.getByLabel('Collection').selectOption('Reinstall (1)'); await next()
  await dialog.getByLabel('Purpose').selectOption('required'); await dialog.getByLabel('Start from').selectOption('Network, boot media, or the installed Windows'); await next(); await dialog.getByText('1 computer will be erased').waitFor(); await dialog.getByText(/next maintenance window/).waitFor(); await dialog.getByText('NEW-PC-1').waitFor(); await shot('deploy-sequence')
  await click('Deploy', dialog); await dialog.getByText('Enter 1 to confirm.').waitFor(); await fill('Type the number of computers to confirm', '1', dialog); await click('Deploy', dialog); await click('Close', wizard)
  await row(/Capture reference/).click(); await click('Deploy', ribbon); await dialog.getByText(/does not erase the disk/).waitFor(); await dialog.getByLabel('Collection').selectOption('Reinstall (1)'); await next(); await dialog.getByText(/Starts in Windows, through the agent/).waitFor(); await dialog.getByLabel('Purpose').selectOption('required'); await next(); await dialog.getByText('1 computer will be reset and captured').waitFor(); await fill('Type the number of computers to confirm', '1', dialog); await click('Deploy', dialog); await click('Close', wizard)
  await click('Deployment Settings', ribbon); await dialog.getByLabel('Offer to unknown computers').check(); await dialog.getByText(/anyone on the network/).waitFor(); await fill('Password', 'boot password', dialog); await shot('osd-settings'); await click('OK', dialog); await dialog.waitFor({ state: 'hidden' })

  // Variables: a hidden value does not come back
  await node('Assets and Compliance'); await node('Device Collections'); await row(/^Reinstall/).click(); await click('Collection Variables', ribbon); await click('Add variable', dialog); await fill('Name 1', 'Office', dialog); await fill('Value 1', 'Rome', dialog); await click('Add variable', dialog); await fill('Name 2', 'LicenseKey', dialog); await dialog.getByLabel('Hidden').nth(1).check(); await fill('Value 2', 'do not show', dialog); await shot('variables'); await click('OK', dialog); await dialog.waitFor({ state: 'hidden' })
  await click('Collection Variables', ribbon); await dialog.getByLabel('Name 2').waitFor(); assert.deepEqual([await dialog.getByLabel('Name 1').inputValue(), await dialog.getByLabel('Value 1').inputValue(), await dialog.getByLabel('Value 2').inputValue()], ['LicenseKey', '', 'Rome']); await click('OK', dialog); await dialog.waitFor({ state: 'hidden' })
  await node('Assets and Compliance'); await node('Device Collections'); await row(/^Reinstall/).click(); await click('Protect', ribbon); await dialog.getByText(/never offered an operating system/).waitFor(); await click('Protect', dialog); await dialog.waitFor({ state: 'hidden' }); await page.getByText('Protected from operating system deployment').waitFor(); await shot('protected-collection')
  await node('Monitoring'); await node('Deployments'); await row(/Install Windows 11.*Reinstall.*Required/).click(); assert(await ribbon.getByRole('button', { name: 'Run Again' }).isDisabled(), 'a task sequence must not run again for a whole collection')
  await click('Properties', ribbon); await next(); await dialog.getByLabel('This deployment is active').uncheck(); await next(); await click('Save', dialog); await click('Close', wizard); await row(/Install Windows 11.*Not active/).waitFor()
  await click('Delete', ribbon); await click('Delete', dialog); await row(/Install Windows 11/).waitFor({ state: 'detached' }); await node('Operating System Deployments'); await shot('osd-runs')
  await node('Administration'); await node('Distribution Points'); await row(/site server|Online/i).first().click(); await click('Properties', ribbon); await dialog.getByLabel(/Start computers from the network/).check(); await dialog.getByLabel('Answer after (seconds)').waitFor(); await shot('pxe'); await click('Cancel', dialog)
}
