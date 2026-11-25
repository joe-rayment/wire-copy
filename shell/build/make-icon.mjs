// Renders build/icon.svg into the icon files the shell and electron-builder use:
//   icon.png (1024, electron-builder linux + BrowserWindow), icon.icns (mac), icons/<n>x<n>.png.
// One-off asset step, run by hand when icon.svg changes:
//   npm i --prefix /tmp/iconkit sharp png2icons && NODE_PATH=/tmp/iconkit/node_modules node shell/build/make-icon.mjs
import { createRequire } from 'node:module'
import { readFileSync, writeFileSync, mkdirSync } from 'node:fs'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'

const require = createRequire(join(process.env.NODE_PATH || '.', 'x'))
const sharp = require('sharp')
const png2icons = require('png2icons')

const here = dirname(fileURLToPath(import.meta.url))
const svg = readFileSync(join(here, 'icon.svg'))
const render = n => sharp(svg, { density: 72 * n / 1024 * 4 }).resize(n, n).png().toBuffer()

const big = await render(1024)
writeFileSync(join(here, 'icon.png'), big)
mkdirSync(join(here, 'icons'), { recursive: true })
for (const n of [16, 32, 48, 64, 128, 256, 512]) writeFileSync(join(here, 'icons', `${n}x${n}.png`), await render(n))
writeFileSync(join(here, 'icon.icns'), png2icons.createICNS(big, png2icons.BICUBIC, 0))
console.log('icon: wrote icon.png, icon.icns, icons/*.png')
