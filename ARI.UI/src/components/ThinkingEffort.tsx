import { BrainIcon } from "./ThreadIcons"
import { useRef, useEffect, useState } from "react"
import { apiFetch } from "../auth"

// Only renders when the model in use supports reasoning effort.

const STOP_LABELS = ["Low", "Medium", "High"]
const STOP_BLURBS = [
    "Concludes thoughts quickly",
    "Allows longer, more complex reasoning",
    "Use for the most complex tasks — allows a nearly unbounded chain of thought, at the expense of response time",
]

interface Props {
    serverReady: boolean
    codeMode:    boolean
}

export default function ThinkingEffort({ serverReady, codeMode }: Props) {
    const [supported, setSupported] = useState(false)
    const [step, setStep]           = useState(0)
    const [open, setOpen]           = useState(false)
    const wrapRef = useRef<HTMLDivElement>(null)

    // The step is global, but support is per pipeline.
    useEffect(() => {
        let cancelled = false
        async function load() {
            try {
                const res = await apiFetch("/api/v1/reasoningEffort")
                if (cancelled) return
                const effort = await res.json()
                setSupported(codeMode ? effort?.support?.coder === true : effort?.support?.dialogue === true)
                if (typeof effort?.step === "number") setStep(effort.step)
            } catch {
                if (!cancelled) setSupported(false)
            }
        }
        load()
        return () => { cancelled = true }
    }, [serverReady, codeMode])

    useEffect(() => {
        if (!open) return
        function onDown(e: MouseEvent) {
            if (wrapRef.current && !wrapRef.current.contains(e.target as Node)) setOpen(false)
        }
        document.addEventListener("mousedown", onDown)
        return () => document.removeEventListener("mousedown", onDown)
    }, [open])

    function changeStep(next: number) {
        setStep(next)
        apiFetch("/api/v1/admin/settings", {
            method: "PATCH",
            headers: { "Content-Type": "application/json" },
            body: JSON.stringify({ reasoningEffort: next }),
        }).catch(() => { /* best-effort; UI already reflects the choice */ })
    }

    if (!supported) return null

    return (
        <div id="thinking-effort" ref={wrapRef}>
            <button
                id="btn-thinking-effort"
                className={open ? "active" : ""}
                title={`Thinking effort — ${STOP_LABELS[step]}`}
                onClick={() => setOpen(o => !o)}
            >
                <BrainIcon size={16} />
            </button>
            {open && (
                <div id="thinking-effort-popup">
                    <div className="te-head">
                        <span className="te-head-label">Effort</span>
                        <span className="te-head-value">{STOP_LABELS[step]}</span>
                    </div>
                    <div className="te-ends">
                        <span>Faster</span>
                        <span>Smarter</span>
                    </div>
                    <input
                        className="te-slider"
                        type="range"
                        min={0}
                        max={STOP_LABELS.length - 1}
                        step={1}
                        value={step}
                        onChange={e => changeStep(parseInt(e.target.value, 10))}
                    />
                    <p className="te-blurb">{STOP_BLURBS[step]}</p>
                </div>
            )}
        </div>
    )
}
