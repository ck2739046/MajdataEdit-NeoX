using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.PropertyGrid.Services;
using Avalonia.Threading;
using MajdataEdit_NeoX.Lang;
using MajdataEdit_NeoX.Models.Connection;
using MajdataEdit_NeoX.Models.IO;
using MajdataEdit_NeoX.Types;
using MsBox.Avalonia.Enums;
using System;
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace MajdataEdit_NeoX.ViewModels;

/// <summary>
/// 与 HachimiDX 的交互：外部 load/exit 指令、Yes/No 保存确认，
/// 以及把 play/pause/seek 同步给 HachimiDX 的播放器。
/// </summary>
public partial class MainViewModel
{
    private readonly HachimiDxIpc _hachimiDxIpc = new();
    private readonly SemaphoreSlim _hachimiLoadGate = new(1, 1);

    /// <summary>收到 HachimiDX 的 exit 指令；关窗流程据此跳过三选一保存框。</summary>
    public bool IsExitRequestedByHachimi { get; private set; }

    private void InitializeHachimiDxIpc()
    {
        // HachimiDX 只有 Windows 版；设计器/其他平台不监听端口，避免无意义的绑定失败。
        if (Avalonia.Controls.Design.IsDesignMode || !OperatingSystem.IsWindows())
            return;

        _hachimiDxIpc.LoadRequested += OnHachimiLoad;
        _hachimiDxIpc.ExitRequested += OnHachimiExit;
        try
        {
            _hachimiDxIpc.Start();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[HachimiDX] IPC start failed: {ex.Message}");
        }
    }

    private void OnHachimiLoad(object? sender, HachimiDxIpc.LoadCommandEventArgs e) =>
        _ = Dispatcher.UIThread.InvokeAsync(async () =>
        {
            try
            {
                await LoadChartFromHachimiAsync(e.Folder, e.Maidata, e.Track, e.Pv);
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[HachimiDX] load failed: {ex}");
            }
        });

    private void OnHachimiExit(object? sender, EventArgs e) =>
        _ = Dispatcher.UIThread.InvokeAsync(async () =>
        {
            try
            {
                IsExitRequestedByHachimi = true;
                await ConfirmSaveForHachimiAsync();
            }
            catch (Exception ex)
            {
                // 保存确认失败也继续退出：HachimiDX 会等进程结束，卡在这里没有意义。
                Debug.WriteLine($"[HachimiDX] exit save failed: {ex}");
            }

            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
                desktop.MainWindow?.Close();
        });

    /// <summary>
    /// 处理 HachimiDX 的 load：先 Yes/No 确认保存，再按显式路径打开谱面。
    /// 显式给出 track/pv 时不再按 track.mp3/ogg、pv.*/bg.mp4 自动搜索；文件名由
    /// <see cref="ChartFolder"/> 记住，之后编辑器内重载会继续用同一组路径。
    /// </summary>
    public async Task LoadChartFromHachimiAsync(string folder, string maidata, string track, string? pv)
    {
        await _hachimiLoadGate.WaitAsync();
        try
        {
            await ConfirmSaveForHachimiAsync();

            var storageFolder = await _fileDialog.FindFolderAsync(folder);
            if (storageFolder is null)
            {
                Debug.WriteLine($"[HachimiDX] load folder not found: {folder}");
                return;
            }

            // 外部 load 可能发生在播放中；先停下，避免文件/谱面请求和播放状态打架。
            if (_viewState is ViewStatus.Playing)
                await PauseAsync(true);

            var loaded = await OpenChartAsync(
                storageFolder,
                maidataName: maidata,
                trackName: track,
                // null 表示沿用目录扫描；空串表示 HachimiDX 明确不给 View 提供 pv。
                videoName: pv ?? string.Empty);
            if (!loaded)
                Debug.WriteLine($"[HachimiDX] load failed: {folder}/{maidata} (track: {track})");
        }
        finally
        {
            _hachimiLoadGate.Release();
        }
    }

    /// <summary>
    /// HachimiDX 触发的保存确认：只给 Yes/No，没有取消；Yes 保存后继续，No 直接继续。
    /// </summary>
    public async Task ConfirmSaveForHachimiAsync()
    {
        if (_chartFolder is null || Maidata is not { IsDirty: true })
            return;

        var save = await MessageBox.TryConfirmAsync(
            LocalizationService.Default[LangKeys.Msg_ChartNotSaved],
            LocalizationService.Default[LangKeys.Gui_Warning],
            Icon.Warning);
        if (save == true)
            await SaveFileAsync();
    }

    public void BroadcastToHachimi(JsonObject payload) => _hachimiDxIpc.SendEvent(payload);

    private void BroadcastPlay(double position, float speed, double delaySeconds) =>
        BroadcastToHachimi(new JsonObject
        {
            ["type"] = "play",
            ["position"] = position,
            ["speed"] = speed,
            ["delaySeconds"] = delaySeconds,
            ["pvOffset"] = PvOffset,
        });

    private void BroadcastPause(double position) =>
        BroadcastToHachimi(new JsonObject
        {
            ["type"] = "pause",
            ["position"] = position,
            ["pvOffset"] = PvOffset,
        });

    private void BroadcastSeek(double position) =>
        BroadcastToHachimi(new JsonObject
        {
            ["type"] = "seek",
            ["position"] = position,
            ["pvOffset"] = PvOffset,
        });
}
