# Single settings are saved against the value they replace

`PUT /api/adventures/{id}` replaces every setting. Two tabs or devices opened at the same version therefore overwrite each other even when they change different settings: one saves a premise, the other a genre, and the premise is empty again. The browser asks for the saved version before it saves (#91), but two saves at the same moment still pass each other. The guided setup will also save one step at a time, without knowing the rest.

**`PATCH /api/adventures/{id}` names each changed setting with the value it replaces and the new one** (#95): `{"premise": {"from": "", "to": "A caravan …"}}`. Inside the adventure's command queue (ADR-0010) the server compares `from` with the stored value, setting by setting:

- The stored value is still `from`: the setting changes.
- The stored value is already `to`: nothing to do. Both wanted the same, or a request is repeated because its answer was lost.
- Anything else: somebody else changed it. The whole request is refused with 409 `settings_changed`, and `fields` names these settings. Nothing is saved, so the client can ask for exactly those settings. The answer has only their names; to show the other version, the client loads the adventure again.

The changed settings are then checked together with the ones that stay, by the same rules as a `PUT`. An attribute range whose two ends were changed by two people is refused if they no longer fit together.

**Both values have to be sent, a null as null, and an unknown name or a plain null instead of a change is refused** (400). A partial update that ignores what it does not understand would answer "saved" to a misspelt setting, and read a dropped `to` as "clear this". The unset provider is the one setting that is really null. Responses leave nulls out, so a client that reads it from the adventure has to send `"from": null` itself. The language is fixed when the adventure is created; it is no setting here, so naming it is refused like any unknown name.

## Considered

- **A version number for the settings, as an entity card has (ADR-0030).** It needs a column that every way of writing a setting must keep up to date, and it says only that something changed. The client would have to load the adventure again, find out what, merge and send again, in a loop, even when the other person changed a different setting. A card is edited and pinned as a whole, so there the version is the right size; settings are independent of each other. The browser already keeps the saved version a draft began from (#91), so it has `from` at hand.
- **`PATCH` without `from`.** Different settings would no longer overwrite each other, but the same one still would, unnoticed.
- **Only replacing `PUT`.** It stays for the setup form as it is today, and for scripts. Once the guided setup has replaced that form, nothing in the UI should use it.

## Consequences

- No migration: the comparison needs only what is stored anyway.
- A repeated request wins again if somebody has put back exactly the old value in between: the comparison cannot tell that from "not changed yet". A version number could, but this needs a lost answer, a revert and a repeat. A client should therefore not repeat a change by itself long afterwards.
- A long premise is sent twice. That is at most 4,000 characters.
- Texts are compared as they are stored (trimmed), and with line breaks treated alike, because browsers may send them back differently.
- The provider (`PUT …/provider`) and the turn deadline keep their own endpoints, which also work after the start.
