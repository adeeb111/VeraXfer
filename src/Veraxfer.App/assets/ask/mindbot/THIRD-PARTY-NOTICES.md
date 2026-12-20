# Third-party notices

## Word tables for reading how people type

`src/plain-words.json`:
- Word tables (chat words, contractions, common misspellings, common words and names) from PyBot,
  https://github.com/huggingface/pybot, `bot/understanding/lexicon.py`, Copyright Hugging Face, Apache License 2.0
  (https://www.apache.org/licenses/LICENSE-2.0). Changed: read out of the Python source into JSON; no code was copied.
- The order of the 30,000 most frequent English words from SymSpell's `frequency_dictionary_en_82_765.txt`,
  https://github.com/wolfgarbe/SymSpell, Copyright (c) 2018 Wolf Garbe, MIT licence. Changed: words only, counts removed.
- `src/moves.ts` follows ideas from PyBot's `bot/compose` and `bot/memory` modules (reactions to an answer,
  news and setbacks said back, "just let me vent", hand-offs, people named in chat); its word lists are adapted from
  them and its replies are new. Apache License 2.0.

## Situations and their roles (FrameNet)

`src/frames.json` (built by `scripts/build-frames.mjs`) holds, for each English verb FrameNet annotates, the situation
(frame) it names and which part of a sentence says which role in it, from FrameNet Release 1.7 (International Computer
Science Institute, Berkeley; https://framenet.icsi.berkeley.edu), licensed under the Creative Commons Attribution 3.0
Unported License (https://creativecommons.org/licenses/by/3.0/). Changes: only counts of how roles are realized, the
"Perspective_on" links between frames and noun names of roles were taken, and reduced to one line per verb sense; each
verb's past form comes from WordNet 3.0's verb.exc (notice below), and its rank from src/plain-words.json.

## Parts of speech and word senses (WordNet)

`src/lexicon.json` (built by `scripts/build-lexicon.mjs`): which of the 30,000 most frequent words can be verbs,
adjectives or adverbs, words sharing one of a noun's, verb's or adjective's two most common senses, and the forms
WordNet links as derived from one another, from WordNet 3.0 (https://wordnet.princeton.edu/), via the npm package
wordnet-db. Changed: only those words and fields kept.

`src/ideas.json` (built by `scripts/build-ideas.mjs`): which of those words name a part of the body, an illness, a harm or
a person, from the same WordNet data.

`src/reference/*.json` (built by `scripts/build-reference.mjs`) comes from the same WordNet data: what each of those
words is a kind of, is a part of, and its opposites. Changed: only links between those words kept, no definitions.

`src/grammar/pos.json` (built by `scripts/build-grammar-words.mjs`): which parts of speech each of the 30,000 most frequent
words can be, the most used first, by WordNet's tagged sense counts, from the same WordNet data. Changed: only the
words and the order of their parts of speech kept.

`src/nouns/*.json` (built by `scripts/build-world.mjs`): what 9,071 everyday nouns are, in one short line, and what they are a kind of, from the
same WordNet data. Changed: only common words kept, definitions cut short, offensive ones left out.

`src/effects.json` (built by `scripts/build-effects.mjs`): what 700 verbs leave behind (who is where, who has what), from
VerbNet 3 (University of Colorado Boulder, https://verbs.colorado.edu/verbnet/; the copy in nltk_data). Changed: only the
changes of place and possession kept, by verb.

VerbNet 3.0 License (also applies to VerbNet 3.X versions) This software and database is being provided to you, the
LICENSEE, by the University of Colorado under the following license. By obtaining, using and/or copying this software
and database, you agree that you have read, understood, and will comply with these terms and conditions.: Permission
to use, copy, modify and distribute this software and database and its documentation for any purpose and without fee
or royalty is hereby granted, provided that you agree to comply with the following copyright notice and statements,
including the disclaimer, and that the same appear on ALL copies of the software, database and documentation,
including modifications that you make for internal use or for distribution. VerbNet 3.0 (or 3.X) Copyright 2009 by
University of Colorado. All rights reserved. THIS SOFTWARE AND DATABASE IS PROVIDED "AS IS" AND THE UNIVERSITY OF
COLORADO MAKES NO REPRESENTATIONS OR WARRANTIES, EXPRESS OR IMPLIED. BY WAY OF EXAMPLE, BUT NOT LIMITATION, UNIVERSITY
OF COLORADO MAKES NO REPRESENTATIONS OR WARRANTIES OF MERCHANT- ABILITY OR FITNESS FOR ANY PARTICULAR PURPOSE OR THAT
THE USE OF THE LICENSED SOFTWARE, DATABASE OR DOCUMENTATION WILL NOT INFRINGE ANY THIRD PARTY PATENTS, COPYRIGHTS,
TRADEMARKS OR OTHER RIGHTS. The name of University of Colorado or CU may not be used in advertising or publicity
pertaining to distribution of the software and/or database. Title to copyright in this software, database and any
associated documentation shall at all times remain with University of Colorado and LICENSEE agrees to preserve same.
Please reference the following document(s) in any description of applications based on VerbNet 3.0 or 3.X: Karin
Kipper, Anna Korhonen, Neville Ryant, Martha Palmer, A Large-scale Classification of English Verbs, Language Resources
and Evaluation Journal, 42(1), pp. 21-40, Springer Netherland, 2008. and/or Karin Kipper Schuler, Anna Korhonen, Susan
W. Brown, VerbNet overview, extensions, mappings and apps, Tutorial, NAACL-HLT 2009, Boulder, Colorado.

`src/relations.json` (built by `scripts/build-relations.mjs`) comes from the same WordNet 3.0 data: adjectives and
their direct opposites, and the person nouns WordNet defines as a role of another ("the mother of your father or
mother"). Changed: only those words, read from the definitions.

WordNet Release 3.0. This software and database is being provided to you, the LICENSEE, by Princeton University under
the following license. By obtaining, using and/or copying this software and database, you agree that you have read,
understood, and will comply with these terms and conditions.: Permission to use, copy, modify and distribute this
software and database and its documentation for any purpose and without fee or royalty is hereby granted, provided that
you agree to comply with the following copyright notice and statements, including the disclaimer, and that the same
appear on ALL copies of the software, database and documentation, including modifications that you make for internal
use or for distribution. WordNet 3.0 Copyright 2006 by Princeton University. All rights reserved. THIS SOFTWARE AND
DATABASE IS PROVIDED "AS IS" AND PRINCETON UNIVERSITY MAKES NO REPRESENTATIONS OR WARRANTIES, EXPRESS OR IMPLIED. BY WAY
OF EXAMPLE, BUT NOT LIMITATION, PRINCETON UNIVERSITY MAKES NO REPRESENTATIONS OR WARRANTIES OF MERCHANT- ABILITY OR
FITNESS FOR ANY PARTICULAR PURPOSE OR THAT THE USE OF THE LICENSED SOFTWARE, DATABASE OR DOCUMENTATION WILL NOT INFRINGE
ANY THIRD PARTY PATENTS, COPYRIGHTS, TRADEMARKS OR OTHER RIGHTS. The name of Princeton University or Princeton may not be
used in advertising or publicity pertaining to distribution of the software and/or database. Title to copyright in this
software, database and any associated documentation shall at all times remain with Princeton University and LICENSEE
agrees to preserve same.

## The Stoics (Ask's built-in pack)

`src/stoic.json`: public-domain texts from Project Gutenberg (through the GITenberg mirror), the words only,
without Project Gutenberg's header, footer or licence, which do not apply once they are removed:
- Marcus Aurelius, *Meditations*, translated by Meric Casaubon (Project Gutenberg #2680);
- Epictetus, *The Enchiridion*, translated by Thomas Wentworth Higginson, 1865 (Project Gutenberg #45109);
- *A Selection from the Discourses of Epictetus*, translated by George Long (Project Gutenberg #10661).

## PDF reading in the desktop app (pdf.js)

The desktop app ships pdf.js (`pdfjs-dist`, https://github.com/mozilla/pdf.js), Copyright Mozilla Foundation, Apache License 2.0, unchanged, as
the window's PDF reader (`desktop/ui/pdf.ts`). It is not part of the MindBot package: an app that uses the package gives its own reader
(`src/sdk/pdfjs.ts`).

## Model2Vec potion-base-4M (src/meaning-table/table.bin)

A table of word-piece vectors by MinishLab, https://huggingface.co/minishlab/potion-base-4M, MIT License. Changed for MindBot: kept in
8 bits with one scale a row, and pieces not written in Latin letters left out (`scripts/build-meaning.mjs`).
