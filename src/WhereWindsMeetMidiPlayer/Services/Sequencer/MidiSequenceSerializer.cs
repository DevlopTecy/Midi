using Melanchall.DryWetMidi.Common;
using Melanchall.DryWetMidi.Core;
using Melanchall.DryWetMidi.Interaction;
using WhereWindsMeetMidiPlayer.Helpers;
using WhereWindsMeetMidiPlayer.Infrastructure;
using WhereWindsMeetMidiPlayer.Models;

namespace WhereWindsMeetMidiPlayer.Services.Sequencer;

/// <summary>
/// Lossless import/export between Debra's Sequencer document and standard Type-1 .mid files via DryWetMidi,
/// plus local auto-draft JSON persistence.
/// </summary>
public static class MidiSequenceSerializer
{
    private const int PercussionChannel = 9;
    private static readonly int[] MelodicChannels = [0, 1, 2, 3, 4, 5, 6, 7, 8, 10, 11, 12, 13, 14, 15];

    public static MidiFile BuildMidiFile(MidiSequenceDocument doc)
    {
        var bpm = Math.Clamp(doc.Bpm, 30, 320);
        var usPerQuarter = (long)Math.Round(60_000_000.0 / bpm);

        var midiFile = new MidiFile
        {
            TimeDivision = new TicksPerQuarterNoteTimeDivision(MidiSequenceDocument.DefaultPpqn)
        };

        var tempoTrack = new TrackChunk();
        tempoTrack.Events.Add(new SequenceTrackNameEvent(string.IsNullOrWhiteSpace(doc.Title) ? "Untitled" : doc.Title.Trim()));
        tempoTrack.Events.Add(new SetTempoEvent(usPerQuarter));
        tempoTrack.Events.Add(new TimeSignatureEvent((byte)Math.Clamp(doc.Numerator, 1, 16), (byte)Math.Clamp(doc.Denominator, 1, 16)));
        midiFile.Chunks.Add(tempoTrack);

        List<SequencerNote> snapshot;
        lock (doc.Notes)
        {
            snapshot = doc.Notes.Select(n => n.Clone()).ToList();
        }

        var anySolo = doc.ChannelStates.Values.Any(c => c.IsSolo);
        var melodicIndex = 0;

        foreach (var group in snapshot.GroupBy(n => n.InstrumentId, StringComparer.OrdinalIgnoreCase))
        {
            doc.ChannelStates.TryGetValue(group.Key, out var state);
            if (state?.IsMuted == true || (anySolo && state is not { IsSolo: true }))
                continue;

            var inst = SequencerInstrumentCatalog.FindById(group.Key);
            var channel = inst.IsPercussion
                ? PercussionChannel
                : MelodicChannels[melodicIndex++ % MelodicChannels.Length];

            var trackChunk = new TrackChunk();
            trackChunk.Events.Add(new SequenceTrackNameEvent(inst.DisplayName));
            if (!inst.IsPercussion)
            {
                trackChunk.Events.Add(new ProgramChangeEvent((SevenBitNumber)Math.Clamp(inst.GmProgram, 0, 127))
                {
                    Channel = (FourBitNumber)channel
                });
            }

            var vol = (int)Math.Round(Math.Clamp(state?.Volume ?? 100, 0, 100) * 1.27);
            var rev = state is { IsReverbEnabled: true } ? (int)Math.Round(state.Reverb) : 0;
            trackChunk.Events.Add(new ControlChangeEvent((SevenBitNumber)7, (SevenBitNumber)vol) { Channel = (FourBitNumber)channel });
            trackChunk.Events.Add(new ControlChangeEvent((SevenBitNumber)91, (SevenBitNumber)rev) { Channel = (FourBitNumber)channel });

            var timeline = new List<(long Tick, int Order, MidiEvent Event)>();
            foreach (var note in group)
            {
                var startTick = Math.Max(0, note.StartTick);
                var endTick = startTick + Math.Max(15, note.DurationTicks);
                var key = (SevenBitNumber)Math.Clamp(note.MidiNote, 0, 127);
                var vel = (SevenBitNumber)Math.Clamp(note.Velocity, 1, 127);

                timeline.Add((startTick, 1, new NoteOnEvent(key, vel) { Channel = (FourBitNumber)channel }));
                timeline.Add((endTick, 0, new NoteOffEvent(key, (SevenBitNumber)0) { Channel = (FourBitNumber)channel }));
            }

            long lastTick = 0;
            foreach (var item in timeline.OrderBy(t => t.Tick).ThenBy(t => t.Order))
            {
                var delta = Math.Max(0, item.Tick - lastTick);
                item.Event.DeltaTime = delta;
                trackChunk.Events.Add(item.Event);
                lastTick = item.Tick;
            }

            midiFile.Chunks.Add(trackChunk);
        }

        return midiFile;
    }

    public static void ExportToMidi(MidiSequenceDocument doc, string filePath)
    {
        var dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir);

        BuildMidiFile(doc).Write(filePath, overwriteFile: true);
    }

    public static MidiSequenceDocument ImportFromMidi(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("MIDI file not found.", filePath);

        var midiFile = MidiFile.Read(filePath, MidiTextEncoding.ReadingSettings);
        var tempoMap = midiFile.GetTempoMap();
        var bpm = ResolveInitialBpm(tempoMap);
        var (num, den) = ResolveTimeSignature(tempoMap);
        var title = MidiTitleHelper.ResolveTitle(midiFile, filePath);

        var doc = new MidiSequenceDocument
        {
            Title = string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(filePath) : title,
            Bpm = Math.Round(bpm, 1),
            Numerator = num,
            Denominator = den
        };

        var ticksPerWhole = MidiSequenceDocument.DefaultPpqn * 4.0;
        var importedNotes = new List<SequencerNote>();
        var chunks = midiFile.GetTrackChunks().ToList();

        // Pass 1: Collect global channel ProgramChanges across all chunks as fallback for Type-0/multi-chunk files.
        var globalChannelPrograms = new Dictionary<int, int>();
        foreach (var chunk in chunks)
        {
            foreach (var ev in chunk.Events)
            {
                if (ev is ProgramChangeEvent pc && !globalChannelPrograms.ContainsKey(pc.Channel))
                    globalChannelPrograms[pc.Channel] = pc.ProgramNumber;
            }
        }

        // Pass 2: Extract timed ProgramChanges + TrackName hints + Channel Volumes per chunk.
        var distinctChannelIndices = new HashSet<(int ChunkIdx, int Channel)>();

        for (var chunkIdx = 0; chunkIdx < chunks.Count; chunkIdx++)
        {
            var chunk = chunks[chunkIdx];
            var trackName = string.Empty;
            var timedPrograms = new List<(long AbsTick, int Channel, int Program)>();
            var channelVolume = new Dictionary<int, int>();

            long runningTick = 0;
            foreach (var ev in chunk.Events)
            {
                runningTick += ev.DeltaTime;
                switch (ev)
                {
                    case SequenceTrackNameEvent nameEv when string.IsNullOrWhiteSpace(trackName):
                        trackName = nameEv.Text ?? string.Empty;
                        break;
                    case ProgramChangeEvent pc:
                        timedPrograms.Add((runningTick, pc.Channel, pc.ProgramNumber));
                        break;
                    case ControlChangeEvent cc when cc.ControlNumber == 7:
                        channelVolume[cc.Channel] = cc.ControlValue;
                        break;
                }
            }

            foreach (var note in chunk.GetNotes())
            {
                var startMusical = note.TimeAs<MusicalTimeSpan>(tempoMap);
                var lenMusical = note.LengthAs<MusicalTimeSpan>(tempoMap);

                var startTick = Math.Max(0, (long)Math.Round(startMusical.Numerator / (double)startMusical.Denominator * ticksPerWhole));
                var durationTicks = Math.Max(30, (long)Math.Round(lenMusical.Numerator / (double)lenMusical.Denominator * ticksPerWhole));

                var ch = (int)note.Channel;
                var isPerc = ch == PercussionChannel || IsPercussionTrackName(trackName);
                var inst = ResolveNoteInstrument(note.Time, ch, isPerc, trackName, timedPrograms, globalChannelPrograms, distinctChannelIndices, chunkIdx);

                importedNotes.Add(new SequencerNote
                {
                    MidiNote = note.NoteNumber,
                    StartTick = startTick,
                    DurationTicks = durationTicks,
                    Velocity = Math.Clamp((int)note.Velocity, 1, 127),
                    InstrumentId = inst.Id
                });

                if (channelVolume.TryGetValue(ch, out var midiVol))
                {
                    if (!doc.ChannelStates.TryGetValue(inst.Id, out var chState))
                    {
                        chState = new SequencerInstrumentChannelState
                        {
                            InstrumentId = inst.Id,
                            DisplayName = inst.DisplayName,
                            Category = inst.Category,
                            ColorHex = inst.ColorHex
                        };
                        doc.ChannelStates[inst.Id] = chState;
                    }
                    chState.Volume = Math.Round(Math.Clamp(midiVol / 1.27, 15, 100));
                }
            }
        }

        doc.Notes = importedNotes
            .OrderBy(n => n.StartTick)
            .ThenBy(n => n.MidiNote)
            .ToList();

        var maxEnd = doc.Notes.Count == 0 ? 0 : doc.Notes.Max(n => n.EndTick);
        var neededMeasures = Math.Max(8, (int)Math.Ceiling(maxEnd / (double)doc.TicksPerMeasure) + 1);
        doc.MeasureCount = Math.Clamp(neededMeasures, 8, 256);

        return doc;
    }

    private static SequencerInstrument ResolveNoteInstrument(
        long noteRawTick,
        int channel,
        bool isPercussion,
        string trackName,
        List<(long AbsTick, int Channel, int Program)> timedPrograms,
        Dictionary<int, int> globalChannelPrograms,
        HashSet<(int ChunkIdx, int Channel)> seenTracks,
        int chunkIdx)
    {
        if (isPercussion)
            return SequencerInstrumentCatalog.FindById("drum_kit");

        // Latest ProgramChange on this channel at or before the note time.
        var hasTimedProgram = false;
        var program = 0;
        for (var i = timedPrograms.Count - 1; i >= 0; i--)
        {
            if (timedPrograms[i].Channel == channel && timedPrograms[i].AbsTick <= noteRawTick)
            {
                program = timedPrograms[i].Program;
                hasTimedProgram = true;
                break;
            }
        }

        if (!hasTimedProgram)
        {
            var firstOnCh = timedPrograms.FirstOrDefault(p => p.Channel == channel);
            if (timedPrograms.Any(p => p.Channel == channel))
            {
                program = firstOnCh.Program;
                hasTimedProgram = true;
            }
            else if (globalChannelPrograms.TryGetValue(channel, out var globalProg))
            {
                program = globalProg;
                hasTimedProgram = true;
            }
        }

        // If ProgramChange is absent or 0, try matching descriptive track name ("Flute", "Violin", "Bass", etc.).
        if ((!hasTimedProgram || program == 0) && !string.IsNullOrWhiteSpace(trackName))
        {
            var byName = MatchInstrumentByTrackName(trackName);
            if (byName is not null)
                return byName;
        }

        if (hasTimedProgram)
            return SequencerInstrumentCatalog.MatchFromGmProgram(program, isPercussion: false);

        // Distinct channel without ProgramChange fallback -> vary cleanly across piano/keyboard presets so layers stay distinguishable.
        seenTracks.Add((chunkIdx, channel));
        return (channel % 4) switch
        {
            1 => SequencerInstrumentCatalog.FindById("grand_piano"),
            2 => SequencerInstrumentCatalog.FindById("strings"),
            3 => SequencerInstrumentCatalog.FindById("acoustic_guitar"),
            _ => SequencerInstrumentCatalog.FindById("electric_piano")
        };
    }

    private static bool IsPercussionTrackName(string trackName)
    {
        if (string.IsNullOrWhiteSpace(trackName))
            return false;
        var lower = trackName.ToLowerInvariant();
        return lower.Contains("drum") || lower.Contains("percussion") || lower.Contains("perc");
    }

    private static SequencerInstrument? MatchInstrumentByTrackName(string trackName)
    {
        var lower = trackName.ToLowerInvariant();
        if (lower.Contains("harpsichord")) return SequencerInstrumentCatalog.FindById("harpsichord");
        if (lower.Contains("organ")) return SequencerInstrumentCatalog.FindById("church_organ");
        if (lower.Contains("rhodes")) return SequencerInstrumentCatalog.FindById("rhodes");
        if (lower.Contains("electric piano") || lower.Contains("epiano") || lower.Contains("e.piano")) return SequencerInstrumentCatalog.FindById("electric_piano");
        if (lower.Contains("grand piano") || lower.Contains("piano")) return SequencerInstrumentCatalog.FindById("grand_piano");
        if (lower.Contains("flute") || lower.Contains("dizi") || lower.Contains("xiao")) return SequencerInstrumentCatalog.FindById("flute");
        if (lower.Contains("violin") || lower.Contains("erhu")) return SequencerInstrumentCatalog.FindById("violin");
        if (lower.Contains("cello")) return SequencerInstrumentCatalog.FindById("cello");
        if (lower.Contains("harp") || lower.Contains("guzheng") || lower.Contains("guqin")) return SequencerInstrumentCatalog.FindById("concert_harp");
        if (lower.Contains("koto")) return SequencerInstrumentCatalog.FindById("koto");
        if (lower.Contains("sitar")) return SequencerInstrumentCatalog.FindById("sitar");
        if (lower.Contains("pizz")) return SequencerInstrumentCatalog.FindById("pizzicato");
        if (lower.Contains("strings") || lower.Contains("string")) return SequencerInstrumentCatalog.FindById("strings");
        if (lower.Contains("choir") || lower.Contains("vocal") || lower.Contains("voice")) return SequencerInstrumentCatalog.FindById("choir");
        if (lower.Contains("slap")) return SequencerInstrumentCatalog.FindById("slap_bass");
        if (lower.Contains("synth bass")) return SequencerInstrumentCatalog.FindById("synth_bass");
        if (lower.Contains("bass")) return SequencerInstrumentCatalog.FindById("bass_guitar");
        if (lower.Contains("distortion")) return SequencerInstrumentCatalog.FindById("distortion_guitar");
        if (lower.Contains("electric guitar")) return SequencerInstrumentCatalog.FindById("electric_guitar");
        if (lower.Contains("guitar")) return SequencerInstrumentCatalog.FindById("acoustic_guitar");
        if (lower.Contains("sax")) return SequencerInstrumentCatalog.FindById("saxophone");
        if (lower.Contains("horn")) return SequencerInstrumentCatalog.FindById("french_horn");
        if (lower.Contains("trombone")) return SequencerInstrumentCatalog.FindById("trombone");
        if (lower.Contains("brass") || lower.Contains("trumpet")) return SequencerInstrumentCatalog.FindById("brass");
        if (lower.Contains("music box")) return SequencerInstrumentCatalog.FindById("music_box");
        if (lower.Contains("xylo")) return SequencerInstrumentCatalog.FindById("xylophone");
        if (lower.Contains("vibra")) return SequencerInstrumentCatalog.FindById("vibraphone");
        if (lower.Contains("8-bit") || lower.Contains("8bit") || lower.Contains("chiptune")) return SequencerInstrumentCatalog.FindById("8bit_square");
        if (lower.Contains("synth") || lower.Contains("lead") || lower.Contains("pad")) return SequencerInstrumentCatalog.FindById("synthesizer");
        return null;
    }

    public static void SaveDraft(MidiSequenceDocument doc)
    {
        try
        {
            AppPaths.EnsureCreated();
            List<SequencerNote> snapshot;
            lock (doc.Notes)
            {
                snapshot = doc.Notes.Select(n => n.Clone()).ToList();
            }

            var dto = new SequencerDraftDto
            {
                Title = doc.Title,
                Bpm = doc.Bpm,
                Numerator = doc.Numerator,
                Denominator = doc.Denominator,
                MeasureCount = doc.MeasureCount,
                Notes = snapshot,
                ChannelStates = doc.ChannelStates.Values.Select(c => c.Clone()).ToList()
            };
            JsonFileStore.Write(AppPaths.SequencerDraftFile, dto);
        }
        catch (Exception ex)
        {
            AppPaths.WriteDiagnosticLog("sequencer-save-draft", ex);
        }
    }

    public static MidiSequenceDocument? LoadDraft()
    {
        try
        {
            var dto = JsonFileStore.Read<SequencerDraftDto>(AppPaths.SequencerDraftFile);
            if (dto is null)
                return null;

            var doc = new MidiSequenceDocument
            {
                Title = string.IsNullOrWhiteSpace(dto.Title) ? "Untitled" : dto.Title,
                Bpm = Math.Clamp(dto.Bpm, 30, 320),
                Numerator = Math.Clamp(dto.Numerator, 1, 16),
                Denominator = Math.Clamp(dto.Denominator, 1, 16),
                MeasureCount = Math.Clamp(dto.MeasureCount, 4, 256),
                Notes = dto.Notes ?? []
            };
            foreach (var ch in dto.ChannelStates ?? [])
                doc.ChannelStates[ch.InstrumentId] = ch;
            return doc;
        }
        catch
        {
            return null;
        }
    }

    private static double ResolveInitialBpm(TempoMap tempoMap)
    {
        try
        {
            var firstChange = tempoMap.GetTempoChanges().FirstOrDefault();
            var tempo = firstChange?.Value ?? tempoMap.GetTempoAtTime(new MetricTimeSpan(0));
            if (tempo.MicrosecondsPerQuarterNote <= 0)
                return 110;

            var bpm = Math.Clamp(60_000_000.0 / tempo.MicrosecondsPerQuarterNote, 30, 320);
            var roundedInt = Math.Round(bpm);
            return Math.Abs(bpm - roundedInt) < 0.08 ? roundedInt : Math.Round(bpm, 1);
        }
        catch
        {
            return 110;
        }
    }

    private static (int Numerator, int Denominator) ResolveTimeSignature(TempoMap tempoMap)
    {
        try
        {
            var ts = tempoMap.GetTimeSignatureAtTime(new MetricTimeSpan(0));
            return (Math.Clamp((int)ts.Numerator, 1, 16), Math.Clamp((int)ts.Denominator, 1, 16));
        }
        catch
        {
            return (4, 4);
        }
    }

    private sealed class SequencerDraftDto
    {
        public string Title { get; set; } = "Untitled";
        public double Bpm { get; set; } = 110;
        public int Numerator { get; set; } = 4;
        public int Denominator { get; set; } = 4;
        public int MeasureCount { get; set; } = 8;
        public List<SequencerNote>? Notes { get; set; }
        public List<SequencerInstrumentChannelState>? ChannelStates { get; set; }
    }
}
