import { useRef, useState, useEffect, useLayoutEffect } from "react"
import type { PipelineOption } from "../hooks/usePipelines"

interface Props {
    pipelines:   PipelineOption[]
    // Null is Default: Dialogue, unless a bound Repository project forces Code.
    value:       string | null
    onChange:    (id: string | null) => void
    orientation?: "horizontal" | "vertical"
    disabled?:   boolean
}

export default function PipelineSelector({ pipelines, value, onChange, orientation = "horizontal", disabled = false }: Props) {
    const options: Array<{ id: string | null; label: string }> = [
        { id: null, label: "Default" },
        // dialogue is what Default resolves to, not a separate pin.
        ...pipelines.filter(p => p.id !== "dialogue" && p.id !== "dream"),
    ]

    const activeIndex = Math.max(0, options.findIndex(o => o.id === value))
    const btnRefs = useRef<Array<HTMLButtonElement | null>>([])
    const mounted = useRef(false)
    const [thumb, setThumb] = useState<{ left: number; width: number } | null>(null)
    // Skips the transition on the very first paint.
    const [instant, setInstant] = useState(true)
    const [animating, setAnimating] = useState(false)

    // Measured, since labels vary in width.
    useLayoutEffect(() => {
        const btn = btnRefs.current[activeIndex]
        if (!btn) return
        setThumb({ left: btn.offsetLeft, width: btn.offsetWidth })
    }, [activeIndex, pipelines.length, orientation])

    // So no divider shows through the gliding pill.
    useEffect(() => {
        if (!mounted.current) return
        setAnimating(true)
        const t = setTimeout(() => setAnimating(false), 220)
        return () => clearTimeout(t)
    }, [activeIndex])

    useEffect(() => {
        mounted.current = true
        setInstant(false)
    }, [])

    const isH = orientation === "horizontal"

    return (
        <div className={`pipeline-selector ${orientation}${disabled ? " disabled" : ""}${animating ? " animating" : ""}`} role="radiogroup" aria-label="Pipeline">
            {isH && thumb && (
                <span
                    className={`pipeline-thumb${instant ? " instant" : ""}`}
                    style={{ transform: `translateX(${thumb.left}px)`, width: thumb.width }}
                />
            )}
            {options.map((o, i) => (
                <button
                    key={o.id ?? "default"}
                    ref={el => { btnRefs.current[i] = el }}
                    type="button"
                    className={`pipeline-option${value === o.id ? " active" : ""}`}
                    role="radio"
                    aria-checked={value === o.id}
                    title={o.id === null ? "Default — Dialogue, unless a bound Repository project switches to Code" : o.label}
                    disabled={disabled}
                    onClick={e => { e.stopPropagation(); onChange(o.id) }}
                >
                    {o.label}
                </button>
            ))}
        </div>
    )
}
