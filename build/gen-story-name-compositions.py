"""Writes src/GhostQuillDM/StoryNameCompositions.cs: the canonical compositions StoryNames applies (#18, ADR-0023).

Every code point in U+00C0-U+04FF and U+1E00-U+1FFF whose canonical decomposition is one base and one combining mark and which NFC
composes again, as three characters per entry (base, mark, composed), from the Unicode data of the Python that runs it (the file names
the version). string.Normalize leaves text unchanged in the invariant globalization mode the server runs in, so the server carries this
table instead. Run from the repository root: python build/gen-story-name-compositions.py
"""
import unicodedata

RANGES = [range(0xC0, 0x500), range(0x1E00, 0x2000)]


def pairs():
    for block in RANGES:
        for cp in block:
            decomposition = unicodedata.decomposition(chr(cp))
            if not decomposition or decomposition.startswith("<"):
                continue
            parts = [int(x, 16) for x in decomposition.split()]
            if len(parts) == 2 and unicodedata.normalize("NFC", chr(parts[0]) + chr(parts[1])) == chr(cp):
                yield parts[0], parts[1], cp


def main():
    entries = list(pairs())
    lines = []
    for i in range(0, len(entries), 12):
        chunk = "".join("\\u%04X\\u%04X\\u%04X" % p for p in entries[i:i + 12])
        lines.append(("        \"" if i == 0 else "        + \"") + chunk + "\"")
    body = "\n".join(lines)
    source = f"""namespace GhostQuillDM;

/// <summary>
/// The canonical compositions <see cref="StoryNames"/> applies (#18): a letter followed by a combining mark becomes its precomposed letter, for
/// the Latin, Greek and Cyrillic letters (U+00C0–U+04FF) and Latin Extended Additional and Greek Extended (U+1E00–U+1FFF), Unicode
/// {unicodedata.unidata_version}. Needed because <see cref="string.Normalize()"/> leaves text unchanged in the invariant globalization mode the server runs in.
/// Generated with Python's unicodedata by build/gen-story-name-compositions.py: every code point in those ranges whose canonical decomposition
/// is one base and one mark and which NFC composes again; three characters per entry (base, mark, composed).
/// </summary>
internal static class StoryNameCompositions
{{
    public const string Table =
{body};
}}
"""
    with open("src/GhostQuillDM/StoryNameCompositions.cs", "w", encoding="utf-8", newline="") as f:
        f.write(source)
    print(f"{len(entries)} compositions, Unicode {unicodedata.unidata_version}")


if __name__ == "__main__":
    main()
