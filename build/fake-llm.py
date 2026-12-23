"""Minimal OpenAI-compatible streaming server for smoke tests and manual UI testing.

Usage: python build/fake-llm.py [port]   (default 5099)
A prompt containing "fail" returns an error inside the 200 stream, like llama.cpp does, every time (so an action with "fail" in it makes
that round's DM turn fail, also on the DM's automatic retry). "fail-once" fails only the first time that exact prompt is asked for (the
automatic retry succeeds), "fail-twice" the first two times (the turn fails, the host's Retry succeeds), for trying #11's retries.
POST /fail-next/N makes the next N DM requests fail the same way, whatever they ask (e.g. a regeneration, or the start).
Starting an adventure gets a campaign bible and an opening narration in the adventure language (both in Markdown); a later
round's DM turn gets a narration that names the round's characters.
Condensing a long action (#23) gets a short version that starts with "condensed-by-fake-llm" and keeps the action's first words;
a DM turn whose prompt holds such a version says "read-condensed" at its end, so a test can see that the DM read it.
Set FAKE_LLM_CONDENSE_DELAY (seconds) to make condensing slow, for trying a turn forced while an action is condensed, and
FAKE_LLM_FAIL_DELAY (seconds) to hold a failing reply's partial text on screen before its error.
A DM prompt sent again unchanged (the host regenerating a turn, #10) gets a reply that ends in "(version N)" / "(Fassung N)", so the
new version can be told from the old one.
Mechanical tags (#13): a DM turn whose prompt holds a marker ends with tag lines for the first character the round's actions name (they
stream word by word, so a tag is split across deltas): "tag-hp-3" / "tag-hp+2" gives [[hp: Name | -3]] / [[hp: Name | +2]],
"tag-item-rope" [[item+: Name | rope]], "tag-cond-poisoned" [[condition+: Name | poisoned]], "tag-check-Agility-13"
[[check: Name | Agility | 13]], and "tag-broken" a tag that does not parse ([[hp: Name | minus 1]]), which the server hands to the utility
model: asked to rewrite broken tags, this server answers with [[hp: Name | -N]] for every broken "minus N" hp tag it is shown. A DM turn whose prompt holds a
rolled check (#13) says "read-roll" at its end, so a test can see that the DM read the roll. Likewise a DM turn told about changes to the
cast (#14: a character joined, left or became an NPC) says "read-cast-changes", and one whose system message lists former player characters
as NPCs says "read-npcs".
A non-streamed request is a JSON chat (#16): like LM Studio, "response_format": {"type": "json_object"} is refused with HTTP 400; a
json_schema request gets a JSON object built from its schema, unless the model's name contains "no-schema" (then json_schema is refused
too, so the chat falls back to no response_format and gets the object in a ```json fence, built from the schema in its system message).
The Archivist's JSON chat (#17), recognised by "round_summary" in its schema, gets a result in the adventure language: a summary naming the
round and its characters, a public fact and a dm_only fact about the first character, and a thread change (it opens "The dragon's cave" /
"Die Drachenhöhle" while no thread is open, and updates the first open thread after that). It keeps entity cards (#18): round 0 creates
the dragon ("Drache", an npc with the aliases "der Drache" and "Drachen" / "dragon", alias "the dragon") and its cave (a place, "Drachenhöhle"
/ "dragon's cave"); every later round appends a note to the dragon's card, and round 2 also updates its description. Round 3 creates
the kobold Zirrax and leaks a secret as small models do (#68): its dm_only update of his card is told in the summary's last sentence and in a
public update too. A round whose record
holds "scene-end" ends the scene; one holding "archivist-fail" gets HTTP 500 (the outbox retries it). Set FAKE_LLM_ARCHIVIST_DELAY (seconds)
to make it slow, for trying a DM turn that waits for it.
Closing a chapter (#21): the chapter summary's JSON chat, recognised by "chapter_summary" in its schema, gets a summary in the adventure
language that says "fake-chapter-summary" and names the chapter's number and rounds; the synopsis's, recognised by "story_synopsis", gets
one that says "fake-synopsis" and how many chapters it read. A chapter whose record holds "chapter-fail" gets HTTP 500 (the outbox retries it).
A model whose name contains "no-max-tokens" refuses max_tokens with HTTP 400, as OpenAI's o-series and GPT-5 are reported to (#82), and answers a
request with max_completion_tokens.
A model whose name contains "no-bounds" refuses a json_schema with minimum, maximum or maxItems with HTTP 400, as Anthropic's API does (#86).
Every reply names the requested model, except for a model named "wrong-model": that is answered by "fake-loaded-model", as LM Studio
answers an unknown model with the one it has loaded (for trying the provider test's warning).
POST /v1/embeddings (#24) answers as LM Studio does: a vector per input, in order, usage 0. A vector is the input's words (lower case, without
a "search_document: " / "search_query: " prefix) hashed into FAKE_LLM_EMBEDDING_DIMENSION dimensions (default 768) and L2-normalised, so texts
that share words are alike; a few words stand for others ("einsam" for "allein", "Lindwurm" for "Drache", "wyrm" for "dragon"), so a
memory can be found by its meaning without a word the full-text search would find; such a word weighs 20 times as much as another, as the
one thing a short text is about. An input holding "embed-fail" gets HTTP 500, and an
embedding model named "wrong-model" is answered by "fake-loaded-model" (for trying the model substitution check).
Every answer is HTTP/1.0 and closes its connection without announcing it, as the simplest servers do: the app must cope with that (#78).
Set FAKE_LLM_LOG to a file to get a line per step of every connection (#78), with the time and the connection's number: "accepted", "headers"
(they have arrived, with the path), "read" (the body too, with the path and the type of response_format), "answered" (with the status, once the
answer is written) and "closed"; or "ended without a request", "error" with the exception's class, and "not accepted" with the class of what
accept failed with (number "?"). Never a prompt, a header's value or a key. A log that cannot be written is said once on stderr.
"""
import hashlib
import threading
import json
import os
import re
import sys
import time
from datetime import datetime, timezone
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

REPLIES = {
    "bible-de": "**Schauplatz**\n- Die Drachenhöhle unter dem versunkenen Königreich.\n\n**Geheimnisse**\n- Der König lebt.",
    "bible-en": "**Setting**\n- The dragon's cave below the drowned kingdom.\n\n**Secrets**\n- The king is alive.",
    "opening-de": "Willkommen, Reisende! Die **Drachenhöhle** wartet.\n\n> Wer stört meinen *Schlaf*?\n\n- Ein Tor aus Eis\n- Ein Pfad ins Dunkel",
    "opening-en": "Welcome, travellers! The **dragon's cave** awaits.\n\n> Who disturbs my *sleep*?\n\n- A gate of ice\n- A path into the dark",
    "turn-de": "Der Boden **bebt**, als ihr handelt. {names}: Die Drachenhöhle antwortet mit einem tiefen *Grollen*.\n\n> Wer wagt es?\n\nWas tut ihr?",
    "turn-en": "The ground **shakes** as you act. {names}: the dragon's cave answers with a deep *rumble*.\n\n> Who dares?\n\nWhat do you do?",
    "default": "Willkommen, Reisende! Die Drachenhöhle wartet.",
}


def names_in(prompt):
    """The characters named in the round's actions (<action character="...">)."""
    return ", ".join(re.findall(r'<action character="([^"]*)">', prompt)) or "?"


CONDENSE_DELAY = float(os.environ.get("FAKE_LLM_CONDENSE_DELAY", "0"))
FAIL_DELAY = float(os.environ.get("FAKE_LLM_FAIL_DELAY", "0"))
SEEN = {}
WRITTEN = {}
SEEN_LOCK = threading.Lock()
FAIL_NEXT = [0]


def count(table, messages):
    """Counts this exact prompt in table and returns how often it is in there now, this one included."""
    key = hashlib.sha256(json.dumps(messages, sort_keys=True).encode()).hexdigest()
    with SEEN_LOCK:
        table[key] = table.get(key, 0) + 1
        return table[key]


def times_seen(messages):
    """How often this exact prompt has been asked for, failed requests included (for the fail-once and fail-twice markers)."""
    return count(SEEN, messages)


def times_written(messages):
    """How often a reply to this exact prompt has been written, this one included (failed requests do not count)."""
    return count(WRITTEN, messages)


def take_failure():
    """Whether this DM request is one of those POST /fail-next/N asked to fail."""
    with SEEN_LOCK:
        if FAIL_NEXT[0] > 0:
            FAIL_NEXT[0] -= 1
            return True
        return False


def should_fail(prompt, seen):
    """Whether a DM request fails: by the markers in its prompt (see above; seen: how often it was asked for), or by /fail-next."""
    # A failed roll (#13) reads "...: failure" in the DM's prompt; it is no marker.
    prompt = re.sub(r": failure\b", "", prompt)
    if take_failure():
        return True
    if "fail-twice" in prompt:
        return seen <= 2
    if "fail-once" in prompt:
        return seen <= 1
    return "fail" in prompt


def is_extracting(messages):
    system = messages[0].get("content", "") if messages else ""
    return "mechanical tag lines" in system or "mechanischen Tag-Zeilen" in system


def extracted_for(prompt):
    """The tags a broken DM turn meant: every [[hp: Name | minus N]] it holds, in the fixed format."""
    lines = [f"[[hp: {name} | -{amount}]]" for name, amount in re.findall(r"\[\[hp: ([^|\]\n]+?) \| minus (\d+)\]\]", prompt)]
    return "\n".join(lines) or "NONE"


def tags_for(prompt):
    """The tag lines the markers in a DM prompt ask for (see above), for the first character the round's actions name."""
    name = (re.findall(r'<action character="([^"]*)">', prompt) or ["?"])[0]
    lines = [f"[[hp: {name} | {sign}{amount}]]" for sign, amount in re.findall(r"tag-hp([+-])(\d+)", prompt)]
    lines += [f"[[item+: {name} | {item}]]" for item in re.findall(r"tag-item-(\w+)", prompt)]
    lines += [f"[[condition+: {name} | {cond}]]" for cond in re.findall(r"tag-cond-(\w+)", prompt)]
    lines += [f"[[check: {name} | {attr} | {difficulty}]]" for attr, difficulty in re.findall(r"tag-check-(\w+)-(\d+)", prompt)]
    if "tag-broken" in prompt:
        lines.append(f"[[hp: {name} | minus 1]]")
    return lines


def is_condensing(messages):
    system = (messages[0].get("content", "") if messages else "").lower()
    return "condense" in system or "verdicht" in system


def condensed_for(prompt):
    """A short version of the fenced action: its first words."""
    match = re.search(r'<action character="[^"]*">\n(.*?)\n</action>', prompt, re.S)
    words = (match.group(1) if match else "").split()[:8]
    return "condensed-by-fake-llm: " + " ".join(words)


def answering_model(body):
    model = body.get("model", "fake")
    return "fake-loaded-model" if model == "wrong-model" else model


def instance_of(schema):
    """A value that matches a JSON schema of the subset the JSON chat uses."""
    kind = schema.get("type")
    if kind == "object":
        return {name: instance_of(child) for name, child in schema.get("properties", {}).items()}
    if kind == "array":
        return [instance_of(schema["items"])] if schema.get("maxItems", 1) > 0 else []
    if kind == "integer":
        return schema.get("minimum", schema.get("maximum", 1))
    if kind == "number":
        return 0.5
    if kind == "boolean":
        return False
    if "enum" in schema:
        return schema["enum"][-1]
    return "Willkommen, Reisende! (fake-json)"


def bounds_refusal(schema):
    """Anthropic's words (#86) for the first number bound in a schema or one inside it; None without any."""
    kind = schema.get("type")
    found = [key for key in ("maximum", "minimum", "maxItems") if key in schema]
    if found:
        named = f"properties {', '.join(found)} are" if len(found) > 1 else f"property '{found[0]}' is"
        return f"response_format.json_schema.schema: For '{kind}' type, {named} not supported"
    children = [*schema.get("properties", {}).values(), *([schema["items"]] if "items" in schema else [])]
    return next((refusal for refusal in map(bounds_refusal, children) if refusal), None)


def schema_in_prompt(messages):
    """The schema the JSON chat appends to the system message (its last line, in any language)."""
    system = messages[0].get("content", "") if messages and messages[0].get("role") == "system" else ""
    match = re.search(r"\n(\{[^\n]*\})\s*$", system)
    return json.loads(match.group(1)) if match else {"type": "object", "properties": {}}


ARCHIVIST_DELAY = float(os.environ.get("FAKE_LLM_ARCHIVIST_DELAY", "0"))


def is_archivist(messages):
    system = messages[0].get("content", "") if messages else ""
    return '"round_summary"' in system


def archivist_reply(messages):
    """An Archivist result for the round in the last message, in its language (see above)."""
    record = messages[-1].get("content", "")
    german = "Runde " in record
    round_number = (re.findall(r"(?:Round|Runde) (\d+)\.", record) or ["?"])[0]
    names = re.findall(r'<action character="([^"]*)">', record) or re.findall(r"(?:player characters|Spielerfiguren): ([^,\n(]+)", record) or ["?"]
    name = names[0].strip()
    open_thread = re.search(r"^- (#\d+) ", record, re.M)
    if open_thread:
        change = {"op": "update", "thread": open_thread.group(1), "note": f"Runde {round_number} bringt Neues." if german else f"Round {round_number} moved it on."}
    else:
        change = {"op": "open", "thread": "Die Drachenhöhle" if german else "The dragon's cave",
                  "note": "Etwas wartet in der Höhle." if german else "Something waits in the cave."}
    if german:
        summary = f"In Runde {round_number} handelten {', '.join(names)}; die Drachenhöhle antwortete mit einem Grollen."
        facts = [{"text": f"{name} hat die Drachenhöhle betreten.", "importance": 6, "visibility": "public", "entities": [name, "Drachenhöhle"]},
                 {"text": "Der Drache hat {0} schon bemerkt.".format(name), "importance": 8, "visibility": "dm_only", "entities": ["Drache", name]}]
    else:
        summary = f"In round {round_number}, {', '.join(names)} acted; the dragon's cave answered with a rumble."
        facts = [{"text": f"{name} entered the dragon's cave.", "importance": 6, "visibility": "public", "entities": [name, "dragon's cave"]},
                 {"text": f"The dragon has already noticed {name}.", "importance": 8, "visibility": "dm_only", "entities": ["dragon", name]}]
    dragon = "Drache" if german else "dragon"
    new_cards, updates, notes = [], [], []
    if round_number == "0":
        new_cards = [
            {"name": dragon, "kind": "npc", "aliases": ["der Drache", "Drachen"] if german else ["the dragon"],
             "description": "Ein alter Drache, der in der Höhle schläft." if german else "An old dragon asleep in the cave.", "visibility": "public"},
            {"name": "Drachenhöhle" if german else "dragon's cave", "kind": "place", "aliases": [],
             "description": "Eine Höhle im Berg." if german else "A cave in the mountain.", "visibility": "public"},
        ]
    else:
        notes = [{"card": dragon, "note": f"Runde {round_number}: Der Drache regt sich." if german else f"Round {round_number}: the dragon stirs.",
                  "visibility": "dm_only"}]
    if round_number == "2":
        updates = [{"card": dragon, "field": "description",
                    "value": "Ein alter Drache, der erwacht ist." if german else "An old dragon, now awake.", "visibility": "public"}]
    if round_number == "3":
        # A card of its own, which no later round names: the later prompts, whose size the smoke test counts on, stay as they are.
        new_cards = [{"name": "Zirrax", "kind": "npc", "aliases": [], "description": "Ein Kobold." if german else "A kobold.", "visibility": "public"}]
        secret = "Zirrax hütet Rubine." if german else "Zirrax guards rubies."
        summary += " " + secret
        # The second without a visibility, as a model without a grammar may leave it out: read as public, and guarded.
        updates = [{"card": "Zirrax", "field": "description", "value": secret, "visibility": "dm_only"},
                   {"card": "Zirrax", "field": "description", "value": secret}]
    return {"round_summary": summary, "summary_importance": 5, "facts": facts, "thread_changes": [change], "new_cards": new_cards,
            "card_updates": updates, "card_notes": notes, "retired_cards": [], "scene_ended": "scene-end" in record}


def is_chapter(messages):
    return '"chapter_summary"' in (messages[0].get("content", "") if messages else "")


def is_synopsis(messages):
    return '"story_synopsis"' in (messages[0].get("content", "") if messages else "")


def chapter_reply(messages):
    """A chapter summary for the chapter in the last message, in its language (see above)."""
    record = messages[-1].get("content", "")
    found = re.search(r"(?:Chapter|Kapitel) (\d+), (?:rounds|Runden) (\d+) (?:to|bis) (\d+)", record)
    number, first, last = found.groups() if found else ("?", "?", "?")
    if "Kapitel " in record:
        return {"chapter_summary": f"fake-chapter-summary: In Kapitel {number} (Runden {first} bis {last}) näherten sich die Figuren der Drachenhöhle."}
    return {"chapter_summary": f"fake-chapter-summary: In chapter {number} (rounds {first} to {last}), the characters drew near the dragon's cave."}


def synopsis_reply(messages):
    """A synopsis of the chapters in the last message, in its language (see above)."""
    record = messages[-1].get("content", "")
    german = "Die Kapitel der Geschichte" in record
    chapters = len(re.findall(r"^(?:Chapter|Kapitel) \d+ \(", record, re.M))
    if german:
        return {"story_synopsis": f"fake-synopsis: Die Geschichte bisher, aus {chapters} Kapiteln: Die Figuren suchen die Drachenhöhle."}
    return {"story_synopsis": f"fake-synopsis: The story so far, from {chapters} chapters: the characters seek the dragon's cave."}


def reply_for(prompt):
    if "Schreibe den DM-Zug" in prompt:
        return "turn-de"
    if "Write the DM turn" in prompt:
        return "turn-en"
    if "Runde 0" in prompt:
        return "opening-de"
    if "round 0" in prompt:
        return "opening-en"
    if "Kampagnenbibel" in prompt:
        return "bible-de"
    if "campaign bible" in prompt:
        return "bible-en"
    return "default"


# Characters per token the fake's usage reports (#19 calibrates from it); FAKE_LLM_RATIO changes it, e.g. to try the calibration's bounds.
RATIO = float(os.environ.get("FAKE_LLM_RATIO", "3.1"))


def usage(messages, reply):
    """Usage as a real server reports it: RATIO characters per token plus 8 tokens per message."""
    prompt = round(sum(len(m.get("content") or "") for m in messages) / RATIO) + 8 * len(messages)
    completion = max(1, round(len(reply) / RATIO))
    return {"prompt_tokens": prompt, "completion_tokens": completion, "total_tokens": prompt + completion}


EMBEDDING_DIMENSION = int(os.environ.get("FAKE_LLM_EMBEDDING_DIMENSION", "768"))
SYNONYMS = {"einsam": "allein", "lindwurm": "drache", "wyrm": "dragon"}


def embedding(text):
    """A deterministic stand-in for an embedding (see above)."""
    for prefix in ("search_document: ", "search_query: "):
        if text.startswith(prefix):
            text = text[len(prefix):]
    vector = [0.0] * EMBEDDING_DIMENSION
    for word in re.findall(r"[^\W_]+", text.lower()):
        weight = 20.0 if word in SYNONYMS or word in SYNONYMS.values() else 1.0
        word = SYNONYMS.get(word, word)
        bucket = int.from_bytes(hashlib.md5(word.encode("utf-8")).digest()[:4], "little") % EMBEDDING_DIMENSION
        vector[bucket] += weight
    vector[0] += 0.01
    length = sum(v * v for v in vector) ** 0.5
    return [v / length for v in vector]


LOG_PATH = os.environ.get("FAKE_LLM_LOG")
LOG_LOCK = threading.Lock()
LOG_FAILED = [False]


def log_step(number, step):
    """One line of the connection log (see above), with the time as the app's call log has it (UTC). A failed write must not cost the connection."""
    if not LOG_PATH:
        return
    with LOG_LOCK:
        try:
            with open(LOG_PATH, "a", encoding="utf-8", newline="\n") as log:
                log.write(f"{datetime.now(timezone.utc):%H:%M:%S.%f} connection {number}: {step}\n")
        except OSError as error:
            if not LOG_FAILED[0]:
                LOG_FAILED[0] = True
                print(f"fake-llm: the connection log has gaps, a line could not be written ({type(error).__name__})", file=sys.stderr, flush=True)


class Server(ThreadingHTTPServer):
    """The server, with its connections numbered and logged from accept to close."""
    # On Windows, SO_REUSEADDR lets a second server listen on a port in use, and the other one may get its connections: not there, so it refuses to
    # start instead (#108).
    allow_reuse_address = os.name != "nt"
    accepted = 0

    def __init__(self, *args):
        self.numbers = {}
        super().__init__(*args)

    def get_request(self):
        try:
            request, address = super().get_request()
        except OSError as error:
            # socketserver passes over this without a word.
            log_step("?", f"not accepted: {type(error).__name__}")
            raise
        self.accepted += 1
        self.numbers[request] = self.accepted
        log_step(self.accepted, "accepted")
        return request, address

    def handle_error(self, request, client_address):
        log_step(self.numbers.get(request, "?"), f"error: {type(sys.exc_info()[1]).__name__}")
        super().handle_error(request, client_address)

    def shutdown_request(self, request):
        number = self.numbers.pop(request, "?")
        super().shutdown_request(request)
        log_step(number, "closed")


class Handler(BaseHTTPRequestHandler):
    status = None

    def log_step(self, step):
        log_step(self.server.numbers.get(self.connection, "?"), step)

    def handle_one_request(self):
        super().handle_one_request()
        self.log_step(f"answered {self.status}" if self.status else "ended without a request")

    def send_response(self, code, message=None):
        self.status = int(code)
        super().send_response(code, message)

    def do_POST(self):
        self.log_step(f"headers {self.path}")
        length = int(self.headers.get("Content-Length") or 0)
        if self.path.startswith("/fail-next/"):
            times = self.path.rsplit("/", 1)[1]
            if not times.isdigit():
                self.send_response(400)
                self.end_headers()
                return
            with SEEN_LOCK:
                FAIL_NEXT[0] = int(times)
            self.send_response(204)
            self.end_headers()
            return
        body = json.loads(self.rfile.read(length) or b"{}")
        self.log_step(f"read {self.path}, response_format {(body.get('response_format') or {}).get('type', 'none')}")
        if self.path.endswith("/embeddings"):
            inputs = body.get("input", [])
            inputs = [inputs] if isinstance(inputs, str) else inputs
            if any("embed-fail" in text for text in inputs):
                self.answer(500, {"error": {"message": "model not loaded"}})
                return
            self.answer(200, {
                "object": "list",
                "data": [{"object": "embedding", "embedding": embedding(text), "index": i} for i, text in enumerate(inputs)],
                "model": answering_model(body),
                "usage": {"prompt_tokens": 0, "total_tokens": 0},
            })
            return
        if "max_tokens" in body and "no-max-tokens" in body.get("model", ""):
            self.answer(400, {"error": {
                "message": "Unsupported parameter: 'max_tokens' is not supported with this model. Use 'max_completion_tokens' instead.",
                "type": "invalid_request_error", "param": "max_tokens", "code": "unsupported_parameter"}})
            return
        messages = body.get("messages", [{}])
        prompt = messages[-1].get("content", "")
        if body.get("stream") is False:
            self.json_chat(body, messages)
            return
        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.end_headers()

        model = answering_model(body)

        def send(obj):
            obj["model"] = model
            self.wfile.write(f"data: {json.dumps(obj)}\n\n".encode())
            self.wfile.flush()
            time.sleep(0.05)

        seen = 0 if is_condensing(messages) or is_extracting(messages) else times_seen(messages)
        if is_extracting(messages):
            text = extracted_for(prompt)
        elif is_condensing(messages):
            time.sleep(CONDENSE_DELAY)
            text = condensed_for(prompt)
        elif should_fail(prompt, seen):
            # Some text first, slowly enough to be seen, so trying it in the browser shows the partial text being discarded.
            for word in ["Partial ", "text ", "that ", "never ", "finishes "]:
                send({"choices": [{"index": 0, "delta": {"content": word}}]})
            time.sleep(FAIL_DELAY)
            send({"error": {"code": 500, "message": "context size exceeded", "type": "server_error"}})
            return
        else:
            text = REPLIES[reply_for(prompt)].replace("{names}", names_in(prompt))
            if "condensed-by-fake-llm" in prompt:
                text += " read-condensed"
            if re.search(r"(rolled|gewürfelt) \d+, [+-]\d+ = -?\d+", prompt):
                text += " read-roll"
            if "Changes at the table" in prompt or "Änderungen am Tisch" in prompt:
                text += " read-cast-changes"
            if "<npc-sheets>\n###" in (messages[0].get("content", "") if messages else ""):
                text += " read-npcs"
            written = times_written(messages)
            if written > 1:
                german = reply_for(prompt).endswith("-de")
                text += f" ({'Fassung' if german else 'version'} {written})"
            tags = tags_for(prompt) if reply_for(prompt).startswith("turn-") else []
            if tags:
                text += "\n\n" + "\n".join(tags)
        for word in text.split(" "):
            send({"choices": [{"index": 0, "delta": {"content": word + " "}}]})
        send({"choices": [{"index": 0, "delta": {}, "finish_reason": "stop"}]})
        send({"choices": [], "usage": usage(messages, text)})
        self.wfile.write(b"data: [DONE]\n\n")

    def json_chat(self, body, messages):
        kind = (body.get("response_format") or {}).get("type")
        if kind == "json_object" or (kind == "json_schema" and "no-schema" in body.get("model", "")):
            # LM Studio's answer to a response_format type it does not take.
            self.answer(400, {"error": "'response_format.type' must be 'json_schema' or 'text'"})
            return
        if kind == "json_schema" and "no-bounds" in body.get("model", ""):
            refusal = bounds_refusal(body["response_format"]["json_schema"]["schema"])
            if refusal:
                self.answer(400, {"error": {"code": "invalid_request_error", "message": refusal, "type": "invalid_request_error", "param": None}})
                return
        if is_archivist(messages):
            time.sleep(ARCHIVIST_DELAY)
            if "archivist-fail" in messages[-1].get("content", ""):
                self.answer(500, {"error": {"message": "model not loaded"}})
                return
            value = archivist_reply(messages)
        elif is_chapter(messages):
            value = chapter_reply(messages)
        elif is_synopsis(messages):
            value = synopsis_reply(messages)
        elif kind == "json_schema":
            value = instance_of(body["response_format"]["json_schema"]["schema"])
        else:
            value = instance_of(schema_in_prompt(messages))
        if kind == "json_schema":
            content = json.dumps(value, ensure_ascii=False)
        else:
            content = "```json\n" + json.dumps(value, ensure_ascii=False, indent=2) + "\n```"
        self.answer(200, {
            "id": "chatcmpl-fake",
            "object": "chat.completion",
            "model": answering_model(body),
            "choices": [{"index": 0, "message": {"role": "assistant", "content": content}, "finish_reason": "stop"}],
            "usage": usage(messages, content),
        })

    def answer(self, status, obj):
        data = json.dumps(obj).encode()
        self.send_response(status)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def log_message(self, *args):
        pass


port = int(sys.argv[1]) if len(sys.argv) > 1 else 5099
Server(("127.0.0.1", port), Handler).serve_forever()
