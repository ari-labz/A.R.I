Changes in v0.22.0:

- ARI searches the web with her own browser: search engines, or the search box of one site. The Web Search plugin (SearXNG) is now optional, and when it finds nothing she tries her browser before answering.
- Calls: ARI waits longer for you to finish, longer still when you trail off, and never starts talking over you if you carry on after a pause.
- Calls: the screen stays on during a call. If the connection drops or the phone is locked, the call reconnects by itself instead of going quiet.
- Calls: hanging up shows the call as a normal chat, and that's how it opens from the sidebar later. The new-message sound no longer plays during a call.
- Memory: a voice call is now remembered once. Before, copies made to speed up her replies could be saved as conversations of their own.
- Projects can have notes that ARI reads at the start of every conversation in that project. You can write them on the project's page, and she can add to them.
- The thinking control is a button in the chat box.
- The thread inspector can open saved chats that have left memory, and works better on phones.
- Existing installs keep their own pause length for calls: set `SilenceMs` to 800 under Listener in AriConfig.json to get the new one.
