export class ApiError extends Error { constructor(public status: number, message: string, public body: any) { super(message) } }

let onSignedOut = () => {}
export const setSignedOutHandler = (f: () => void) => { onSignedOut = f }

export async function api<T = any>(method: string, path: string, body?: unknown, headers: Record<string, string> = {}): Promise<T> {
  let r: Response
  try {
    r = await fetch('/api' + path, {
      method, body: body === undefined ? undefined : JSON.stringify(body),
      headers: { 'X-OpenSite': '1', ...(body === undefined ? {} : { 'Content-Type': 'application/json' }), ...headers },
    })
  } catch { throw new ApiError(0, 'The site server cannot be reached. Check the connection and try again.', null) }
  const text = await r.text()
  let data: any = null
  try { data = text ? JSON.parse(text) : null } catch { /* not JSON */ }
  if (!r.ok) {
    if (r.status === 401 && path !== '/login' && path !== '/me' && !path.startsWith('/setup')) onSignedOut()
    throw new ApiError(r.status, data?.error ?? `The server answered with error ${r.status}.`, data)
  }
  return data as T
}

export interface Me { id: number; userName: string; displayName: string; mustChangePassword: boolean; permissions: string[]; roles: string[] }
export const can = (me: Me, p: string) => me.permissions.includes('*') || me.permissions.includes(p)
export const when = (s?: string | null) => (s && !s.startsWith('0001') && !s.startsWith('-') ? new Date(s).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' }) : 'Never')
