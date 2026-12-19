#!/usr/bin/env node
// Makes an app bundle say that it opens web addresses, so its Dock icon takes one
// (workspace-johgm).
//
//   node scripts/claim-web-addresses.js <Something.app>
//
// macOS lets a web address — a browser's address, a link, a tab the browser hands over
// as its address — be dropped on an app's Dock icon only when the app's Info.plist claims
// the address's scheme (CFBundleURLTypes: http, https). That claim is all Chrome and
// Firefox declare to take one; neither has a Service. An app that does not claim it is
// simply not offered the drop: nothing lights up and nothing happens. The dropped address
// then reaches the app as the "open location" Apple event (Electron: `open-url`; an
// AppleScript app: `on open location`).
//
// Used on the two bundles `./run` works with, neither of which claims anything as made:
//   - Electron's own bundle, whose Dock icon wears the Wire Copy picture while the app
//     runs (`run` calls this before it launches);
//   - the droplet scripts/make-droplet.sh makes.
// (The packaged app gets the same claim from shell/package.json, build.mac.protocols.)
//
// What it does: adds the claim to Contents/Info.plist unless it is there already; then,
// on macOS, re-signs the bundle if it was signed (a changed Info.plist breaks the seal),
// and tells Launch Services to read the bundle again (the Dock asks Launch Services, which
// otherwise keeps what it read before). Prints `claimed` or `already`.
//
// A side effect to know about: an app that claims http and https is listed by macOS among
// the apps that can be the default web browser. Nothing here makes it the default.
const fs = require('fs')
const path = require('path')
const { spawnSync } = require('child_process')

const CLAIM = [
  '\t\t<dict>',
  '\t\t\t<key>CFBundleTypeRole</key>',
  '\t\t\t<string>Viewer</string>',
  '\t\t\t<key>CFBundleURLName</key>',
  '\t\t\t<string>Web address</string>',
  '\t\t\t<key>CFBundleURLSchemes</key>',
  '\t\t\t<array>',
  '\t\t\t\t<string>http</string>',
  '\t\t\t\t<string>https</string>',
  '\t\t\t</array>',
  '\t\t</dict>'
].join('\n')

// The plist's text with the claim in it, or null when it claims http and https already.
function withClaim (xml) {
  for (const m of xml.matchAll(/<key>CFBundleURLSchemes<\/key>\s*<array>([\s\S]*?)<\/array>/g)) {
    if (/<string>\s*http\s*<\/string>/.test(m[1]) && /<string>\s*https\s*<\/string>/.test(m[1])) return null
  }
  // It names other schemes already: ours goes first in that list.
  const list = /<key>CFBundleURLTypes<\/key>\s*<array>/.exec(xml)
  if (list) {
    const at = list.index + list[0].length
    return xml.slice(0, at) + '\n' + CLAIM + xml.slice(at)
  }
  const emptyList = /<key>CFBundleURLTypes<\/key>\s*<array\s*\/>/.exec(xml)
  if (emptyList) {
    return xml.slice(0, emptyList.index) + '<key>CFBundleURLTypes</key>\n\t<array>\n' + CLAIM + '\n\t</array>' +
      xml.slice(emptyList.index + emptyList[0].length)
  }
  // No list yet: a new one, as the last entry of the plist's top dictionary.
  const end = /<\/dict>\s*<\/plist>\s*$/.exec(xml)
  if (!end) return undefined
  return xml.slice(0, end.index) + '\t<key>CFBundleURLTypes</key>\n\t<array>\n' + CLAIM + '\n\t</array>\n' + xml.slice(end.index)
}

function fail (why) {
  console.error(why)
  process.exit(1)
}

function main () {
  const app = process.argv[2]
  if (!app) fail('usage: node scripts/claim-web-addresses.js <Something.app>')
  const plist = path.join(app, 'Contents', 'Info.plist')
  let buf
  try { buf = fs.readFileSync(plist) } catch { fail(`${plist} cannot be read`) }
  if (buf.subarray(0, 6).toString('latin1') === 'bplist') fail(`${plist} is a binary property list; only the text form is changed here`)
  const next = withClaim(buf.toString('utf8'))
  if (next === null) { console.log('already'); return }
  if (next === undefined) fail(`${plist} does not look like a property list (no closing </dict></plist>)`)

  // Whole or not at all: a half-written Info.plist would stop the app from opening.
  const tmp = plist + '.wirecopy-tmp'
  try {
    fs.writeFileSync(tmp, next, { mode: fs.statSync(plist).mode })
    fs.renameSync(tmp, plist)
  } catch (err) {
    try { fs.unlinkSync(tmp) } catch {}
    fail(`${plist} cannot be written: ${err.message}`)
  }

  if (process.platform === 'darwin') {
    // A signed bundle's seal covers Info.plist: sign it again the way it was (ad hoc).
    if (fs.existsSync(path.join(app, 'Contents', '_CodeSignature'))) {
      const signed = spawnSync('codesign', ['--force', '--sign', '-', app], { stdio: 'ignore' })
      if (signed.status !== 0) console.error(`wirecopy: ${app} could not be signed again after its Info.plist changed; macOS may refuse to open it`)
    }
    // Launch Services re-reads a bundle whose date changed, and at once when told to.
    const now = new Date()
    try { fs.utimesSync(app, now, now) } catch {}
    const lsregister = '/System/Library/Frameworks/CoreServices.framework/Versions/A/Frameworks/LaunchServices.framework/Versions/A/Support/lsregister'
    const told = fs.existsSync(lsregister) ? spawnSync(lsregister, ['-f', app], { stdio: 'ignore' }) : null
    if (!told || told.status !== 0) console.error(`wirecopy: macOS could not be told at once that ${app} now takes web addresses; its icon may refuse one until macOS reads the app again`)
  }
  console.log('claimed')
}

main()
