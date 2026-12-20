using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using WhereWindsMeetMidiPlayer.Helpers;
using WhereWindsMeetMidiPlayer.Infrastructure;
using WhereWindsMeetMidiPlayer.Models;
using WhereWindsMeetMidiPlayer.Services;

namespace WhereWindsMeetMidiPlayer.ViewModels;

public sealed partial class TagEditorRowItem : ObservableObject
{
    public Song Song { get; }

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private string _title = string.Empty;
    [ObservableProperty] private string _customArtist = string.Empty;

    public string FileName => Path.GetFileName(Song.FilePath);
    public string DurationText => Song.DurationMs > 0 ? TimeFormat.FromMillisecondsLong(Song.DurationMs) : "MIDI";
    public string BpmText => Song.Bpm > 0 ? $"{Song.Bpm:0} BPM" : "—";

    public TagEditorRowItem(Song song, bool isSelected = false)
    {
        Song = song;
        _isSelected = isSelected;
        _title = song.Title;
        _customArtist = song.CustomArtist ?? string.Empty;
    }
}

public partial class MainViewModel
{
    public ObservableCollection<TagEditorRowItem> FilteredTagEditorRows { get; } = [];
    private readonly List<TagEditorRowItem> _allTagEditorRows = [];

    [ObservableProperty] private bool _isSmartPlaylistModalOpen;
    [ObservableProperty] private string _draftSmartPlaylistName = "Most Played";
    [ObservableProperty] private SmartPlaylistKind _draftSmartPlaylistKind = SmartPlaylistKind.MostPlayed;
    [ObservableProperty] private double _draftSmartMinBpm = 125;
    [ObservableProperty] private double _draftSmartMaxBpm = 95;
    [ObservableProperty] private string _draftSmartKeyword = string.Empty;
    [ObservableProperty] private int _draftSmartMaxTracks = 40;
    [ObservableProperty] private string _draftSmartPreviewText = string.Empty;

    [ObservableProperty] private bool _isTagEditorModalOpen;
    [ObservableProperty] private string _tagEditorSearchText = string.Empty;
    [ObservableProperty] private string _tagEditorBatchArtist = string.Empty;
    [ObservableProperty] private string _tagEditorSummaryText = string.Empty;

    private bool _editingExistingSmartPlaylist;

    public ImageSource CurrentPlaylistCoverImage =>
        PlaylistCollageRenderer.ResolvePlaylistCover(_currentPlaylist, _currentPlaylistPath, PlaylistSongs);

    public bool IsCurrentPlaylistSmart => _currentPlaylist.SmartRule is not null;

    public string CurrentPlaylistSmartBadgeText =>
        _currentPlaylist.SmartRule?.Describe() ?? string.Empty;

    public bool HasCustomPlaylistCover =>
        !string.IsNullOrWhiteSpace(_currentPlaylist.CoverImagePath) && File.Exists(_currentPlaylist.CoverImagePath);

    public bool IsSmartKindMostPlayed => DraftSmartPlaylistKind == SmartPlaylistKind.MostPlayed;
    public bool IsSmartKindRecentlyAdded => DraftSmartPlaylistKind == SmartPlaylistKind.RecentlyAdded;
    public bool IsSmartKindFastTempo => DraftSmartPlaylistKind == SmartPlaylistKind.FastTempo;
    public bool IsSmartKindChillTempo => DraftSmartPlaylistKind == SmartPlaylistKind.ChillTempo;
    public bool IsSmartKindCleanPlayable => DraftSmartPlaylistKind == SmartPlaylistKind.CleanPlayable;
    public bool IsSmartKindKeywordMatch => DraftSmartPlaylistKind == SmartPlaylistKind.KeywordMatch;

    private void NotifyCurrentPlaylistVisuals()
    {
        PlaylistCollageRenderer.InvalidateForPlaylist(_currentPlaylistPath ?? _currentPlaylist.Id);
        UiDispatcher.Post(() =>
        {
            OnPropertyChanged(nameof(CurrentPlaylistCoverImage));
            OnPropertyChanged(nameof(IsCurrentPlaylistSmart));
            OnPropertyChanged(nameof(CurrentPlaylistSmartBadgeText));
            OnPropertyChanged(nameof(HasCustomPlaylistCover));
            ResetPlaylistCoverToCollageCommand.NotifyCanExecuteChanged();
            EditCurrentSmartPlaylistRuleCommand.NotifyCanExecuteChanged();
            RefreshCurrentSmartPlaylistCommand.NotifyCanExecuteChanged();
        });
    }

    [RelayCommand]
    private async Task PickPlaylistCoverImageAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose Custom Playlist Cover",
            Filter = "Images (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp"
        };
        if (dialog.ShowDialog() != true)
            return;

        await SetPlaylistCustomCoverFromFileAsync(dialog.FileName);
    }

    public async Task SetPlaylistCustomCoverFromFileAsync(string imagePath)
    {
        try
        {
            var importedPath = PlaylistCollageRenderer.ImportCustomCoverImage(imagePath, _currentPlaylist.Id);
            _currentPlaylist.CoverImagePath = importedPath;
            PlaylistCollageRenderer.InvalidateForPlaylist(_currentPlaylistPath ?? _currentPlaylist.Id);
            NotifyCurrentPlaylistVisuals();

            if (!string.IsNullOrWhiteSpace(_currentPlaylistPath) || PlaylistSongs.Count > 0 || _currentPlaylist.SmartRule is not null)
                await PersistCurrentPlaylistAsync();

            RefreshSavedPlaylists();
        }
        catch (Exception ex)
        {
            DebraDialogs.Error("Playlist Cover", ExceptionMessageHelper.FormatUserMessage(ex));
        }
    }

    [RelayCommand(CanExecute = nameof(HasCustomPlaylistCover))]
    private async Task ResetPlaylistCoverToCollageAsync()
    {
        _currentPlaylist.CoverImagePath = null;
        PlaylistCollageRenderer.InvalidateForPlaylist(_currentPlaylistPath ?? _currentPlaylist.Id);
        NotifyCurrentPlaylistVisuals();

        if (!string.IsNullOrWhiteSpace(_currentPlaylistPath) || PlaylistSongs.Count > 0 || _currentPlaylist.SmartRule is not null)
            await PersistCurrentPlaylistAsync();

        RefreshSavedPlaylists();
    }

    [RelayCommand]
    private void OpenNewSmartPlaylistModal()
    {
        _editingExistingSmartPlaylist = false;
        DraftSmartPlaylistKind = SmartPlaylistKind.MostPlayed;
        DraftSmartPlaylistName = "Most Played";
        DraftSmartMinBpm = 125;
        DraftSmartMaxBpm = 95;
        DraftSmartKeyword = string.Empty;
        DraftSmartMaxTracks = 40;
        RefreshSmartRulePreview();
        IsSmartPlaylistModalOpen = true;
    }

    [RelayCommand(CanExecute = nameof(IsCurrentPlaylistSmart))]
    private void EditCurrentSmartPlaylistRule()
    {
        if (_currentPlaylist.SmartRule is not { } rule)
            return;

        _editingExistingSmartPlaylist = true;
        DraftSmartPlaylistName = PlaylistName;
        DraftSmartPlaylistKind = rule.Kind;
        DraftSmartMinBpm = rule.MinBpm;
        DraftSmartMaxBpm = rule.MaxBpm;
        DraftSmartKeyword = rule.Keyword;
        DraftSmartMaxTracks = rule.MaxTracks;
        RefreshSmartRulePreview();
        IsSmartPlaylistModalOpen = true;
    }

    [RelayCommand]
    private void CloseSmartPlaylistModal() => IsSmartPlaylistModalOpen = false;

    [RelayCommand]
    private void SelectSmartRuleKind(SmartPlaylistKind kind)
    {
        DraftSmartPlaylistKind = kind;
        if (!_editingExistingSmartPlaylist || string.IsNullOrWhiteSpace(DraftSmartPlaylistName))
        {
            DraftSmartPlaylistName = kind switch
            {
                SmartPlaylistKind.MostPlayed => "Most Played",
                SmartPlaylistKind.RecentlyAdded => "Recently Added",
                SmartPlaylistKind.FastTempo => "Fast Tempo (125+ BPM)",
                SmartPlaylistKind.ChillTempo => "Chill & Slow (< 95 BPM)",
                SmartPlaylistKind.CleanPlayable => "Clean Range Ready",
                SmartPlaylistKind.KeywordMatch => "Custom Keyword Mix",
                _ => "Smart Playlist"
            };
        }
        RefreshSmartRulePreview();
    }

    partial void OnDraftSmartPlaylistKindChanged(SmartPlaylistKind value)
    {
        OnPropertyChanged(nameof(IsSmartKindMostPlayed));
        OnPropertyChanged(nameof(IsSmartKindRecentlyAdded));
        OnPropertyChanged(nameof(IsSmartKindFastTempo));
        OnPropertyChanged(nameof(IsSmartKindChillTempo));
        OnPropertyChanged(nameof(IsSmartKindCleanPlayable));
        OnPropertyChanged(nameof(IsSmartKindKeywordMatch));
        RefreshSmartRulePreview();
    }

    partial void OnDraftSmartMinBpmChanged(double value) => RefreshSmartRulePreview();
    partial void OnDraftSmartMaxBpmChanged(double value) => RefreshSmartRulePreview();
    partial void OnDraftSmartKeywordChanged(string value) => RefreshSmartRulePreview();
    partial void OnDraftSmartMaxTracksChanged(int value) => RefreshSmartRulePreview();

    private SmartPlaylistRule BuildDraftSmartRule() => new()
    {
        Kind = DraftSmartPlaylistKind,
        MinBpm = Math.Clamp(DraftSmartMinBpm, 40, 260),
        MaxBpm = Math.Clamp(DraftSmartMaxBpm, 40, 220),
        Keyword = DraftSmartKeyword?.Trim() ?? string.Empty,
        MaxTracks = Math.Clamp(DraftSmartMaxTracks, 5, 200)
    };

    private void RefreshSmartRulePreview()
    {
        var rule = BuildDraftSmartRule();
        if (rule.Kind is SmartPlaylistKind.FastTempo or SmartPlaylistKind.ChillTempo)
            EnsureLibraryBpmPopulated(maxToParse: 80);

        var matched = EvaluateSmartPlaylistSongs(rule);
        DraftSmartPreviewText = matched.Count == 1
            ? "Matches 1 song from your library"
            : $"Matches {matched.Count} songs from your library";
    }

    [RelayCommand]
    private async Task SaveSmartPlaylistAsync()
    {
        var name = string.IsNullOrWhiteSpace(DraftSmartPlaylistName)
            ? "Smart Playlist"
            : DraftSmartPlaylistName.Trim();

        var rule = BuildDraftSmartRule();
        if (rule.Kind is SmartPlaylistKind.FastTempo or SmartPlaylistKind.ChillTempo)
            EnsureLibraryBpmPopulated(maxToParse: 200);

        var evaluatedSongs = EvaluateSmartPlaylistSongs(rule);
        AppPaths.EnsureCreated();
        var targetPath = _editingExistingSmartPlaylist && !string.IsNullOrWhiteSpace(_currentPlaylistPath)
            ? _currentPlaylistPath
            : PlaylistService.DefaultPlaylistPath(name);

        if (!_editingExistingSmartPlaylist && File.Exists(targetPath))
        {
            if (!DebraDialogs.Confirm(
                    "Replace playlist?",
                    $"A playlist named \"{name}\" already exists. Replace it with this Smart Playlist?",
                    confirmLabel: "Replace",
                    cancelLabel: "Cancel"))
                return;
        }

        var playlist = _editingExistingSmartPlaylist ? _currentPlaylist : _playlistService.CreatePlaylist(name);
        playlist.Name = name;
        playlist.SmartRule = rule;
        playlist.Songs = evaluatedSongs.Select(s => s.CloneForPlaylist()).ToList();

        IsSmartPlaylistModalOpen = false;
        CancelPendingAutoSave();
        _playlistLoadGeneration++;
        _suppressAutoSave = true;
        try
        {
            await _playlistService.SaveAsync(playlist, targetPath);
            ApplyCurrentPlaylist(playlist, targetPath, playlist.Songs.ToList());
            IsRightQueueTab = false;
            RefreshSavedPlaylists();
        }
        catch (Exception ex)
        {
            DebraDialogs.Error("Smart Playlist", ex.Message);
        }
        finally
        {
            _suppressAutoSave = false;
        }
    }

    [RelayCommand(CanExecute = nameof(IsCurrentPlaylistSmart))]
    private async Task RefreshCurrentSmartPlaylistAsync()
    {
        var targetPlaylist = _currentPlaylist;
        if (targetPlaylist.SmartRule is not { } rule)
            return;

        if (rule.Kind is SmartPlaylistKind.FastTempo or SmartPlaylistKind.ChillTempo)
            await Task.Run(() => EnsureLibraryBpmPopulated(maxToParse: 250)).ConfigureAwait(true);

        if (!ReferenceEquals(_currentPlaylist, targetPlaylist) || targetPlaylist.SmartRule is null)
            return;

        var songs = EvaluateSmartPlaylistSongs(rule).Select(s => s.CloneForPlaylist()).ToList();
        targetPlaylist.Songs = songs;
        ApplyCurrentPlaylist(targetPlaylist, _currentPlaylistPath, songs.ToList());

        if (!string.IsNullOrWhiteSpace(_currentPlaylistPath))
            await PersistCurrentPlaylistAsync();
    }

    public List<Song> EvaluateSmartPlaylistSongs(SmartPlaylistRule rule)
    {
        var max = Math.Clamp(rule.MaxTracks, 5, 200);
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pool = new List<Song>(LibrarySongs.Count);
        foreach (var song in LibrarySongs)
        {
            var key = PlaylistService.NormalizePathKey(song.FilePath);
            if (!string.IsNullOrEmpty(key) && seenPaths.Add(key))
                pool.Add(song);
        }

        switch (rule.Kind)
        {
            case SmartPlaylistKind.MostPlayed:
            {
                var counts = _history.Items
                    .Where(h => !string.IsNullOrWhiteSpace(h.FilePath))
                    .GroupBy(h => h.FilePath, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);

                var played = pool
                    .Where(s => counts.ContainsKey(s.FilePath))
                    .OrderByDescending(s => counts[s.FilePath])
                    .ThenBy(s => s.DisplayTitle, StringComparer.OrdinalIgnoreCase)
                    .Take(max)
                    .ToList();
                return played;
            }
            case SmartPlaylistKind.RecentlyAdded:
                return pool
                    .OrderByDescending(s => s.AddedAt)
                    .ThenBy(s => s.DisplayTitle, StringComparer.OrdinalIgnoreCase)
                    .Take(max)
                    .ToList();

            case SmartPlaylistKind.FastTempo:
                return pool
                    .Where(s => s.Bpm >= rule.MinBpm)
                    .OrderByDescending(s => s.Bpm)
                    .ThenBy(s => s.DisplayTitle, StringComparer.OrdinalIgnoreCase)
                    .Take(max)
                    .ToList();

            case SmartPlaylistKind.ChillTempo:
                return pool
                    .Where(s => s.Bpm > 0 && s.Bpm <= rule.MaxBpm)
                    .OrderBy(s => s.Bpm)
                    .ThenBy(s => s.DisplayTitle, StringComparer.OrdinalIgnoreCase)
                    .Take(max)
                    .ToList();

            case SmartPlaylistKind.CleanPlayable:
                return pool
                    .Where(s => s.NoteCount > 0 && s.OutOfRangeNoteCount == 0)
                    .OrderBy(s => s.DisplayTitle, StringComparer.OrdinalIgnoreCase)
                    .Take(max)
                    .ToList();

            case SmartPlaylistKind.KeywordMatch:
            {
                var kw = rule.Keyword?.Trim() ?? string.Empty;
                return pool
                    .Where(s => string.IsNullOrEmpty(kw)
                             || s.DisplayTitle.Contains(kw, StringComparison.OrdinalIgnoreCase)
                             || (!string.IsNullOrWhiteSpace(s.CustomArtist) && s.CustomArtist.Contains(kw, StringComparison.OrdinalIgnoreCase))
                             || Path.GetFileNameWithoutExtension(s.FilePath).Contains(kw, StringComparison.OrdinalIgnoreCase))
                    .OrderBy(s => s.DisplayTitle, StringComparer.OrdinalIgnoreCase)
                    .Take(max)
                    .ToList();
            }
            default:
                return pool.Take(max).ToList();
        }
    }

    private void EnsureLibraryBpmPopulated(int maxToParse = 100)
    {
        var parsedCount = 0;
        foreach (var song in LibrarySongs.ToList())
        {
            if (song.Bpm > 0 || string.IsNullOrWhiteSpace(song.FilePath) || !File.Exists(song.FilePath))
                continue;

            try
            {
                var parsed = _midiParser.Parse(song.FilePath);
                if (parsed.BeatsPerMinute > 0)
                {
                    song.Bpm = Math.Round(parsed.BeatsPerMinute, 1);
                    _songMetadataCache.StoreSong(song.FilePath, SmartTranspose, StrictNoteRange, song);
                }
            }
            catch
            {
                // Skip unreadable file.
            }

            parsedCount++;
            if (parsedCount >= maxToParse)
                break;
        }
    }

    // ==================== LIBRARY BATCH TAG & ARTIST EDITOR ====================

    [RelayCommand]
    private void OpenTagEditorModal(Song? focusSong)
    {
        _allTagEditorRows.Clear();
        foreach (var song in LibrarySongs)
        {
            var isFocused = focusSong is not null && (song.Id == focusSong.Id
                || song.FilePath.Equals(focusSong.FilePath, StringComparison.OrdinalIgnoreCase));
            var row = new TagEditorRowItem(song, isFocused);
            row.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(TagEditorRowItem.IsSelected))
                    UpdateTagEditorSummary();
            };
            _allTagEditorRows.Add(row);
        }

        TagEditorSearchText = string.Empty;
        TagEditorBatchArtist = focusSong?.CustomArtist ?? string.Empty;
        ApplyTagEditorFilter();
        UpdateTagEditorSummary();
        IsTagEditorModalOpen = true;
    }

    [RelayCommand]
    private void CloseTagEditorModal() => IsTagEditorModalOpen = false;

    partial void OnTagEditorSearchTextChanged(string value) => ApplyTagEditorFilter();

    private void ApplyTagEditorFilter()
    {
        var query = TagEditorSearchText?.Trim() ?? string.Empty;
        FilteredTagEditorRows.Clear();

        foreach (var row in _allTagEditorRows)
        {
            if (string.IsNullOrEmpty(query)
                || row.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || row.CustomArtist.Contains(query, StringComparison.OrdinalIgnoreCase)
                || row.FileName.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredTagEditorRows.Add(row);
            }
        }

        UpdateTagEditorSummary();
    }

    private void UpdateTagEditorSummary()
    {
        var selected = _allTagEditorRows.Count(r => r.IsSelected);
        TagEditorSummaryText = selected > 0
            ? $"{selected} selected · {_allTagEditorRows.Count} songs in library"
            : $"{FilteredTagEditorRows.Count} showing · {_allTagEditorRows.Count} total";
    }

    [RelayCommand]
    private void SelectAllVisibleTagRows()
    {
        foreach (var row in FilteredTagEditorRows)
            row.IsSelected = true;
        UpdateTagEditorSummary();
    }

    [RelayCommand]
    private void ClearTagRowSelection()
    {
        foreach (var row in _allTagEditorRows)
            row.IsSelected = false;
        UpdateTagEditorSummary();
    }

    [RelayCommand]
    private void ApplyBatchArtistToCheckedRows()
    {
        var artist = CleanDisplayArtist(TagEditorBatchArtist);
        var targets = _allTagEditorRows.Where(r => r.IsSelected).ToList();
        if (targets.Count == 0)
            targets = FilteredTagEditorRows.ToList();

        foreach (var row in targets)
            row.CustomArtist = artist;
    }

    [RelayCommand]
    private void AutoDetectTagArtists()
    {
        var targets = _allTagEditorRows.Where(r => r.IsSelected).ToList();
        if (targets.Count == 0)
            targets = FilteredTagEditorRows.ToList();

        foreach (var row in targets)
        {
            var (songName, detectedArtist) = SplitTitleAndArtist(row.Title);
            if (!string.IsNullOrWhiteSpace(detectedArtist))
            {
                row.CustomArtist = CleanDisplayArtist(detectedArtist);
                if (!string.IsNullOrWhiteSpace(songName))
                    row.Title = songName;
            }
        }
    }

    [RelayCommand]
    private void SaveTagEditorChanges()
    {
        var changedCount = 0;
        foreach (var row in _allTagEditorRows)
        {
            var nextTitle = string.IsNullOrWhiteSpace(row.Title) ? row.Song.Title : row.Title.Trim();
            var nextArtist = CleanDisplayArtist(row.CustomArtist);
            var effectiveArtist = string.IsNullOrWhiteSpace(nextArtist) ? null : nextArtist;

            if (!string.Equals(row.Song.Title, nextTitle, StringComparison.Ordinal)
                || !string.Equals(row.Song.CustomArtist, effectiveArtist, StringComparison.Ordinal))
            {
                row.Song.Title = nextTitle;
                row.Song.CustomArtist = effectiveArtist;
                PersistSongTagOverride(row.Song, saveSettings: false);
                SyncSongTagsAcrossCollections(row.Song);
                changedCount++;
            }
        }

        if (changedCount > 0)
        {
            _settings.Save();
            _libraryViewSource.View?.Refresh();
            RefreshLibraryStats();
            RefreshOverviewShelves();
        }

        IsTagEditorModalOpen = false;
    }

    public void ApplySavedTagOverridesToSong(Song song)
    {
        if (string.IsNullOrWhiteSpace(song.FilePath))
            return;

        if (_settings.Settings.LibrarySongTagOverrides.TryGetValue(song.FilePath, out var ov))
        {
            if (!string.IsNullOrWhiteSpace(ov.Title))
                song.Title = ov.Title;
            if (!string.IsNullOrWhiteSpace(ov.CustomArtist))
                song.CustomArtist = ov.CustomArtist;
        }
    }

    public void PersistSongTagOverride(Song song, bool saveSettings = true)
    {
        if (string.IsNullOrWhiteSpace(song.FilePath))
            return;

        var cleanArtist = string.IsNullOrWhiteSpace(song.CustomArtist) ? null : CleanDisplayArtist(song.CustomArtist);
        var cleanTitle = string.IsNullOrWhiteSpace(song.Title) ? null : song.Title.Trim();

        if (string.IsNullOrWhiteSpace(cleanTitle) && string.IsNullOrWhiteSpace(cleanArtist))
        {
            _settings.Settings.LibrarySongTagOverrides.Remove(song.FilePath);
        }
        else
        {
            _settings.Settings.LibrarySongTagOverrides[song.FilePath] = new LibrarySongTagOverride
            {
                Title = cleanTitle,
                CustomArtist = cleanArtist
            };
        }

        song.NotifyTagsChanged();
        if (saveSettings)
            _settings.Save();
    }

    private void SyncSongTagsAcrossCollections(Song source)
    {
        foreach (var target in PlaylistSongs.Concat(QueueSongs).Concat(FavoriteSongs).Concat(PracticeLibrarySongs))
        {
            if (target.FilePath.Equals(source.FilePath, StringComparison.OrdinalIgnoreCase))
            {
                target.Title = source.Title;
                target.CustomArtist = source.CustomArtist;
                target.NotifyTagsChanged();
            }
        }

        if (!string.IsNullOrWhiteSpace(_currentPlaylistPath))
            ScheduleAutoSave();
    }
}
