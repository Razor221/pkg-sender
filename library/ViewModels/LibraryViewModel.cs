using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using Avalonia;
using Avalonia.Media.Imaging;
using ReactiveUI;

namespace PkgSender.ViewModels;

public sealed class GameItem : ReactiveObject
{
    public string Path { get; init; } = "";
    private string _title = "";
    public string Title
    {
        get => _title;
        set { this.RaiseAndSetIfChanged(ref _title, value); _searchHay = null; }
    }

    private string _meta = "";
    public string Meta { get => _meta; set => this.RaiseAndSetIfChanged(ref _meta, value); }

    public string SizeText { get; init; } = "";
    public long SizeBytes { get; init; }

    private string _platform = "";
    public string Platform { get => _platform; set => this.RaiseAndSetIfChanged(ref _platform, value); }

    public string Format { get; init; } = "pkg";
    public string FormatLabel { get; init; } = "PKG";
    public bool IsFolder { get; init; }

    private string _contentId = "";
    public string ContentId
    {
        get => _contentId;
        set { this.RaiseAndSetIfChanged(ref _contentId, value); _searchHay = null; }
    }

    private string _titleId = "";
    public string TitleId { get => _titleId; set => this.RaiseAndSetIfChanged(ref _titleId, value); }

    private string _version = "";
    public string Version { get => _version; set => this.RaiseAndSetIfChanged(ref _version, value); }

    private string _digest = "";
    public string Digest { get => _digest; set => this.RaiseAndSetIfChanged(ref _digest, value); }

    private string _contentType = "";
    public string ContentType { get => _contentType; set => this.RaiseAndSetIfChanged(ref _contentType, value); }

    // Archive origin metadata (empty defaults for loose files).
    public string ArchivePath { get; init; } = "";
    public string ArchiveEntryKey { get; init; } = "";
    public string ArchiveFormat { get; init; } = ""; // "" | "zip" | "rar" | "7z"
    public string ArchiveBadgeLabel { get; init; } = ""; // "ZIP" | "ZIP • STORE" | "RAR" | "7Z" | "LOCKED"
    public bool IsArchived => !string.IsNullOrEmpty(ArchivePath);
    public bool IsArchiveCompressed { get; init; }
    public bool IsEncrypted { get; init; }
    public bool PasswordRequired { get; init; }

    private bool _isSolidDeferred;
    public bool IsSolidDeferred { get => _isSolidDeferred; set => this.RaiseAndSetIfChanged(ref _isSolidDeferred, value); }

    public IReadOnlyList<string>? ArchiveVolumes { get; init; }
    public string OriginTooltip { get; init; } = "";
    public string PhysicalPath => IsArchived ? ArchivePath : Path;
    public string DisplayFileName =>
        IsArchived && !string.IsNullOrEmpty(ArchiveEntryKey)
            ? System.IO.Path.GetFileName(ArchiveEntryKey)
            : System.IO.Path.GetFileName(PhysicalPath);

    private Bitmap? _cover;
    public Bitmap? Cover { get => _cover; set => this.RaiseAndSetIfChanged(ref _cover, value); }

    private bool _hasCover;
    public bool HasCover
    {
        get => _hasCover;
        set
        {
            this.RaiseAndSetIfChanged(ref _hasCover, value);
            this.RaisePropertyChanged(nameof(NoCover));
        }
    }

    public bool NoCover => !HasCover;
    public byte[]? IconData { get; set; }

    private bool _isPs5;
    public bool IsPs5 { get => _isPs5; set => this.RaiseAndSetIfChanged(ref _isPs5, value); }

    private bool _isPs4;
    public bool IsPs4 { get => _isPs4; set => this.RaiseAndSetIfChanged(ref _isPs4, value); }

    private bool _isDlc;
    public bool IsDlc { get => _isDlc; set => this.RaiseAndSetIfChanged(ref _isDlc, value); }

    // Family linking: updates/DLCs of one title stay visibly together.
    private string _familyKey = "";
    public string FamilyKey
    {
        get => _familyKey;
        set { this.RaiseAndSetIfChanged(ref _familyKey, value); _searchHay = null; }
    }

    private string _role = "Game"; // Game | Patch | DLC | Image
    public string Role
    {
        get => _role;
        set
        {
            this.RaiseAndSetIfChanged(ref _role, value);
            this.RaisePropertyChanged(nameof(IsImage));
            this.RaisePropertyChanged(nameof(IsPatch));
            this.RaisePropertyChanged(nameof(ShowFamilyLinks));
        }
    }

    public bool IsImage => Role == "Image";
    public bool IsPatch => Role == "Patch";
    public int FamilyCount { get; set; }
    public bool HasFamily { get; set; }
    public string FamilyTip { get; set; } = "";
    public int UpdateCount { get; set; }
    public int DlcCount { get; set; }
    public bool HasUpdates => UpdateCount > 0;
    public bool HasDlcs => DlcCount > 0;
    /// <summary>Direct shortcuts on base-game cards into the Updates/DLC sections.</summary>
    public bool ShowFamilyLinks => Role == "Game" && (HasUpdates || HasDlcs);
    public string UpdateLinkLabel => UpdateCount == 1 ? "Update 1" : $"Updates {UpdateCount}";
    public string DlcLinkLabel => $"DLC {DlcCount}";
    /// <summary>Lowercased search haystack, built once (title+ids+file name).
    /// Filtering thousands of rows per keystroke must not re-lowercase.</summary>
    private string? _searchHay;
    public string SearchHay => _searchHay ??=
        (Title + "\n" + ContentId + "\n" + FamilyKey + "\n" + DisplayFileName + "\n" +
         System.IO.Path.GetFileName(PhysicalPath) + "\n" + ArchiveEntryKey).ToLowerInvariant();
    // Shape language: cards always rectangular; only the PS5 cover image is round.
    public CornerRadius CardRadius { get; init; }

    private CornerRadius _imageRadius;
    public CornerRadius ImageRadius { get => _imageRadius; set => this.RaiseAndSetIfChanged(ref _imageRadius, value); }

    private bool _isSelected;
    public bool IsSelected { get => _isSelected; set => this.RaiseAndSetIfChanged(ref _isSelected, value); }
}

public sealed class QueueItem : ReactiveObject
{
    public GameItem Game { get; init; } = null!;

    private string _state = "queued";
    public string State
    {
        get => _state;
        set
        {
            this.RaiseAndSetIfChanged(ref _state, value);
            this.RaisePropertyChanged(nameof(CanPause));
            this.RaisePropertyChanged(nameof(CanResend));
            this.RaisePropertyChanged(nameof(IsArchivePrep));
        }
    }

    public bool IsArchivePrep => State is "preparing" or "extracting";

    private double _percent;
    public double Percent { get => _percent; set => this.RaiseAndSetIfChanged(ref _percent, value); }

    private string _message = "";
    public string Message { get => _message; set => this.RaiseAndSetIfChanged(ref _message, value); }

    private string _speed = "";
    public string Speed { get => _speed; set => this.RaiseAndSetIfChanged(ref _speed, value); }

    private bool _canResume;
    public bool CanResume { get => _canResume; set { this.RaiseAndSetIfChanged(ref _canResume, value); this.RaisePropertyChanged(nameof(CanResend)); } }

    /// <summary>Full re-push of a failed row (fresh counter + new push).
    /// Resume instead continues the same URL from the last byte.</summary>
    public bool CanResend => CanResume && State == "failed";

    private bool _isPaused;
    public bool IsPaused
    {
        get => _isPaused;
        set { this.RaiseAndSetIfChanged(ref _isPaused, value); this.RaisePropertyChanged(nameof(PauseText)); }
    }

    private bool _isSent;
    /// <summary>Finished rows: green tint + pinned to the bottom of the queue.</summary>
    public bool IsSent { get => _isSent; set => this.RaiseAndSetIfChanged(ref _isSent, value); }

    private bool _canReorder;
    /// <summary>▲▼ handles: PS4 sequential mode only, never on finished rows.</summary>
    public bool CanReorder { get => _canReorder; set => this.RaiseAndSetIfChanged(ref _canReorder, value); }

    /// <summary>Pause button glyph: ⏸ while running, ▶ while paused.</summary>
    public string PauseText => IsPaused ? "▶" : "⏸";

    /// <summary>Pause only makes sense before the row is done.</summary>
    public bool CanPause => State is "queued" or "preparing" or "extracting" or "sending" or "copying";
}

/// <summary>One game folder in the DLC section (a base game and its DLC files).</summary>
public sealed class DlcFolderItem
{
    public string FamilyKey { get; init; } = "";
    public string Title { get; init; } = "";
    public string Meta { get; init; } = "";
    public string CountLabel { get; init; } = "";
    public Bitmap? Cover { get; init; }
    public bool HasCover => Cover != null;
    public bool NoCover => Cover == null;
    public int DlcCount { get; init; }
    public int UpdateCount { get; init; }
    public bool HasUpdates => UpdateCount > 0;
    public string UpdateLinkLabel => $"Updates {UpdateCount}";
}

public sealed class LibraryViewModel : ReactiveObject
{
    private string _psIp = "";
    public string PsIp { get => _psIp; set => this.RaiseAndSetIfChanged(ref _psIp, value); }

    private string _pcIp = "";
    public string PcIp { get => _pcIp; set => this.RaiseAndSetIfChanged(ref _pcIp, value); }

    private string _remoteDir = "/data/homebrew";
    public string RemoteDir { get => _remoteDir; set => this.RaiseAndSetIfChanged(ref _remoteDir, value); }

    private string _search = "";
    public string Search { get => _search; set => this.RaiseAndSetIfChanged(ref _search, value); }

    private bool _isFiltering;
    public bool IsFiltering { get => _isFiltering; set => this.RaiseAndSetIfChanged(ref _isFiltering, value); }

    private string _filterLabel = "";
    public string FilterLabel { get => _filterLabel; set => this.RaiseAndSetIfChanged(ref _filterLabel, value); }

    private string _platformFilter = "All";
    public string PlatformFilter { get => _platformFilter; set => this.RaiseAndSetIfChanged(ref _platformFilter, value); }

    private string _sortMode = "Name";
    public string SortMode { get => _sortMode; set => this.RaiseAndSetIfChanged(ref _sortMode, value); }

    private string _category = "All";
    public string Category { get => _category; set => this.RaiseAndSetIfChanged(ref _category, value); }

    private bool _showDlcFolders;
    public bool ShowDlcFolders { get => _showDlcFolders; set => this.RaiseAndSetIfChanged(ref _showDlcFolders, value); }

    private bool _showDrill;
    public bool ShowDrill { get => _showDrill; set => this.RaiseAndSetIfChanged(ref _showDrill, value); }

    private string _drillLabel = "";
    public string DrillLabel { get => _drillLabel; set => this.RaiseAndSetIfChanged(ref _drillLabel, value); }

    private bool _sequentialMode;
    public bool SequentialMode { get => _sequentialMode; set => this.RaiseAndSetIfChanged(ref _sequentialMode, value); }

    private string _status = "Ready.";
    public string Status { get => _status; set => this.RaiseAndSetIfChanged(ref _status, value); }

    private string _testResult = "";
    public string TestResult { get => _testResult; set => this.RaiseAndSetIfChanged(ref _testResult, value); }

    private double _totalProgress;
    public double TotalProgress { get => _totalProgress; set => this.RaiseAndSetIfChanged(ref _totalProgress, value); }

    private bool _isBusy;
    public bool IsBusy { get => _isBusy; set => this.RaiseAndSetIfChanged(ref _isBusy, value); }

    private bool _isSending;
    public bool IsSending { get => _isSending; set => this.RaiseAndSetIfChanged(ref _isSending, value); }

    private string _gamesLabel = "No games yet — press Scan drives… (or + Add folder), pick games, then Send PKG.";
    public string GamesLabel { get => _gamesLabel; set => this.RaiseAndSetIfChanged(ref _gamesLabel, value); }

    private string _queueLabel = "Queue is empty";
    public string QueueLabel { get => _queueLabel; set => this.RaiseAndSetIfChanged(ref _queueLabel, value); }

    private string _etaText = "";
    public string EtaText { get => _etaText; set => this.RaiseAndSetIfChanged(ref _etaText, value); }

    private string _speedText = "";
    public string SpeedText { get => _speedText; set => this.RaiseAndSetIfChanged(ref _speedText, value); }

    public ObservableCollection<GameItem> Games { get; } = new();
    public ObservableCollection<DlcFolderItem> DlcFolders { get; } = new();
    public ObservableCollection<QueueItem> Queue { get; } = new();
    public ObservableCollection<string> PcIps { get; } = new();
}
