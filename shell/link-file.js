// A saved web address: the .webloc file a browser makes when its address (or a link) is
// dragged to the desktop or a Finder window. Dropped on the window or the icon, the page
// it names is read aloud.
//
// A .webloc is a property list holding one entry, URL. macOS writes it in the XML form
// or the binary one ("bplist00"); both are read here, without any program of the system's,
// so it works the same on every computer. Nothing else in the file is used.
const fs = require('fs')
const path = require('path')

const MAX_BYTES = 64 * 1024 // a .webloc is a few hundred bytes; anything big is not one

function isLinkFile (file) {
  return typeof file === 'string' && path.extname(file).toLowerCase() === '.webloc'
}

// The http(s) address the file names, or null.
function webAddressIn (file) {
  let buf
  try {
    if (fs.statSync(file).size > MAX_BYTES) return null
    buf = fs.readFileSync(file)
  } catch { return null }
  let url = null
  try {
    url = buf.subarray(0, 8).toString('latin1') === 'bplist00' ? binaryPlistString(buf, 'URL') : xmlPlistString(buf.toString('utf8'), 'URL')
  } catch { url = null }
  if (!url) return null
  try {
    const u = new URL(url.trim())
    return u.protocol === 'http:' || u.protocol === 'https:' ? u.href : null
  } catch { return null }
}

function xmlPlistString (xml, key) {
  const m = new RegExp('<key>\\s*' + key + '\\s*</key>\\s*<string>([^<]*)</string>').exec(xml)
  if (!m) return null
  return m[1]
    .replace(/&#x([0-9a-f]+);/gi, (_, h) => String.fromCodePoint(parseInt(h, 16)))
    .replace(/&#(\d+);/g, (_, d) => String.fromCodePoint(parseInt(d, 10)))
    .replace(/&lt;/g, '<').replace(/&gt;/g, '>').replace(/&quot;/g, '"').replace(/&apos;/g, "'")
    .replace(/&amp;/g, '&')
}

// The string value of `key` in the top-level dictionary of a binary property list.
// Layout (Apple's CFBinaryPList): objects, an offset table, and a 32-byte trailer.
function binaryPlistString (buf, key) {
  if (buf.length < 40) return null
  const t = buf.length - 32
  const offsetSize = buf[t + 6]
  const refSize = buf[t + 7]
  const count = Number(buf.readBigUInt64BE(t + 8))
  const top = Number(buf.readBigUInt64BE(t + 16))
  const tableAt = Number(buf.readBigUInt64BE(t + 24))
  if (!offsetSize || !refSize || count <= 0 || count > 4096 || top >= count || tableAt + count * offsetSize > t) return null

  const uint = (at, size) => {
    if (at < 0 || at + size > buf.length) throw new Error('out of range')
    let v = 0
    for (let i = 0; i < size; i++) v = v * 256 + buf[at + i]
    return v
  }
  const offsetOf = ref => {
    if (ref >= count) throw new Error('bad reference')
    return uint(tableAt + ref * offsetSize, offsetSize)
  }
  // A length in the marker's low nibble, or (0xF) in the integer object after it.
  const lengthAt = at => {
    const low = buf[at] & 0x0f
    if (low !== 0x0f) return { length: low, start: at + 1 }
    const marker = buf[at + 1]
    if ((marker & 0xf0) !== 0x10) throw new Error('bad length')
    const size = 1 << (marker & 0x0f)
    return { length: uint(at + 2, size), start: at + 2 + size }
  }
  const stringAt = ref => {
    const at = offsetOf(ref)
    const type = buf[at] & 0xf0
    if (type !== 0x50 && type !== 0x60 && type !== 0x70) return null
    const { length, start } = lengthAt(at)
    if (type === 0x50) return buf.toString('latin1', start, start + length)
    if (type === 0x70) return buf.toString('utf8', start, start + length)
    const chars = []
    for (let i = 0; i < length; i++) chars.push(uint(start + i * 2, 2))
    return String.fromCharCode(...chars)
  }

  const at = offsetOf(top)
  if ((buf[at] & 0xf0) !== 0xd0) return null
  const { length: entries, start } = lengthAt(at)
  for (let i = 0; i < entries; i++) {
    if (stringAt(uint(start + i * refSize, refSize)) === key) {
      return stringAt(uint(start + (entries + i) * refSize, refSize))
    }
  }
  return null
}

module.exports = { isLinkFile, webAddressIn }
