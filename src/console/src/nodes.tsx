import { JSX, ReactNode } from 'react'
import { api, can, Me, when } from './api'
import { Column } from './ListView'
import { AddToCollection, ClientSettings, CollectionWizard, DeviceCollections, DirectoryEditor, InstallCommand, Members, ResourceExplorer } from './devices'
import { AddUserWizard, Confirm, RenameSite, ResetPassword, RoleEditor, UserProperties } from './security'

export interface Action { label: string; group: string; icon: string; needs: string; onRow?: boolean; primary?: boolean; blocked?: (row: any, me: Me) => string | false; dialog: (row: any, close: () => void, refresh: () => void) => ReactNode }
export interface Node {
  id: string; label: string; icon: string; children?: Node[]; needs?: string; phase?: number; about?: string
  load?: () => Promise<any[]>; columns?: Column[]; actions?: Action[]; /** Seconds between automatic refreshes. */ poll?: number; title?: (r: any) => string; details?: (r: any) => Record<string, [string, ReactNode][] | JSX.Element>
}
const later = (id: string, label: string, icon: string, phase: number, about: string): Node => ({ id, label, icon, phase, about })
const badge = (v: string) => <span className={'badge ' + ({ OK: 'ok', Enabled: 'ok', Success: 'ok', Information: 'info', Warning: 'warn', Error: 'bad', Failed: 'bad', Locked: 'warn', 'Not reporting': 'bad', Online: 'ok', Active: 'ok', Blocked: 'bad' }[v] ?? '')}>{v}</span>
const date = (key: string, label: string): Column => ({ key, label, width: 170, text: r => when(r[key]) })
const state = (key: string, label: string): Column => ({ key, label, width: 120, render: r => badge(r[key]) })

const noAgent = (r: any): string | false => r.blocked ? 'This device is blocked' : r.status === 'No agent' && 'This device has no agent'

export const workspaces: Node[] = [
  { id: 'assets', label: 'Assets and Compliance', icon: 'devices', children: [
    { id: 'devices', label: 'Devices', icon: 'devices', needs: 'device.read', poll: 20, load: () => api('GET', '/devices'), title: r => r.name,
      columns: [{ key: 'name', label: 'Name', width: 180 }, state('status', 'Status'), { key: 'userName', label: 'Signed-in user', width: 180 }, { key: 'osName', label: 'Operating system', width: 180 }, { key: 'osVersion', label: 'OS version', width: 130 }, { key: 'model', label: 'Model', width: 160 }, { key: 'domain', label: 'Domain', width: 120 }, date('lastSeen', 'Last contact')],
      actions: [
        { label: 'Install Agent', group: 'Create', icon: 'add', needs: 'device.manage', dialog: (_, close, done) => <InstallCommand onClose={close} onDone={done} /> },
        { label: 'Resource Explorer', group: 'Device', icon: 'list', needs: 'device.read', onRow: true, primary: true, dialog: (r, close) => <ResourceExplorer device={r} onClose={close} /> },
        { label: 'Add to Collection', group: 'Device', icon: 'folder', needs: 'device.manage', onRow: true, dialog: (r, close, done) => <AddToCollection device={r} onClose={close} onDone={done} /> },
        { label: 'Collect Inventory', group: 'Client Notification', icon: 'log', needs: 'device.manage', onRow: true, blocked: noAgent, dialog: (r, close, done) => <Confirm plain title="Collect inventory" action="Send request" text={`Ask ${r.name} to send its inventory now?${r.status === 'Offline' ? ' It is offline and will do this when it next connects.' : ''}`} run={() => api('POST', '/devices/actions', { ids: [r.id], type: 'inventory' })} onClose={close} onDone={done} /> },
        { label: 'Check Policy', group: 'Client Notification', icon: 'refresh', needs: 'device.manage', onRow: true, blocked: noAgent, dialog: (r, close, done) => <Confirm plain title="Check policy" action="Send request" text={`Ask ${r.name} to fetch its policy now?`} run={() => api('POST', '/devices/actions', { ids: [r.id], type: 'policy' })} onClose={close} onDone={done} /> },
        { label: 'Block', group: 'Security', icon: 'shield', needs: 'device.manage', onRow: true, blocked: noAgent, dialog: (r, close, done) => <Confirm title="Block device" action="Block" text={`Block ${r.name}? The site stops accepting its agent until you unblock it.`} run={() => api('POST', '/devices/block', { ids: [r.id], blocked: true })} onClose={close} onDone={done} /> },
        { label: 'Unblock', group: 'Security', icon: 'key', needs: 'device.manage', onRow: true, blocked: r => !r.blocked && 'This device is not blocked', dialog: (r, close, done) => <Confirm plain title="Unblock device" action="Unblock" text={`Let the agent on ${r.name} connect again?`} run={() => api('POST', '/devices/block', { ids: [r.id], blocked: false })} onClose={close} onDone={done} /> },
        { label: 'Delete', group: 'Security', icon: 'trash', needs: 'device.manage', onRow: true, dialog: (r, close, done) => <Confirm title="Delete device" action="Delete" text={`Delete ${r.name} and its inventory? This does not remove the agent from the computer; it must enrol again to come back.${r.inDirectory ? ' The next Active Directory discovery adds it back without an agent.' : ''}`} run={() => api('POST', '/devices/delete', { ids: [r.id] })} onClose={close} onDone={done} /> },
      ],
      details: r => ({ Summary: [['Name', r.name], ['Status', badge(r.status)], ['Domain', r.domain || 'Workgroup'], ['Signed-in user', r.userName || 'None'], ['Operating system', [r.osName, r.osVersion].filter(Boolean).join(' ') || 'Unknown'], ['Computer', [r.manufacturer, r.model].filter(Boolean).join(' ') || 'Unknown'], ['Serial number', r.serialNumber || 'Unknown'], ['IP addresses', r.addresses.join(', ') || 'Unknown']],
        Agent: [['Version', r.agentVersion || 'No agent'], ['Architecture', r.architecture || 'Unknown'], ['Enrolled', when(r.enrolledAt)], ['Last contact', when(r.lastSeen)], ['Last inventory', when(r.lastInventory)], ['Device ID', <code>{r.uid}</code>]], Collections: <DeviceCollections key={r.id} id={r.id} /> }) },
    { id: 'device-collections', label: 'Device Collections', icon: 'folder', needs: 'device.read', poll: 20, load: () => api('GET', '/collections'), title: r => r.name,
      columns: [{ key: 'name', label: 'Name', width: 260 }, { key: 'members', label: 'Members', width: 90 }, { key: 'limitingName', label: 'Limiting collection', width: 200 }, { key: 'rules', label: 'Rules', width: 70 }, state('status', 'Status'), date('changedAt', 'Members changed'), { key: 'description', label: 'Description' }],
      actions: [
        { label: 'Create Collection', group: 'Create', icon: 'add', needs: 'device.manage', dialog: (_, close, done) => <CollectionWizard onClose={close} onDone={done} /> },
        { label: 'Properties', group: 'Collection', icon: 'edit', needs: 'device.manage', onRow: true, primary: true, blocked: r => r.builtIn && 'Built-in collections cannot be changed', dialog: (r, close, done) => <CollectionWizard collection={r} onClose={close} onDone={done} /> },
        { label: 'Update Membership', group: 'Collection', icon: 'refresh', needs: 'device.manage', onRow: true, dialog: (r, close, done) => <Confirm plain title="Update membership" action="Update" text={`Evaluate the rules now, for ${r.name} and every other collection? This also happens by itself within five minutes.`} run={() => api('POST', '/collections/update-membership')} onClose={close} onDone={done} /> },
        { label: 'Delete', group: 'Collection', icon: 'trash', needs: 'device.manage', onRow: true, blocked: r => r.builtIn && 'Built-in collections cannot be deleted', dialog: (r, close, done) => <Confirm title="Delete collection" action="Delete" text={`Delete the collection ${r.name}? The devices in it are not deleted.`} run={() => api('DELETE', `/collections/${r.id}`)} onClose={close} onDone={done} /> },
      ],
      details: r => ({ Summary: [['Name', r.name], ['Description', r.description || 'None'], ['Members', r.members], ['Limiting collection', r.limitingName ?? 'None'], ['Status', r.lastError ? <>{badge('Error')} {r.lastError}</> : badge('OK')], ['Last evaluated', when(r.evaluatedAt)], ['Members changed', when(r.changedAt)]], Members: <Members key={`${r.id} ${r.changedAt}`} id={r.id} /> }) },
    { id: 'users', label: 'Users', icon: 'users', needs: 'device.read', load: () => api('GET', '/users'), title: r => r.displayName || r.userName,
      columns: [{ key: 'userName', label: 'User name', width: 200 }, { key: 'displayName', label: 'Display name', width: 200 }, state('status', 'Status'), { key: 'mail', label: 'E-mail', width: 220 }, { key: 'department', label: 'Department', width: 140 }, { key: 'ou', label: 'Organizational unit' }],
      details: r => ({ Summary: [['User name', r.userName], ['Display name', r.displayName || 'None'], ['Status', badge(r.status)], ['E-mail', r.mail || 'None'], ['Title', r.title || 'None'], ['Department', r.department || 'None'], ['Domain', r.domain], ['Organizational unit', r.ou || 'None']], Groups: r.groups.map((g: string) => [g, 'Direct member']) }) },
  ] },
  { id: 'library', label: 'Software Library', icon: 'library', children: [
    { id: 'appmgmt', label: 'Application Management', icon: 'folder', children: [
      later('applications', 'Applications', 'box', 4, 'Software with detection rules, requirements and dependencies.'), later('packages', 'Packages', 'box', 4, 'Simple command-line programs.')] },
    { id: 'osd', label: 'Operating Systems', icon: 'folder', children: [
      later('drivers', 'Drivers', 'disk', 6, 'Imported drivers, tagged by computer model.'), later('driver-packages', 'Driver Packages', 'box', 6, 'Sets of drivers for a computer model.'),
      later('os-images', 'Operating System Images', 'disk', 5, 'Windows images imported from your own media or captured from a reference PC.'), later('boot-images', 'Boot Images', 'disk', 5, 'WinPE images that start a deployment over the network or from USB.'),
      later('task-sequences', 'Task Sequences', 'list', 5, 'The ordered steps that install and configure Windows.')] },
  ] },
  { id: 'monitoring', label: 'Monitoring', icon: 'monitor', children: [
    later('deployments', 'Deployments', 'box', 4, 'Progress and results of each deployment.'), later('distribution', 'Distribution Status', 'server', 3, 'Which distribution points have which content.'),
    { id: 'system-status', label: 'System Status', icon: 'folder', children: [
      { id: 'status-messages', label: 'Status Messages', icon: 'log', needs: 'monitoring.read', load: () => api('GET', '/status-messages'), title: r => r.component,
        columns: [state('severity', 'Severity'), date('at', 'Time'), { key: 'component', label: 'Component', width: 150 }, { key: 'hostName', label: 'Computer', width: 160 }, { key: 'message', label: 'Message' }],
        details: r => ({ Summary: [['Severity', badge(r.severity)], ['Time', when(r.at)], ['Component', r.component], ['Computer', r.hostName], ['Message', r.message]] }) },
      { id: 'audit', label: 'Audit Log', icon: 'shield', needs: 'audit.read', load: () => api('GET', '/audit'), title: r => r.action,
        columns: [date('at', 'Time'), { key: 'userName', label: 'User', width: 140 }, { key: 'action', label: 'Action', width: 150 }, { key: 'objectType', label: 'Object type', width: 110 }, { key: 'objectName', label: 'Object', width: 180 }, state('result', 'Result'), { key: 'clientIp', label: 'From', width: 130 }, { key: 'detail', label: 'Detail' }],
        details: r => ({ Summary: [['Time', when(r.at)], ['User', r.userName], ['Action', r.action], ['Object', `${r.objectType} ${r.objectName}`], ['Result', badge(r.result)], ['From', r.clientIp || 'Server'], ['Detail', r.detail || 'None']] }) },
    ] },
  ] },
  { id: 'administration', label: 'Administration', icon: 'admin', children: [
    { id: 'site-config', label: 'Site Configuration', icon: 'folder', children: [
      { id: 'sites', label: 'Sites', icon: 'home', needs: 'site.read', load: async () => [{ id: 1, ...(await api('GET', '/site')) }], title: r => `${r.code} - ${r.name}`,
        columns: [{ key: 'code', label: 'Site code', width: 90 }, { key: 'name', label: 'Name' }, { key: 'hostName', label: 'Server', width: 200 }, { key: 'version', label: 'Version', width: 90 }, { key: 'platform', label: 'Platform', width: 140 }],
        actions: [{ label: 'Properties', group: 'Properties', icon: 'edit', needs: 'site.manage', onRow: true, primary: true, dialog: (r, close, done) => <RenameSite site={r} onClose={close} onDone={done} /> }],
        details: r => ({ Summary: [['Site code', r.code], ['Name', r.name], ['Server', r.hostName], ['Installed', when(r.created)], ['Version', r.version], ['Platform', r.platform], ['Content folder', r.contentPath]],
          Database: [['Database', r.database], ['PostgreSQL version', r.databaseVersion], ['Schema version', r.schemaVersion]], Certificate: [['Expires', when(r.certificateExpires)], ['SHA-256 fingerprint', <code>{r.certificateFingerprint.match(/.{2}/g).join(':')}</code>]] }) },
      { id: 'servers', label: 'Servers and Site System Roles', icon: 'server', needs: 'site.read', load: () => api('GET', '/site-systems'), title: r => r.hostName,
        columns: [{ key: 'hostName', label: 'Name', width: 220 }, state('status', 'Status'), { key: 'roles', label: 'Roles' }, { key: 'platform', label: 'Platform', width: 140 }, { key: 'version', label: 'Version', width: 90 }, date('lastSeen', 'Last contact')],
        details: r => ({ Summary: [['Name', r.hostName], ['Status', badge(r.status)], ['Platform', r.platform], ['Version', r.version], ['Added', when(r.createdAt)], ['Last contact', when(r.lastSeen)]], 'Site system roles': r.roles.map((x: string) => [x, 'Installed']) }) },
    ] },
    { id: 'client-install', label: 'Client Configuration', icon: 'folder', children: [
      { id: 'install-commands', label: 'Agent Install Commands', icon: 'key', needs: 'device.read', load: () => api('GET', '/install-commands'), title: r => r.name,
        columns: [{ key: 'name', label: 'Name', width: 240 }, state('status', 'Status'), { key: 'uses', label: 'Used', width: 110, text: r => r.maxUses ? `${r.uses} of ${r.maxUses}` : String(r.uses) }, date('expiresAt', 'Expires'), { key: 'createdBy', label: 'Created by', width: 140 }, date('createdAt', 'Created')],
        actions: [{ label: 'Create Command', group: 'Create', icon: 'add', needs: 'device.manage', dialog: (_, close, done) => <InstallCommand onClose={close} onDone={done} /> },
          { label: 'Delete', group: 'Command', icon: 'trash', needs: 'device.manage', onRow: true, dialog: (r, close, done) => <Confirm title="Delete install command" action="Delete" text={`Delete ${r.name}? The command stops working. Computers that already enrolled are not affected.`} run={() => api('DELETE', `/install-commands/${r.id}`)} onClose={close} onDone={done} /> }],
        details: r => ({ Summary: [['Name', r.name], ['Status', badge(r.status)], ['Used', r.maxUses ? `${r.uses} of ${r.maxUses}` : r.uses], ['Expires', when(r.expiresAt)], ['May replace devices', r.allowReplace ? 'Yes' : 'No'], ['Created', `${when(r.createdAt)} by ${r.createdBy}`]] }) },
      { id: 'client-settings', label: 'Client Settings', icon: 'edit', needs: 'site.read', load: () => api('GET', '/client-settings'), title: r => r.name,
        columns: [{ key: 'name', label: 'Name', width: 260 }, { key: 'checkInMinutes', label: 'Check-in (minutes)', width: 160 }, { key: 'inventoryHours', label: 'Inventory (hours)' }],
        actions: [{ label: 'Properties', group: 'Settings', icon: 'edit', needs: 'site.manage', onRow: true, primary: true, dialog: (r, close, done) => <ClientSettings settings={r} onClose={close} onDone={done} /> }],
        details: r => ({ Summary: [['Check in every', `${r.checkInMinutes} minutes`], ['Inventory every', `${r.inventoryHours} hours`]] }) },
    ] },
    { id: 'directories', label: 'Active Directory Domains', icon: 'globe', needs: 'site.read', load: () => api('GET', '/directories'), title: r => r.dnsName,
      columns: [{ key: 'dnsName', label: 'Domain', width: 200 }, state('status', 'Status'), { key: 'server', label: 'Domain controller', width: 200 }, { key: 'computers', label: 'Computers', width: 100 }, { key: 'users', label: 'Users', width: 80 }, { key: 'signIn', label: 'Console sign-in', width: 120, text: r => (r.signIn ? 'Allowed' : 'Off') }, date('lastSuccess', 'Last discovery')],
      actions: [{ label: 'Connect Domain', group: 'Create', icon: 'add', needs: 'site.manage', dialog: (_, close, done) => <DirectoryEditor onClose={close} onDone={done} /> },
        { label: 'Properties', group: 'Domain', icon: 'edit', needs: 'site.manage', onRow: true, primary: true, dialog: (r, close, done) => <DirectoryEditor directory={r} onClose={close} onDone={done} /> },
        { label: 'Run Discovery', group: 'Domain', icon: 'refresh', needs: 'site.manage', onRow: true, dialog: (r, close, done) => <Confirm plain title="Run discovery" action="Run now" text={`Read computers and users from ${r.dnsName} now?`} run={() => api('POST', `/directories/${r.id}/sync`)} onClose={close} onDone={done} /> },
        { label: 'Disconnect', group: 'Domain', icon: 'trash', needs: 'site.manage', onRow: true, dialog: (r, close, done) => <Confirm title="Disconnect domain" action="Disconnect" text={`Disconnect ${r.dnsName}? Its ${r.users} users and the computers without an agent are removed from the console. Nothing changes in Active Directory.`} run={() => api('DELETE', `/directories/${r.id}`)} onClose={close} onDone={done} /> }],
      details: r => ({ Summary: [['Domain', `${r.dnsName} (${r.netbiosName})`], ['Status', r.lastError ? <>{badge('Error')} {r.lastError}</> : badge(r.status)], ['Domain controller', `${r.server}:${r.port}, ${r.security === 'ldaps' ? 'LDAPS' : 'StartTLS'}`], ['Certificate', r.fingerprint ? <code>{r.fingerprint.match(/.{2}/g).join(':')}</code> : 'Checked against trusted authorities'], ['Account', r.bindUser], ['Runs every', `${r.syncMinutes} minutes`], ['Last discovery', when(r.lastSuccess)]] }) },
    later('boundaries', 'Boundary Groups', 'globe', 3, 'Network ranges that decide which distribution point a client uses.'),
    later('dps', 'Distribution Points', 'server', 3, 'Windows and Linux servers that hold content near your clients and answer network boot.'),
    { id: 'security', label: 'Security', icon: 'folder', children: [
      { id: 'admin-users', label: 'Administrative Users', icon: 'users', needs: 'security.read', load: () => api('GET', '/admin-users'), title: r => r.userName,
        columns: [{ key: 'userName', label: 'User name', width: 180 }, { key: 'displayName', label: 'Display name', width: 200 }, { key: 'source', label: 'Source', width: 130 }, state('status', 'Status'), { key: 'roles', label: 'Security roles' }, date('lastLogin', 'Last sign-in')],
        actions: [
          { label: 'Add User', group: 'Create', icon: 'add', needs: 'security.manage', dialog: (_, close, done) => <AddUserWizard onClose={close} onDone={done} /> },
          { label: 'Properties', group: 'User', icon: 'edit', needs: 'security.manage', onRow: true, primary: true, dialog: (r, close, done) => <UserProperties user={r} onClose={close} onDone={done} /> },
          { label: 'Reset Password', group: 'User', icon: 'key', needs: 'security.manage', onRow: true, blocked: (r, me) => r.source !== 'Local' ? 'This password is managed in Active Directory' : r.id === me.id && 'Use the account menu to change your own password', dialog: (r, close, done) => <ResetPassword user={r} onClose={close} onDone={done} /> },
          { label: 'Delete', group: 'User', icon: 'trash', needs: 'security.manage', onRow: true, blocked: (r, me) => r.id === me.id && 'You cannot delete your own account', dialog: (r, close, done) => <Confirm title="Delete user" action="Delete" text={`Delete ${r.userName}? They lose access immediately. Their audit history is kept.`} run={() => api('DELETE', `/admin-users/${r.id}`)} onClose={close} onDone={done} /> },
        ],
        details: r => ({ Summary: [['User name', r.userName], ['Display name', r.displayName], ['Status', badge(r.status)], ['Created', when(r.createdAt)], ['Last sign-in', when(r.lastLogin)], ['Password', r.source !== 'Local' ? 'Managed in Active Directory' : r.mustChangePassword ? 'Must be changed at next sign-in' : 'Set by the user']], 'Security roles': r.roles.map((x: string) => [x, 'Assigned']) }) },
      { id: 'roles', label: 'Security Roles', icon: 'shield', needs: 'security.read', load: () => api('GET', '/roles'), title: r => r.name,
        columns: [{ key: 'name', label: 'Name', width: 270 }, { key: 'builtIn', label: 'Type', width: 100, text: r => (r.builtIn ? 'Built-in' : 'Custom') }, { key: 'members', label: 'Users', width: 80 }, { key: 'description', label: 'Description' }],
        actions: [
          { label: 'Create Role', group: 'Create', icon: 'add', needs: 'security.manage', dialog: (_, close, done) => <RoleEditor onClose={close} onDone={done} /> },
          { label: 'Properties', group: 'Role', icon: 'edit', needs: 'security.read', onRow: true, primary: true, dialog: (r, close, done) => <RoleEditor role={r} onClose={close} onDone={done} /> },
          { label: 'Copy', group: 'Role', icon: 'log', needs: 'security.manage', onRow: true, dialog: (r, close, done) => <RoleEditor role={r} copy onClose={close} onDone={done} /> },
          { label: 'Delete', group: 'Role', icon: 'trash', needs: 'security.manage', onRow: true, blocked: r => r.builtIn ? 'Built-in roles cannot be deleted' : r.members > 0 && 'This role is still assigned to users', dialog: (r, close, done) => <Confirm title="Delete role" action="Delete" text={`Delete the role ${r.name}?`} run={() => api('DELETE', `/roles/${r.id}`)} onClose={close} onDone={done} /> },
        ],
        details: r => ({ Summary: [['Name', r.name], ['Description', r.description || 'None'], ['Type', r.builtIn ? 'Built-in' : 'Custom'], ['Users', r.members]], Permissions: r.permissions.map((p: string) => [p === '*' ? 'All permissions' : p, 'Allowed']) }) },
    ] },
  ] },
]

/** Trail of nodes from the workspace down to the given id. */
export function trail(id: string, nodes = workspaces): Node[] {
  for (const n of nodes) { if (n.id === id) return [n]; const t = n.children && trail(id, n.children); if (t?.length) return [n, ...t] }
  return []
}
export const visible = (n: Node, me: Me) => !n.needs || can(me, n.needs)
