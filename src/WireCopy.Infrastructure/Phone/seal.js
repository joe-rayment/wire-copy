// Wire Copy - seal this page for my computers.
// Runs in the page, from the "Save to Wire Copy" shortcut's Run JavaScript on Web Page step.
// TILLS holds one line for each computer. Wire Copy fills it in when it writes this file
// to iCloud Drive; a shortcut set up by scanning a code puts its computers file there.
var TILLS = `PUT-COMPUTERS-HERE`;

(async function () {
  var CONTEXT = 'wirecopy-phone-v1|';
  var ALPHABET = 'ABCDEFGHIJKLMNOPQRSTUVWXYZ234567';
  function say(message) { completion(String(message)); }
  function b64(bytes) {
    var a = new Uint8Array(bytes), s = '';
    for (var i = 0; i < a.length; i += 0x8000) s += String.fromCharCode.apply(null, a.subarray(i, i + 0x8000));
    return btoa(s);
  }
  function b32encode(bytes) {
    var a = new Uint8Array(bytes), out = '', buffer = 0, bits = 0;
    for (var i = 0; i < a.length; i++) {
      buffer = (buffer << 8) | a[i]; bits += 8;
      while (bits >= 5) { out += ALPHABET[(buffer >> (bits - 5)) & 31]; bits -= 5; }
      buffer &= (1 << bits) - 1;
    }
    if (bits > 0) out += ALPHABET[(buffer << (5 - bits)) & 31];
    return out;
  }
  function b32decode(text) {
    var out = new Uint8Array(Math.floor(text.length * 5 / 8)), buffer = 0, bits = 0, n = 0;
    for (var i = 0; i < text.length; i++) {
      buffer = (buffer << 5) | ALPHABET.indexOf(text[i]); bits += 5;
      if (bits >= 8) { out[n++] = (buffer >> (bits - 8)) & 255; bits -= 8; }
      buffer &= (1 << bits) - 1;
    }
    return out;
  }
  try {
    // The computers this phone knows: one line each, either a card Wire Copy wrote
    // (WIRECOPY/key/name) or a code that was scanned. Only the key and the name are used;
    // a line that is not exactly one of those is ignored.
    var keys = {};
    TILLS.split(/\r?\n/).forEach(function (line) {
      var m = /^(?:WIRECOPY|HTTP:\/\/[0-9.]+:[0-9]+\/C\/[A-Z2-7]+)\/([A-Z2-7]{104})\/([A-Z0-9-]{1,16})$/.exec(line.trim());
      if (m) keys[m[1]] = m[2];
    });
    if (Object.keys(keys).length === 0) {
      return say('No Wire Copy computer known yet. Open Wire Copy on your computer and press g p, then try again. Not saved.');
    }
    if (!(window.crypto && crypto.subtle)) {
      return say('This page cannot be sealed: it is not an https page. Not saved.');
    }
    var enc = new TextEncoder();
    var id = b32encode(crypto.getRandomValues(new Uint8Array(14))).slice(0, 22);
    var plain = enc.encode(JSON.stringify({
      url: location.href,
      title: document.title,
      html: document.documentElement.outerHTML,
      savedAt: new Date().toISOString()
    }));
    var z = 'none';
    if (typeof CompressionStream === 'function') {
      plain = new Uint8Array(await new Response(new Blob([plain]).stream().pipeThrough(new CompressionStream('gzip'))).arrayBuffer());
      z = 'gzip';
    }
    // One key for this page, used once; the page is encrypted under it.
    var contentKey = crypto.getRandomValues(new Uint8Array(32));
    var iv = crypto.getRandomValues(new Uint8Array(12));
    var aes = await crypto.subtle.importKey('raw', contentKey, 'AES-GCM', false, ['encrypt']);
    var ct = await crypto.subtle.encrypt({ name: 'AES-GCM', iv: iv, additionalData: enc.encode(CONTEXT + id) }, aes, plain);
    // That key is then wrapped once for each computer, so any one of them can open the page
    // and nothing else can - this phone included.
    var eph = await crypto.subtle.generateKey({ name: 'ECDH', namedCurve: 'P-256' }, true, ['deriveBits']);
    var ephRaw = new Uint8Array(await crypto.subtle.exportKey('raw', eph.publicKey));
    var to = [];
    for (var keyText in keys) {
      try {
        var raw = b32decode(keyText);
        var kid = b32encode(await crypto.subtle.digest('SHA-256', raw)).slice(0, 16);
        var pub = await crypto.subtle.importKey('raw', raw, { name: 'ECDH', namedCurve: 'P-256' }, false, []);
        var shared = await crypto.subtle.deriveBits({ name: 'ECDH', public: pub }, eph.privateKey, 256);
        var hk = await crypto.subtle.importKey('raw', shared, 'HKDF', false, ['deriveKey']);
        var kek = await crypto.subtle.deriveKey(
          { name: 'HKDF', hash: 'SHA-256', salt: ephRaw, info: enc.encode(CONTEXT + kid) },
          hk, { name: 'AES-GCM', length: 256 }, false, ['encrypt']);
        var wiv = crypto.getRandomValues(new Uint8Array(12));
        var w = await crypto.subtle.encrypt({ name: 'AES-GCM', iv: wiv }, kek, contentKey);
        to.push({ k: kid, iv: b64(wiv), w: b64(w) });
      } catch (e) { /* a line whose key is not a real key: skipped */ }
    }
    if (to.length === 0) {
      return say('None of the saved computer codes could be used. Run Wire Copy Checkout again at your computer. Not saved.');
    }
    completion(JSON.stringify({ v: 1, id: id, eph: b64(ephRaw), to: to, iv: b64(iv), z: z, ct: b64(ct) }));
  } catch (e) {
    say('Could not seal this page: ' + ((e && e.message) || e) + '. Not saved.');
  }
})();
