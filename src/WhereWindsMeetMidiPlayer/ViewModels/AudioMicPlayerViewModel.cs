using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using WhereWindsMeetMidiPlayer.Models;
using WhereWindsMeetMidiPlayer.Services;
using WhereWindsMeetMidiPlayer.Services.AudioMic;

namespace WhereWindsMeetMidiPlayer.ViewModels;

public sealed partial class AudioMicPlayerViewModel : ObservableObject, IDisposable
{
    private const string VbCableUrl = "https://vb-audio.com/Cable/";
    private const string VbCableZipUrl = "https://download.vb-audio.com/Download_CABLE/VBCABLE_Driver_Pack46.zip";

    private readonly AppSettingsService _settings;
    private readonly Action _scheduleSettingsSave;
    private readonly AudioSessionDiscoveryService _discovery = new();
    private readonly AudioMicRouterService _router = new();
    private readonly VirtualMicRecorderService _recorder = new();
    private readonly AudioDeviceWatcher _deviceWatcher;
    private readonly DispatcherTimer _meterTimer;

    private bool _suppressSave;
    private bool _isRefreshingDevices;
    private bool _isVisibleSection;
    private bool _isDraggingSeek;
    private bool _disposed;

    public ObservableCollection<AudioEndpointOption> VirtualOutputDevices { get; } = [];
    public ObservableCollection<AudioEndpointOption> PhysicalMicrophones { get; } = [];
    public ObservableCollection<AudioEndpointOption> AllRenderDevices { get; } = [];
    public ObservableCollection<AudioEndpointOption> LoopbackSourceDevices { get; } = [];
    public ObservableCollection<AudioSessionItem> ActiveAudioSessions { get; } = [];

    [ObservableProperty] private AudioEndpointOption? _selectedVirtualOutput;
    [ObservableProperty] private AudioEndpointOption? _selectedPhysicalMic;
    [ObservableProperty] private AudioEndpointOption? _selectedMonitorDevice;
    [ObservableProperty] private AudioEndpointOption? _selectedLoopbackDevice;
    [ObservableProperty] private AudioSessionItem? _selectedAppSession;

    [ObservableProperty] private AudioCaptureSourceMode _sourceMode = AudioCaptureSourceMode.AppProcess;
    [ObservableProperty] private VoiceRouteMode _voiceMode = VoiceRouteMode.MusicOnlyReplaceVoice;
    [ObservableProperty] private AudioMicQualityProfile _qualityProfile = AudioMicQualityProfile.GameVoiceOptimized;
    [ObservableProperty] private string? _qualityHealthWarning;
    [ObservableProperty] private string? _overdriveWarning;

    [ObservableProperty] private int _musicVolumePercent = 85;
    [ObservableProperty] private int _voiceVolumePercent = 100;
    [ObservableProperty] private bool _autoDucking = true;
    [ObservableProperty] private bool _monitorLocally;
    [ObservableProperty] private int _toggleHotkeyVk = 0x77; // F8

    [ObservableProperty] private bool _isLive;
    [ObservableProperty] private float _musicPeakLevel;
    [ObservableProperty] private float _micPeakLevel;
    [ObservableProperty] private float _outputPeakLevel;
    [ObservableProperty] private bool _isAutoDuckingActive;

    [ObservableProperty] private string _statusHeadline = "Ready to Stream to Mic";
    [ObservableProperty] private string _statusDetail = "Select Spotify or your browser, then click Go Live on Mic.";
    [ObservableProperty] private string? _warningBanner;

    [ObservableProperty] private string _localFileTitle = "No audio file loaded";
    [ObservableProperty] private string _localFilePath = string.Empty;
    [ObservableProperty] private bool _hasLocalFile;
    [ObservableProperty] private bool _isLocalPlaying;
    [ObservableProperty] private double _localDurationSeconds = 1;
    [ObservableProperty] private double _localPositionSeconds;
    [ObservableProperty] private string _localPositionText = "0:00";
    [ObservableProperty] private string _localDurationText = "0:00";
    [ObservableProperty] private bool _isSendingTestTone;
    [ObservableProperty] private bool _isRecordingCheck;
    [ObservableProperty] private bool _isPlayingCheck;
    [ObservableProperty] private bool _hasRecordedClip;
    [ObservableProperty] private string _micCheckStatusText = "Record what Discord/game hears";
    [ObservableProperty] private string? _bluetoothMicWarning;
    [ObservableProperty] private bool _showDependencyModal;
    [ObservableProperty] private string _dependencyStatusMessage = "Audio Mic Player uses VB-Audio Virtual Cable so music plays through your microphone.";
    [ObservableProperty] private bool _dependencyIsMissing;
    [ObservableProperty] private bool _dependencyIsVerified;

    public AudioMicPlayerViewModel(AppSettingsService settings, Action scheduleSettingsSave)
    {
        _settings = settings;
        _scheduleSettingsSave = scheduleSettingsSave;

        _router.RoutingStoppedUnexpectedly += (_, message) =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                IsLive = false;
                RefreshDevicesAndApps();
                WarningBanner = $"Audio routing stopped: {message}";
                RefreshStatusLabels();
            });
        };

        _router.LocalDeck.PlaybackReachedEnd += (_, _) =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                IsLocalPlaying = false;
                LocalPositionSeconds = 0;
                LocalPositionText = "0:00";
            });
        };

        _recorder.RecordingStopped += (_, err) =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                IsRecordingCheck = false;
                var wavPath = _recorder.LastRecordedFilePath ?? VirtualMicRecorderService.DefaultPreviewWavPath;
                HasRecordedClip = File.Exists(wavPath) && new FileInfo(wavPath).Length > 44;
                MicCheckStatusText = string.IsNullOrWhiteSpace(err)
                    ? (HasRecordedClip ? $"Recorded {_recorder.RecordedDuration.TotalSeconds:F1}s clip" : "No clip recorded")
                    : $"Recording interrupted: {err}";
            });
        };

        _recorder.PlaybackStopped += (_, _) =>
        {
            Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                IsPlayingCheck = false;
                MicCheckStatusText = HasRecordedClip
                    ? $"Clip ready ({_recorder.RecordedDuration.TotalSeconds:F1}s)"
                    : "Record what Discord/game hears";
            });
        };

        var existingClip = VirtualMicRecorderService.DefaultPreviewWavPath;
        if (File.Exists(existingClip) && new FileInfo(existingClip).Length > 44)
        {
            _hasRecordedClip = true;
            _micCheckStatusText = "Previous clip ready";
        }

        LoadSavedSettings();
        RefreshDevicesAndApps();

        _deviceWatcher = new AudioDeviceWatcher(() =>
        {
            Application.Current?.Dispatcher.BeginInvoke(HandleHardwareDevicesChanged);
        });

        _meterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _meterTimer.Tick += OnMeterTick;
    }

    public bool HasVirtualCable => VirtualOutputDevices.Count > 0;
    public bool ShowMissingVirtualCableBanner => !HasVirtualCable;
    public bool HasActiveAudioSessions => ActiveAudioSessions.Count > 0;
    public bool HasPhysicalMonitorDevice => AllRenderDevices.Count > 0;
    public bool ShowNoHeadphonesHint => !HasPhysicalMonitorDevice;

    public bool IsAppSourceMode => SourceMode == AudioCaptureSourceMode.AppProcess;
    public bool IsSystemLoopbackMode => SourceMode == AudioCaptureSourceMode.SystemLoopback;
    public bool IsLocalFileMode => SourceMode == AudioCaptureSourceMode.LocalFile;

    public bool IsReplaceVoiceMode => VoiceMode == VoiceRouteMode.MusicOnlyReplaceVoice;
    public bool IsMixMode => VoiceMode == VoiceRouteMode.MixMusicAndVoice;
    public bool IsVoiceOnlyMode => VoiceMode == VoiceRouteMode.VoiceOnlyPassthrough;
    public bool IsHiFiQualityProfile => QualityProfile == AudioMicQualityProfile.HiFiStereo;
    public bool IsGameVoiceQualityProfile => QualityProfile == AudioMicQualityProfile.GameVoiceOptimized;
    public bool HasQualityHealthWarning => !string.IsNullOrWhiteSpace(QualityHealthWarning);
    public bool HasOverdriveWarning => !string.IsNullOrWhiteSpace(OverdriveWarning);

    public string LiveButtonLabel => IsLive ? "Stop Mic Broadcast" : "Go Live on Mic";
    public string VoiceQuickToggleLabel => VoiceMode == VoiceRouteMode.VoiceOnlyPassthrough
        ? "Switch to Music on Mic"
        : "Switch to My Voice";
    public string HotkeyLabel => FormatVirtualKeyLabel(ToggleHotkeyVk);

    public string PairedCaptureDeviceHint
    {
        get
        {
            if (SelectedVirtualOutput is null)
                return "CABLE Output (VB-Audio Virtual Cable)";

            var name = SelectedVirtualOutput.FriendlyName;
            if (name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase))
                return "CABLE Output (VB-Audio Virtual Cable)";
            if (name.Contains("Voicemeeter Input", StringComparison.OrdinalIgnoreCase))
                return "Voicemeeter Out B1 (VB-Audio Voicemeeter VAIO)";
            if (name.Contains("Voicemeeter AUX", StringComparison.OrdinalIgnoreCase))
                return "Voicemeeter Out B2 (VB-Audio Voicemeeter VAIO)";
            return name.Replace("Input", "Output", StringComparison.OrdinalIgnoreCase);
        }
    }

    public string RecordCheckButtonLabel => IsRecordingCheck ? "Stop Rec" : "● Record Check";
    public string PlayCheckButtonLabel => IsPlayingCheck ? "⏹ Stop" : "▶ Hear Clip";

    public AudioMicRouterService Router => _router;
    public VirtualMicRecorderService Recorder => _recorder;

    partial void OnIsRecordingCheckChanged(bool value) => OnPropertyChanged(nameof(RecordCheckButtonLabel));
    partial void OnIsPlayingCheckChanged(bool value) => OnPropertyChanged(nameof(PlayCheckButtonLabel));

    public void SetSectionActive(bool active)
    {
        _isVisibleSection = active;
        if (active)
        {
            RefreshDevicesAndApps();
            if (!HasVirtualCable || !CheckCurrentDependencyReady(out _))
            {
                DependencyIsMissing = false;
                DependencyIsVerified = false;
                DependencyStatusMessage = "VB-Audio Virtual Cable is required so other apps can receive music from your mic. Have you downloaded and installed it?";
                ShowDependencyModal = true;
            }
            if (!_meterTimer.IsEnabled)
                _meterTimer.Start();
        }
        else if (!IsLive && !IsRecordingCheck && _meterTimer.IsEnabled)
        {
            _meterTimer.Stop();
        }
    }

    private void HandleHardwareDevicesChanged()
    {
        if (_disposed)
            return;

        var prevMonitorId = SelectedMonitorDevice?.DeviceId;
        var prevMicId = SelectedPhysicalMic?.DeviceId;
        var prevVirtualId = SelectedVirtualOutput?.DeviceId;

        RefreshDevicesAndApps();

        var deviceSwapped =
            !string.Equals(prevMonitorId, SelectedMonitorDevice?.DeviceId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(prevMicId, SelectedPhysicalMic?.DeviceId, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(prevVirtualId, SelectedVirtualOutput?.DeviceId, StringComparison.OrdinalIgnoreCase);

        if (IsLive && deviceSwapped)
        {
            if (SelectedVirtualOutput is null)
                StopLive();
            else
                RestartRoutingSafely();
        }
    }

    [RelayCommand]
    private void SelectSourceMode(AudioCaptureSourceMode mode)
    {
        SourceMode = mode;
        if (IsLive)
            RestartRoutingSafely();
    }

    [RelayCommand]
    private void SelectVoiceMode(VoiceRouteMode mode)
    {
        var prevNeedsMic = VoiceMode != VoiceRouteMode.MusicOnlyReplaceVoice;
        var nextNeedsMic = mode != VoiceRouteMode.MusicOnlyReplaceVoice;
        VoiceMode = mode;
        if (IsLive && prevNeedsMic != nextNeedsMic)
            RestartRoutingSafely();
        else
            ApplyLiveRoutingControls();
        RefreshStatusLabels();
    }

    [RelayCommand]
    public void ToggleQuickVoiceOverride()
    {
        var next = VoiceMode == VoiceRouteMode.VoiceOnlyPassthrough
            ? VoiceRouteMode.MusicOnlyReplaceVoice
            : VoiceRouteMode.VoiceOnlyPassthrough;
        SelectVoiceMode(next);
    }

    [RelayCommand]
    private void SelectQualityProfile(AudioMicQualityProfile profile)
    {
        QualityProfile = profile;
    }

    [RelayCommand]
    private void RefreshDevicesAndApps()
    {
        var (virtualOuts, allRenders, mics) = _discovery.EnumerateEndpoints();

        _suppressSave = true;
        _isRefreshingDevices = true;
        try
        {
            VirtualOutputDevices.Clear();
            foreach (var d in virtualOuts)
                VirtualOutputDevices.Add(d);

            AllRenderDevices.Clear();
            foreach (var d in allRenders.Where(r => !r.IsVirtualCable))
                AllRenderDevices.Add(d);

            PhysicalMicrophones.Clear();
            foreach (var d in mics)
                PhysicalMicrophones.Add(d);
            PhysicalMicrophones.Add(new AudioEndpointOption(
                string.Empty,
                "None (No Physical Mic)",
                IsVirtualCable: false,
                IsDefault: false));

            var savedOutId = _settings.Settings.AudioMicVirtualOutputDeviceId;
            SelectedVirtualOutput = VirtualOutputDevices.FirstOrDefault(d => d.DeviceId == savedOutId)
                ?? VirtualOutputDevices.FirstOrDefault();

            var savedMicId = _settings.Settings.AudioMicInputDeviceId;
            SelectedPhysicalMic = PhysicalMicrophones.FirstOrDefault(d => d.DeviceId == savedMicId)
                ?? PhysicalMicrophones.FirstOrDefault(d => d.IsDefault && !d.IsCaptureLoopback && !string.IsNullOrEmpty(d.DeviceId))
                ?? PhysicalMicrophones.FirstOrDefault(d => !d.IsCaptureLoopback && !string.IsNullOrEmpty(d.DeviceId))
                ?? PhysicalMicrophones.FirstOrDefault(d => string.IsNullOrEmpty(d.DeviceId))
                ?? PhysicalMicrophones.FirstOrDefault();

            var savedMonId = _settings.Settings.AudioMicMonitorDeviceId;
            SelectedMonitorDevice = AllRenderDevices.FirstOrDefault(d => d.DeviceId == savedMonId)
                ?? AllRenderDevices.FirstOrDefault(d => d.IsDefault)
                ?? AllRenderDevices.FirstOrDefault();

            RefreshLoopbackDevicesLocked();

            if (AllRenderDevices.Count == 0 && MonitorLocally)
                MonitorLocally = false;
        }
        finally
        {
            _isRefreshingDevices = false;
            _suppressSave = false;
        }

        OnPropertyChanged(nameof(HasVirtualCable));
        OnPropertyChanged(nameof(ShowMissingVirtualCableBanner));
        OnPropertyChanged(nameof(PairedCaptureDeviceHint));
        OnPropertyChanged(nameof(HasPhysicalMonitorDevice));
        OnPropertyChanged(nameof(ShowNoHeadphonesHint));

        RefreshApps();
        RefreshBluetoothWarning();
        RefreshQualityHealthWarning();
        RefreshStatusLabels();
    }

    [RelayCommand]
    public void RefreshApps()
    {
        var savedPref = _settings.Settings.AudioMicLastSourceProcess;
        if (AudioSessionDiscoveryService.IsExcludedVoiceApp(savedPref))
            savedPref = "Spotify";

        var previousProcess = SelectedAppSession?.ProcessName ?? savedPref;
        var sessions = _discovery.EnumerateActiveAudioSessions();

        _suppressSave = true;
        try
        {
            ActiveAudioSessions.Clear();
            foreach (var s in sessions)
                ActiveAudioSessions.Add(s);

            SelectedAppSession =
                ActiveAudioSessions.FirstOrDefault(s =>
                    s.IsActive && string.Equals(s.ProcessName, previousProcess, StringComparison.OrdinalIgnoreCase))
                ?? ActiveAudioSessions.FirstOrDefault(s => s.IsKnownMusicOrBrowser && s.IsActive)
                ?? ActiveAudioSessions.FirstOrDefault(s =>
                    string.Equals(s.ProcessName, previousProcess, StringComparison.OrdinalIgnoreCase))
                ?? ActiveAudioSessions.FirstOrDefault(s => s.IsActive)
                ?? ActiveAudioSessions.FirstOrDefault();
        }
        finally
        {
            _suppressSave = false;
        }

        OnPropertyChanged(nameof(HasActiveAudioSessions));
        RefreshStatusLabels();
    }

    [RelayCommand]
    private void ToggleLive()
    {
        if (IsLive)
            StopLive();
        else
            StartLive();
    }

    public void StartLive()
    {
        WarningBanner = null;

        if (SelectedVirtualOutput is null)
        {
            if (IsLive)
                StopLive();
            WarningBanner = "No virtual audio cable output found. Install VB-Audio Virtual Cable, then click Refresh Devices.";
            RefreshStatusLabels();
            return;
        }

        if (SourceMode == AudioCaptureSourceMode.AppProcess)
        {
            RefreshApps();
            if (SelectedAppSession is null)
            {
                if (IsLive)
                    StopLive();
                WarningBanner = "No active Spotify or browser audio session found. Start playing a song in Spotify/YouTube and click Refresh Apps, or use System Loopback / Local File.";
                return;
            }

            if (!AudioSessionDiscoveryService.IsExcludedVoiceApp(SelectedAppSession.ProcessName))
            {
                _settings.Settings.AudioMicLastSourceProcess = SelectedAppSession.ProcessName;
                _scheduleSettingsSave();
            }
        }

        if (SourceMode == AudioCaptureSourceMode.LocalFile && !HasLocalFile)
        {
            if (IsLive)
                StopLive();
            WarningBanner = "Select an MP3, WAV, FLAC, or M4A file first.";
            return;
        }

        try
        {
            var loopbackDev = SelectedLoopbackDevice
                ?? SelectedMonitorDevice
                ?? AllRenderDevices.FirstOrDefault(d => !d.IsVirtualCable && d.IsDefault)
                ?? AllRenderDevices.FirstOrDefault(d => !d.IsVirtualCable);
            var loopbackDevId = loopbackDev?.DeviceId;

            if (SourceMode == AudioCaptureSourceMode.SystemLoopback && string.IsNullOrWhiteSpace(loopbackDevId))
            {
                if (IsLive)
                    StopLive();
                WarningBanner = "No playback or loopback interface detected. Plug in speakers/headphones or choose Local File.";
                return;
            }

            var micDeviceId = string.IsNullOrWhiteSpace(SelectedPhysicalMic?.DeviceId)
                ? null
                : SelectedPhysicalMic.DeviceId;

            _router.Start(
                virtualOutputDeviceId: SelectedVirtualOutput.DeviceId,
                sourceMode: SourceMode,
                targetProcessId: SelectedAppSession?.ProcessId,
                loopbackDeviceId: loopbackDevId,
                physicalMicDeviceId: micDeviceId,
                monitorLocally: MonitorLocally,
                monitorDeviceId: SelectedMonitorDevice?.DeviceId,
                routeMode: VoiceMode,
                musicVolumePercent: MusicVolumePercent,
                voiceVolumePercent: VoiceVolumePercent,
                autoDucking: AutoDucking,
                loopbackIsCaptureDevice: loopbackDev?.IsCaptureLoopback ?? false,
                qualityProfile: QualityProfile);

            IsLive = true;
            IsLocalPlaying = _router.LocalDeck.IsPlaying;
            if (!_meterTimer.IsEnabled)
                _meterTimer.Start();

            RefreshStatusLabels();
        }
        catch (Exception ex)
        {
            IsLive = false;
            WarningBanner = $"Could not start Audio Mic Player: {ex.Message}";
            RefreshStatusLabels();
        }
    }

    [RelayCommand]
    public void StopLive()
    {
        _router.Stop();
        _router.LocalDeck.Pause();
        IsLive = false;
        IsLocalPlaying = false;
        MusicPeakLevel = 0;
        MicPeakLevel = 0;
        OutputPeakLevel = 0;
        IsAutoDuckingActive = false;

        if (!_isVisibleSection && _meterTimer.IsEnabled)
            _meterTimer.Stop();

        RefreshStatusLabels();
    }

    [RelayCommand]
    private void BrowseLocalAudioFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Choose an audio track for Mic Player",
            Filter = "Audio Files|*.mp3;*.wav;*.flac;*.m4a;*.aac;*.wma;*.ogg|All Files|*.*"
        };

        if (dialog.ShowDialog() != true)
            return;

        LoadLocalAudioFile(dialog.FileName);
        SourceMode = AudioCaptureSourceMode.LocalFile;
        if (IsLive)
            RestartRoutingSafely();
    }

    public void LoadLocalAudioFile(string filePath)
    {
        try
        {
            _router.LocalDeck.LoadFile(filePath);
            LocalFilePath = filePath;
            LocalFileTitle = Path.GetFileNameWithoutExtension(filePath);
            HasLocalFile = true;
            LocalDurationSeconds = Math.Max(1, _router.LocalDeck.TotalDuration.TotalSeconds);
            LocalDurationText = FormatTime(_router.LocalDeck.TotalDuration);
            LocalPositionSeconds = 0;
            LocalPositionText = "0:00";
            IsLocalPlaying = false;
            WarningBanner = null;

            _settings.Settings.AudioMicLastLocalFilePath = filePath;
            _scheduleSettingsSave();
        }
        catch (Exception ex)
        {
            WarningBanner = $"Could not open audio file: {ex.Message}";
        }
    }

    [RelayCommand]
    private void ToggleLocalDeckPlayPause()
    {
        if (!HasLocalFile)
        {
            BrowseLocalAudioFile();
            return;
        }

        if (_router.LocalDeck.IsPlaying)
        {
            _router.LocalDeck.Pause();
            IsLocalPlaying = false;
        }
        else
        {
            if (SelectedVirtualOutput is null)
            {
                WarningBanner = "Install or select a Virtual Cable Output first to stream your local track to mic.";
                return;
            }

            SourceMode = AudioCaptureSourceMode.LocalFile;
            _router.LocalDeck.Play();
            if (!IsLive)
                StartLive();
            else
                IsLocalPlaying = _router.LocalDeck.IsPlaying;

            if (!IsLive)
            {
                _router.LocalDeck.Pause();
                IsLocalPlaying = false;
            }
        }
    }

    [RelayCommand]
    private void StopLocalDeck()
    {
        _router.LocalDeck.Stop();
        IsLocalPlaying = false;
        LocalPositionSeconds = 0;
        LocalPositionText = "0:00";
    }

    public void BeginSeek() => _isDraggingSeek = true;

    public void CommitSeek(double seconds)
    {
        _isDraggingSeek = false;
        if (!HasLocalFile)
            return;

        var target = TimeSpan.FromSeconds(Math.Clamp(seconds, 0, LocalDurationSeconds));
        _router.LocalDeck.Seek(target);
        LocalPositionSeconds = target.TotalSeconds;
        LocalPositionText = FormatTime(target);
    }

    [RelayCommand]
    private void OpenVbCableDownload() => OpenExternalTarget(VbCableUrl);

    [RelayCommand]
    private void OpenWindowsSoundSettings() => OpenExternalTarget("ms-settings:sound");

    [RelayCommand]
    private void OpenWindowsRecordingSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "control.exe",
                Arguments = "mmsys.cpl,,1",
                UseShellExecute = true
            });
        }
        catch
        {
            OpenExternalTarget("ms-settings:sound");
        }
    }

    private bool CheckCurrentDependencyReady(out string summary)
    {
        foreach (var outOpt in VirtualOutputDevices)
        {
            var paired = _discovery.ResolvePairedVirtualCaptureDevice(outOpt.FriendlyName);
            if (paired is not null)
            {
                summary = $"{outOpt.FriendlyName} → {paired.FriendlyName}";
                return true;
            }
        }

        summary = "VB-Audio Virtual Cable (CABLE Input / CABLE Output) was not found.";
        return false;
    }

    [RelayCommand]
    private void OpenDependencyModal()
    {
        RefreshDevicesAndApps();
        if (CheckCurrentDependencyReady(out var summary))
        {
            DependencyIsVerified = true;
            DependencyIsMissing = false;
            DependencyStatusMessage = $"✓ Installed & ready: {summary}";
        }
        else
        {
            DependencyIsVerified = false;
            DependencyIsMissing = false;
            DependencyStatusMessage = "VB-Audio Virtual Cable is required so other apps can receive music from your mic. Have you downloaded and installed it?";
        }

        ShowDependencyModal = true;
    }

    [RelayCommand]
    private void CloseDependencyModal() => ShowDependencyModal = false;

    [RelayCommand]
    private void VerifyDependencyInstalled() => VerifyDependencyInstalledInternal(autoCloseIfFound: true);

    public bool VerifyDependencyInstalledInternal(bool autoCloseIfFound = false)
    {
        RefreshDevicesAndApps();
        if (CheckCurrentDependencyReady(out var summary))
        {
            DependencyIsVerified = true;
            DependencyIsMissing = false;
            DependencyStatusMessage = $"✓ Dependency verified: {summary}";
            if (autoCloseIfFound)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(700).ConfigureAwait(false);
                    Application.Current?.Dispatcher.BeginInvoke(() => ShowDependencyModal = false);
                });
            }

            return true;
        }

        DependencyIsVerified = false;
        DependencyIsMissing = true;
        DependencyStatusMessage = "Dependency missing — VB-Audio Virtual Cable was not detected yet. Install it (redownload below if needed), then click Yes, Downloaded again.";
        return false;
    }

    [RelayCommand]
    private void DownloadDependencyWithCmd()
    {
        var folderDialog = new OpenFolderDialog
        {
            Title = "Choose folder to download VB-Audio Virtual Cable"
        };

        if (folderDialog.ShowDialog() != true || string.IsNullOrWhiteSpace(folderDialog.FolderName))
            return;

        LaunchVbCableCmdDownloader(folderDialog.FolderName);
    }

    public void LaunchVbCableCmdDownloader(string targetDirectory)
    {
        Directory.CreateDirectory(targetDirectory);
        var zipPath = Path.Combine(targetDirectory, "VBCABLE_Driver_Pack46.zip");
        var extractDir = Path.Combine(targetDirectory, "VBCABLE_Driver_Pack46");
        var setupExe = Path.Combine(extractDir, "VBCABLE_Setup_x64.exe");

        var escapedUrl = VbCableZipUrl.Replace("'", "''");
        var escapedZip = zipPath.Replace("'", "''");
        var escapedExtract = extractDir.Replace("'", "''");
        var escapedSetup = setupExe.Replace("'", "''");

        var psScript = $@"
$ErrorActionPreference = 'Stop'
Write-Host '============================================================'
Write-Host ' Debra MIDI Studio - VB-Audio Virtual Cable Downloader'
Write-Host '============================================================'
Write-Host 'Download Folder: {escapedExtract}'
Write-Host 'Downloading VBCABLE_Driver_Pack46.zip from vb-audio.com...'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
Invoke-WebRequest -Uri '{escapedUrl}' -OutFile '{escapedZip}' -UseBasicParsing
Write-Host 'Extracting package...'
if (Test-Path '{escapedExtract}') {{ Remove-Item '{escapedExtract}' -Recurse -Force }}
Expand-Archive -Path '{escapedZip}' -DestinationPath '{escapedExtract}' -Force
Write-Host ''
Write-Host 'Download & extraction complete!' -ForegroundColor Green
Write-Host 'NEXT STEPS:' -ForegroundColor Yellow
Write-Host '  1. Right-click VBCABLE_Setup_x64.exe -> Run as administrator'
Write-Host '  2. Click Install Driver (reboot if Windows asks)'
Write-Host '  3. Back in Debra, click Yes, Downloaded to verify.'
if (Test-Path '{escapedSetup}') {{ Start-Process explorer.exe -ArgumentList '/select,""{escapedSetup}""' }}
else {{ Start-Process explorer.exe -ArgumentList '""{escapedExtract}""' }}
";

        var encodedCmd = Convert.ToBase64String(Encoding.Unicode.GetBytes(psScript));
        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/k title Debra VB-Cable Setup & powershell -NoProfile -ExecutionPolicy Bypass -EncodedCommand {encodedCmd}",
            WorkingDirectory = targetDirectory,
            UseShellExecute = true
        });

        DependencyIsMissing = false;
        DependencyIsVerified = false;
        DependencyStatusMessage = $"Downloading VB-Cable into \"{targetDirectory}\" in CMD. After running VBCABLE_Setup_x64.exe as Admin, click 'Yes, Downloaded'.";
    }

    [RelayCommand]
    private async Task SendTestToneToMicAsync()
    {
        if (IsSendingTestTone)
            return;

        if (SelectedVirtualOutput is null)
        {
            WarningBanner = "No virtual cable output found (install VB-Audio Virtual Cable first).";
            return;
        }

        if (IsLive)
        {
            WarningBanner = "Already Live — pause or stop broadcast first to send a standalone test tone.";
            return;
        }

        WarningBanner = null;
        IsSendingTestTone = true;
        try
        {
            await _router.PlayTestToneAsync(SelectedVirtualOutput.DeviceId);
        }
        catch (Exception ex)
        {
            WarningBanner = $"Test tone failed: {ex.Message}";
        }
        finally
        {
            IsSendingTestTone = false;
        }
    }

    [RelayCommand]
    private void ToggleRecordMicCheck()
    {
        if (IsRecordingCheck)
        {
            StopRecordMicCheck();
            return;
        }

        if (IsPlayingCheck)
        {
            _recorder.StopPlayback();
            IsPlayingCheck = false;
        }

        var pairedCapture = _discovery.ResolvePairedVirtualCaptureDevice(SelectedVirtualOutput?.FriendlyName);
        if (pairedCapture is null)
        {
            WarningBanner = $"Could not find paired virtual mic capture device for {SelectedVirtualOutput?.FriendlyName ?? "Virtual Cable"}.";
            return;
        }

        WarningBanner = null;
        try
        {
            _recorder.StartRecording(pairedCapture.DeviceId);
            IsRecordingCheck = true;
            if (!_meterTimer.IsEnabled)
                _meterTimer.Start();

            MicCheckStatusText = IsLive
                ? $"Recording {pairedCapture.FriendlyName} (0.0s)"
                : $"Recording {pairedCapture.FriendlyName} — click Go Live if silent";
        }
        catch (Exception ex)
        {
            IsRecordingCheck = false;
            WarningBanner = $"Could not record virtual mic: {ex.Message}";
        }
    }

    public void StopRecordMicCheck()
    {
        _recorder.StopRecording();
        IsRecordingCheck = false;
        var wavPath = _recorder.LastRecordedFilePath ?? VirtualMicRecorderService.DefaultPreviewWavPath;
        HasRecordedClip = File.Exists(wavPath) && new FileInfo(wavPath).Length > 44;
        MicCheckStatusText = HasRecordedClip
            ? $"Clip ready ({_recorder.RecordedDuration.TotalSeconds:F1}s)"
            : "No audio captured";
        if (!_isVisibleSection && !IsLive && _meterTimer.IsEnabled)
            _meterTimer.Stop();
    }

    [RelayCommand]
    private void TogglePlayMicCheck()
    {
        if (IsPlayingCheck)
        {
            _recorder.StopPlayback();
            IsPlayingCheck = false;
            MicCheckStatusText = HasRecordedClip
                ? $"Clip ready ({_recorder.RecordedDuration.TotalSeconds:F1}s)"
                : "Record what Discord/game hears";
            return;
        }

        if (IsRecordingCheck)
            StopRecordMicCheck();

        if (!HasRecordedClip)
        {
            WarningBanner = "Record a clip first so you can hear what comes out of your virtual microphone.";
            return;
        }

        WarningBanner = null;
        try
        {
            var playbackDeviceId = SelectedMonitorDevice is { IsVirtualCable: false }
                ? SelectedMonitorDevice.DeviceId
                : AllRenderDevices.FirstOrDefault(d => !d.IsVirtualCable && d.IsDefault)?.DeviceId
                  ?? AllRenderDevices.FirstOrDefault(d => !d.IsVirtualCable)?.DeviceId;

            _recorder.StartPlayback(playbackDeviceId);
            IsPlayingCheck = true;
            MicCheckStatusText = "Playing back virtual mic recording...";
        }
        catch (Exception ex)
        {
            IsPlayingCheck = false;
            WarningBanner = $"Could not play recording: {ex.Message}";
        }
    }

    [RelayCommand]
    private void SaveMicCheckClip()
    {
        var wavPath = _recorder.LastRecordedFilePath ?? VirtualMicRecorderService.DefaultPreviewWavPath;
        if (!File.Exists(wavPath))
            return;

        var dialog = new SaveFileDialog
        {
            Title = "Save Mic Check Recording",
            Filter = "WAV Audio|*.wav",
            FileName = $"debra-mic-check-{DateTime.Now:yyyyMMdd-HHmmss}.wav"
        };
        if (dialog.ShowDialog() == true)
        {
            try
            {
                File.Copy(wavPath, dialog.FileName, overwrite: true);
                WarningBanner = null;
                MicCheckStatusText = $"Saved {Path.GetFileName(dialog.FileName)}";
            }
            catch (Exception ex)
            {
                WarningBanner = $"Could not save recording: {ex.Message}";
            }
        }
    }

    [RelayCommand]
    private void CycleToggleHotkey()
    {
        // Cycle clean non-conflicting function keys F7 / F8 / F9 / F10.
        ToggleHotkeyVk = ToggleHotkeyVk switch
        {
            0x76 => 0x77, // F7 -> F8
            0x77 => 0x78, // F8 -> F9
            0x78 => 0x79, // F9 -> F10
            _ => 0x76     // -> F7
        };
    }

    partial void OnSelectedVirtualOutputChanged(AudioEndpointOption? value)
    {
        OnPropertyChanged(nameof(PairedCaptureDeviceHint));
        if (!_isRefreshingDevices)
        {
            var wasSuppressed = _suppressSave;
            _suppressSave = true;
            try
            {
                RefreshLoopbackDevicesLocked();
            }
            finally
            {
                _suppressSave = wasSuppressed;
            }
            RefreshQualityHealthWarning();
        }

        if (_suppressSave)
            return;

        _settings.Settings.AudioMicVirtualOutputDeviceId = value?.DeviceId;
        _scheduleSettingsSave();
        RefreshStatusLabels();
        if (IsLive)
            RestartRoutingSafely();
    }

    partial void OnSelectedLoopbackDeviceChanged(AudioEndpointOption? value)
    {
        RefreshQualityHealthWarning();
        RefreshStatusLabels();
        if (_suppressSave)
            return;

        _settings.Settings.AudioMicLoopbackDeviceId = value?.DeviceId;
        _scheduleSettingsSave();
        if (IsLive && SourceMode == AudioCaptureSourceMode.SystemLoopback)
            RestartRoutingSafely();
    }

    partial void OnQualityProfileChanged(AudioMicQualityProfile value)
    {
        OnPropertyChanged(nameof(IsHiFiQualityProfile));
        OnPropertyChanged(nameof(IsGameVoiceQualityProfile));
        ApplyLiveRoutingControls();
        if (_suppressSave)
            return;

        _settings.Settings.AudioMicQualityProfile = value;
        _scheduleSettingsSave();
    }

    private void RefreshLoopbackDevicesLocked()
    {
        var loopbackSources = _discovery.EnumerateLoopbackSources(SelectedVirtualOutput?.DeviceId);
        LoopbackSourceDevices.Clear();
        foreach (var d in loopbackSources)
            LoopbackSourceDevices.Add(d);

        var savedLoopbackId = _settings.Settings.AudioMicLoopbackDeviceId;
        SelectedLoopbackDevice = LoopbackSourceDevices.FirstOrDefault(d => d.DeviceId == savedLoopbackId)
            ?? LoopbackSourceDevices.FirstOrDefault(d => d.IsDefault && !d.IsVirtualCable && !d.IsCaptureLoopback)
            ?? LoopbackSourceDevices.FirstOrDefault();
    }

    partial void OnQualityHealthWarningChanged(string? value) =>
        OnPropertyChanged(nameof(HasQualityHealthWarning));

    private void RefreshQualityHealthWarning()
    {
        var activeLoopback = SourceMode == AudioCaptureSourceMode.SystemLoopback ? SelectedLoopbackDevice : null;
        QualityHealthWarning = _discovery.CheckEndpointQualityHealth(SelectedVirtualOutput, activeLoopback);
    }

    partial void OnOverdriveWarningChanged(string? value) =>
        OnPropertyChanged(nameof(HasOverdriveWarning));

    [RelayCommand]
    private void NormalizeMusicVolume() => MusicVolumePercent = 85;

    private void RefreshOverdriveWarning()
    {
        OverdriveWarning = MusicVolumePercent > 115
            ? $"Music Volume is {MusicVolumePercent}% — overdriving >115% triggers game/Discord mic AGC crunch (90s-radio sound)."
            : null;
    }

    partial void OnSelectedPhysicalMicChanged(AudioEndpointOption? value)
    {
        RefreshBluetoothWarning();
        if (_suppressSave)
            return;

        _settings.Settings.AudioMicInputDeviceId = value?.DeviceId;
        _scheduleSettingsSave();
        if (IsLive)
            RestartRoutingSafely();
    }

    partial void OnSelectedMonitorDeviceChanged(AudioEndpointOption? value)
    {
        if (_suppressSave)
            return;

        _settings.Settings.AudioMicMonitorDeviceId = value?.DeviceId;
        _scheduleSettingsSave();
        if (IsLive && (MonitorLocally || SourceMode == AudioCaptureSourceMode.SystemLoopback))
            RestartRoutingSafely();
    }

    partial void OnSelectedAppSessionChanged(AudioSessionItem? value)
    {
        if (_suppressSave || value is null)
            return;

        _settings.Settings.AudioMicLastSourceProcess = value.ProcessName;
        _scheduleSettingsSave();
        RefreshStatusLabels();
        if (IsLive && SourceMode == AudioCaptureSourceMode.AppProcess)
            RestartRoutingSafely();
    }

    partial void OnSourceModeChanged(AudioCaptureSourceMode value)
    {
        OnPropertyChanged(nameof(IsAppSourceMode));
        OnPropertyChanged(nameof(IsSystemLoopbackMode));
        OnPropertyChanged(nameof(IsLocalFileMode));
        RefreshQualityHealthWarning();
        RefreshStatusLabels();
        if (_suppressSave)
            return;

        _settings.Settings.AudioMicSourceMode = value;
        _scheduleSettingsSave();
    }

    partial void OnVoiceModeChanged(VoiceRouteMode value)
    {
        OnPropertyChanged(nameof(IsReplaceVoiceMode));
        OnPropertyChanged(nameof(IsMixMode));
        OnPropertyChanged(nameof(IsVoiceOnlyMode));
        OnPropertyChanged(nameof(VoiceQuickToggleLabel));
        RefreshBluetoothWarning();
        if (_suppressSave)
            return;

        _settings.Settings.AudioMicReplaceVoice = value == VoiceRouteMode.MusicOnlyReplaceVoice;
        _scheduleSettingsSave();
    }

    private void RefreshBluetoothWarning()
    {
        if (IsReplaceVoiceMode || SelectedPhysicalMic is null || string.IsNullOrEmpty(SelectedPhysicalMic.DeviceId))
        {
            BluetoothMicWarning = null;
            return;
        }

        BluetoothMicWarning = AudioSessionDiscoveryService.DetectBluetoothMicConflict(
            SelectedPhysicalMic.FriendlyName,
            AllRenderDevices);
    }

    partial void OnMusicVolumePercentChanged(int value)
    {
        var clamped = Math.Clamp(value, 0, 200);
        if (clamped != value)
        {
            MusicVolumePercent = clamped;
            return;
        }

        ApplyLiveRoutingControls();
        RefreshOverdriveWarning();
        if (!_suppressSave)
        {
            _settings.Settings.AudioMicMusicVolumePercent = clamped;
            _scheduleSettingsSave();
        }
    }

    partial void OnVoiceVolumePercentChanged(int value)
    {
        var clamped = Math.Clamp(value, 0, 150);
        if (clamped != value)
        {
            VoiceVolumePercent = clamped;
            return;
        }

        ApplyLiveRoutingControls();
        RefreshOverdriveWarning();
        if (!_suppressSave)
        {
            _settings.Settings.AudioMicVoiceVolumePercent = clamped;
            _scheduleSettingsSave();
        }
    }

    partial void OnAutoDuckingChanged(bool value)
    {
        ApplyLiveRoutingControls();
        RefreshOverdriveWarning();
        if (!_suppressSave)
        {
            _settings.Settings.AudioMicAutoDucking = value;
            _scheduleSettingsSave();
        }
    }

    partial void OnMonitorLocallyChanged(bool value)
    {
        if (_suppressSave)
            return;

        _settings.Settings.AudioMicMonitorLocally = value;
        _scheduleSettingsSave();
        if (IsLive)
            RestartRoutingSafely();
    }

    partial void OnToggleHotkeyVkChanged(int value)
    {
        OnPropertyChanged(nameof(HotkeyLabel));
        if (_suppressSave)
            return;

        _settings.Settings.AudioMicToggleHotkeyVk = value;
        _scheduleSettingsSave();
    }

    partial void OnIsLiveChanged(bool value)
    {
        OnPropertyChanged(nameof(LiveButtonLabel));
    }

    private void ApplyLiveRoutingControls()
    {
        _router.UpdateRoutingControls(VoiceMode, MusicVolumePercent, VoiceVolumePercent, AutoDucking, QualityProfile);
    }

    private void RestartRoutingSafely()
    {
        if (!IsLive)
            return;

        StartLive();
    }

    private void OnMeterTick(object? sender, EventArgs e)
    {
        var telemetry = _router.GetTelemetrySnapshot();
        MusicPeakLevel = telemetry.MusicPeak;
        MicPeakLevel = telemetry.MicPeak;
        OutputPeakLevel = telemetry.OutputPeak;
        IsAutoDuckingActive = telemetry.IsDucking;

        if (!string.IsNullOrWhiteSpace(telemetry.WarningMessage) && WarningBanner != telemetry.WarningMessage)
            WarningBanner = telemetry.WarningMessage;

        if (IsRecordingCheck)
        {
            var elapsed = _recorder.RecordedDuration;
            MicCheckStatusText = $"Recording virtual mic... {elapsed.TotalSeconds:F1}s";
            if (elapsed.TotalSeconds >= 60)
                StopRecordMicCheck();
        }

        if (HasLocalFile && !_isDraggingSeek)
        {
            var pos = _router.LocalDeck.Position;
            LocalPositionSeconds = pos.TotalSeconds;
            LocalPositionText = FormatTime(pos);
            IsLocalPlaying = _router.LocalDeck.IsPlaying;
        }
    }

    private void LoadSavedSettings()
    {
        _suppressSave = true;
        try
        {
            var s = _settings.Settings;
            SourceMode = s.AudioMicSourceMode;
            MusicVolumePercent = Math.Clamp(s.AudioMicMusicVolumePercent, 0, 200);
            VoiceVolumePercent = Math.Clamp(s.AudioMicVoiceVolumePercent, 0, 150);
            VoiceMode = s.AudioMicReplaceVoice ? VoiceRouteMode.MusicOnlyReplaceVoice : VoiceRouteMode.MixMusicAndVoice;
            AutoDucking = s.AudioMicAutoDucking;
            MonitorLocally = s.AudioMicMonitorLocally;
            QualityProfile = s.AudioMicQualityProfile;
            ToggleHotkeyVk = s.AudioMicToggleHotkeyVk is >= 0x70 and <= 0x7B ? s.AudioMicToggleHotkeyVk : 0x77;

            if (!string.IsNullOrWhiteSpace(s.AudioMicLastLocalFilePath) && File.Exists(s.AudioMicLastLocalFilePath))
                LoadLocalAudioFile(s.AudioMicLastLocalFilePath);
            RefreshOverdriveWarning();
        }
        finally
        {
            _suppressSave = false;
        }
    }

    private void RefreshStatusLabels()
    {
        if (!HasVirtualCable)
        {
            StatusHeadline = "Virtual Cable Required";
            StatusDetail = "Install VB-Audio Virtual Cable (free), then click Refresh Devices to enable Mic Broadcast.";
            return;
        }

        if (!IsLive)
        {
            StatusHeadline = $"Standby · {SelectedVirtualOutput?.FriendlyName ?? "Virtual Mic"}";
            StatusDetail = SourceMode switch
            {
                AudioCaptureSourceMode.AppProcess => SelectedAppSession is not null
                    ? $"Ready to stream {SelectedAppSession.DisplayTitle} directly into {PairedCaptureDeviceHint}."
                    : "Start playing Spotify or YouTube in your browser, then click Refresh Apps.",
                AudioCaptureSourceMode.SystemLoopback => SelectedLoopbackDevice is not null
                    ? $"Ready to capture {SelectedLoopbackDevice.FriendlyName} ({SelectedLoopbackDevice.FormatSummary}) into {PairedCaptureDeviceHint}."
                    : $"Ready to capture loopback interface into {PairedCaptureDeviceHint}.",
                AudioCaptureSourceMode.LocalFile => HasLocalFile
                    ? $"Ready to play \"{LocalFileTitle}\" into {PairedCaptureDeviceHint}."
                    : "Choose an audio file to stream through your microphone.",
                _ => string.Empty
            };
            return;
        }

        var sourceName = SourceMode switch
        {
            AudioCaptureSourceMode.AppProcess => SelectedAppSession?.DisplayTitle ?? "App Audio",
            AudioCaptureSourceMode.SystemLoopback => SelectedLoopbackDevice?.FriendlyName ?? "Loopback Audio",
            AudioCaptureSourceMode.LocalFile => LocalFileTitle,
            _ => "Music"
        };

        StatusHeadline = VoiceMode switch
        {
            VoiceRouteMode.MusicOnlyReplaceVoice => $"ON AIR · Streaming {sourceName} (Voice Replaced)",
            VoiceRouteMode.MixMusicAndVoice => $"ON AIR · Mixing Voice + {sourceName}",
            VoiceRouteMode.VoiceOnlyPassthrough => "ON AIR · Voice Only (Music Muted)",
            _ => "ON AIR"
        };

        StatusDetail = $"Set Discord or Game Microphone input to: {PairedCaptureDeviceHint}";
    }

    private static string FormatVirtualKeyLabel(int vk) => vk switch
    {
        >= 0x70 and <= 0x7B => $"F{vk - 0x6F}",
        _ => "F8"
    };

    private static string FormatTime(TimeSpan ts) =>
        ts.TotalHours >= 1 ? ts.ToString(@"h\:mm\:ss") : ts.ToString(@"m\:ss");

    private static void OpenExternalTarget(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo { FileName = target, UseShellExecute = true });
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _meterTimer.Stop();
        _deviceWatcher.Dispose();
        _recorder.Dispose();
        _router.Dispose();
    }
}
