import { ReactNode } from 'react'
import { api, can, Me, when } from './api'
import { Column } from './ListView'
import { AddUserWizard, Confirm, RenameSite, ResetPassword, RoleEditor, UserProperties } from './security'

export interface Action { label: string; group: string; icon: string; needs: string; onRow?: boolean; primary?: boolean; blocked?: (row: any, me: Me) => string | false; dialog: (row: any, close: () => void, refresh: () => void) => ReactNode }
export interface Node {
  id: string; label: string; icon: string; children?: Node[]; needs?: string; phase?: number; about?: string
  load?: () => Promise<any[]>; columns?: Column[]; actions?: Action[]; title?: (r: any) => string; details?: (r: any) => Record<string, [string, ReactNode][]>
}
const later = (id: string, label: string, icon: string, phase: number, about: string): Node => ({ id, label, icon, phase, about })
const badge = (v: string) => <span className={'badge ' + ({ OK: 'ok', Enabled: 'ok', Success: 'ok', Information: 'info', Warning: 'warn', Error: 'bad', Failed: 'bad', Locked: 'warn', 'Not reporting': 'bad' }[v] ?? '')}>{v}</span>
const date = (key: string, label: string): Column => ({ key, label, width: 170, text: r => when(r[key]) })
const state = (key: string, label: string): Column => ({ key, label, width: 120, render: r => badge(r[key]) })

export const workspaces: Node[] = [
  { id: 'assets', label: 'Assets and Compliance', icon: 'devices', children: [
    later('devices', 'Devices', 'devices', 2, 'Every computer with the OpenSite agent, with its status and inventory.'),
    later('device-collections', 'Device Collections', 'folder', 2, 'Groups of devices, built by hand or by query, that you target with deployments.'),
    later('users', 'Users', 'users', 2, 'People discovered from Active Directory.'),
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
    later('boundaries', 'Boundary Groups', 'globe', 3, 'Network ranges that decide which distribution point a client uses.'),
    later('dps', 'Distribution Points', 'server', 3, 'Windows and Linux servers that hold content near your clients and answer network boot.'),
    { id: 'security', label: 'Security', icon: 'folder', children: [
      { id: 'admin-users', label: 'Administrative Users', icon: 'users', needs: 'security.read', load: () => api('GET', '/admin-users'), title: r => r.userName,
        columns: [{ key: 'userName', label: 'User name', width: 180 }, { key: 'displayName', label: 'Display name', width: 200 }, state('status', 'Status'), { key: 'roles', label: 'Security roles' }, date('lastLogin', 'Last sign-in')],
        actions: [
          { label: 'Add User', group: 'Create', icon: 'add', needs: 'security.manage', dialog: (_, close, done) => <AddUserWizard onClose={close} onDone={done} /> },
          { label: 'Properties', group: 'User', icon: 'edit', needs: 'security.manage', onRow: true, primary: true, dialog: (r, close, done) => <UserProperties user={r} onClose={close} onDone={done} /> },
          { label: 'Reset Password', group: 'User', icon: 'key', needs: 'security.manage', onRow: true, blocked: (r, me) => r.id === me.id && 'Use the account menu to change your own password', dialog: (r, close, done) => <ResetPassword user={r} onClose={close} onDone={done} /> },
          { label: 'Delete', group: 'User', icon: 'trash', needs: 'security.manage', onRow: true, blocked: (r, me) => r.id === me.id && 'You cannot delete your own account', dialog: (r, close, done) => <Confirm title="Delete user" action="Delete" text={`Delete ${r.userName}? They lose access immediately. Their audit history is kept.`} run={() => api('DELETE', `/admin-users/${r.id}`)} onClose={close} onDone={done} /> },
        ],
        details: r => ({ Summary: [['User name', r.userName], ['Display name', r.displayName], ['Status', badge(r.status)], ['Created', when(r.createdAt)], ['Last sign-in', when(r.lastLogin)], ['Password', r.mustChangePassword ? 'Must be changed at next sign-in' : 'Set by the user']], 'Security roles': r.roles.map((x: string) => [x, 'Assigned']) }) },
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
