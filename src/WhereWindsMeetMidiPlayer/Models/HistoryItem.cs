using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace WhereWindsMeetMidiPlayer.Models;

public enum PlaybackStatus
{
    Completed,
    Skipped,
    Stopped,
    Error
}

public sealed class HistoryItem : INotifyPropertyChanged
{
    private bool _isNew;

    public string Id { get; set; } = Guid.NewGuid().ToString();
    public string SongTitle { get; set; } = string.Empty;
    public string FilePath { get; set; } = string.Empty;
    public DateTime PlayedAt { get; set; } = DateTime.UtcNow;
    public long DurationMs { get; set; }
    public PlaybackStatus Status { get; set; }

    [JsonIgnore]
    public bool IsNew
    {
        get => _isNew;
        set
        {
            if (_isNew == value)
                return;
            _isNew = value;
            OnPropertyChanged();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}
