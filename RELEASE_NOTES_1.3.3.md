# Debra MIDI Player 1.3.3

A playback-quality update. No new buttons this time — just your songs sounding closer to what the arranger wrote. 🎶

## 🎹 Smarter chords (FFXIV)

Chord thinning used to be a bit heavy-handed: it flattened arpeggios and cut finales short. It now listens to the music before it cuts anything:

- **Up to 3 voices always play** — that's the impact chord. Only genuinely fat stacks (4+ notes struck at once) are thinned, keeping the bass, the melody and the strongest inner voice.
- **Arpeggios and rolls stay intact** — if the arranger spread the notes out on purpose, Debra keeps every one of them instead of merging them into a chord.
- **Finales ring in full** — a chord left to ring into silence (a phrase ending, the last chord of the song) keeps all of its notes.
- **Fast passages never lag** — a rolled chord starts *before* the beat so the melody lands on time. When there's no room for the full roll, Debra tightens the strum first, and only drops to the outer pair as a last resort. The melody note stays on the beat, always.

## 🎸 A more natural strum

Rolled chords now use a humanized shape: the roll starts unhurried and tightens toward the beat, like a real strum instead of a machine-gun burst. The spacing widens when the song gives it room and squeezes back to the safe floor when it doesn't.

## 🔁 Smart Transpose off = faithful mode

Turning **Smart Transpose off** now really means "play the file as written":

- No key detection, no global re-keying. Out-of-range notes are still folded by octaves so nothing ever disappears.
- The toggle now **re-prepares the loaded song on the spot** (playing, paused, or prepared at 0:00) — no more reloading the song to hear the difference.
- The player badge shows the exact semitones applied, so you always know what you're hearing.

## 🛠️ Under the hood

- Chord alignment now runs in both modes, so the engine can always roll a chord low-to-high with the melody on the beat instead of smearing notes in file order.
- The old "adaptive voicing" option is gone — the new chord logic covers it, with better musical judgment.
- An empty schedule now warns instead of silently keeping the previous song.

## 🌍 Languages

All 10 languages: English, Français, Deutsch, Español, Italiano, Português, 日本語, 中文, Tiếng Việt, العربية.

💜 Play something with big chords and let us know how it feels — this one is all about the ears.
