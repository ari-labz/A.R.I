import { useState, useEffect, useCallback } from "react"
import { apiFetch } from "../auth"

interface Note { title: string; text: string; updatedAt: string }

/** The project's own notes: Ari keeps them as she learns, and they come with every conversation in the project. */
export default function ProjectKnowledge({ projectId }: { projectId: string }) {
    const [notes,   setNotes]   = useState<Note[] | null>(null)
    const [codeMap, setCodeMap] = useState<string | null>(null)
    // The note being edited; an empty original title is a new one.
    const [draft,   setDraft]   = useState<{ original: string; title: string; text: string } | null>(null)
    const [saving,  setSaving]  = useState(false)
    const [error,   setError]   = useState<string | null>(null)
    const url = `/api/v1/projects/${projectId}/knowledge`

    const load = useCallback(async () => {
        try {
            const res = await apiFetch(url)
            if (!res.ok) throw new Error()
            const data = await res.json()
            setNotes(data.notes ?? [])
            setCodeMap(data.codeMap ?? null)
            setError(null)
        } catch { setError("Couldn't load what Ari knows about this project.") }
    }, [url])
    useEffect(() => { void load() }, [load])

    async function remove(title: string) {
        const res = await apiFetch(`${url}?title=${encodeURIComponent(title)}`, { method: "DELETE" })
        if (!res.ok) throw new Error((await res.json().catch(() => null))?.error ?? "Couldn't delete it.")
    }

    async function save() {
        if (!draft) return
        setSaving(true)
        setError(null)
        try {
            const taken = notes?.some(n => n.title.toLowerCase() === draft.title.trim().toLowerCase() && n.title !== draft.original)
            if (taken) throw new Error("There's already a note with that title.")
            const res = await apiFetch(url, {
                method: "PUT",
                headers: { "Content-Type": "application/json" },
                body: JSON.stringify({ title: draft.title, text: draft.text }),
            })
            if (!res.ok) throw new Error((await res.json().catch(() => null))?.error ?? "Couldn't save it.")
            const saved: Note = await res.json()
            if (draft.original && draft.original.toLowerCase() !== saved.title.toLowerCase()) await remove(draft.original)
            setDraft(null)
            await load()
        } catch (e) { setError(e instanceof Error ? e.message : "Couldn't save it.") }
        finally { setSaving(false) }
    }

    async function handleDelete(title: string) {
        if (!confirm(`Delete the note "${title}"? Ari will no longer know what it says.`)) return
        try {
            await remove(title)
            setDraft(null)
            await load()
        } catch (e) { setError(e instanceof Error ? e.message : "Couldn't delete it.") }
    }

    const editor = draft && (
        <div className="knowledge-editor">
            <input type="text" aria-label="Title" placeholder="Title, e.g. Overview" value={draft.title} onChange={e => setDraft({ ...draft, title: e.target.value })} />
            <textarea aria-label="Note" rows={10} placeholder="What Ari should know" value={draft.text} onChange={e => setDraft({ ...draft, text: e.target.value })} />
            <div className="form-actions">
                {draft.original && <button type="button" className="btn-danger" disabled={saving} onClick={() => void handleDelete(draft.original)}>Delete</button>}
                <button type="button" className="btn-secondary" disabled={saving} onClick={() => setDraft(null)}>Cancel</button>
                <button type="button" className="btn-primary" disabled={saving || !draft.title.trim() || !draft.text.trim()} onClick={() => void save()}>{saving ? "Saving…" : "Save note"}</button>
            </div>
        </div>
    )

    return (
        <div className="project-section">
            <div className="project-section-header">
                <h2>Knowledge</h2>
                <span className="field-optional">What Ari knows about this project. It comes with every conversation in it, and she adds to it as you work</span>
            </div>
            {notes?.length === 0 && !draft && <p className="knowledge-empty">No notes yet. Ari starts them as you work on the project together, or you can write the first one.</p>}
            {notes?.map(n => draft?.original === n.title ? <div key={n.title}>{editor}</div> : (
                <details key={n.title} className="knowledge-note">
                    <summary>
                        <span className="knowledge-title">{n.title}</span>
                        <span className="field-optional">{new Date(n.updatedAt).toLocaleDateString()}</span>
                    </summary>
                    <div className="knowledge-text">{n.text.trim()}</div>
                    <button type="button" className="btn-secondary" onClick={() => setDraft({ original: n.title, title: n.title, text: n.text.trim() })}>Edit</button>
                </details>
            ))}
            {codeMap && (
                <details className="knowledge-note">
                    <summary><span className="knowledge-title">Code map</span><span className="field-optional">made automatically</span></summary>
                    <pre className="knowledge-text knowledge-map">{codeMap}</pre>
                </details>
            )}
            {draft?.original === "" && editor}
            {error && <p className="form-error">{error}</p>}
            {!draft && notes && <button type="button" className="btn-secondary knowledge-add" onClick={() => setDraft({ original: "", title: notes.length ? "" : "Overview", text: "" })}>Add a note</button>}
        </div>
    )
}
