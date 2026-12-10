Changes in v0.17.0:

- End-to-end encryption: signing in is now an encrypted handshake (SRP). Your password never leaves your device, and the server keeps only a verifier it can't sign in with. Each device gets its own key, and everything after sign-in is encrypted between that device and A·R·I: messages, Ari's replies as they stream, attachments, images, the control panel and the live connections. A copied cookie or token is useless without the device's key.
- Every request now goes to one address with its real destination sealed inside, so someone watching the connection can't tell which feature or chat is in use.
- Existing accounts switch to encrypted sign-in by themselves the first time they sign in after updating. Sessions from before the update are signed out once.
- Scripts that signed in with a password need a personal access token instead. Tokens work on the same machine, or over HTTPS from another one.
- Security: a content security policy lets pages run only A·R·I's own code, role changes apply straight away, usernames and passwords are limited to 50 characters, and a device that loses its key goes back to the sign-in screen.
- Ari's charts and visuals now draw in their own sandboxed frame.
- The brain now reads the text of files you upload and pages you link, so what you send can become memories.
- Memory search by meaning: Ari can find a note even when you describe it in different words. It uses a small embedding model that downloads once (about 640 MB).
- Ari is given the text of an uploaded PDF, Word, Excel or PowerPoint file with the message that brought it, so she can answer about it straight away.
- The chat shows where a memory was taken from, and a message sent twice from a phone with a patchy connection only counts once.
- Models stay in the standard models folder when the config doesn't name one, instead of the install folder.
- Needs A·R·I Desktop v0.6.0 for project sync.
