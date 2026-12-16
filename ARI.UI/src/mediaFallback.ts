// Chat pictures are drawn with data-ari-src and loaded by public/e2ee.js. A device still running an older e2ee.js
// (cached before it learned data-ari-src) would leave them blank, so then the address goes into src and the old script
// loads them the way it used to.
export function startMediaFallback() {
    const ready = window.ARIE2EE?.ready ?? Promise.resolve()
    ready.then(() => {
        if (typeof window.ARIE2EE?.forgetMedia === "function")
            return
        const fill = (img: Element) => {
            const src = img.getAttribute("data-ari-src")
            if (src && img.getAttribute("src") !== src)
                img.setAttribute("src", src)
        }
        document.querySelectorAll("img[data-ari-src]").forEach(fill)
        new MutationObserver(records => {
            for (const r of records) {
                if (r.type === "attributes")
                    fill(r.target as Element)
                else
                    r.addedNodes.forEach(n => {
                        if (n.nodeType !== 1)
                            return
                        const el = n as Element
                        if (el.matches("img[data-ari-src]"))
                            fill(el)
                        el.querySelectorAll("img[data-ari-src]").forEach(fill)
                    })
            }
        }).observe(document.documentElement, { subtree: true, childList: true, attributes: true, attributeFilter: ["data-ari-src"] })
    }).catch(() => { })
}
