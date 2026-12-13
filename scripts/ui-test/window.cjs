// Opens the test page in a hidden window, prints its results and exits 1 when a check fails.
const { app, BrowserWindow } = require("electron")
const fail = why => { console.error(why); app.exit(1) }
setTimeout(() => fail("The test page didn't finish within a minute."), 60000)
app.whenReady().then(async () => {
    app.dock?.hide()
    const win = new BrowserWindow({ width: 900, height: 700, show: false, webPreferences: { offscreen: true, backgroundThrottling: false } })
    win.webContents.on("console-message", (_e, level, text) => { if (level >= 3 && !text.startsWith("Failed to load resource")) console.error(text) })
    await win.loadFile(process.argv[process.argv.length - 1])
    const results = await win.webContents.executeJavaScript("window.runTests()")
    for (const r of results) console.log(`  ${r.ok ? "ok  " : "FAIL"}  ${r.name}  (${r.detail})`)
    app.exit(results.length > 0 && results.every(r => r.ok) ? 0 : 1)
}).catch(e => fail(e.stack || e))
