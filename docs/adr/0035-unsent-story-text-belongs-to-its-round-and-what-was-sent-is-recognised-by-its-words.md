# Unsent story text belongs to its round, and what was sent is recognised by its words

The settings, the character sheets and the Codex keep what is typed into them until it is saved (#91, #98). The four forms of the playing page did not: an action, the shorter version of a long one, an OOC message and the host's edit of a DM turn were lost with the page. They differ from the other forms in two ways. The page they stand on moves on by itself, with the round. And what they send is a message to others, so sending it twice, or for the wrong round, cannot be taken back.

**The four forms keep their text as drafts in the browser tab, like every other form (#101), with rules of their own for the moment when the round moves on.**

- **An action remembers the round and the character it was written for.** When either has moved on, the text stays in the action box, because most of it often still fits. The page says for which round it was written, and the first press on "Submit" only asks: "Really send for round 13?". The request names the round the page had checked, so the server refuses it if that round is over by then. The press that raised the question does not answer it: a second click of a double click, a held key and a press within the next 0.6 seconds count for nothing.
- **While the turn before is rewritten, the action box stays open and only sending waits (#148).** The server takes no action then, but the round is the same, so there is nothing to ask before the text is sent afterwards. Hiding the box, as before, took the cursor away in the middle of a word and closed a phone's keyboard; a box that is locked closes it too. So the page says at the box that sending waits, and later that the turn is another one now.
- **A shorter version and an edit of a DM turn belong to one round for good.** There is one draft per round. Once the round's DM turn has started, or the turn is final, the text can no longer be sent anywhere. It stays below, to be read and copied, until the user discards it.
- **When the adventure is finished, unsent text stays readable.** Every other draft goes then, because it can no longer be saved. But the end comes from the host, often while others are typing, and a long action that vanishes in front of its player cannot be written again. So the four texts stay in the tab that has them, to be read, copied and discarded, until the user signs out or the adventure is deleted or no longer theirs. The action of a character that has died is shown the same way.
- **An action that was changed, or a DM turn that has a new version, is told like any newer version**: the text stays, the note says so, and the next save replaces the newer one. Until now the turn's editor had to load the new version first, which threw the host's text away.
- **What was sent is recognised by its words.** An answer can be lost: by a reload, a broken connection, or because another tab sent the same text. So the page compares a draft with what the adventure has: the user's action in that round, their OOC messages since they began to write, the round's shorter versions, the turn's text. If the words are the same, it was sent, and the draft goes. The stream that brings all this may be down together with the answer, so after a chat message without an answer the page asks the server for the newest messages before it posts again.

## Considered

- **Moving an action silently into the next round**, as before. "I hold the door" can be wrong a round later, and nobody would notice until the DM has written it.
- **Emptying the action box when the round moves on.** The text would be safe from the wrong round, and lost after every deadline.
- **A key for each message, made by the browser and kept by the server**, so that a repeated request is recognised. It needs a column in the event log and a rule for how long keys count, and the page would still have to ask what became of its key after a reload. The words are already there. They fail only when a user sends the same words twice on purpose while the first answer is lost: then the second message has to be typed again.
- **Opening the turn's editor again after a reload**, as the character sheet does. The host would come back to a form in place of the story. The page says that there are unsaved changes and offers to go on.

## Consequences

- A chat message can still arrive twice in one case: the request is still on its way when the page asks for the newest messages and finds nothing, and the user has pressed "Send" again. Only a key kept by the server would close that gap. An action, a shorter version or an edit sent twice is the same text in the same place.
- Nothing about an unsent text goes to the server, so it cannot say that somebody is writing, and the text is only in the tab it was typed in.
- The page can compare only with rounds it has loaded (the last three, and earlier ones the user asked for) and with the newest 50 messages. An answer lost longer ago is not recognised, and the text comes back as unsent, with its round named.
- A text typed for an earlier round needs two presses, also when the player has looked at it.
