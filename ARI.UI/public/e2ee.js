// A·R·I device encryption (browser half). Loaded as a plain script before the app and the control panel, so every
// fetch(), EventSource and WebSocket to /api is sealed with this device's key without any call site knowing.
// Pages load this as /e2ee.js?v=N with a year-long immutable cache: bump N in index.html and controlpanel.html on every change.
// The server half is ARI.API/Auth/Srp.cs, E2ee.cs and E2eeMiddleware.cs; the two must match byte for byte.
//
// Sign-in is SRP-6a: the password never leaves the device, the server stores only a verifier, and both sides end up
// with a shared key. That key never leaves this browser either: it is kept as a non-extractable CryptoKey in IndexedDB.
(function () {
    "use strict"
    if (window.ARIE2EE) return

    const VERSION = "ari-e2ee-v1"
    const IDENTITY = "ari"
    const N_HEX =
        "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD129024E088A67CC74020BBEA63B139B22514A08798E3404DD" +
        "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245E485B576625E7EC6F44C42E9A637ED6B0BFF5CB6F406B7ED" +
        "EE386BFB5A899FA5AE9F24117C4B1FE649286651ECE45B3DC2007CB8A163BF0598DA48361C55D39A69163FA8FD24CF5F" +
        "83655D23DCA3AD961C62F356208552BB9ED529077096966D670C354E4ABC9804F1746C08CA18217C32905E462E36CE3B" +
        "E39E772C180E86039B2783A2EC07A28FB5C55DF06F4C52C9DE2BCBF6955817183995497CEA956AE515D2261898FA0510" +
        "15728E5A8AAAC42DAD33170D04507A33A85521ABDF1CBA64ECFB850458DBEF0A8AEA71575D060C7DB3970F85A6E1E4C7" +
        "ABF5AE8CDB0933D71E8C94E04A25619DCEE3D2261AD2EE6BF12FFA06D98A0864D87602733EC86A64521F2B18177B200C" +
        "BBE117577A615D6C770988C0BAD946E208E24FA074E5AB3143DB5BFCE0FD108E4B82D120A93AD2CAFFFFFFFFFFFFFFFF"
    const N = BigInt("0x" + N_HEX)
    const G = 5n
    const LEN = N_HEX.length / 2
    const PBKDF2_ITERATIONS = 600000

    // Calls that happen before there is a session, so they can't be sealed.
    const PLAIN_PATHS = [
        "/api/v1/auth/login", "/api/v1/auth/srp/start", "/api/v1/auth/srp/finish",
        "/api/v1/health", "/api/v1/theme", "/api/v1/branding", "/api/v1/setup/",
        // Also sent by the notification handler of a locked phone, which has no key; the call's own secret allows it.
        "/api/v1/calls/state",
    ]

    const subtle = crypto.subtle
    const enc = new TextEncoder()
    const dec = new TextDecoder()
    const nativeFetch = window.fetch.bind(window)
    const NativeEventSource = window.EventSource

    /* ── bytes and numbers ─────────────────────────────────────────── */
    const hexToBytes = h => { const s = h.length % 2 ? "0" + h : h; const b = new Uint8Array(s.length / 2); for (let i = 0; i < b.length; i++) b[i] = parseInt(s.substr(i * 2, 2), 16); return b }
    const bytesToHex = b => Array.from(b, x => x.toString(16).padStart(2, "0")).join("")
    const bigToHex = n => { const h = n.toString(16); return h.length % 2 ? "0" + h : h }
    const bytesToBig = b => b.length ? BigInt("0x" + bytesToHex(b)) : 0n
    const bigToBytes = n => hexToBytes(bigToHex(n))
    const pad = n => { const raw = bigToBytes(n); if (raw.length >= LEN) return raw; const out = new Uint8Array(LEN); out.set(raw, LEN - raw.length); return out }
    const concat = (...parts) => { const out = new Uint8Array(parts.reduce((s, p) => s + p.length, 0)); let o = 0; for (const p of parts) { out.set(p, o); o += p.length } return out }
    const b64 = b => { let s = ""; for (let i = 0; i < b.length; i += 0x8000) s += String.fromCharCode.apply(null, b.subarray(i, i + 0x8000)); return btoa(s) }
    const unb64 = s => { const bin = atob(s.replace(/-/g, "+").replace(/_/g, "/")); const b = new Uint8Array(bin.length); for (let i = 0; i < bin.length; i++) b[i] = bin.charCodeAt(i); return b }
    const b64url = b => b64(b).replace(/\+/g, "-").replace(/\//g, "_").replace(/=+$/, "")
    const mod = (a, m) => ((a % m) + m) % m
    function modPow(base, exp, m) {
        let r = 1n; base = mod(base, m)
        while (exp > 0n) { if (exp & 1n) r = r * base % m; base = base * base % m; exp >>= 1n }
        return r
    }
    const sha256 = async (...parts) => new Uint8Array(await subtle.digest("SHA-256", concat(...parts)))
    const randomBytes = n => crypto.getRandomValues(new Uint8Array(n))

    /* ── SRP-6a ────────────────────────────────────────────────────── */
    let kCache = null
    const K = async () => kCache ??= bytesToBig(await sha256(pad(N), pad(G)))

    async function stretch(password, salt, iterations) {
        const base = await subtle.importKey("raw", enc.encode(password), "PBKDF2", false, ["deriveBits"])
        const bits = await subtle.deriveBits({ name: "PBKDF2", hash: "SHA-256", salt, iterations }, base, 256)
        return bytesToHex(new Uint8Array(bits))
    }

    async function privateX(salt, password, iterations) {
        const stretched = await stretch(password, salt, iterations)
        const inner = await sha256(enc.encode(IDENTITY + ":" + stretched))
        return bytesToBig(await sha256(salt, inner))
    }

    // A new salt and verifier for a password. Only these go to the server, never the password.
    async function makeVerifier(password) {
        if (password.length < 8 || password.length > 50) throw new Error("Passwords must be 8 to 50 characters.")
        const salt = randomBytes(16)
        const x = await privateX(salt, password, PBKDF2_ITERATIONS)
        return { salt: bytesToHex(salt), verifier: bigToHex(modPow(G, x, N)) }
    }

    async function clientProof(start, password) {
        const salt = hexToBytes(start.salt)
        const B = BigInt("0x" + start.b)
        if (mod(B, N) === 0n) throw new Error("The server sent an invalid sign-in challenge.")
        const x = await privateX(salt, password, start.iterations || PBKDF2_ITERATIONS)
        let a, A
        do { a = bytesToBig(randomBytes(32)); A = modPow(G, a, N) } while (A === 0n)
        const u = bytesToBig(await sha256(pad(A), pad(B)))
        if (u === 0n) throw new Error("The server sent an invalid sign-in challenge.")
        const k = await K()
        const S = modPow(mod(B - k * modPow(G, x, N), N), a + u * x, N)
        const key = await sha256(pad(S))
        const m1 = await sha256(pad(A), pad(B), key)
        const m2 = await sha256(pad(A), m1, key)
        return { A: bigToHex(A), m1, m2, key }
    }

    async function postJson(path, body) {
        const res = await nativeFetch(path, { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify(body), credentials: "same-origin" })
        const data = await res.json().catch(() => ({}))
        if (!res.ok) { const e = new Error(data.error || `Sign-in failed (${res.status})`); e.status = res.status; e.data = data; throw e }
        return data
    }

    /* ── device keys ───────────────────────────────────────────────── */
    async function deriveKeys(srpKey, sessionId) {
        const base = await subtle.importKey("raw", srpKey, "HKDF", false, ["deriveKey"])
        const make = (info, usage) => subtle.deriveKey(
            { name: "HKDF", hash: "SHA-256", salt: enc.encode(sessionId), info: enc.encode(VERSION + "|" + info) },
            base, { name: "AES-GCM", length: 256 }, false, [usage, usage === "encrypt" ? "decrypt" : "encrypt"])
        return { sessionId, c2s: await make("c2s", "encrypt"), s2c: await make("s2c", "decrypt") }
    }

    const DB = "ari-e2ee", STORE = "keys", SLOT = "current"
    function idb(mode, fn) {
        return new Promise((resolve, reject) => {
            const open = indexedDB.open(DB, 1)
            open.onupgradeneeded = () => open.result.createObjectStore(STORE)
            open.onerror = () => reject(open.error)
            open.onsuccess = () => {
                const tx = open.result.transaction(STORE, mode)
                const req = fn(tx.objectStore(STORE))
                tx.oncomplete = () => { open.result.close(); resolve(req && req.result) }
                tx.onerror = () => { open.result.close(); reject(tx.error) }
            }
        })
    }

    let keys = null
    const ready = idb("readonly", s => s.get(SLOT)).then(k => { keys = k || null }).catch(() => { keys = null })

    async function saveKeys(k) { keys = k; try { await idb("readwrite", s => s.put(k, SLOT)) } catch { /* private mode: keys live for this page only */ } }
    async function clearKeys() { keys = null; try { await idb("readwrite", s => s.delete(SLOT)) } catch { } await clearMedia() }

    async function seal(key, plain, aad) {
        const nonce = randomBytes(12)
        const ct = new Uint8Array(await subtle.encrypt({ name: "AES-GCM", iv: nonce, additionalData: enc.encode(aad) }, key, plain))
        return concat(nonce, ct)
    }
    async function open(key, sealed, aad) {
        const pt = await subtle.decrypt({ name: "AES-GCM", iv: sealed.subarray(0, 12), additionalData: enc.encode(aad) }, key, sealed.subarray(12))
        return new Uint8Array(pt)
    }
    function frame(metaObj, body) {
        const meta = enc.encode(JSON.stringify(metaObj))
        const head = new Uint8Array(4); new DataView(head.buffer).setUint32(0, meta.length)
        return concat(head, meta, body)
    }
    function unframe(plain) {
        const len = new DataView(plain.buffer, plain.byteOffset).getUint32(0)
        return { meta: JSON.parse(dec.decode(plain.subarray(4, 4 + len))), body: plain.subarray(4 + len) }
    }

    /* ── sign-in ───────────────────────────────────────────────────── */
    // Signs in with SRP. An account still on its old password hash is upgraded first: its password goes once,
    // with a new verifier, and is then never accepted in a request again.
    async function login(username, password, isDesktop, deviceHint) {
        let start = await postJson("/api/v1/auth/srp/start", { username })
        if (start.legacy) {
            const upgrade = await makeVerifier(password)
            await postJson("/api/v1/auth/login", { username, password, isDesktop, deviceHint, upgrade })
            start = await postJson("/api/v1/auth/srp/start", { username })
        }
        const p = await clientProof(start, password)
        const done = await postJson("/api/v1/auth/srp/finish", { challengeId: start.challengeId, a: p.A, proof: bytesToHex(p.m1), isDesktop, deviceHint })
        // The server must prove it holds the verifier too, or this isn't the real server.
        if (done.serverProof !== bytesToHex(p.m2)) throw new Error("The server could not prove its identity. Sign-in stopped.")
        // The reply is sealed with keys made for this challenge, since the session id is inside it.
        const loginKeys = await deriveKeys(p.key, start.challengeId)
        const result = JSON.parse(dec.decode(await open(loginKeys.s2c, unb64(done.sealedLogin), `${VERSION}|login|${start.challengeId}`)))
        await saveKeys(await deriveKeys(p.key, result.sessionId))
        return result
    }

    // Proves the password again for a sensitive change (new password, new username), without sending it.
    async function reauth(username, password) {
        const start = await postJson("/api/v1/auth/srp/start", { username })
        if (start.legacy) throw new Error("Sign out and back in once to turn on encrypted sign-in first.")
        const p = await clientProof(start, password)
        return { challengeId: start.challengeId, a: p.A, proof: bytesToHex(p.m1) }
    }

    /* ── sealed fetch ──────────────────────────────────────────────── */
    function shouldSeal(url) {
        if (!keys || url.origin !== location.origin || !url.pathname.startsWith("/api/")) return false
        return !PLAIN_PATHS.some(p => p.endsWith("/") ? url.pathname.startsWith(p) : url.pathname === p)
    }

    async function sealRequest(method, url, contentType, body) {
        const meta = { t: Date.now(), q: url.search, ct: contentType || null }
        return seal(keys.c2s, frame(meta, body), `${VERSION}|req|${method.toUpperCase()}|${url.pathname}`)
    }

    // Requests go through one fixed address with their real method and path sealed inside, so someone watching the
    // connection can't tell which feature or chat is in use. Only paths in plain form can (the server checks the same).
    const TUNNEL = "/api/v1/e2ee"
    const tunnelable = path => /^(\/[A-Za-z0-9_\-~]+(\.[A-Za-z0-9_\-~]+)*)+\/?$/.test(path) && path !== TUNNEL
    async function sealTunnelled(method, url, contentType, body) {
        const meta = { t: Date.now(), q: url.search, ct: contentType || null, m: method.toUpperCase(), p: url.pathname }
        return seal(keys.c2s, frame(meta, body), `${VERSION}|req|TUNNEL|${TUNNEL}`)
    }

    function streamOpener(res, requestNonce) {
        let seq = 0, text = ""
        const reader = res.body.getReader()
        return new ReadableStream({
            async pull(controller) {
                while (true) {
                    const cut = text.indexOf("\n\n")
                    if (cut >= 0) {
                        const evt = text.slice(0, cut); text = text.slice(cut + 2)
                        const line = evt.split("\n").find(l => l.startsWith("data: "))
                        if (!line) continue
                        const plain = await open(keys.s2c, unb64(line.slice(6)), `${VERSION}|sse|${requestNonce}|${seq++}`)
                        controller.enqueue(plain)
                        return
                    }
                    const { done, value } = await reader.read()
                    if (done) { controller.close(); return }
                    text += dec.decode(value, { stream: true })
                }
            },
            cancel(reason) { return reader.cancel(reason) },
        })
    }

    async function sealedFetch(input, init) {
        await ready
        const req = new Request(input, init)
        const url = new URL(req.url)
        if (!shouldSeal(url)) {
            const plainRes = await nativeFetch(input, init)
            // No key here but the server holds one for this sign-in (the key was lost): sign out so the device can sign in again.
            if (!keys && url.origin === location.origin && url.pathname.startsWith("/api/") && (plainRes.status === 401 || plainRes.status === 403)) {
                const data = await plainRes.clone().json().catch(() => null)
                if (data && data.e2eeSignOut) window.dispatchEvent(new CustomEvent("ari-e2ee-refused", { detail: data }))
            }
            return plainRes
        }

        const method = req.method
        const hasBody = !["GET", "HEAD"].includes(method)
        const body = hasBody ? new Uint8Array(await req.arrayBuffer()) : new Uint8Array(0)
        const tunnel = tunnelable(url.pathname)
        const sealed = tunnel
            ? await sealTunnelled(method, url, req.headers.get("Content-Type"), body)
            : await sealRequest(method, url, req.headers.get("Content-Type"), body)
        const requestNonce = b64(sealed.subarray(0, 12))

        const headers = new Headers(req.headers)
        headers.delete("Content-Type")
        const sendBody = hasBody || tunnel
        if (sendBody) { headers.set("X-ARI-E2EE", "1"); headers.set("Content-Type", "application/octet-stream") }
        else headers.set("X-ARI-E2EE-Env", b64(sealed))

        const res = await nativeFetch(tunnel ? TUNNEL : url.pathname, {
            method: tunnel ? "POST" : method, headers, body: sendBody ? sealed : undefined,
            signal: req.signal, credentials: req.credentials, cache: req.cache, redirect: req.redirect, keepalive: init?.keepalive,
        })

        const mode = res.headers.get("X-ARI-E2EE")
        if (mode === "1") {
            const { meta, body: plain } = unframe(await open(keys.s2c, new Uint8Array(await res.arrayBuffer()), `${VERSION}|res|${requestNonce}`))
            const h = new Headers(res.headers)
            h.delete("X-ARI-E2EE"); h.delete("Content-Length")
            if (meta.ct) h.set("Content-Type", meta.ct)
            return new Response(plain, { status: res.status, statusText: res.statusText, headers: h })
        }
        if (mode === "sse") {
            const h = new Headers(res.headers); h.delete("X-ARI-E2EE")
            return new Response(streamOpener(res, requestNonce), { status: res.status, statusText: res.statusText, headers: h })
        }
        if (res.status === 403 || res.status === 401) {
            const data = await res.clone().json().catch(() => null)
            if (data && data.e2eeSignOut) window.dispatchEvent(new CustomEvent("ari-e2ee-refused", { detail: data }))
        }
        return res
    }

    /* ── sealed EventSource ────────────────────────────────────────── */
    // A stand-in for EventSource: the native one carries a fresh sealed envelope in the address, and each event arrives sealed.
    // Reconnects make a new envelope, because the server refuses an envelope it has already seen.
    class SealedEventSource extends EventTarget {
        static CONNECTING = 0; static OPEN = 1; static CLOSED = 2
        constructor(url, opts) {
            super()
            this.url = new URL(url, location.href).href
            this.withCredentials = !!(opts && opts.withCredentials)
            this.readyState = 0
            this.onopen = this.onmessage = this.onerror = null
            this._closed = false
            this._connect()
        }
        get CONNECTING() { return 0 } get OPEN() { return 1 } get CLOSED() { return 2 }
        async _connect() {
            const url = new URL(this.url)
            const tunnel = tunnelable(url.pathname)
            const sealed = tunnel ? await sealTunnelled("GET", url, null, new Uint8Array(0)) : await sealRequest("GET", url, null, new Uint8Array(0))
            if (this._closed) return
            const nonce = b64(sealed.subarray(0, 12))
            let seq = 0
            const es = new NativeEventSource(`${tunnel ? TUNNEL : url.pathname}?_e2ee=${b64url(sealed)}`, { withCredentials: this.withCredentials })
            this._es = es
            es.onopen = () => { this.readyState = 1; this._emit(new Event("open")) }
            es.onmessage = async e => {
                let text
                try { text = dec.decode(await open(keys.s2c, unb64(e.data), `${VERSION}|sse|${nonce}|${seq++}`)) }
                catch { es.close(); this._fail(); return }
                this._dispatchText(text)
            }
            es.onerror = () => { es.close(); this._fail() }
        }
        _fail() {
            if (this._closed) return
            this.readyState = 0
            this._emit(new Event("error"))
            setTimeout(() => { if (!this._closed) this._connect() }, 3000)
        }
        _dispatchText(text) {
            let type = "message", data = [], id = ""
            for (const line of text.split(/\r?\n/)) {
                if (!line || line.startsWith(":")) continue
                const i = line.indexOf(":")
                const field = i < 0 ? line : line.slice(0, i)
                const value = i < 0 ? "" : line.slice(i + 1).replace(/^ /, "")
                if (field === "event") type = value
                else if (field === "data") data.push(value)
                else if (field === "id") id = value
            }
            if (!data.length) return
            this._emit(new MessageEvent(type, { data: data.join("\n"), lastEventId: id, origin: location.origin }))
        }
        _emit(evt) {
            const handler = evt.type === "open" ? this.onopen : evt.type === "message" ? this.onmessage : evt.type === "error" ? this.onerror : null
            if (handler) handler.call(this, evt)
            this.dispatchEvent(evt)
        }
        close() { this._closed = true; this.readyState = 2; if (this._es) this._es.close() }
    }

    function PatchedEventSource(url, opts) {
        const u = new URL(url, location.href)
        if (!shouldSeal(u)) return new NativeEventSource(url, opts)
        return new SealedEventSource(url, opts)
    }
    PatchedEventSource.CONNECTING = 0; PatchedEventSource.OPEN = 1; PatchedEventSource.CLOSED = 2
    PatchedEventSource.prototype = NativeEventSource.prototype

    /* ── media and links ───────────────────────────────────────────── */
    // <img>, <video> and <audio> pointing at /api can't be sealed by the browser, so they are fetched sealed here and shown
    // from a local blob. The chat draws pictures with data-ari-src and no src, so the browser never makes the plain request
    // the server would refuse. Pictures load once they are on or near the screen, the most recently sent first, a few at a
    // time so the live event stream keeps a connection. Loaded pictures are kept between visits only encrypted, under a key
    // made on this device that can't be read out of it; signing out deletes the key and everything it locks.
    const MEDIA_DB = "ari-media", PICS = "pics", META = "meta"
    const AT_ONCE = 3, PRELOAD = "1500px 0px", MAX_KEPT = 400
    const blobFor = new Map()

    function mediaDb(mode, store, fn) {
        return new Promise((resolve, reject) => {
            const open = indexedDB.open(MEDIA_DB, 1)
            open.onupgradeneeded = () => { open.result.createObjectStore(PICS); open.result.createObjectStore(META) }
            open.onerror = () => reject(open.error)
            open.onsuccess = () => {
                const tx = open.result.transaction(store, mode)
                const req = fn(tx.objectStore(store))
                tx.oncomplete = () => { open.result.close(); resolve(req && req.result) }
                tx.onerror = () => { open.result.close(); reject(tx.error) }
            }
        })
    }

    // Generated here and stored as a CryptoKey that can't be exported, so the kept pictures are unreadable outside this app.
    let restKey = null
    function atRestKey() {
        if (!keys) return Promise.resolve(null)
        return restKey ??= (async () => {
            let k = await mediaDb("readonly", META, s => s.get("key")).catch(() => null)
            if (!k) {
                k = await subtle.generateKey({ name: "AES-GCM", length: 256 }, false, ["encrypt", "decrypt"])
                await mediaDb("readwrite", META, s => s.put(k, "key")).catch(() => { })
            }
            return k
        })().catch(() => (restKey = null))
    }

    // A scratchpad picture never changes once saved (each has its own time-stamped name), so a kept copy can't go stale.
    const keepable = href => { try { return new URL(href).pathname.includes("/scratchpad/") } catch { return false } }

    async function fromRest(href) {
        const k = await atRestKey()
        if (!k) return null
        const e = await mediaDb("readonly", PICS, s => s.get(href)).catch(() => null)
        if (!e) return null
        try { return new Blob([await subtle.decrypt({ name: "AES-GCM", iv: e.iv }, k, e.ct)], { type: e.type }) } catch { return null }
    }
    async function toRest(href, blob) {
        const k = await atRestKey()
        if (!k) return
        const iv = randomBytes(12)
        const ct = await subtle.encrypt({ name: "AES-GCM", iv }, k, await blob.arrayBuffer())
        await mediaDb("readwrite", PICS, s => s.put({ iv, ct, type: blob.type, at: Date.now() }, href)).catch(() => { })
        trimRest()
    }
    // Keeps the newest MAX_KEPT pictures.
    async function trimRest() {
        const all = await mediaDb("readonly", PICS, s => s.getAll()).catch(() => null)
        const names = await mediaDb("readonly", PICS, s => s.getAllKeys()).catch(() => null)
        if (!all || !names || all.length <= MAX_KEPT) return
        const old = names.map((n, i) => [n, all[i].at]).sort((a, b) => a[1] - b[1]).slice(0, all.length - MAX_KEPT)
        await mediaDb("readwrite", PICS, s => { old.forEach(([n]) => s.delete(n)); return null }).catch(() => { })
    }
    async function forgetMedia(threadKey) {
        const part = `/threads/${encodeURIComponent(threadKey)}/`
        for (const [href, p] of blobFor) if (href.includes(part)) { blobFor.delete(href); p.then(u => URL.revokeObjectURL(u)).catch(() => { }) }
        const names = await mediaDb("readonly", PICS, s => s.getAllKeys()).catch(() => null)
        if (names) await mediaDb("readwrite", PICS, s => { names.filter(n => n.includes(part)).forEach(n => s.delete(n)); return null }).catch(() => { })
    }
    async function clearMedia() {
        restKey = null
        for (const p of blobFor.values()) p.then(u => URL.revokeObjectURL(u)).catch(() => { })
        blobFor.clear()
        await new Promise(r => { const d = indexedDB.deleteDatabase(MEDIA_DB); d.onsuccess = d.onerror = d.onblocked = () => r() })
    }

    async function sealedBlobUrl(href) {
        if (blobFor.has(href)) return blobFor.get(href)
        const p = (async () => {
            const kept = keepable(href) ? await fromRest(href) : null
            if (kept) return URL.createObjectURL(kept)
            const r = await sealedFetch(href)
            if (!r.ok) throw new Error(String(r.status))
            const b = await r.blob()
            if (keepable(href)) toRest(href, b).catch(() => { })
            return URL.createObjectURL(b)
        })()
        blobFor.set(href, p)
        p.catch(() => blobFor.delete(href))
        return p
    }
    function sealable(raw) {
        if (!raw || raw.startsWith("blob:") || raw.startsWith("data:")) return null
        try { const u = new URL(raw, location.href); return shouldSeal(u) ? u.href : null } catch { return null }
    }

    // Waiting pictures, loaded the most recently sent (furthest down the page) first.
    const waiting = new Set()
    let running = 0
    const newestFirst = (a, b) => (a.compareDocumentPosition(b) & Node.DOCUMENT_POSITION_FOLLOWING ? 1 : -1)
    function show(el, href, url) { if (el.__ariHref === href && el.getAttribute("src") !== url) el.setAttribute("src", url) }
    function pump() {
        while (running < AT_ONCE && waiting.size) {
            const el = [...waiting].sort(newestFirst)[0]
            waiting.delete(el)
            if (!el.isConnected) continue
            const href = el.__ariHref
            running++
            sealedBlobUrl(href).then(url => show(el, href, url)).catch(() => retry(el, href)).finally(() => { running--; pump() })
        }
    }

    // A dropped connection or a busy server shouldn't leave a picture blank for good.
    function retry(el, href) {
        const tries = (el.__ariTries || 0) + 1
        el.__ariTries = tries
        if (tries > 4 || el.__ariHref !== href)
            return
        setTimeout(() => { if (el.isConnected && el.__ariHref === href) { waiting.add(el); pump() } }, 1500 * tries)
    }

    // Watched against the scrolling part of the chat, so "near the screen" means near what is actually visible.
    const watchers = new Map()
    function scrollRoot(el) {
        for (let p = el.parentElement; p && p !== document.body; p = p.parentElement) {
            const o = getComputedStyle(p).overflowY
            if (o === "auto" || o === "scroll") return p
        }
        return null
    }
    function watcherFor(root) {
        if (!watchers.has(root))
            watchers.set(root, new IntersectionObserver(entries => {
                for (const e of entries) {
                    if (!e.isIntersecting) continue
                    watchers.get(root).unobserve(e.target)
                    waiting.add(e.target)
                }
                pump()
            }, { root, rootMargin: PRELOAD }))
        return watchers.get(root)
    }

    function track(el) {
        const lazy = el.getAttribute("data-ari-src")
        const raw = lazy || el.getAttribute("src")
        // Without this device's key nothing is sealed, so the address is used as it is.
        if (!keys) { if (lazy && el.getAttribute("src") !== lazy) el.setAttribute("src", lazy); return }
        const href = sealable(raw)
        if (!href || el.__ariHref === href) return
        el.__ariHref = href
        if (blobFor.has(href)) { blobFor.get(href).then(url => show(el, href, url)).catch(() => { }); return }
        if (el.tagName !== "IMG") { waiting.add(el); pump(); return }
        watcherFor(scrollRoot(el)).observe(el)
    }
    const MEDIA = "img[data-ari-src],img[src],video[src],audio[src],source[src]"
    function scan(root) {
        if (!root.querySelectorAll) return
        if (root.matches && root.matches(MEDIA)) track(root)
        root.querySelectorAll(MEDIA).forEach(track)
    }
    new MutationObserver(records => ready.then(() => {
        for (const r of records) {
            if (r.type === "attributes") track(r.target)
            else r.addedNodes.forEach(n => n.nodeType === 1 && scan(n))
        }
    })).observe(document.documentElement, { subtree: true, childList: true, attributes: true, attributeFilter: ["src", "data-ari-src"] })
    ready.then(() => scan(document))

    document.addEventListener("click", e => {
        const a = e.target.closest && e.target.closest("a[href]")
        const href = a && sealable(a.getAttribute("href"))
        if (!href) return
        e.preventDefault()
        sealedFetch(href).then(r => r.blob()).then(b => {
            const url = URL.createObjectURL(b)
            if (a.hasAttribute("download")) { const t = document.createElement("a"); t.href = url; t.download = a.getAttribute("download") || ""; t.click() }
            else window.open(url, a.target || "_blank")
            setTimeout(() => URL.revokeObjectURL(url), 60000)
        }).catch(() => { })
    }, true)

    /* ── WebSockets ─────────────────────────────────────────────────── */
    // A stand-in for WebSocket on A·R·I's sockets. Sealing is async, so the native socket opens once a proof is ready:
    // a fresh sealed envelope for "GET <path>" that also carries the real query, so the thread key never travels in the clear.
    // Every message is then one sealed binary frame: [type byte: 0 text, 1 binary][payload], sealed with
    // "ws|openNonce|direction|sequence", so frames can't be altered, dropped, reordered, replayed or moved to another socket.
    const SOCKET_PATHS = ["/api/v1/client", "/api/v1/listener/stream"]
    const NativeWebSocket = window.WebSocket

    class SealedWebSocket extends EventTarget {
        static CONNECTING = 0; static OPEN = 1; static CLOSING = 2; static CLOSED = 3
        constructor(url, protocols) {
            super()
            this.url = url.href
            this.protocol = ""
            this.extensions = ""
            this.binaryType = "blob"
            this.readyState = 0
            this.onopen = this.onmessage = this.onerror = this.onclose = null
            this._sendSeq = 0; this._recvSeq = 0
            this._sendChain = Promise.resolve(); this._recvChain = Promise.resolve()
            this._closeWanted = null
            this._open(url, protocols).catch(() => this._fail(1006, "could not encrypt the connection"))
        }
        get CONNECTING() { return 0 } get OPEN() { return 1 } get CLOSING() { return 2 } get CLOSED() { return 3 }
        get bufferedAmount() { return this._ws ? this._ws.bufferedAmount : 0 }
        async _open(url, protocols) {
            await ready
            if (!keys) throw new Error("no device key")
            const proof = await sealRequest("GET", url, null, new Uint8Array(0))
            this._nonce = b64(proof.subarray(0, 12))
            if (this._closeWanted) { this._finish(this._closeWanted[0], this._closeWanted[1]); return }
            const wire = new URL(url.pathname, url.href)
            wire.searchParams.set("_e2ee", b64url(proof))
            const ws = protocols === undefined ? new NativeWebSocket(wire.href) : new NativeWebSocket(wire.href, protocols)
            ws.binaryType = "arraybuffer"
            this._ws = ws
            ws.onopen = () => { this.protocol = ws.protocol; this.readyState = 1; this._emit(new Event("open")) }
            ws.onmessage = e => {
                const seq = this._recvSeq++
                this._recvChain = this._recvChain.then(async () => {
                    let plain
                    try { plain = await open(keys.s2c, new Uint8Array(e.data), `${VERSION}|ws|${this._nonce}|s2c|${seq}`) }
                    catch { ws.close(4001, "message could not be decrypted"); return }
                    const body = plain.subarray(1)
                    const data = plain[0] === 0 ? dec.decode(body)
                        : this.binaryType === "arraybuffer" ? body.slice().buffer : new Blob([body])
                    this._emit(new MessageEvent("message", { data, origin: location.origin }))
                })
            }
            ws.onerror = () => this._emit(new Event("error"))
            ws.onclose = e => this._recvChain.then(() => this._finish(e.code, e.reason, e.wasClean))
        }
        send(data) {
            if (this.readyState !== 1) throw new DOMException("WebSocket is not open", "InvalidStateError")
            const seq = this._sendSeq++
            this._sendChain = this._sendChain.then(async () => {
                let type = 1, bytes
                if (typeof data === "string") { type = 0; bytes = enc.encode(data) }
                else if (data instanceof Blob) bytes = new Uint8Array(await data.arrayBuffer())
                else if (ArrayBuffer.isView(data)) bytes = new Uint8Array(data.buffer, data.byteOffset, data.byteLength)
                else bytes = new Uint8Array(data)
                const sealed = await seal(keys.c2s, concat(new Uint8Array([type]), bytes), `${VERSION}|ws|${this._nonce}|c2s|${seq}`)
                if (this._ws && this._ws.readyState === 1) this._ws.send(sealed)
            }).catch(() => { })
        }
        close(code, reason) {
            if (this.readyState >= 2) return
            this.readyState = 2
            if (!this._ws) { this._closeWanted = [code || 1000, reason || ""]; return }
            this._sendChain.then(() => this._ws.close(code, reason))
        }
        _fail(code, reason) { this._emit(new Event("error")); this._finish(code, reason, false) }
        _finish(code, reason, wasClean) {
            if (this.readyState === 3) return
            this.readyState = 3
            this._emit(new CloseEvent("close", { code: code || 1006, reason: reason || "", wasClean: !!wasClean }))
        }
        _emit(evt) {
            const handler = this["on" + evt.type]
            if (typeof handler === "function") handler.call(this, evt)
            this.dispatchEvent(evt)
        }
    }

    function PatchedWebSocket(url, protocols) {
        const u = new URL(url, location.href)
        const asHttp = new URL(u.href.replace(/^ws/, "http"))
        if (keys && asHttp.host === location.host && SOCKET_PATHS.includes(u.pathname))
            return new SealedWebSocket(asHttp, protocols)
        return protocols === undefined ? new NativeWebSocket(url) : new NativeWebSocket(url, protocols)
    }
    PatchedWebSocket.prototype = NativeWebSocket.prototype
    for (const k of ["CONNECTING", "OPEN", "CLOSING", "CLOSED"]) PatchedWebSocket[k] = NativeWebSocket[k]

    /* ── Desktop app ───────────────────────────────────────────────── */
    // Project sync runs in the Desktop app's main process, which can't reach this device's key, so it asks this page
    // to make its requests through the sealed fetch.
    if (window.electronBridge && window.electronBridge.onSealedFetch) {
        window.electronBridge.onSealedFetch(async ({ url, method, headers, body }) => {
            const res = await sealedFetch(url, { method, headers, body: body ? new Uint8Array(body) : undefined })
            return { status: res.status, contentType: res.headers.get("Content-Type"), body: new Uint8Array(await res.arrayBuffer()) }
        })
    }

    /* ── lost or mismatched key ─────────────────────────────────────── */
    // When the server can't open this device's requests (its key was lost, or belongs to another session), the device
    // forgets its key, signs out and reloads, which lands on the sign-in screen. Once per page, so it can never loop.
    let recovering = false
    window.addEventListener("ari-e2ee-refused", async () => {
        if (recovering) return
        recovering = true
        try { if (sessionStorage.getItem("ari-e2ee-recovered") === String(Math.floor(Date.now() / 60000))) return } catch { }
        try { sessionStorage.setItem("ari-e2ee-recovered", String(Math.floor(Date.now() / 60000))) } catch { }
        await clearKeys()
        await nativeFetch("/api/v1/auth/logout", { method: "POST", credentials: "same-origin" }).catch(() => { })
        location.reload()
    })

    window.fetch = sealedFetch
    window.EventSource = PatchedEventSource
    window.WebSocket = PatchedWebSocket

    window.ARIE2EE = {
        ready,
        login,
        makeVerifier,
        reauth,
        clear: clearKeys,
        forgetMedia,
        get active() { return !!keys },
    }
})()
