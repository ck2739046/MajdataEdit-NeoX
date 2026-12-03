using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.PropertyGrid.Services;
using Avalonia.Threading;
using AvaloniaEdit.Document;
using Cimai;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Controls;
using Dock.Serializer.SystemTextJson;
using MajdataEdit_NeoX.Base;
using MajdataEdit_NeoX.Input;
using MajdataEdit_NeoX.Lang;
using MajdataEdit_NeoX.Managers;
using MajdataEdit_NeoX.Models.Connection;
using MajdataEdit_NeoX.Models.Fumen;
using MajdataEdit_NeoX.Models.IO;
using MajdataEdit_NeoX.Models.Plugin;
using MajdataEdit_NeoX.Models.Setting;
using MajdataEdit_NeoX.Models.Track;
using MajdataEdit_NeoX.Services;
using MajdataEdit_NeoX.Services.FileDialog;
using MajdataEdit_NeoX.Types;
using MajSimai.Diagnostics;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;

namespace MajdataEdit_NeoX.ViewModels;

public partial class MainViewModel : ViewModelBase, IAsyncDisposable
{
    // Design
    public MainViewModel() : this(new AvaloniaFileDialogService(() => null)) { }

    // 组合根注入
    private readonly IFileDialogService _fileDialog;
    // 初始化时注入
    public IEditorService? Editor { get; set; }
    public MainViewModel(IFileDialogService fileDialog)
    {
        _fileDialog = fileDialog;

        LoadSettings();
        LocalizationService.Default.SelectCulture(Language.ToCultureName());

        _player = new PlayerConnection(Settings.EditSetting.PlayerIps);
        _player.OnConnectedChanged += connected =>
        {
            _pushedChart = false;
            _pushedSetting = false;
            _pushedLoaded = false;
            OnPropertyChanged(nameof(IsConnected));
            OnPropertyChanged(nameof(ActiveConnectionCount));
            _ = SynchronizeConnectedPlayersAsync();
        };

        _chartEditStore = new(MajEnv.DatabaseFile);
        _autoSave = new AutoSaveManager(
            new AutoSaveStore(MajEnv.DatabaseFile),
            () => _chartFolder,
            () => Maidata is { } editing ? MaidataFile.Deparse(editing) : null,
            () => Settings.EditSetting);

        // 会话标记：先把本次标脏，同时拿到「上次没正常退出」的证据。
        // 读不懂（库打不开 / 权限）时当作正常退出，宁可少提示一次，不要每次开机都弹。
        _session = new SessionStore(MajEnv.DatabaseFile);
        _session = new SessionStore(MajEnv.DatabaseFile);
        _interruptedSessionStart = Avalonia.Controls.Design.IsDesignMode ? null : _session.Begin();

        _pluginsMng = new();
        _pluginsMng.OnPluginsChanged += () =>
        {
            OnPropertyChanged(nameof(Plugins));
            RebuildPluginShortcuts();
        };

        RegisterShortcuts();

        _timelineTimer.Tick += (_, _) =>
        {
            if (!_player.IsConnected) return;
            if (_viewState is not ViewStatus.Playing) return;
            PlayheadTime = NextPlayingTime();
        };
        _timelineTimer.Start();

        Factory = new MainDockFactory(this);
        Layout = LoadLayout() ?? Factory.CreateLayout()!;
        Factory.InitLayout(Layout);

        InitializeHachimiDxIpc();
    }

    // 子VM

    /// <summary>恢复面板 VM 的装配点（视图附加到树之后调用）。</summary>
    public RecoverViewModel CreateRecoverViewModel() =>
        new(_autoSave.Store,
            () => _chartFolder,
            _fileDialog.FindFolderAsync,
            // 恢复/打开都会换掉当前谱面：先过一遍未保存确认。用户取消时返回 true，
            // 免得恢复面板把「取消」当成失败报出来（此时文件可能已经写过）。
            async chart => !await ConfirmLeaveChartAsync() || await OpenChartAsync(chart.Folder),
            () => _autoSave.Suppress());



    #region Layout

    public MainDockFactory Factory { get; } = null!;
    private IRootDock _layout = null!;
    public IRootDock Layout
    {
        get => _layout;
        set
        {
            if (ReferenceEquals(_layout, value)) return;
            _layout = value;
            OnPropertyChanged(nameof(Layout));
        }
    }

    private void SaveLayout()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MajEnv.LayoutFile)!);
            using var stream = File.Create(MajEnv.LayoutFile);
            new DockSerializer().Save(stream, Layout);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to save dock layout: {ex.Message}");
        }
    }

    private IRootDock? LoadLayout()
    {
        if (!File.Exists(MajEnv.LayoutFile)) return null;

        try
        {
            using var stream = File.OpenRead(MajEnv.LayoutFile);
            return new DockSerializer().Load<IRootDock?>(stream);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to load dock layout: {ex.Message}");
            return null;
        }
    }

    #endregion



    #region 设置

    // 全局唯一，不要直接修改内部项，用转发的property修改
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Language))]
    [NotifyPropertyChangedFor(nameof(FontSize))]
    [NotifyPropertyChangedFor(nameof(WaveAnimated))]
    [NotifyPropertyChangedFor(nameof(WordWrap))]
    [NotifyPropertyChangedFor(nameof(BackgroundImagePath))]
    public partial MajSetting Settings { get; set; } = new();

    /// <summary>
    /// 设置文件的序列化选项：缩进排版，枚举写成数字（与既有 Settings.json 保持一致）。
    /// </summary>
    private static readonly JsonSerializerOptions SettingsJsonOptions = new()
    {
        WriteIndented = true,
    };

    public void LoadSettings()
    {
        try
        {
            if (File.Exists(MajEnv.SettingsFile))
            {
                var json = File.ReadAllText(MajEnv.SettingsFile);
                // 集合属性（List<string>）要整体替换而不是往默认实例里追加，
                // 这里靠 MajSetting 上的 [JsonObjectCreationHandling(Replace)] 保证。
                Settings = JsonSerializer.Deserialize<MajSetting>(json, SettingsJsonOptions) ?? new();
            }
            else
            {
                Settings = new MajSetting();
                SaveSettings(); // Save defaults
            }
        }
        catch (Exception ex)
        {
            // If load fails, use defaults
            Console.WriteLine($"Failed to load settings: {ex.Message}");
            Settings = new MajSetting();
        }
    }

    public void SaveSettings()
    {
        try
        {
            if (Settings == null)
                return;

            var directory = Path.GetDirectoryName(MajEnv.SettingsFile);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var json = JsonSerializer.Serialize(Settings, SettingsJsonOptions);
            File.WriteAllText(MajEnv.SettingsFile, json);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to save settings: {ex.Message}");
            throw;
        }
    }

    private static readonly HashSet<string> ViewSettingPropertyNames = typeof(MajViewSetting).GetProperties().Select(o => o.Name).ToHashSet();
    private static readonly HashSet<string> VolumeSettingPropertyNames = typeof(MajVolumeSetting).GetProperties().Select(o => o.Name).ToHashSet();
    // PropertyGrid 修改设置时，通过此入口提醒设置变更。
    [RelayCommand]
    public void NotifySettingsChanged(string settingName)
    {
        switch (settingName)
        {
            case nameof(MajSetting.EditSetting.PlayerIps):
                _ = _player.SetPlayersAsync(Settings.EditSetting.PlayerIps);
                break;
            case nameof(MajSetting.EditSetting.Language):
                LocalizationService.Default.SelectCulture(Language.ToCultureName());
                OnPropertyChanged(nameof(TapSpeedText));
                OnPropertyChanged(nameof(TouchSpeedText));
                break;
            case nameof(MajSetting.EditSetting.AutoSaveEnabled):
            case nameof(MajSetting.EditSetting.AutoSaveDebounceSeconds):
            case nameof(MajSetting.EditSetting.AutoSaveKeep):
                _autoSave.ApplySettings();
                break;
        }
        if (ViewSettingPropertyNames.Contains(settingName) ||
            VolumeSettingPropertyNames.Contains(settingName))
        {
            _pushedSetting = false;
            _ = EnsurePlayableAsync();
        }

        if (settingName is nameof(MajViewSetting.TapSpeed))
            OnPropertyChanged(nameof(TapSpeedText));
        else if (settingName is nameof(MajViewSetting.TouchSpeed))
            OnPropertyChanged(nameof(TouchSpeedText));

        OnPropertyChanged(settingName);
        SaveSettings();
    }

    // 模板代码，对设置项进行展开和提醒

    public UiLanguage Language
    {
        get => Settings.EditSetting.Language;
        set
        {
            if (Settings.EditSetting.Language.Equals(value))
                return;

            Settings.EditSetting.Language = value;
            OnPropertyChanged(nameof(Language));
        }
    }

    public float FontSize
    {
        get => Settings.EditSetting.FontSize;
        set
        {
            if (Settings.EditSetting.FontSize.Equals(value))
                return;

            Settings.EditSetting.FontSize = value;
            OnPropertyChanged(nameof(FontSize));
        }
    }

    public bool WaveAnimated
    {
        get => Settings.EditSetting.WaveAnimated;
        set
        {
            if (Settings.EditSetting.WaveAnimated.Equals(value))
                return;

            Settings.EditSetting.WaveAnimated = value;
            OnPropertyChanged(nameof(WaveAnimated));
        }
    }

    public bool WordWrap
    {
        get => Settings.EditSetting.WordWrap;
        set
        {
            if (Settings.EditSetting.WordWrap.Equals(value))
                return;

            Settings.EditSetting.WordWrap = value;
            OnPropertyChanged(nameof(WordWrap));
        }
    }

    public string BackgroundImagePath
    {
        get => Settings.EditSetting.BackgroundImagePath;
        set
        {
            if (Settings.EditSetting.BackgroundImagePath.Equals(value))
                return;

            Settings.EditSetting.BackgroundImagePath = value;
            OnPropertyChanged(nameof(BackgroundImagePath));
        }
    }
    public double BackgroundImageOpacity
    {
        get => Settings.EditSetting.BackgroundImageOpacity;
        set
        {
            if (Settings.EditSetting.BackgroundImageOpacity.Equals(value))
                return;

            Settings.EditSetting.BackgroundImageOpacity = value;
            OnPropertyChanged(nameof(BackgroundImageOpacity));
        }
    }
    public double BackgroundBlurRadius
    {
        get => Settings.EditSetting.BackgroundBlurRadius;
        set
        {
            if (Settings.EditSetting.BackgroundBlurRadius.Equals(value))
                return;

            Settings.EditSetting.BackgroundBlurRadius = value;
            OnPropertyChanged(nameof(BackgroundBlurRadius));
        }
    }
    public double BackgroundOffsetX
    {
        get => Settings.EditSetting.BackgroundOffsetX;
        set
        {
            if (Settings.EditSetting.BackgroundOffsetX.Equals(value))
                return;

            Settings.EditSetting.BackgroundOffsetX = value;
            OnPropertyChanged(nameof(BackgroundOffsetX));
        }
    }
    public double BackgroundOffsetY
    {
        get => Settings.EditSetting.BackgroundOffsetY;
        set
        {
            if (Settings.EditSetting.BackgroundOffsetY.Equals(value))
                return;

            Settings.EditSetting.BackgroundOffsetY = value;
            OnPropertyChanged(nameof(BackgroundOffsetY));
        }
    }
    public Stretch BackgroundStretch
    {
        get => Settings.EditSetting.BackgroundStretch;
        set
        {
            if (Settings.EditSetting.BackgroundStretch.Equals(value))
                return;

            Settings.EditSetting.BackgroundStretch = value;
            OnPropertyChanged(nameof(BackgroundStretch));
        }
    }

    // Inspector 里显示的流速文本：标签随语言走，数值固定两位小数。
    public string TapSpeedText =>
        $"{LocalizationService.Default[LangKeys.Gui_TapSpeed]}{Settings.ViewSetting.TapSpeed:0.00}";

    public string TouchSpeedText =>
        $"{LocalizationService.Default[LangKeys.Gui_TouchSpeed]}{Settings.ViewSetting.TouchSpeed:0.00}";

    #endregion

    #region 文件

    [ObservableProperty]
    // 文件变化刷新
    [NotifyPropertyChangedFor(nameof(Title))]
    [NotifyPropertyChangedFor(nameof(WindowTitle))] // Title与WindowTitle绑定
    [NotifyPropertyChangedFor(nameof(Artist))]
    [NotifyPropertyChangedFor(nameof(FinalDesigner))]
    [NotifyPropertyChangedFor(nameof(Offset))]
    [NotifyPropertyChangedFor(nameof(PvOffset))]
    [NotifyPropertyChangedFor(nameof(Level))]
    [NotifyPropertyChangedFor(nameof(Designer))]
    [NotifyPropertyChangedFor(nameof(Fumen))]
    [NotifyPropertyChangedFor(nameof(Chart))]
    public partial MaidataFile? Maidata { get; private set; }
    partial void OnMaidataChanged(MaidataFile? oldValue, MaidataFile? newValue)
    {
        oldValue?.PropertyChanged -= Maidata_PropertyChanged;
        newValue?.PropertyChanged += Maidata_PropertyChanged;
        if (newValue is not null && _chartFolder is not null)
            LoadChartEditRecord(_chartFolder.SessionKey);
        _ = ParseAsync();
    }
    private void Maidata_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        // 内部修改刷新
        switch (e.PropertyName)
        {
            case nameof(MaidataFile.Title):
                OnPropertyChanged(nameof(Title));
                OnPropertyChanged(nameof(WindowTitle)); // Title与WindowTitle绑定
                break;
            case nameof(MaidataFile.Artist):
                OnPropertyChanged(nameof(Artist));
                break;
            case nameof(MaidataFile.Designer):
                OnPropertyChanged(nameof(FinalDesigner));
                break;
            case nameof(MaidataFile.Offset):
                OnPropertyChanged(nameof(Offset));
                break;
            case nameof(MaidataFile.Levels):
                OnPropertyChanged(nameof(Level));
                break;
            case nameof(MaidataFile.Designers):
                OnPropertyChanged(nameof(Designer));
                break;
            case nameof(MaidataFile.Fumens):
                OnPropertyChanged(nameof(Fumen));
                break;
            case nameof(MaidataFile.Charts):
                OnPropertyChanged(nameof(Chart));
                break;
            case nameof(MaidataFile.Commands):
                // command 也是 SimaiRequest 的内容；变更后必须重新推送。
                _pushedChart = false;
                OnPropertyChanged(nameof(PvOffset));
                break;
            case nameof(MaidataFile.IsDirty):
                OnPropertyChanged(nameof(WindowTitle)); // Title与IsDirty绑定
                break;
            default:
                break;
        }

        // 每一笔改动都给自动保存重新起搏。
        if (Maidata?.IsDirty == true) _autoSave.NotifyEdited();

        // 虽然有防抖但还是自己限一下
        if (e.PropertyName is not (nameof(MaidataFile.Charts) or nameof(MaidataFile.IsDirty)))
            _ = DebouncedMaidataChanged();
    }
    private async Task DebouncedMaidataChanged()
    {
        var parsed = false;
        if (Fumen.Length < 20000)
        {
            _ = ParseAsync();
            parsed = true;
        }
        _debouncedMaidataChangedCts?.Cancel();
        _debouncedMaidataChangedCts?.Dispose();

        _debouncedMaidataChangedCts = new();
        try
        {
            await Task.Delay(250, _debouncedMaidataChangedCts.Token);
            if (_debouncedMaidataChangedCts.IsCancellationRequested) return;

            if (!parsed) _ = ParseAsync();
            Diagnostics = SimaiSyntaxChecker.CheckChart(Fumen.AsSpan());
            Signatures = FumenHelper.ParseSignature(Fumen.AsSpan());
        }
        catch (TaskCanceledException) { }
        catch (OperationCanceledException) { }
    }

    // ========编辑态========
    [ObservableProperty]
    // 切换难度刷新
    [NotifyPropertyChangedFor(nameof(Level))]
    [NotifyPropertyChangedFor(nameof(Designer))]
    [NotifyPropertyChangedFor(nameof(Fumen))]
    [NotifyPropertyChangedFor(nameof(Chart))]
    public partial int SelectedDifficulty { get; set; }
    partial void OnSelectedDifficultyChanged(int value) => _ = ParseAsync();

    // 此处对参数进行展开，语义统一，也方便绑定。
    // 不需要OnPropertyChanged，Maidata_PropertyChanged内已经处理。

    public string Title
    {
        get => Maidata?.Title ?? string.Empty;
        set => Maidata?.Title = value;
    }
    public string Artist
    {
        get => Maidata?.Artist ?? string.Empty;
        set => Maidata?.Artist = value;
    }
    public string FinalDesigner
    {
        get => Maidata?.Designer ?? string.Empty;
        set => Maidata?.Designer = value;
    }
    public float Offset
    {
        get => Maidata?.Offset ?? 0f;
        set => Maidata?.Offset = value;
    }

    /// <summary>PV 相对音频的偏移（秒）；随谱面 command 一起推给播放器。</summary>
    public float PvOffset
    {
        get => Maidata?.PvOffset ?? 0f;
        set
        {
            if (Maidata is null) return;
            if (Math.Abs(Maidata.PvOffset - value) < 1e-6f) return;

            Maidata.PvOffset = value;
        }
    }

    public string Level
    {
        get => Maidata?.Levels[SelectedDifficulty] ?? string.Empty;
        set => Maidata?.Levels[SelectedDifficulty] = value;
    }
    public string Designer
    {
        get => Maidata?.Designers[SelectedDifficulty] ?? string.Empty;
        set => Maidata?.Designers[SelectedDifficulty] = value;
    }
    public string Fumen
    {
        get => Maidata?.Fumens[SelectedDifficulty] ?? string.Empty;
        set => Maidata?.Fumens[SelectedDifficulty] = value;
    }
    public SimaiChart? Chart
    {
        get => Maidata is { } m ? m.Charts[SelectedDifficulty] : null;
    }


    // ======外围（一般来说跟着Maidata一起变化）

    private ChartFolder? _chartFolder;

    [ObservableProperty]
    public partial TrackInfo? TrackInfo { get; private set; }

    [ObservableProperty]
    public partial Bitmap? Cover { get; private set; }

    [ObservableProperty]
    public partial IReadOnlyList<SimaiDiagnostic> Diagnostics { get; private set; } = [];

    [ObservableProperty]
    public partial List<Signature> Signatures { get; private set; } = [];



    /// <summary>
    /// 打开、接管并加载一个谱面目录（<c>maidata.txt</c> + <c>track</c> + <c>bg</c>/<c>pv</c>）。
    /// 新建、打开、重载与自动保存恢复都走这一条路径：切目录、读谱面、推资源、连播放器加载。
    /// </summary>
    /// <param name="newChart">
    /// 新建谱面：目录里还没有 <c>maidata.txt</c> 时就地建空文件并给一张空白谱面；
    /// 目录里已经有的时候先提示一声，然后照常打开它。
    /// </param>
    /// <param name="maidataName">maidata 文件名；null 用 <c>maidata.txt</c>。</param>
    /// <param name="trackName">track 文件名；null 按 <c>track.mp3/ogg</c> 扫描。</param>
    /// <param name="videoName">pv 文件名；null 按 <c>pv.*</c>/<c>bg.mp4</c> 扫描，空串表示没有 pv。</param>
    /// <returns>目录里没有 track 时返回 <c>false</c>，且不改动当前已打开的谱面。</returns>
    private async Task<bool> OpenChartAsync(
        IStorageFolder folder,
        bool newChart = false,
        string? maidataName = null,
        string? trackName = null,
        string? videoName = null)
    {
        var hasMaidata = await HasMaidataAsync(folder, maidataName ?? ChartFolder.MaidataName);
        var blank = newChart && !hasMaidata;

        var chart = await ChartFolder.OpenAsync(
            folder,
            createMaidata: blank,
            maidataName: maidataName,
            trackName: trackName,
            videoName: videoName);
        if (chart is null) return false;

        // 想新建但目录里已经有一份：不覆盖，提示一声后按打开处理。
        if (newChart && hasMaidata)
        {
            await InfoAsync(LangKeys.Msg_MaidataAlreadyExist);
        }

        // 离开当前谱面前先把没落盘的改动存成快照。
        await _autoSave.FlushAndSuspendAsync();
        SaveChartEditRecord();
        _chartFolder = chart;
        _recordedChartPath = null;
        _chartEditTimer.Reset();

        Maidata = blank
            ? MaidataFile.New()
            : MaidataFile.Parse(await chart.ReadMaidataAsync());

        await UpdateResourcesAsync();
        await LoadAsync();
        return true;
    }

    /// <summary>目录里是否已经有指定名字的 maidata 文件。</summary>
    private static async Task<bool> HasMaidataAsync(IStorageFolder folder, string maidataName)
    {
        try
        {
            return await folder.GetFileAsync(maidataName) is not null;
        }
        catch
        {
            return false;
        }
    }


    private async Task UpdateResourcesAsync()
    {
        TrackInfo = await ReadTrackInfoAsync(_chartFolder?.Track);
        Cover = await ReadCoverAsync(_chartFolder?.Cover);
    }


    // 音频读进内存再处理：
    private static async Task<TrackInfo?> ReadTrackInfoAsync(IStorageFile? file)
    {
        if (file is null) return null;

        var data = await ReadAllBytesAsync(file);
        try
        {
            return await Task.Run(() => TrackReader.ReadTrack(data.ToArray()));
        }
        catch { return null; /* 吞了 */ }
    }
    private static async Task<Bitmap?> ReadCoverAsync(IStorageFile? file)
    {
        if (file is null) return null;

        var stream = await file.OpenReadAsync();
        return new Bitmap(stream);
    }

    private static async Task<MemoryStream> ReadAllBytesAsync(IStorageFile file)
    {
        await using var stream = await file.OpenReadAsync();
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer);
        return buffer;
    }

    /// <summary>
    /// 把当前的 track/bg/pv 推给播放器。播放器侧要的是它自己能打开的路径，
    /// 因此这里取存储项的 <see cref="IStorageItem.Path"/> 的本地路径；
    /// 拿不到（Android 的 <c>content://</c>、Browser 沙箱）时传空串，
    /// 这是协议约定的「该字段无法提供」的表达方式。
    /// </summary>
    private async Task PushResourcesToPlayerAsync()
    {
        if (!_player.IsConnected) return;
        if (_chartFolder is not { Track: not null } folder) return;

        _pushedLoaded = await _player.FilesAsync(
            folder.TrackLocalPath ?? string.Empty,
            folder.CoverLocalPath ?? string.Empty,
            folder.VideoLocalPath ?? string.Empty);
    }



    private void LoadChartEditRecord(string chartKey)
    {
        var record = _chartEditStore.GetRecord(chartKey);
        _recordedChartPath = chartKey;
        SelectedDifficulty = record?.SelectedDifficulty ?? 0;
        PlayheadTime = record?.TrackTime ?? 0;
        _chartEditTimer.LoadAccumulated(record?.TotalEditDuration ?? TimeSpan.Zero);
        _chartEditTimer.Start();
    }

    private void SaveChartEditRecord()
    {
        if (_recordedChartPath is null) return;

        _chartEditTimer.Pause();
        _chartEditStore.UpsertRecord(new ChartEditRecord(
            SelectedDifficulty,
            PlayheadTime,
            _chartEditTimer.Elapsed,
            _recordedChartPath));
    }

    #endregion



    // ========临时态========

    // 窗口

    public string WindowTitle
    {
        get
        {
            if (Maidata is null)
                return "MajdataEdit-NeoX";
            else
            {
                if (Maidata.IsDirty)
                    return $"{Maidata.Title}*";
                else
                    return $"{Maidata.Title}";
            }
        }
    }


    // 播放/UI

    [ObservableProperty] public partial int CaretOffset { get; set; }
    [ObservableProperty] public partial double CaretTime { get; set; }
    [ObservableProperty] public partial int CaretCombo { get; set; }
    [ObservableProperty] public partial double PlayheadTime { get; set; }

    [ObservableProperty] public partial float PlaybackSpeed { get; set; } = 1f;
    [ObservableProperty] public partial bool IsFollowCursor { get; set; }


    [ObservableProperty] public partial float ZoomLevel { get; set; } = 1f;



    // 连接

    private CancellationTokenSource? _debouncedMaidataChangedCts;

    // 变化通知在构造函数 _player.OnConnectedChanged
    // 因为直接绑的 _client.State，没法 Observable
    public bool IsConnected => _player.IsConnected;
    public int ActiveConnectionCount => _player.ActiveConnectionCount;

    private readonly PlayerConnection _player;
    // 播放态由编辑器自己的命令结果驱动（命令会等到播放器响应），不再从连接层回调。
    private ViewStatus _viewState = ViewStatus.Idle;

    private bool _pushedChart; // 在任一对谱面的更改后，有至少一次谱面解析（断连/播放中会暂时跳过，待连接且空闲后补推）
    private bool _pushedSetting; // 在任一连接完成之后，有至少一次settings提交
    private bool _pushedLoaded; // 在任一连接完成之后，有至少一次Files请求
    private readonly SemaphoreSlim _syncGate = new(1, 1);

    private readonly Stopwatch _timelineClock = new();
    private double _timelineOrigin;
    private float _timelineSpeed = 1f;
    private readonly PlayheadSync _playheadSync = new(MajEnv.PlayheadShmName);
    // 常驻 UI 时钟：非播放状态的 tick 直接跳过，因此不需要启停控制和跨线程取消那套机器。
    private readonly DispatcherTimer _timelineTimer = new() { Interval = TimeSpan.FromMilliseconds(16.666667f) };
    private double? _lastPlayTime; // 供Stop进行回退
    private bool _resettingToStart;

    // 编辑记录（editor.db 的 ChartEditRecords 表）：上次停在哪个难度、播放头在哪
    private readonly ChartEditStore _chartEditStore;
    private readonly ChartEditTimer _chartEditTimer = new();
    private string? _recordedChartPath;

    // 自动保存（防抖写入 editor.db 的 AutoSaves 表）
    private readonly AutoSaveManager _autoSave;

    // 会话标记（editor.db 的 AppSession 表）：用来判断上次是否正常退出
    private readonly SessionStore _session;
    private readonly long? _interruptedSessionStart;
    private bool _crashPrompted;

    // 自更新（Velopack）
    private readonly UpdaterManager _updater = new();
    private bool _updateRunning;


    // Plugins
    private readonly PluginManager _pluginsMng;
    public IReadOnlyList<LuaPlugin> Plugins => _pluginsMng.Plugins;


    private bool _disposed;


    #region Commands - 窗口

    // 选择谱面用的过滤器。Android 的选择器只认 MIME，见 FileDialogFilter。
    private static readonly FileDialogFilter[] TrackFileFilter =
        [new FileDialogFilter("Track Files", ["track.mp3", "track.ogg"], ["audio/mpeg", "audio/ogg"])];
    private static readonly FileDialogFilter[] MaidataFileFilter =
        [new FileDialogFilter("Majdata Files", ["maidata.txt"], ["text/plain"])];

    /// <summary>
    /// 平台是否可靠支持"选中文件 → 取它的父目录"。
    ///
    /// Android 的 <c>content://</c> 上 <c>GetParentAsync</c> 会返回
    /// <c>file:///document/…</c> 这种文件系统里不存在的目录（枚举时
    /// <c>DocumentsContract.GetTreeDocumentId</c> 直接抛异常），Browser 的实现恒返回
    /// <c>null</c>，两者都改成让用户直接选目录。桌面与 iOS 保持选文件。
    /// 可写，方便测试/诊断强制走某一条分支。
    /// </summary>
    public static bool PreferFolderPicker { get; set; } =
        OperatingSystem.IsAndroid() || OperatingSystem.IsBrowser();

    /// <summary>
    /// 选一个谱面目录：支持父目录的平台由所选文件换算，其余平台直接选目录。
    /// 用户取消返回 <c>null</c>；换算不出目录时提示后返回 <c>null</c>。
    /// </summary>
    private async Task<IStorageFolder?> PickChartFolderAsync(string title, IReadOnlyList<FileDialogFilter> filters)
    {
        if (PreferFolderPicker)
            return await _fileDialog.OpenFolderAsync(title);

        var file = await _fileDialog.OpenFileAsync(title, filters);
        if (file is null) return null;

        var folder = await file.GetParentAsync();
        if (folder is null)
            await ErrorAsync(LangKeys.Gui_NoParentFolder);
        return folder;
    }

    [RelayCommand]
    public async Task NewFileAsync()
    {
        // 谱面 = track 所在的目录。目录里还没有 maidata.txt 时就地建一个空文件；
        // 已经有了就提示一声，转而按打开处理。
        var folder = await PickChartFolderAsync(LocalizationService.Default[LangKeys.Gui_Open], TrackFileFilter);
        if (folder is null) return;
        if (!await ConfirmLeaveChartAsync()) return;

        if (!await OpenChartAsync(folder, newChart: true))
            await ErrorAsync(LangKeys.Gui_NoTrackFile);
    }
    [RelayCommand]
    public async Task OpenFileAsync()
    {
        var folder = await PickChartFolderAsync(LocalizationService.Default[LangKeys.Gui_Open], MaidataFileFilter);
        if (folder is null) return;
        if (!await ConfirmLeaveChartAsync()) return;

        if (!await OpenChartAsync(folder))
            await ErrorAsync(LangKeys.Gui_NoTrackFile);
    }
    [RelayCommand]
    public async Task SaveFileAsync()
    {
        if (_chartFolder is null) return;
        if (Maidata is null) return;

        var text = MaidataFile.Deparse(Maidata);
        await _chartFolder.WriteMaidataAsync(text);
        Maidata.MarkAsSaved();
        // 保存后顺手把脏清掉流程交给自动保存这一侧收尾。
        await _autoSave.FlushAndSuspendAsync();
    }

    [RelayCommand]
    public async Task ReloadFileAsync()
    {
        if (_chartFolder is null) return;
        if (!await ConfirmLeaveChartAsync()) return;

        // OpenChartAsync 内部会重新扫描目录，无需先 Refresh。
        // 带上当前谱面的文件名：HachimiDX 显式 load 过的 track/pv 重载时继续复用。
        await OpenChartAsync(
            _chartFolder.Folder,
            maidataName: _chartFolder.MaidataFileName,
            trackName: _chartFolder.ExplicitTrackName,
            videoName: _chartFolder.ExplicitVideoName);
    }


    /// <summary>
    /// 离开当前谱面（关窗、打开/新建、重载）前的一道闸：有未保存改动就问
    /// 「保存 / 不保存 / 取消」。
    /// </summary>
    /// <returns>
    /// <c>true</c> 表示可以继续（已经保存，或用户确认丢弃）；<c>false</c> 表示用户取消了本次操作，
    /// 调用方应原样留在当前谱面。
    /// </returns>
    public async Task<bool> ConfirmLeaveChartAsync()
    {
        // 没有打开的谱面、或改动已经落盘，都不用打扰。
        if (_chartFolder is null || Maidata is not { IsDirty: true }) return true;

        switch (await MessageBox.AskSaveAsync(
            LocalizationService.Default[LangKeys.Msg_ChartNotSaved],
            LocalizationService.Default[LangKeys.Gui_Warning]))
        {
            case SaveChoice.Save:
                await SaveFileAsync();
                return true;
            case SaveChoice.Discard:
                return true;
            default:
                return false;
        }
    }

    [RelayCommand]
    private async Task ImportBgCoverAsync(IStorageFile? source)
    {
        if (_chartFolder is null || source is null) return;

        await _chartFolder.ImportAsync(source, ChartMediaKind.Cover);
        await UpdateResourcesAsync();
        await PushResourcesToPlayerAsync();
    }

    [RelayCommand]
    private async Task ImportBgVideoAsync(IStorageFile? source)
    {
        if (_chartFolder is null || source is null) return;

        await _chartFolder.ImportAsync(source, ChartMediaKind.Video);
        await UpdateResourcesAsync();
        await PushResourcesToPlayerAsync();
    }



    [RelayCommand]
    public void OpenChartInfo()
    {
        Factory.FloatOrActivateTool<ChartInfoTool>();
    }
    [RelayCommand]
    public void OpenSettings()
    {
        Factory.FloatOrActivateTool<SettingsTool>();
    }
    [RelayCommand]
    public void OpenVolumeSettings()
    {
        Factory.FloatOrActivateTool<VolumeSettingsTool>();
    }
    [RelayCommand]
    public void OpenRecover()
    {
        Factory.FloatOrActivateTool<RecoverTool>();
    }

    /// <summary>
    /// 上次没走正常关闭流程时提示一次，并给一条直通恢复面板的路。
    /// 由视图在窗口/视图就绪后调用；没有可提示的内容时什么都不做。
    /// </summary>
    public async Task NotifyInterruptedExitAsync()
    {
        if (_crashPrompted) return;
        _crashPrompted = true;

        if (_interruptedSessionStart is not { } started) return;

        var proceed = await MessageBox.TryConfirmAsync(
            string.Format(
                LocalizationService.Default[LangKeys.Msg_InterruptedExit],
                SessionStore.FormatStartedTime(started)),
            LocalizationService.Default[LangKeys.Gui_Warning]);

        // 弹窗本身失败（没有可用宿主）就留着标记，下次启动还有机会问。
        // 用户点了「否」也算已知晓，置净——否则每次开机都要被问一遍。
        if (proceed is null) return;

        _session.End();

        if (proceed == true) OpenRecover();
    }

    /// <summary>崩溃路径上的同步抢救，见 <see cref="AutoSaveManager.FlushEmergency"/>。</summary>
    public void FlushEmergency() => _autoSave.FlushEmergency();

    [RelayCommand]
    public void OpenBpmTap()
    {
        Factory.FloatOrActivateTool<BpmTapTool>();
    }
    [RelayCommand]
    public void OpenShortcut()
    {
        Factory.FloatOrActivateTool<ShortcutTool>();
    }
    [RelayCommand]
    public void OpenAboutPage()
    {
        Factory.FloatOrActivateTool<AboutTool>();
    }
    [RelayCommand]
    public void OpenErrorList()
    {
        Factory.FloatOrActivateTool<ErrorListTool>();
    }

    /// <summary>
    /// 错误列表跳转：把光标挪到诊断位置并激活编辑器面板。
    /// 与编辑器共用 CaretOffset 双向绑定，这里只改值。
    /// </summary>
    [RelayCommand]
    public void GotoDiagnostic(SimaiDiagnostic? diagnostic)
    {
        if (diagnostic is null || Fumen.Length == 0) return;

        // 行列（1-based）换算成谱面偏移，算法与 FumenEditorView 一致
        var doc = new TextDocument(Fumen);
        if (diagnostic.Line >= 1 && diagnostic.Line <= doc.LineCount)
        {
            var line = doc.GetLineByNumber(diagnostic.Line);
            CaretOffset = line.Offset + Math.Clamp(diagnostic.Column, 1, line.Length + 1) - 1;
        }

        Factory.ActivateEditor();
    }






    [RelayCommand]
    public void ExecutePluginAction(PluginAction? action)
    {
        var input = Editor?.GetSelectedText();
        if (input == null) return;
        var result = action?.Transform.Invoke(input);
        if (result == null) return;
        Editor?.SetSelectedText(result);
    }

    [RelayCommand]
    public void IncreaseFontSize() => StepFontSize(+1);
    [RelayCommand]
    public void DecreaseFontSize() => StepFontSize(-1);
    private void StepFontSize(float delta)
    {
        FontSize = Math.Clamp(FontSize + delta, 6f, 72f);
        SaveSettings();
    }

    [RelayCommand]
    public void IncreasePlaybackSpeed() => StepPlaybackSpeed(+0.1f);
    [RelayCommand]
    public void DecreasePlaybackSpeed() => StepPlaybackSpeed(-0.1f);
    private void StepPlaybackSpeed(float delta)
    {
        var speed = MathF.Round((PlaybackSpeed + delta) * 10f) / 10f;
        PlaybackSpeed = Math.Clamp(speed, 0.1f, 4f);
    }

    /// <summary>Inspector 的流速文本用滚轮微调：±0.25/格，范围 0-20，与 Neo 一致。</summary>
    public void AdjustTapSpeed(int direction) => AdjustSpeed(direction, tap: true);
    public void AdjustTouchSpeed(int direction) => AdjustSpeed(direction, tap: false);
    private void AdjustSpeed(int direction, bool tap)
    {
        var delta = Math.Sign(direction) * 0.25f;
        if (delta == 0f) return;

        if (tap)
            Settings.ViewSetting.TapSpeed = Math.Clamp(Settings.ViewSetting.TapSpeed + delta, 0f, 20f);
        else
            Settings.ViewSetting.TouchSpeed = Math.Clamp(Settings.ViewSetting.TouchSpeed + delta, 0f, 20f);

        // 复用 PropertyGrid 的变更入口：保存 + 标脏 + 推送给播放器。
        NotifySettingsChanged(tap ? nameof(MajViewSetting.TapSpeed) : nameof(MajViewSetting.TouchSpeed));
    }


    private static Task ErrorAsync(string messageKey) =>
        MessageBox.ShowAsync(
            LocalizationService.Default[messageKey],
            LocalizationService.Default[LangKeys.Gui_Error],
            icon: MsBox.Avalonia.Enums.Icon.Error);
    private static Task InfoAsync(string messageKey) =>
        MessageBox.ShowAsync(
            LocalizationService.Default[messageKey],
            LocalizationService.Default[LangKeys.Gui_Info],
            icon: MsBox.Avalonia.Enums.Icon.Info);


    #region 快捷键

    // 插件动作的快捷键挂在独立 owner 下,插件重载时整批换掉,不影响内置快捷键。
    private readonly object _pluginShortcutOwner = new();

    /// <summary>
    /// 把 <see cref="ShortcutDefinitions"/> 里的内置快捷键注册进
    /// <see cref="InputManager"/>,由此获得与窗口/焦点无关的全局派发
    /// (主窗口、浮动窗口、焦点落在任意面板里都生效)。
    /// 撤销/重做是编辑器自身的局部快捷键,不在这里注册。
    /// </summary>
    private void RegisterShortcuts()
    {
        // 设计时/重建时可能重复进构造函数,先清掉本 vm 名下的旧注册。
        InputManager.Instance.Unregister(this);

        foreach (var def in ShortcutDefinitions.All)
        {
            // 带图标键的条目属于插件动作,由 RebuildPluginShortcuts 按实际插件注册。
            if (def.PluginIconKey is not null) continue;
            if (ResolveCommand(def.FunctionKey) is not { } command) continue;

            InputManager.Instance.Register(def.Gesture, command, owner: this);
        }

        RebuildPluginShortcuts();
    }

    /// <summary>快捷键键名 -> 命令。新增全局快捷键时在这里挂上命令即可。</summary>
    private ICommand? ResolveCommand(string functionKey) => functionKey switch
    {
        nameof(LangKeys.Gui_Save) => SaveFileCommand,

        nameof(LangKeys.Shortcut_PlayStop) => PlayStopCommand,
        nameof(LangKeys.Shortcut_PlayPause) => PlayPauseCommand,
        nameof(LangKeys.Shortcut_PlayIncludeOp) => PlayIncludeOpCommand,

        nameof(LangKeys.Shortcut_IncreaseFontSize) => IncreaseFontSizeCommand,
        nameof(LangKeys.Shortcut_DecreaseFontSize) => DecreaseFontSizeCommand,

        nameof(LangKeys.Shortcut_IncreasePlaybackSpeed) => IncreasePlaybackSpeedCommand,
        nameof(LangKeys.Shortcut_DecreasePlaybackSpeed) => DecreasePlaybackSpeedCommand,

        _ => null,
    };

    /// <summary>按当前插件列表重建插件动作快捷键(图标键 -> 快捷键)。</summary>
    private void RebuildPluginShortcuts()
    {
        InputManager.Instance.Unregister(_pluginShortcutOwner);

        foreach (var plugin in _pluginsMng.Plugins)
        {
            foreach (var action in plugin.Actions)
            {
                if (ShortcutDefinitions.ForPluginIcon(action.IconKey) is not { } def) continue;

                InputManager.Instance.Register(
                    def.Gesture,
                    ExecutePluginActionCommand,
                    action,
                    _pluginShortcutOwner);
            }
        }
    }

    #endregion

    #region 更新

    /// <summary>
    /// 启动时的静默检查：没更新、网络失败都不弹框，只在真发现新版本时问一句。
    /// 由窗口 <c>Opened</c> 调用（见 MainWindow.OnOpened），受「启动时检查更新」开关控制。
    /// </summary>
    public async Task AutoCheckUpdateAsync()
    {
        if (!Settings.EditSetting.AutoCheckUpdatesOnStartup) return;
        await RunUpdateCheckAsync(manual: false);
    }

    /// <summary>
    /// 菜单里的手动检查：每种结果都给回复，包括「已经最新」和失败原因。
    /// </summary>
    [RelayCommand]
    public Task CheckUpdateAsync() =>
        RunUpdateCheckAsync(manual: true);

    private async Task RunUpdateCheckAsync(bool manual)
    {
        // 启动检查与手动检查可能撞在一起，只让一遍走完。
        if (_updateRunning) return;
        if (!UpdaterManager.IsSupportedPlatform)
        {
            if (manual) await InfoAsync(LangKeys.Msg_UpdateUnsupportedPlatform);
            return;
        }
        if (!_updater.CanUpdate)
        {
            if (manual) await InfoAsync(LangKeys.Msg_UpdateNotInstalled);
            return;
        }

        _updateRunning = true;
        try
        {
            var target = await _updater.CheckAsync();
            if (target is null)
            {
                // 自动检查时别拿「已经最新」打扰用户。
                if (manual) await InfoAsync(LangKeys.Msg_NoNewVersion);
                return;
            }

            var confirmText = string.Format(
                LocalizationService.Default[LangKeys.Msg_NewVersionDetected],
                target.Version,
                _updater.CurrentVersion ?? MajEnv.MAJDATA_VERSION_STRING);
            if (_updater.IsPortable)
                confirmText += "\n\n" + LocalizationService.Default[LangKeys.Msg_UpdatePortableWarning];

            var confirm = await MessageBox.TryConfirmAsync(
                confirmText,
                LocalizationService.Default[LangKeys.Gui_Info]);
            // false = 用户点了「否」；null = 弹窗没弹出来，自动检查这次就先算了。
            if (confirm is false) return;
            if (confirm is null && !manual) return;

            if (target.NeedsDownload)
            {
                // 进度窗口、取消、关闭都由 MessageBox 托管；取消后直接停在这一版，
                // 包留个半截，下次检查重下一遍。进度按字节报，窗口拿 SizeBytes 当总量。
                await MessageBox.RunWithProgressAsync(
                    LocalizationService.Default[LangKeys.Gui_Info],
                    LocalizationService.Default[LangKeys.Msg_UpdateDownloading],
                    (report, cancel) => _updater.DownloadAsync(target, report, cancel),
                    target.SizeBytes,
                    ProgressViewModel.FormatBytes);
            }

            if (await MessageBox.TryConfirmAsync(
                    LocalizationService.Default[LangKeys.Msg_UpdateReadyRestart],
                    LocalizationService.Default[LangKeys.Gui_Info]) is true)
                await ApplyUpdateAsync(target);
        }
        catch (OperationCanceledException)
        {
            // 用户在进度窗口里取消的下载，不用当错误报。
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Updater] check: {ex}");
            // 启动检查失败不打扰；手动检查要说清是网络/接口的问题。
            if (manual) await ErrorAsync(LangKeys.Msg_CheckUpdateRequestFail);
        }
        finally
        {
            _updateRunning = false;
        }
    }

    /// <summary>
    /// 应用已下载的更新并重启。<c>ApplyUpdatesAndRestart</c> 会立刻接管退出流程，
    /// 所以先把该落的盘落完：有未保存改动先问「保存 / 不保存 / 取消」，
    /// 再强制刷一次自动保存（就算选「不保存」，快照也还在）。
    /// </summary>
    private async Task ApplyUpdateAsync(UpdateTarget target)
    {
        try
        {
            // 取消就留在当前版本，下次检查还能再装。
            if (Maidata is { IsDirty: true })
            {
                switch (await MessageBox.AskSaveAsync(
                    LocalizationService.Default[LangKeys.Msg_ChartNotSaved],
                    LocalizationService.Default[LangKeys.Gui_Warning]))
                {
                    case SaveChoice.Cancel:
                        return;
                    case SaveChoice.Save:
                        await SaveFileAsync();
                        break;
                }
            }

            await _autoSave.FlushAsync(force: true);
            SaveLayout();
            SaveChartEditRecord();
            _session.End();
            _updater.ApplyAndRestart(target);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[Updater] apply: {ex}");
            await MessageBox.ShowAsync(
                string.Format(LocalizationService.Default[LangKeys.Msg_UpdateApplyFailed], ex.Message),
                LocalizationService.Default[LangKeys.Gui_Error],
                icon: MsBox.Avalonia.Enums.Icon.Error);
        }
    }

    #endregion


    // 手动滑动时调用
    [RelayCommand]
    public async Task SeekPlayheadTime(double time)
    {
        PlayheadTime = time;
        MoveCaretToPlayhead(time);

        if (_viewState is ViewStatus.Playing)
            await PauseAsync(true);

        PlayheadTime = time;
        _playheadSync.TryWrite(time);
        BroadcastSeek(time);
    }

    #endregion



    #region Commands - 连接

    private async Task EnsurePlayableAsync()
    {
        if (!_pushedSetting)
        {
            // 播放器拒绝（或没回应）时不算推过，下次再试。
            _pushedSetting = await _player.OptionsAsync(Settings.ViewSetting, Settings.VolumeSetting);
        }
        if (!_pushedLoaded)
        {
            await PushResourcesToPlayerAsync();
        }
    }

    private async Task SynchronizeConnectedPlayersAsync()
    {
        await _syncGate.WaitAsync();
        try
        {
            // 没有 track 就没有可推的资源；路径拿不到不再是阻断条件，
            // FilesAsync 会用空串表达「该字段无法提供」。
            if (!_player.IsConnected || Maidata is null || _chartFolder?.Track is null)
                return;
            if (_viewState is ViewStatus.Playing or ViewStatus.Paused)
                return;

            await PushResourcesToPlayerAsync();
            await EnsurePlayableAsync();
            await ParseAsync();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[MainViewModel] player sync: {ex.Message}");
        }
        finally
        {
            _syncGate.Release();
        }
    }

    private async Task LoadAsync()
    {
        if (_chartFolder?.Track is null) return;
        if (!await _player.ConnectAsync()) return;
        await PushResourcesToPlayerAsync();
    }
    private async Task ParseAsync()
    {
        if (Maidata is null) return;
        if (!_player.IsConnected || _viewState is ViewStatus.Playing)
        {
            _pushedChart = false;
            return;
        }
        _pushedChart = true;
        var designer = string.IsNullOrEmpty(Maidata.Designers[SelectedDifficulty])
            ? Maidata.Designer
            : Maidata.Designers[SelectedDifficulty];
        var chartContent = Maidata.Fumens[SelectedDifficulty] ?? string.Empty;
        // 播放器只解析 content 里的 command 行，不读 maidata 头。
        if (Maidata.PvOffset != 0f)
            chartContent = $"&pv_offset={Maidata.PvOffset.ToString("R", CultureInfo.InvariantCulture)}\n{chartContent}";

        await _player.SimaiAsync(
            chartContent,
            Maidata.Offset,
            Maidata.Title,
            Maidata.Artist,
            designer,
            Maidata.Levels[SelectedDifficulty],
            SelectedDifficulty);
    }
    public async Task PlayAsync(PlaybackMode mode)
    {
        if (Maidata is null) return;
        if (!await _player.ConnectAsync()) return;

        _lastPlayTime = PlayheadTime;

        await EnsurePlayableAsync();
        // 谱面在断连/播放期间改过的话，这里补推一次解析。要在options之后
        if (!_pushedChart)
            await ParseAsync();

        if (await _player.PlayAsync(mode, PlayheadTime, PlaybackSpeed))
            EnterPlaying(mode);
        else
            _viewState = ViewStatus.Error;
    }
    /// <summary>
    /// 暂停/停止播放，两者在线格式上是同一个 Pause：停下后播放头回退到本段起点，
    /// 除非 <paramref name="keepCurrentPlayhead"/>（拖动播放头后的停顿要停在原地）。
    /// </summary>
    [RelayCommand]
    public async Task PauseAsync(bool? keepCurrentPlayhead = false)
    {
        if (!await _player.ConnectAsync()) return;

        if (!await _player.PauseAsync())
        {
            _viewState = ViewStatus.Error;
            return;
        }

        EnterPaused();
        // 播放停下是个自然的存档点。
        await _autoSave.FlushAndSuspendAsync();

        await Task.Delay(33); // 这里等一下Tick结束
        var pausedAt = PlayheadTime;
        // 纯暂停保留本段起点，交给之后的停止键回退；停止则用完即清。
        if (keepCurrentPlayhead != true)
        {
            if (_lastPlayTime.HasValue)
                PlayheadTime = _lastPlayTime.Value;
            _lastPlayTime = null;
        }
        _playheadSync.TryWrite(PlayheadTime);
        // 停止会把播放头拉回本段起点：HachimiDX 的视频也要跟到新位置。
        if (Math.Abs(PlayheadTime - pausedAt) > 1e-6)
            BroadcastSeek(PlayheadTime);

        // 播放中的谱面变更会被 ParseAsync 跳过；暂停后立刻补发，避免拖到下一次 Play。
        if (!_pushedChart)
            await ParseAsync();
    }


    /// <summary>Inspector 的播放/暂停切换键。</summary>
    [RelayCommand]
    public async Task PlayPause()
    {
        if (Maidata is null) return;
        if (!await _player.ConnectAsync()) return;

        switch (_viewState)
        {
            case ViewStatus.Playing:
                await PauseAsync(true);
                break;
            // 协议没有独立的 Resume：从当前播放头重新发一次 Play 即为继续播放。
            default:
                await PlayAsync(PlaybackMode.Normal);
                break;
        }
    }
    /// <summary>快捷键的播放/停止切换。</summary>
    [RelayCommand]
    public async Task PlayStop()
    {
        if (Maidata is null) return;
        if (!await _player.ConnectAsync()) return;

        switch (_viewState)
        {
            case ViewStatus.Playing:
                await PauseAsync(false);
                break;
            default:
                await PlayAsync(PlaybackMode.Normal);
                break;
        }
    }

    /// <summary>播放中先暂停，再把编辑器与播放器的播放头一起拉回开头。</summary>
    [RelayCommand]
    public async Task PauseAndResetToStart()
    {
        if (Maidata is null || _resettingToStart) return;

        _resettingToStart = true;
        try
        {
            if (!await _player.ConnectAsync()) return;

            if (_viewState is ViewStatus.Playing)
            {
                await PauseAsync(true);
                // 暂停没被接受时不要单方面把时间拉回开头，否则两侧位置对不上。
                if (_viewState is not ViewStatus.Paused) return;
            }

            _lastPlayTime = null;
            await SeekPlayheadTime(0);
        }
        finally
        {
            _resettingToStart = false;
        }
    }

    /// <summary>Inspector 的录制模式按键。</summary>
    [RelayCommand]
    public async Task PlayIncludeOp()
    {
        if (Maidata is null) return;
        if (!await _player.ConnectAsync()) return;

        if (_viewState == ViewStatus.Playing)
            await PauseAsync(true);
        await PlayAsync(PlaybackMode.IncludeOp);
    }
    /// <summary>Menu 的导出视频按键。</summary>
    [RelayCommand]
    public async Task PlayRecord()
    {
        if (Maidata is null) return;
        if (!await _player.ConnectAsync()) return;

        if (_viewState == ViewStatus.Playing)
            await PauseAsync(true);
        else // 这里使用 else，经实测await pause再play也不能正常工作，调配这之间的顺序太难了，用户就先点两次吧
            await PlayAsync(PlaybackMode.Record);
    }

    //====================播放连接====================





    private void EnterPlaying(PlaybackMode mode)
    {
        // 起点先垫进共享内存，免得第一帧读到上一次会话留下的值；
        // 视图随后自己接管写方，这一下最多早一帧，之后就以它的音频时钟为准。
        _playheadSync.TryWrite(mode is PlaybackMode.Normal ? PlayheadTime : PlayheadTime - 5);

        _viewState = ViewStatus.Playing;
        if (mode is PlaybackMode.Record) return;
        _timelineClock.Reset();
        _timelineOrigin = mode is PlaybackMode.IncludeOp ? PlayheadTime - 5 : PlayheadTime;
        _timelineSpeed = PlaybackSpeed;
        // 共享内存可用时播放头由视图写，本地钟只是它的替补，照常起搏即可。
        _timelineClock.Restart();

        // HachimiDX 的同步播放器：IncludeOp 的 5 秒开场动画由它延迟对齐；
        // Record 是导出流程，和外部视频同步无关，不广播。
        BroadcastPlay(PlayheadTime, PlaybackSpeed, mode is PlaybackMode.IncludeOp ? 5.0 : 0.0);
    }
    private void EnterPaused()
    {
        _viewState = ViewStatus.Paused;
        _timelineClock.Stop();
        // 播放期间编辑器的写是关着的，停下来的这一刻要立刻把位置交给视图，
        // 否则它会停在自己最后写下的那个值上等下一次写入。
        _playheadSync.TryWrite(PlayheadTime);
        BroadcastPause(PlayheadTime);
    }

    /// <summary>
    /// 播放中推进播放头。播放时视图是写方，这里只做读取，两侧因此是同一个时间来源；
    /// 共享内存拿不到（非桌面平台、视图没起来）时才退回本地独立钟推算。
    /// </summary>
    private double NextPlayingTime()
    {
        if (_playheadSync.TryRead(out var shared))
            return shared;

        return _timelineOrigin + _timelineClock.Elapsed.TotalSeconds * _timelineSpeed;
    }





    #endregion




    #region WIRE UP

    // FumenPos是本timing的逗号之后的位置。

    private bool _isSlidingPlayhead;
    partial void OnCaretOffsetChanged(int value)
    {
        if (_isSlidingPlayhead || Chart is null) return;
        var timings = Chart.Timings;
        if (timings.Length == 0) return;

        int lo = 0, hi = timings.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if ((long)timings[mid].FumenPos <= value)
                lo = mid + 1;
            else
                hi = mid;
        }
        var index = Math.Min(lo, timings.Length - 1);

        var caretTime = timings[index].Time + Offset;
        var combo = 0;
        for (var i = 0; i <= index; i++)
            combo += (int)timings[i].NotesCount;

        CaretTime = caretTime;
        CaretCombo = combo;

        if (InputManager.Instance.IsControl)
        {
            PlayheadTime = caretTime;
            // Ctrl + 点击/方向键是显式跳播放头；HachimiDX 的视频也要跟过去。
            BroadcastSeek(caretTime);
        }
    }
    partial void OnPlayheadTimeChanged(double value)
    {
        // 暂停/空闲时播放头由编辑器持有，写进共享内存让视图跟到同一位置；
        // 播放时写方是视图，读回来的值不再回写，免得两边互相盖。
        if (_viewState is not ViewStatus.Playing) _playheadSync.TryWrite(value);
        // Ordinary time updates move the caret only when following is enabled; explicit seeks do so directly.
        if (IsFollowCursor) MoveCaretToPlayhead(value);
    }

    private void MoveCaretToPlayhead(double time)
    {
        if (Chart is null) return;
        var timings = Chart.Timings;
        if (timings.Length == 0) return;

        int lo = 0, hi = timings.Length;
        while (lo < hi)
        {
            int mid = lo + ((hi - lo) >> 1);
            if (timings[mid].Time + Offset <= time)
                lo = mid + 1;
            else
                hi = mid;
        }

        var index = lo == 0 ? 0 : lo - 1;
        _isSlidingPlayhead = true;
        try
        {
            CaretOffset = (int)timings[index].FumenPos - 1;

            var caretTime = timings[index].Time + Offset;
            var combo = 0;
            for (var i = 0; i <= index; i++)
                combo += (int)timings[i].NotesCount;

            CaretCombo = combo;
            CaretTime = caretTime;
        }
        finally
        {
            _isSlidingPlayhead = false;
        }
    }

    #endregion

    public async ValueTask DisposeAsync()
    {
        // 幂等：正常关窗走一遍，进程退出时异常钩子还会再来一遍，第二遍必须什么都不做。
        if (_disposed) return;
        _disposed = true;

        _timelineTimer.Stop();

        // 关窗前最后抢救一次未落盘的改动。
        await _autoSave.FlushAndSuspendAsync();
        _autoSave.Dispose();

        // 走到这里才算正常退出：清掉会话标记，下次启动不再提示。
        _session.End();
        _session.Dispose();

        // 全局快捷键按 vm 归属注销,避免重开窗口后重复注册。
        InputManager.Instance.Unregister(this);
        InputManager.Instance.Unregister(_pluginShortcutOwner);

        SaveChartEditRecord();
        SaveLayout();

        _hachimiDxIpc.Dispose();
        await _player.DisposeAsync();
        _chartEditStore.Dispose();
        _pluginsMng.Dispose();

        GC.SuppressFinalize(this);
    }
}
