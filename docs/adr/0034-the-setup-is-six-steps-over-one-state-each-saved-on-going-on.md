# The setup is six steps over one state, each saved on going on

A host met the whole setup on one page: controls, invite code, players, characters and a form of fourteen settings, with the start button above all of it. A newcomer could not tell what is needed and what may stay empty, and was refused by the server when something was missing.

**The setup is shown in six steps (#99): Basics, Story, Boundaries, Rules, Players, Start.** The last one is a checklist.

- **The steps are only a view.** The adventure has one Setup state, as before; the server neither knows a step nor remembers how far somebody got. So every step can be opened at any time, in any order, by its own address (`#/adventures/{id}/setup/{step}`), and `#/adventures/{id}` is the checklist, because someone who comes back wants to know what is missing. A migration and a "current step" would only be a second truth beside the settings.
- **A step is saved when the host goes on**, by its button or in any other way (the list of steps, back, the browser's own back). Only what changed is sent, each setting against the value it replaces (ADR-0033). What cannot be saved stays as a draft, and the next page says why. Leaving the setup saves nothing: the draft stays in the tab, as in any other form.
- **Each step has a draft of its own**, so what is unsaved can be named, and an error in one step does not hold back another.
- **Somebody else's change is asked about per setting.** A setting changed only by the other person is taken over. For one both changed, the page shows the other version and asks "Keep mine" or "Take the other one"; until then the draft keeps the value it began from, so nothing can overwrite the other version by mistake. The form as a whole is never "newer".
- **The attributes are applied by a button of their own.** Changing them can make the values of existing characters invalid (spec §3). That should be a decision, not a side effect of going on, so the button names the characters it concerns.
- **"Start" can always be pressed.** It loads the adventure again and then either starts or says what is missing; a disabled button explains nothing. Unsaved changes count as missing: most settings are fixed after the start, so starting without them would lose them. The server's own checks stay as they are and have the last word.

## Considered

- **Saving while typing.** Half-written sentences would reach the players, who can read the settings, and every pause would be a request. Going on is a clear moment.
- **Keeping "Start without the changes"** from the one-page form. With the step named in the checklist, saving or discarding is one click away, and both say what happens.
- **A wizard that opens the steps one after the other.** The second adventure of a host would then be slower to set up than today.
- **The draft of the server settings (#98) for the steps.** Its form also takes over what only the other admin changed, but then has one note for the whole form, and the next save replaces the newer version. Here each setting has its own question and its own answer, and a step can be saved from the checklist without its form.

## Consequences

- The turn deadline has an endpoint of its own, which knows no replaced value (ADR-0033). The browser compares it with the answer it has just received; a change by somebody else within the moment between the two requests is overwritten. The deadline can be changed at any time, so the harm is small.
- A step with a changed deadline takes two requests. If the second is refused, the first one's settings are saved, and the page says what was not.
- What the checklist calls missing repeats the server's conditions for a start (spec §3) in the browser. A new condition there needs a line in the list; without one the start is refused with the server's reason, which the page shows.
- Nothing in the UI uses `PUT /api/adventures/{id}` any more. It stays for scripts.
