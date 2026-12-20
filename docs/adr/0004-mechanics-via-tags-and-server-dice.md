# Game mechanics travel as tag lines in the narration; the server rolls the dice

The DM ends a turn with mechanical tag lines in a fixed format (check requests, HP changes, conditions, items gained or lost). The UI hides them while streaming; the server parses and applies them when the turn becomes final. If parsing fails, a utility-model call extracts them. Dice are rolled by the server when a player presses Roll on a check request, never by the model.

We chose this over JSON-structured narration (which breaks natural streaming), over tool calls (unreliable on small models), and over leaving mechanics to the Archivist (state changes would lag a round and be non-deterministic). It keeps outcomes fair and visible and works with any model.

The tag format, how tags stay hidden, the extraction fallback, death mode and the dice are detailed in [ADR-0019](0019-mechanical-tag-lines-hidden-by-the-server-applied-by-the-turn-final-hook.md) (#13).
