# Audio

## Direction (every sound and all music)
**Breath of the Wild meets Spore.** Sparse, airy piano (single notes and open arpeggios, lots of space, soft felt
attack), lydian / pentatonic colour, glassy shimmer and soft pads, big gentle reverb; organic sounds are wet, squishy
and underwater-muffled (this is inside a body). Transitions and UI moments are small musical gestures (a rising
arpeggio, a falling one back), not generic whooshes or beeps. Nothing harsh or aggressive; tension from sparseness and
dissonant intervals, not loudness. The user often finds sounds too loud / present / sharp / "satisfying": keep things
background, soft, throttled.

## Building blocks (`Synth.cs`)
- Every sound is synthesized once into a float buffer and shared; no recorded clips, no inspector settings (all
  components create themselves; their levels / ranges are constants at the top of each file).
- DSP: seeded `Noise`, sweepable `Biquad`, `Swoosh`, `Bubble`, `Glide`, `Shimmer` (glassy tone), `Grain`,
  `Lowpass` / `Highpass`, Freeverb-style `Reverb`, `Normalize` (returns the buffer), `Loop` (seamless), `Clip` (mono
  for 3D), `Add`. Component parts: `Ensure<T>(name)` (bootstrap), `Source(owner, child, clip, loop, volume, range,
  near)` (2D, or 3D linear when `range` > 0; `child` = own object so a low-pass there leaves the others alone),
  `Level(source, volume, floor, clip, scatter)` (a loop's level: stops at the floor, starts / switches clip, from a
  random point when `scatter`). Audio files `using static Synth`.
- A new sound: a component with `Bootstrap() => Ensure<T>`, clips as instance fields built in `Ready()` (lazily or in
  OnEnable), hooks in OnEnable / OnDisable, builders as `static float[] BuildX()`.
- **Builders must stay sample-identical** when shared DSP or a builder's code changes (float operation order too).
  Check: compile the Audio folder alone with stubs for the gameplay types and call every `Build*` by reflection on
  Unity's NetCoreRuntime/dotnet.exe, before and after, comparing hashes (root CLAUDE.md "Sounds"). Done 2026-11-13
  for the rewrite: 57 clips bit-identical.
- `Sfx`: pool of 24 3D voices for world one-shots. A call is dropped after one distance check against
  `SimulationTicker.CameraPosition` when out of range, over 8 starts this frame, or every voice busy with something louder.
- `CreatureAudio.Player`: the player's VirusMovement (the one without a VirusAI), cached; FocusSound and
  WhiteBloodCellAudio use it.
- If Unity's audio device is stalled (mixer clock not advancing) FocusSound resets it once (`CheckDevice`).
- `Resources/Piano` (Salamander Grand samples, CC-BY 3.0, Alexander Holm, credit in the game) is unused since the
  `Piano` sampler was dropped (two additive piano models sounded synthetic: piano = real samples, never synthesized).
  Resources ship in builds: delete them unless a sound brings piano back.

## FocusSound (follows the player's focus events)
Entering: a wet, muffled underwater inject; after 0.12 s, **no piano** (user asked): a soft underwater bloom = broad
noise wash swelling 300 Hz -> 1.6 kHz, 16 small bubbles rising and thinning, faint D6 + A6 `Shimmer` in a big soft
reverb. Leaving: the wash falling, a few sinking bubbles, a soft A5 shimmer. Rejected: pad + bass + loud swoosh ("too
synth and epic"), runs ("too much / too positive / too much flourish"), 12 three-note gestures. So: organic, soft,
glassy only as a faint colour, never a melody. A script reload re-fires enter: `_inFocus` keeps it from replaying.

## CreatureAudio
- **Steps** ("spider on a slime ball", 6 variants, pitched by leg size): `SpiderLegWalker` calls `Step`. Every player
  step plays, plus every step of the 2 nearest other creatures crawling within 10 m (whole gaits keep rhythm; random
  single legs from many sounded erratic). A soft round "bloo"; a bright click and a thumpy squelch were "too sharp".
- **Crowd bed** (everyone else): one smooth 2D loop (low brown-noise wash + 450 quiet "bloo"s; sparse pitched blips
  sounded like popcorn). Level follows *motion*: a scan of `Organism.All` every 0.1 s sums crawl pace x distance
  falloff (step-driven trailed off after a crowd stopped: feet keep settling). O(creatures) per scan.
- **Impact** (Landing, Pump slam): a trampoline bounce, 4 strength tiers (harder = lower, bigger glide, 2..6
  bounces, a membrane thump, louder).
- **Burst** (dash): underwater whoosh + bubbles.
- **Shatter** (dash release, VirusHead, 3D at the ball, 0.55): the shell breaking under the push, **kinetic**: a hard
  crack (2.6 / 5.2 kHz grains), a quick crunch of 22 short resonant glass grains (1.5-6 kHz, Q 3-6, within 0.09 s), two
  dry glassy knocks, a deep 180 -> 55 Hz thump, a small room. Rejected: a spray of 34 tinkles + a soft
  "whoomp". **Charged** (the dash recharged, the local player only, 3D at the ball, 0.4): the crystal **re-forming**, a
  shatter run backwards (the user: "not enough ch", "a different kind of shatter", too "ding"): 26 tiny tinkles 4.2-8.8
  kHz quickening and swelling into a crisp "tsch" (9 / 5.6 kHz noise) at 0.22 s, a brief C8 glint, a few short sparkles;
  no held tone. Rejected: a struck crystal at G6 / C7 with a fifth (a "ding").
  `Synth.Bell` = a struck crystal (partials 1, 2.32, 4.25, 6.63; 4 ms attack). Listen offline:
  compile Synth.cs + a copy of the builders with a `SimulationTicker` stub (root CLAUDE.md "Sounds").
- **Flight loop**: *water, not air*: deep slowly swelling rush. Nothing narrow or bright in a loop. Low-pass
  250..1750 Hz and pitch 0.92..1.08 with speed; volume 0.15 x speed^1.8 (faint at cruise), rumble under 140 Hz cut.

## RopeAudio (when there's a VirusRope; listens to its events)
- `Anchored`: wet sticky attach (slap + suction "plup" + glue stretch + jelly wobble). Keep contact sounds organic.
- `Spooled`: two *different* loops ("in like a slurp, out like a line being cast"): cast = soft mid swish, warm body,
  faint sheen, capped 2.8 kHz; slurp = wet "aw" formants in irregular gulps, low bubbles, sucked air. Pitch / low-pass
  follow speed (cast 1.5..3.5 kHz, slurp 0.9..2.7 kHz). A soft "squeeze" as it starts from rest. `Stowed`: a wet "plp".
- Rejected: clicker + zip; low brown-noise loop ("sounded like flying"); sparse squelch grains ("too much variation");
  impulse train through vowels ("lawnmower"); narrow swept resonance + falling "plip" ("lasergun"); one shared recipe
  both ways. So: nothing tonal, no pulse trains, no fast pitch drops, no narrow filters.

## WhiteBloodCellAudio (WhiteBloodCells' events)
Tritone swell when one hunts the player, deep gulp on the grab, small gulps while reeling, "thwup" + bubbles + faint
E6/B6 on tearing free, a plop + jelly wobble on merging (louder / lower the harder), a sinking wash + dark tritone when
absorbed, a rising wash + D6/A6 shimmer on respawn. Loops: the 2 nearest cells within 45 m churn (louder hunting /
holding, lower for bigger cells); a gripping cell adds a rubbery strain loop by `Tension` (dark, <= 950 Hz). Throttled
(some were obnoxious): hunt swell at most every 12 s and never twice in a row from one cell, reeling gulps at most every
~2.2 s, a catch that isn't the player at 0.45. Scan O(cells) every 0.25 s.

## InjectionAudio (2D)
The strand being *pulled through*, not a reward (per-stage plups / shimmers were "too much unlockable satisfying"). Two
loops follow `GenomeView.InjectSpeed`: a dry stick-slip rub and soft rung ticks whose pitch (= tick rate) tracks speed;
past `IntoTube` both tighten. One-shots: an unclip (`Started`), a muffled stop (`Delivered`). The slam is the landing
thump. **Open item:** the one-shot source has volume 0 (a leftover of a helper that zeroed every source), so the unclip
and stop are silent; `Source(this)` (volume 1) would make them heard. Not changed: ask the user.

## CraftAudio (2D)
`GenomeView.Synthesis` (`CraftStage`) + `Drawing`: rising / falling D6 E6 A6 glassy arpeggio for the menu, a soft
pluck per recipe (pentatonic step by name hash), a dull tritone "bup-bup" when refused, a suction plup on start, a wet
latch click per store, a straw-suck loop while drawing, a squeeze on dispense, a bloo + two-note shimmer when made.

## HoldTickAudio
Dense quiet ratchet of tiny dry clicks while a `WorldButton` is held, ~22/s -> ~45/s (±15% uneven), pitch 1 -> 1.25
(a slow tick / tock read as a time bomb). Scheduled on the DSP clock 0.12 s ahead; cancelled on let-go or completion.

## ResourceAudio
Start "plup", drain loop at the nearest chunk being extracted, breathy bubbly poof with a faint E6/B6 shimmer.

## Music
`Resources/Music/Exploring.wav` (~140 s, 68 bpm; Drift / Theme / Wonder / Breath) was rendered offline by
`MusicSource~/compose.py` (numpy, real samples: Salamander piano, tonejs-instruments violin / contrabass / harp, CC-BY:
`Resources/Music/CREDITS.txt`). **Nothing plays it now** (AmbientMusic is gone). Must stay background: piano soft and
dark, melody quiet, lots of reverb. To change it: edit PROG / CH / MEL in compose.py (venv with `numpy` + `miniaudio`,
samples in `samples/<instrument>/`). Rejected: one broken-chord pattern per chord ("too simple"); generated "random
sparse" piano over a noise bed.

## Mid-play script reload
Clips and sources are instance fields (serialized on a reload); `Ready()` rebuilds whatever came back empty (jagged
arrays like CreatureAudio's impacts don't survive). Hooks re-subscribe unconditionally (a kept `_hooked` doesn't mean
its handlers survived: RopeAudio, FocusSound). Pooled sources are kept or found again, not remade: Sfx finds "Sfx
Voices", HoldTickAudio its AudioSources, WhiteBloodCellAudio its "White Cell Loop i" children.
