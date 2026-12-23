using System.Text;
using GhostQuillDM.Turns;

namespace GhostQuillDM.Memory;

/// <summary>
/// A text of an earlier round as the secret guard reads it: a memory, DM-only (<see cref="Secret"/>) or public, with the names it concerns, or a
/// description a public card had in that round (<see cref="Card"/>), maybe the host's (<see cref="Host"/>).
/// </summary>
public sealed record EarlierText(int Round, string Text, bool Secret, IReadOnlyList<string> Entities, bool Card = false, bool Host = false);

/// <summary>An action the players took (never a holding back), with its round and character.</summary>
public sealed record EarlierAction(int Round, string Character, string Text);

/// <summary>
/// A reply after the guard: the <see cref="Reply"/> to validate, a code per text withheld (<see cref="ArchivistDrops"/>), the DM-only fact that keeps the
/// summary's withheld sentences, if they say more than the secrets do, and the card changes that keep withheld card texts
/// (<see cref="CardRequest.Kept"/>). The last two come on top of the reply's own operations and their limits. <see cref="Texts"/>: every text it made
/// DM-only, less those that are a secret themselves (<see cref="SecretContext.Stores"/>), which is never guarded as a secret in a later round.
/// </summary>
public sealed record GuardedReply(ArchivistReply Reply, IReadOnlyList<string> Withheld, ValidFact? Kept, List<ArchivistCardUpdate> KeptOnCards)
{
    public IReadOnlyList<string> Texts { get; init; } = [];
}

/// <summary>
/// Keeps the Archivist's secrets out of public memory (#68, spec §6, ADR-0023). A small model marks a secret <c>dm_only</c> and tells it in the round
/// summary, or in a public card's description, of the same reply; before the reply is validated, the server compares its public texts with its
/// DM-only ones and those its prompt showed (<see cref="SecretContext"/>), and turns what repeats a secret into DM-only memory.
/// A secret stays protected until a passage really tells it (<see cref="Secret"/>): to name its people, to ask about it, or a chance word is not to tell.
/// <list type="bullet">
/// <item>A sentence that reports what a player's action says ("Mira asks Marta who stole the Lantern") is excused for that action's words.</item>
/// <item>A secret new in this round is guarded, also where the narration states it: an aside the characters do not witness reads the same.</item>
/// <item>A secret of an earlier round is out once this round's narration, or public memory since, tells it, however often the Archivist marks it DM-only
/// again. A later aside about it reads as its discovery.</item>
/// </list>
/// Deterministic, and derived from the reply, its round and the rounds before, so a rebuild decides as the first pass did.
/// </summary>
public static class SecretGuard
{
    /// <summary>
    /// The reply with every public text that repeats a secret withheld: such sentences leave the round summary, with a sentence right after one that opens
    /// with a pronoun, as it goes on about it; a public fact, card note or retirement becomes DM-only, and so does a new public card whose name tells
    /// one; a card's name, alias or description becomes a DM-only note (<see cref="CardRules"/>).
    /// </summary>
    public static GuardedReply Apply(ArchivistReply reply, ArchivistInput input)
    {
        var context = new SecretContext(reply, input);
        if (!context.HasSecrets)
        {
            return new GuardedReply(reply, [], null, []);
        }
        var withheld = new List<string>();
        bool Withhold(string code, bool told)
        {
            if (told)
            {
                withheld.Add(code);
            }
            return told;
        }
        var (summary, dropped) = Summary(reply.RoundSummary, context);
        Withhold(ArchivistDrops.SummarySecret, dropped.Length > 0);
        List<ArchivistFact> facts = [.. reply.Facts.Select(f =>
            f.Visibility == ArchivistSchema.Public && Withhold(ArchivistDrops.FactSecret, context.Repeats(f.Text)) ? f with { Visibility = ArchivistSchema.DmOnly } : f)];
        List<ArchivistCardNote> Notes(List<ArchivistCardNote> notes) => [.. notes.Select(n =>
            n.Visibility == ArchivistSchema.Public && !context.Hidden(n.Card) && Withhold(ArchivistDrops.CardSecret, context.Repeats(n.Note, n.Card))
                ? n with { Visibility = ArchivistSchema.DmOnly }
                : n)];
        var kept = new List<ArchivistCardUpdate>();
        bool WithholdOnCard(string card, string field, string text)
        {
            if (!Withhold(ArchivistDrops.CardSecret, context.Repeats(text, card)))
            {
                return false;
            }
            kept.Add(new ArchivistCardUpdate(card, field, text, ArchivistSchema.DmOnly));
            return true;
        }
        List<ArchivistNewCard> cards = [.. reply.NewCards.Select(NewCard)];
        List<ArchivistCardUpdate> updates = [.. reply.CardUpdates.Select(Update).OfType<ArchivistCardUpdate>()];
        KeepDescriptions();
        var keptFact = Kept(dropped, reply, input);
        var guarded = reply with
        {
            RoundSummary = summary, Facts = facts, NewCards = cards, CardUpdates = updates, CardNotes = Notes(reply.CardNotes), RetiredCards = Notes(reply.RetiredCards),
        };
        // What is DM-only now and was not: a text the model marked DM-only elsewhere in the reply, or that is stored so and not out, is its secret,
        // wherever else it stands (#76); one the guard withheld in an earlier round is listed there.
        return new GuardedReply(guarded, withheld, keptFact, kept)
        {
            Texts = [.. DmOnly(guarded with { CardUpdates = [.. updates, .. kept] }).Append(keptFact?.Text ?? "").Except(DmOnly(reply))
                .Where(t => t.Length > 0 && !context.Stores(t))],
        };

        // As they are stored: an update is a note, of a name or alias in a phrase.
        IEnumerable<string> DmOnly(ArchivistReply of) => SecretContext.Fresh(of with { CardUpdates = [] }).Select(f => f.Text)
            .Concat(of.CardUpdates.Where(u => u.Visibility == ArchivistSchema.DmOnly).Select(u => CardRules.SecretNoteText(input.Language, u.Field, u.Value)))
            .Select(t => ArchivistRules.Clean(t, multiline: false));

        ArchivistNewCard NewCard(ArchivistNewCard card)
        {
            if (card.Visibility != ArchivistSchema.Public)
            {
                return card;
            }
            if (Withhold(ArchivistDrops.CardSecret, context.Repeats(card.Name)))
            {
                return card with { Visibility = ArchivistSchema.DmOnly };
            }
            List<string> aliases = [.. card.Aliases.Where(a => !WithholdOnCard(card.Name, EntityCards.AddAlias, a))];
            return card with { Aliases = aliases, Description = WithholdOnCard(card.Name, EntityCards.Description, card.Description) ? "" : card.Description };
        }

        // Null for one that would make a card public whose name tells another secret.
        ArchivistCardUpdate? Update(ArchivistCardUpdate update)
        {
            if (SecretContext.MakesPublic(update))
            {
                var names = context.CardsNamed(update.Card).SelectMany(c => c.Terms).DefaultIfEmpty(update.Card);
                return Withhold(ArchivistDrops.CardSecret, names.Any(n => context.Repeats(n, update.Card, ofOthers: true))) ? null : update;
            }
            var guarded = update.Visibility is null or ArchivistSchema.Public && update.Field is EntityCards.Name or EntityCards.Description or EntityCards.AddAlias
                && !context.Hidden(update.Card);
            return guarded && Withhold(ArchivistDrops.CardSecret, context.Repeats(update.Value, update.Card)) ? update with { Visibility = ArchivistSchema.DmOnly } : update;
        }

        // A DM-only card made public keeps its description only if that tells no secret, its own included: it was written for the DM.
        void KeepDescriptions()
        {
            foreach (var name in updates.Where(SecretContext.MakesPublic).Select(u => u.Card).Distinct(StoryNames.Comparer).ToList())
            {
                var descriptions = context.CardsNamed(name).Where(c => c.Visibility == ArchivistSchema.DmOnly).Select(c => c.Description)
                    .Concat(cards.Where(c => c.Visibility == ArchivistSchema.DmOnly && StoryNames.Same(c.Name, name)).Select(c => c.Description)).ToList();
                foreach (var description in descriptions.Where(d => Withhold(ArchivistDrops.CardSecret, context.Repeats(d, name))))
                {
                    if (!updates.Exists(u => u.Field == EntityCards.Description && u.Visibility != ArchivistSchema.DmOnly && context.SameCard(u.Card, name)))
                    {
                        kept.Add(new ArchivistCardUpdate(name, EntityCards.Description, "", ArchivistSchema.Public));
                    }
                    kept.Add(new ArchivistCardUpdate(name, EntityCards.Description, description, ArchivistSchema.DmOnly));
                }
            }
        }
    }

    /// <summary>The words that open the fact a summary's withheld sentences are kept in.</summary>
    private static string KeptPrefix(string language) => PromptTemplates.Text(language, "summary-withheld");

    /// <summary>The summary without the sentences that repeat a secret, or go on about one, and those sentences.</summary>
    private static (string Kept, string Withheld) Summary(string summary, SecretContext context)
    {
        var (kept, withheld) = (new StringBuilder(), new StringBuilder());
        var after = false;
        foreach (var sentence in SecretText.Sentences(summary))
        {
            after = context.Repeats(sentence) || (after && SecretText.OpensWithPronoun(sentence));
            (after ? withheld : kept).Append(sentence);
        }
        return withheld.Length == 0 ? (summary, "") : (kept.ToString().Trim(), withheld.ToString().Trim());
    }

    /// <summary>
    /// The DM-only fact that keeps the summary's withheld sentences, with the reply's entities they name; null when most of their words are in the reply's
    /// DM-only items already, which would show the DM the same twice.
    /// </summary>
    private static ValidFact? Kept(string withheld, ArchivistReply reply, ArchivistInput input)
    {
        List<string> Content(string text) => SecretText.Content(text, input.Language);
        var words = Content(withheld);
        var secrets = reply.Facts.Where(f => f.Visibility == ArchivistSchema.DmOnly).Select(f => f.Text)
            .Concat(reply.CardNotes.Where(n => n.Visibility == ArchivistSchema.DmOnly).Select(n => $"{n.Card} {n.Note}"))
            .Concat(reply.CardUpdates.Where(u => u.Visibility == ArchivistSchema.DmOnly).Select(u => $"{u.Card} {u.Value}")).SelectMany(Content).ToList();
        if (words.Count(w => !secrets.Exists(s => SecretText.SameWord(s, w))) * 2 < words.Count || words.Count == 0)
        {
            return null;
        }
        var text = $"{KeptPrefix(input.Language)} {ArchivistRules.Clean(withheld, multiline: false)}";
        var entities = reply.Facts.SelectMany(f => f.Entities).Where(e => withheld.Contains(e, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(ArchivistSchema.MaxEntities).ToList();
        return new ValidFact(text, (int)Math.Clamp(reply.SummaryImportance, 1, 10), ArchivistSchema.DmOnly, entities);
    }
}
