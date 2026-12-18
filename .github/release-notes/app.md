Changes in v0.21.0:

- Long jobs are no longer cut off when they are going well: writing many files in a row isn't mistaken for a loop, and a message sent mid-build doesn't drop ARI back into planning.
- A real loop ends after three repeats, and ARI says which step kept repeating.
- When a conversation nears the end of its room, ARI stops and tells you what it did, what it found and what is left, instead of being cut off. Pictures now count towards that room.
- During long jobs ARI gives you a short update every few steps.
- Code review checks the work against the plan you approved.
- "Always allow" on a risky command now covers that command on any folder in the chat.
- ARI can read a file outside the open project after you allow it once for that folder.
- A message sent while ARI is still reading the conversation is picked up in seconds.
- ARI can always make a scratch workspace or open a project before writing files, instead of mixing the step up with a reminder.
- Closing or ending the Console always stops the server.
