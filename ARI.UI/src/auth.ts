import { unregisterPush } from "./push"
const TOKEN_KEY = "ari_token"

export type UserRole = "Admin" | "Guest"

export interface AuthUser {
    id:                 number
    username:           string
    role:               UserRole
    displayName:        string
    mustChangePassword: boolean
}

// ── Token storage ─────────────────────────────────────────────────────────────
// Desktop (electronBridge): persisted across restarts via the bridge (30-day JWT).
// Browser: sessionStorage for the life of the tab, backed by the HttpOnly `ari_session`
// cookie the server sets at login. The cookie is what keeps the user signed in after the
// tab is closed — requests with no token still authenticate on it.

type BridgeWithAuth = typeof window.electronBridge & {
    getToken(): string | null
    setToken(token: string): void
    clearToken(): void
}

function bridge(): BridgeWithAuth | null {
    const b = window.electronBridge as BridgeWithAuth | undefined
    return b && typeof b.getToken === "function" ? b : null
}

export function getToken(): string | null {
    return bridge()?.getToken() ?? sessionStorage.getItem(TOKEN_KEY)
}

export function setToken(token: string): void {
    const b = bridge()
    if (b) b.setToken(token)
    else   sessionStorage.setItem(TOKEN_KEY, token)
}

export function clearToken(): void {
    const b = bridge()
    if (b) b.clearToken()
    else   sessionStorage.removeItem(TOKEN_KEY)
}

// ── Fetch helpers ─────────────────────────────────────────────────────────────

export function apiFetch(input: string, init?: RequestInit): Promise<Response> {
    const token = getToken()
    if (!token) return fetch(input, init)
    const headers = new Headers(init?.headers)
    headers.set("Authorization", `Bearer ${token}`)
    return fetch(input, { ...init, headers })
}

// ── Auth API calls ────────────────────────────────────────────────────────────

export interface LoginResult {
    token:               string
    role:                UserRole
    displayName:         string
    mustChangePassword:  boolean
}

// Encrypted sign-in (public/e2ee.js): the password never leaves the device, and this device gets its own key.
export async function login(username: string, password: string, isDesktop: boolean): Promise<LoginResult> {
    return window.ARIE2EE.login(username, password, isDesktop, isDesktop ? "ARI Desktop" : "Browser")
}

async function myUsername(): Promise<string> {
    const me = await fetchMe()
    if (!me) throw new Error("Sign in again first.")
    return me.username
}

// The current password is proved with a fresh exchange and the new one goes as a verifier, so neither is sent.
export async function changePassword(currentPassword: string, newPassword: string): Promise<void> {
    const reauth      = await window.ARIE2EE.reauth(await myUsername(), currentPassword)
    const newVerifier = await window.ARIE2EE.makeVerifier(newPassword)
    const res = await apiFetch("/api/v1/me", {
        method:  "PATCH",
        headers: { "Content-Type": "application/json" },
        body:    JSON.stringify({ reauth, newVerifier }),
    })
    if (!res.ok) {
        const data = await res.json().catch(() => ({}))
        throw new Error((data as { error?: string }).error ?? `Change failed (${res.status})`)
    }
}

// On a fresh tab the session cookie stands in for the token.
export async function fetchMe(): Promise<AuthUser | null> {
    try {
        const res = await apiFetch("/api/v1/me")
        if (!res.ok) return null
        return res.json()
    } catch {
        return null
    }
}

export async function logout(): Promise<void> {
    // While the session is still valid.
    await unregisterPush()
    await apiFetch("/api/v1/auth/logout", { method: "POST" }).catch(() => {})
    clearToken()
    await window.ARIE2EE.clear()
}
