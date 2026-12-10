using WhereWindsMeetMidiPlayer.Models;

namespace WhereWindsMeetMidiPlayer.Infrastructure;

/// <summary>
/// Online Sequencer–inspired instrument bank mapped onto General MIDI programs in GeneralUser GS.
/// </summary>
public static class SequencerInstrumentCatalog
{
    public static IReadOnlyList<SequencerInstrument> All { get; } =
    [
        // Keyboard
        new("electric_piano", "Electric Piano", "Keyboard", "#38BDF8", 4),
        new("grand_piano", "Grand Piano", "Keyboard", "#2563EB", 0),
        new("harpsichord", "Harpsichord", "Keyboard", "#EA580C", 6),
        new("ragtime_piano", "Ragtime Piano", "Keyboard", "#1D4ED8", 3),
        new("rhodes", "Rhodes", "Keyboard", "#60A5FA", 5),
        new("upright_piano", "Upright Piano", "Keyboard", "#64748B", 1),
        new("release_cut_piano", "Release-Cut Piano", "Keyboard", "#EC4899", 2),
        new("church_organ", "Church Organ", "Keyboard", "#3B82F6", 19),

        // Percussion
        new("drum_kit", "Drum Kit", "Percussion", "#DC2626", 0, IsPercussion: true),
        new("8bit_drum_kit", "8-Bit Drum Kit", "Percussion", "#991B1B", 0, IsPercussion: true),
        new("808_drum_kit", "808 Drum Kit", "Percussion", "#9D174D", 25, IsPercussion: true),
        new("909_drum_kit", "909 Drum Kit", "Percussion", "#9333EA", 25, IsPercussion: true),
        new("rock_kit", "Rock Kit", "Percussion", "#818CF8", 16, IsPercussion: true),
        new("xylophone", "Xylophone", "Percussion", "#EF4444", 13),
        new("vibraphone", "Vibraphone", "Percussion", "#06B6D4", 11),
        new("music_box", "Music Box", "Percussion", "#14B8A6", 10),
        new("steel_drums", "Steel Drums", "Percussion", "#94A3B8", 114),

        // Brass
        new("french_horn", "French Horn", "Brass", "#A16207", 60),
        new("trombone", "Trombone", "Brass", "#EAB308", 57),
        new("brass", "Brass", "Brass", "#FDBA74", 61),
        new("saxophone", "Saxophone", "Brass", "#A3E635", 66),
        new("alto_sax", "Alto Sax", "Brass", "#65A30D", 65),

        // Orchestra
        new("violin", "Violin", "Orchestra", "#A8A29E", 40),
        new("cello", "Cello", "Orchestra", "#92400E", 42),
        new("concert_harp", "Concert Harp", "Orchestra", "#16A34A", 46),
        new("pizzicato", "Pizzicato", "Orchestra", "#FDE68A", 45),
        new("flute", "Flute", "Orchestra", "#BEF264", 73),
        new("strings", "Strings", "Orchestra", "#818CF8", 48),
        new("choir", "Choir", "Orchestra", "#F9A8D4", 52),

        // Guitar & World Pluck
        new("acoustic_guitar", "Acoustic Guitar", "Guitar", "#F97316", 25),
        new("electric_guitar", "Electric Guitar", "Guitar", "#22C55E", 27),
        new("bass", "Bass", "Guitar", "#475569", 32),
        new("bass_guitar", "Bass Guitar", "Guitar", "#334155", 33),
        new("slap_bass", "Slap Bass", "Guitar", "#6366F1", 36),
        new("jazz_guitar", "Jazz Guitar", "Guitar", "#A3A336", 26),
        new("distortion_guitar", "Distortion Guitar", "Guitar", "#15803D", 30),
        new("clean_guitar", "Clean Guitar", "Guitar", "#EAB308", 28),
        new("sitar", "Sitar", "Guitar", "#CA8A04", 104),
        new("koto", "Koto / Guqin", "Guitar", "#EA580C", 107),

        // Electronic
        new("synthesizer", "Synthesizer", "Electronic", "#E2E8F0", 81),
        new("smooth_synth", "Smooth Synth", "Electronic", "#DB2777", 89),
        new("synth_pluck", "Synth Pluck", "Electronic", "#4F46E5", 80),
        new("scifi", "Sci-Fi", "Electronic", "#C0CA33", 103),
        new("8bit_sine", "8-Bit Sine", "Electronic", "#FB7185", 80),
        new("8bit_square", "8-Bit Square", "Electronic", "#4ADE80", 80),
        new("8bit_saw", "8-Bit Sawtooth", "Electronic", "#22D3EE", 81),
        new("8bit_triangle", "8-Bit Triangle", "Electronic", "#E879F9", 78),
        new("pop_synth", "Pop Synth", "Electronic", "#34D399", 84),
        new("synth_bass", "Synth Bass", "Electronic", "#10B981", 38),
        new("808_bass", "808 Bass", "Electronic", "#059669", 39)
    ];

    public static SequencerInstrument Default => All[0];

    public static SequencerInstrument FindById(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            foreach (var inst in All)
            {
                if (string.Equals(inst.Id, id, StringComparison.OrdinalIgnoreCase))
                    return inst;
            }
        }
        return Default;
    }

    public static SequencerInstrument MatchFromGmProgram(int program, bool isPercussion)
    {
        if (isPercussion)
            return FindById("drum_kit");

        foreach (var inst in All)
        {
            if (!inst.IsPercussion && inst.GmProgram == program)
                return inst;
        }

        // Group fallback by GM family (every 8 programs is a GM family).
        return (program / 8) switch
        {
            0 => FindById("grand_piano"),
            1 => FindById("music_box"),
            2 => FindById("church_organ"),
            3 => FindById("acoustic_guitar"),
            4 => FindById("bass_guitar"),
            5 => FindById("strings"),
            6 => FindById("strings"),
            7 => FindById("brass"),
            8 or 9 => FindById("flute"),
            10 or 11 => FindById("synthesizer"),
            13 => FindById("koto"),
            _ => Default
        };
    }

    public static long GetGridSnapTicks(SequencerGridSnap snap) => snap switch
    {
        SequencerGridSnap.Whole => 1920,
        SequencerGridSnap.Half => 960,
        SequencerGridSnap.Quarter => 480,
        SequencerGridSnap.Eighth => 240,
        SequencerGridSnap.Sixteenth => 120,
        SequencerGridSnap.ThirtySecond => 60,
        SequencerGridSnap.Triplet => 160,
        _ => 1
    };

    public static string GetGridSnapLabel(SequencerGridSnap snap) => snap switch
    {
        SequencerGridSnap.Whole => "1/1",
        SequencerGridSnap.Half => "1/2",
        SequencerGridSnap.Quarter => "1/4",
        SequencerGridSnap.Eighth => "1/8",
        SequencerGridSnap.Sixteenth => "1/16",
        SequencerGridSnap.ThirtySecond => "1/32",
        SequencerGridSnap.Triplet => "Triplet",
        _ => "Free"
    };
}
