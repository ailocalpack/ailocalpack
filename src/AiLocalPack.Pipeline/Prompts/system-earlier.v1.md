You don't start from nothing: an earlier translation of this game into {{earlierLanguage}} was made on this computer with an extractor and a rebuilder you wrote then, and the app copied them into `scripts/` (`scripts/README.md` says how the format works and how they run). `earlier/strings.json` is what that extractor found: {{stringCount}} strings.

- Read `scripts/README.md`, then run the extractor on the game before you explore anything. When it finds the same strings as `earlier/strings.json`, the format is known: don't work it out again, keep the scripts and go on to the checks of the round trip.
- When it fails or finds less, the game was updated or the scripts depended on something: repair them, and write new ones only when repairing makes no sense. Texts that are new in the game are fine.
- Look for what was made only for {{earlierLanguage}}: a text encoding or code page, a font swap or drawn letters, letter tables, a fixed language name or tag. Change those for {{languageName}}, and check that its letters come through the round trip.
- Keep the keys as they are, and keep `scripts/README.md` true.
