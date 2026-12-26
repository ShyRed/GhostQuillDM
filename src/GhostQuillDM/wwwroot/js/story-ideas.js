// The ready-made story ideas and the suggestions of the setup (#112, ADR-0034, docs/spec.md §8), in every adventure language. They become part of the
// adventure, so they follow its language and not the page's; that is why they are not in i18n/. Both languages have the same set in the same order.
export const STORY_IDEAS = {
  en: {
    ideas: [
      {
        title: 'The Salt Road',
        line: 'A caravan, a dried-up sea, a traitor',
        premise: 'A caravan crosses a dried-up sea. Something is still alive under the salt, and someone in the caravan is selling the way to it. The characters have hired on as guards.',
        genre: 'Fantasy',
        tone: 'Tense',
      },
      {
        title: 'Night Shift',
        line: 'A space station with one voice too many',
        premise: 'Six people keep an old station running through the long night. Since yesterday a seventh voice answers on the radio. It knows the characters’ names.',
        genre: 'Science fiction',
        tone: 'Dark',
      },
      {
        title: 'The Village Without Winter',
        line: 'A strange gift, and its price',
        premise: 'For ten years no snow has fallen in the village, and nobody there speaks about why. Now the first child has disappeared, and the characters are asked to look for it.',
        genre: 'Mystery',
        tone: 'Dark',
      },
      {
        title: 'The Worst Heist in Town',
        line: 'Good friends, bad plan',
        premise: 'The characters owe money to the wrong baker. Tonight they break into the guild hall to steal a cake recipe. They are not the only burglars there.',
        genre: 'Fantasy',
        tone: 'Light-hearted',
      },
    ],
    genre: ['Fantasy', 'Science fiction', 'Horror', 'Mystery', 'Western'],
    tone: ['Dark', 'Light-hearted', 'Heroic', 'Dry humour', 'Tense'],
    lines: ['Sexual violence', 'Harm to children', 'Cruelty to animals', 'Suicide and self-harm'],
    veils: ['Torture', 'Sex', 'Detailed gore'],
  },
  de: {
    ideas: [
      {
        title: 'Die Salzstraße',
        line: 'Eine Karawane, ein trockenes Meer, ein Verräter',
        premise: 'Eine Karawane durchquert ein ausgetrocknetes Meer. Unter dem Salz lebt noch etwas, und jemand in der Karawane verkauft den Weg dorthin. Die Charaktere sind als Wachen angeheuert.',
        genre: 'Fantasy',
        tone: 'Spannend',
      },
      {
        title: 'Nachtschicht',
        line: 'Eine Raumstation mit einer Stimme zu viel',
        premise: 'Sechs Leute halten eine alte Station durch die lange Nacht am Laufen. Seit gestern antwortet im Funk eine siebte Stimme. Sie kennt die Namen der Charaktere.',
        genre: 'Science-Fiction',
        tone: 'Düster',
      },
      {
        title: 'Das Dorf ohne Winter',
        line: 'Ein seltsames Geschenk und sein Preis',
        premise: 'Seit zehn Jahren fällt im Dorf kein Schnee, und niemand dort spricht darüber, warum. Jetzt ist das erste Kind verschwunden, und die Charaktere sollen es suchen.',
        genre: 'Krimi',
        tone: 'Düster',
      },
      {
        title: 'Der schlechteste Einbruch der Stadt',
        line: 'Gute Freunde, schlechter Plan',
        premise: 'Die Charaktere schulden dem falschen Bäcker Geld. Heute Nacht brechen sie ins Zunfthaus ein, um ein Kuchenrezept zu stehlen. Sie sind nicht die einzigen Einbrecher dort.',
        genre: 'Fantasy',
        tone: 'Unbeschwert',
      },
    ],
    genre: ['Fantasy', 'Science-Fiction', 'Horror', 'Krimi', 'Western'],
    tone: ['Düster', 'Unbeschwert', 'Heldenhaft', 'Trockener Humor', 'Spannend'],
    lines: ['Sexuelle Gewalt', 'Gewalt gegen Kinder', 'Grausamkeit gegen Tiere', 'Suizid und Selbstverletzung'],
    veils: ['Folter', 'Sex', 'Blutige Einzelheiten'],
  },
};
