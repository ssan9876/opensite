// Renders src/console/public/icon.svg to a multi-size Windows icon.
import { chromium } from 'playwright-core'
import { readFileSync, writeFileSync } from 'node:fs'
const svg = readFileSync('../../src/console/public/icon.svg', 'utf8'), b = await chromium.launch({ channel: 'msedge' }), out = []
for (const s of [16, 24, 32, 48, 256]) {
  const p = await b.newPage({ viewport: { width: s, height: s } })
  await p.setContent(`<style>body{margin:0}svg{display:block;width:${s}px;height:${s}px}</style>${svg}`)
  out.push([s, await p.screenshot({ omitBackground: true })])
}
await b.close()
const head = Buffer.alloc(6 + 16 * out.length); head.writeUInt16LE(1, 2); head.writeUInt16LE(out.length, 4)
let at = head.length
out.forEach(([s, png], i) => { const o = 6 + 16 * i; head[o] = s & 255; head[o + 1] = s & 255; head.writeUInt16LE(1, o + 4); head.writeUInt16LE(32, o + 6); head.writeUInt32LE(png.length, o + 8); head.writeUInt32LE(at, o + 12); at += png.length })
writeFileSync('../../src/OpenSite.Server/icon.ico', Buffer.concat([head, ...out.map(x => x[1])]))
