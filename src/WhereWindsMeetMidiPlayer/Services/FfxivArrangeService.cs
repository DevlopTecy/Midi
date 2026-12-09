using System.Text.RegularExpressions;
using WhereWindsMeetMidiPlayer.Infrastructure;
using WhereWindsMeetMidiPlayer.Models;

namespace WhereWindsMeetMidiPlayer.Services;

/// <summary>
/// FFXIV-only arrangement pass, run before transpose/range/scheduling:
/// BMP-style track octave suffixes ("Flute+1"), chord onset alignment, and
/// outer-voices chord reduction so dense MIDI files stay playable on the
/// 37-key monophonic performance instrument. WWM playback never goes through here.
/// </summary>
public static class FfxivArrangeService
{
    // "Piano+1", "Flute -2": trailing ±octave suffix, BMP/MidiBard ecosystem convention.
    private static readonly Regex TrackOctaveSuffixRegex = new(@"([+-]\d)\s*$", RegexOptions.Compiled);

    /// <summary>Applies per-track ±octave suffixes from track names (octaves, not semitones; |shift| ≤ 4).</summary>
    public static void ApplyTrackOctaveSuffixes(List<NormalizedNote> notes, IReadOnlyList<MidiTrackInfo> tracks)
    {
        var shifts = new Dictionary<int, int>();
        foreach (var track in tracks)
        {
            if (string.IsNullOrWhiteSpace(track.Name))
                continue;

            var match = TrackOctaveSuffixRegex.Match(track.Name);
            if (match.Success
                && int.TryParse(match.Groups[1].Value, out var octaves)
                && octaves != 0
                && Math.Abs(octaves) <= 4)
                shifts[track.Index] = octaves * 12;
        }

        if (shifts.Count == 0)
            return;

        foreach (var note in notes)
        {
            if (!shifts.TryGetValue(note.TrackIndex, out var shift))
                continue;

            note.NoteNumber += shift;
            note.NoteName = NoteNames.FromMidiNumber(note.NoteNumber);
        }
    }

    /// <summary>
    /// Merges near-simultaneous chord members onto one onset: notes starting within
    /// <paramref name="windowMs"/> of a cluster anchor AND overlapping a still-sounding
    /// cluster note snap back to the anchor start (note end preserved). Sequential runs
    /// don't overlap, so fast melodic lines are left untouched.
    /// </summary>
    public static List<NormalizedNote> AlignNearSimultaneous(List<NormalizedNote> notes, int windowMs)
    {
        if (windowMs <= 0 || notes.Count < 2)
            return notes;

        var sorted = notes.OrderBy(n => n.StartMs).ThenBy(n => n.NoteNumber).ToList();
        var anchorStart = sorted[0].StartMs;
        var clusterMaxEnd = anchorStart + sorted[0].DurationMs;
        for (var i = 1; i < sorted.Count; i++)
        {
            var note = sorted[i];
            if (note.StartMs - anchorStart <= windowMs && note.StartMs < clusterMaxEnd)
            {
                clusterMaxEnd = Math.Max(clusterMaxEnd, note.StartMs + note.DurationMs);
                note.DurationMs += note.StartMs - anchorStart;
                note.PreAlignStartMs = note.StartMs;
                note.StartMs = anchorStart;
            }
            else
            {
                anchorStart = note.StartMs;
                clusterMaxEnd = note.StartMs + note.DurationMs;
            }
        }

        return sorted;
    }

    /// <summary>Voices a stacked chord may keep. Four struck together muddies the instrument.</summary>
    private const int StackedChordVoiceCap = 3;

    /// <summary>Authored onset spread that marks a rolled figure rather than a struck chord.</summary>
    private const int RolledFigureSpreadMs = 25;

    /// <summary>Silence after a chord that lets it ring in full - a phrase ending or a finale.</summary>
    private const int FinaleGapMs = 600;

    /// <summary>Voices a chord keeps when even the tightest roll will not fit the gap.</summary>
    private const int CrowdedChordVoiceFloor = 2;

    /// <summary>
    /// Keeps the melody breathing without flattening the writing. Up to three voices are always
    /// played - that is the impact chord. Beyond that the group is only thinned when it is a
    /// genuine stack: an arpeggio the author wrote (alignment pulled its onsets together, so the
    /// voices did not really start at once) and a chord left ringing into silence both keep every
    /// voice. A real stack is cut to its outer voices plus the strongest inner one. Run after
    /// alignment so chords group on exact onsets, and before transpose so detection scores only
    /// played notes.
    /// <para>
    /// Fast passages get one extra cut: a roll is a pre-roll, so it eats backwards into the gap
    /// since the previous onset. When even <paramref name="tightRollSpacingMs"/> cannot fit three
    /// voices in that gap, the chord drops to its outer pair instead of arriving late. Rolled
    /// figures and finales are exempt from this too.
    /// </para>
    /// </summary>
    public static List<NormalizedNote> ReduceChords(List<NormalizedNote> notes, int tightRollSpacingMs)
    {
        var result = new List<NormalizedNote>(notes.Count);
        result.AddRange(notes.Where(n => n.Skipped));

        var chords = notes
            .Where(n => !n.Skipped)
            .GroupBy(n => n.StartMs)
            .OrderBy(g => g.Key)
            .ToList();

        for (var i = 0; i < chords.Count; i++)
        {
            var onset = chords[i].Key;
            var voices = chords[i]
                .GroupBy(n => n.NoteNumber)
                .Select(g => g.OrderByDescending(n => n.Velocity).First())
                .OrderBy(n => n.NoteNumber)
                .ToList();

            var spread = voices.Max(n => n.PreAlignStartMs > 0 ? n.PreAlignStartMs - onset : 0);
            var gapToNext = i + 1 < chords.Count ? chords[i + 1].Key - onset : long.MaxValue;

            if (spread >= RolledFigureSpreadMs || gapToNext >= FinaleGapMs)
            {
                result.AddRange(voices);
                continue;
            }

            var cap = StackedChordVoiceCap;
            if (i > 0)
            {
                var room = onset - chords[i - 1].Key - PlaybackEngine.MonophonicRollBreatherMs;
                while (cap > CrowdedChordVoiceFloor
                    && PlaybackEngine.MonophonicRollCostMs(cap, tightRollSpacingMs) > room)
                    cap--;
            }

            if (voices.Count <= cap)
            {
                result.AddRange(voices);
                continue;
            }

            var lowest = voices[0];
            var highest = voices[^1];
            var center = lowest.NoteNumber + highest.NoteNumber;

            result.Add(lowest);
            result.AddRange(voices
                .Skip(1).Take(voices.Count - 2)
                .OrderByDescending(n => n.Velocity)
                .ThenBy(n => Math.Abs(2 * n.NoteNumber - center))
                .Take(cap - 2)
                .OrderBy(n => n.NoteNumber));
            result.Add(highest);
        }

        return result;
    }
}
