import { api } from './api'

const host = () => (window as any).chrome?.webview
/** True in the OpenSite Console app, false in a web browser. */
export const inApp = () => !!host()

/** The app signs the server's challenge with a key that never leaves the computer. Undefined in a browser, or in an app too old to know this. */
export async function proof(): Promise<any> {
  const app = host()
  if (!app) return undefined
  const { challenge } = await api('GET', '/console/challenge')
  return new Promise(done => {
    const end = (v: any) => { clearTimeout(t); app.removeEventListener('message', hear); done(v) }
    const hear = (e: any) => { if (e.data?.type === 'proof' && e.data.challenge === challenge) end({ name: e.data.name, key: e.data.key, challenge, signature: e.data.signature }) }
    const t = setTimeout(() => end(undefined), 5000)
    app.addEventListener('message', hear)
    app.postMessage({ type: 'sign', challenge })
  })
}

/** Newer versions of the app leave their menu to this page, which saves a row on the screen. An older one keeps its own. */
export const menuInPage = () => inApp() && navigator.userAgent.includes('OpenSiteConsole/')
export const command = (name: 'menu' | 'connect' | 'zoom-in' | 'zoom-out' | 'zoom-reset' | 'about') => { if (menuInPage()) host().postMessage({ type: 'command', name }) }
