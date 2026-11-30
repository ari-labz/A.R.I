// The rules live on the server (CommandPolicy), so the client never second-guesses them.

export type SegmentTier = "readonly" | "allowable" | "dangerous" | "opaque"

export interface SegmentInfo {
    // The command as written.
    text:    string
    // Null for dangerous or opaque commands, which are never stored.
    key:     string | null
    tier:    SegmentTier
    // Shown in the prompt.
    reason?: string
    threadScoped?: boolean
}

export type CommandDecision = "deny" | "allow" | "whitelist"

// The server drops keys that must never be stored.
export function cleanAllowlist(list: unknown): string[] {
    if (!Array.isArray(list)) return []
    const out: string[] = []
    for (const raw of list) {
        if (typeof raw !== "string") continue
        const key = raw.trim()
        if (key && !out.includes(key)) out.push(key)
    }
    return out
}

export interface DecideDeps {
    check:   (command: string) => Promise<SegmentInfo[] | null>
    ask:     (segment: SegmentInfo, command: string) => Promise<CommandDecision>
    persist: (list: string[]) => Promise<boolean>
}

export interface Decision {
    // The command may run.
    allowed:   boolean
    allowlist: string[]
    // Approved every time but not saved: good for this session only.
    unsaved:   string[]
}

export async function decideCommand(command: string, allowlist: readonly string[], deps: DecideDeps): Promise<Decision> {
    let current = [...allowlist]
    const unsaved: string[] = []
    const needing = await deps.check(command)
        ?? [{ text: command.trim(), key: null, tier: "opaque" as const, reason: "ARI couldn't check this command" }]
    for (const segment of needing) {
        if (segment.tier === "allowable" && segment.key && current.includes(segment.key)) continue
        const decision = await deps.ask(segment, command)
        if (decision === "deny") return { allowed: false, allowlist: current, unsaved }
        if (decision === "whitelist" && segment.tier === "allowable" && segment.key && !current.includes(segment.key)) {
            current = [...current, segment.key]
            if (!await deps.persist(current)) unsaved.push(segment.key)
        }
    }
    return { allowed: true, allowlist: current, unsaved }
}
