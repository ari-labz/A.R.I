import { useState, useEffect } from "react"
import { apiFetch } from "../auth"

export interface PipelineOption { id: string; label: string }

const FALLBACK: PipelineOption[] = [
    { id: "dialogue", label: "Default" },
    { id: "code",     label: "Code" },
]

export function usePipelines(): PipelineOption[] {
    const [pipelines, setPipelines] = useState<PipelineOption[]>(FALLBACK)

    useEffect(() => {
        let alive = true
        fetch("/api/v1/pipelines")
            .then(r => (r.ok ? r.json() : null))
            .then((list: PipelineOption[] | null) => { if (alive && Array.isArray(list) && list.length) setPipelines(list) })
            .catch(() => { /* keep fallback */ })
        return () => { alive = false }
    }, [])

    return pipelines
}

// The server only lists speech while the voice module runs.
let voiceRunning: Promise<boolean> | null = null
export function useVoiceAvailable(): boolean {
    const [available, setAvailable] = useState(false)
    useEffect(() => {
        let alive = true
        voiceRunning ??= apiFetch("/api/v1/pipelines")
            .then(r => (r.ok ? r.json() : []))
            .then((list: PipelineOption[]) => Array.isArray(list) && list.some(p => p.id === "speech"))
            .catch(() => false)
        voiceRunning.then(v => { if (alive) setAvailable(v) })
        return () => { alive = false }
    }, [])
    return available
}
