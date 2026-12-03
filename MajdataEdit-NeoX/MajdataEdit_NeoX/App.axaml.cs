using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.PropertyGrid.Localization;
using Avalonia.PropertyGrid.Services;
using Avalonia.Threading;
using MajdataEdit_NeoX.Base;
using MajdataEdit_NeoX.Input;
using MajdataEdit_NeoX.Services.FileDialog;
using MajdataEdit_NeoX.ViewModels;
using MajdataEdit_NeoX.Views;
using System;
using System.Collections.Specialized;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace MajdataEdit_NeoX;

public partial class App : Application
{
    public override void Initialize()
    {
        AppDomain.CurrentDomain.UnhandledException += (sender, e) => LogCrashed((Exception)e.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (sender, e) => LogCrashed(e.Exception);

        AvaloniaXamlLoader.Load(this);
#if DEBUG
        this.AttachDeveloperTools();
#endif
    }

    /// <summary>
    /// 进程退出前的最后一道抢救：异常路径上没机会走关窗流程，所以这里补一次同步落盘。
    /// 会话标记故意不清——上次没正常退出，正是下次启动该提示的依据。
    /// </summary>
    static void LogCrashed(Exception ex)
    {
        try
        {
            if ((Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow?.DataContext
                    is MainViewModel desktopVm)
                desktopVm.FlushEmergency();
            else if (Current?.ApplicationLifetime is ISingleViewApplicationLifetime { MainView: { } view })
                (view.DataContext as MainViewModel)?.FlushEmergency();
        }
        catch (Exception flushEx)
        {
            Debug.WriteLine($"[App] emergency flush on crash: {flushEx.Message}");
        }

        try
        {
            Directory.CreateDirectory(MajEnv.MajData);
            File.WriteAllText(MajEnv.CrashFile, $"{ex.Message}\n{ex.StackTrace}\n\n" +
                $"inner:{ex.InnerException?.Message}\n{ex.InnerException?.StackTrace}");
        }
        catch (Exception writeEx)
        {
            Debug.WriteLine($"[App] write crash log: {writeEx.Message}");
        }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        MajEnv.InitializeUserFiles();

        LocalizationService.Default.AddExtraService(new AssemblyJsonAssetLocalizationService(typeof(App).Assembly));

        // 组合根：IFileDialogService 注入 MainViewModel（提示走 MessageBox.Avalonia，不再注入）。
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var fileDialog = new AvaloniaFileDialogService(() => desktop.MainWindow?.StorageProvider);

            var mainWindow = new MainWindow
            {
                DataContext = new MainViewModel(fileDialog),
            };

            // 不用 OnMainWindowClose：主窗口关闭时若窗口表里还留着 owned 窗口（比如保存确认框），
            // Avalonia 会中止 shutdown 且不再重试，窗口没了但主循环继续跑，进程就残留了。
            // 显式 Shutdown 走 force 分支，不受该中止条件影响；Post 出去避免在 Closed 事件里重入。
            mainWindow.Closed += (_, _) => Dispatcher.UIThread.Post(() => desktop.Shutdown());

            desktop.MainWindow = mainWindow;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            // 集中给所有 Window 挂 InputManager:desktop.Windows 运行时是
            // AvaloniaList<Window>(实现 INotifyCollectionChanged)。MainWindow
            // 经由 MainWindow setter 进入集合,浮动窗口 (HostWindow) 由 Dock
            // 12 内部 window.Show() 也会进入集合,统一在 OnDesktopWindowsChanged
            // 里 Attach,无需每个 Window 单独写 Attach。
            if (desktop.Windows is INotifyCollectionChanged ncc)
            {
                ncc.CollectionChanged += OnDesktopWindowsChanged;
            }
        }
        else if (ApplicationLifetime is IActivityApplicationLifetime singleViewFactoryApplicationLifetime)
        {
            // 单视图没有 MainWindow，StorageProvider 只能从已挂到 visual tree 的
            // TopLevel 上取；view 变量在工厂被调用时才赋值，lambda 是惰性的，
            // 所以首次弹对话框时一定能拿到正确的 provider。
            MainView? view = null;
            var fileDialog = new AvaloniaFileDialogService(() => TopLevel.GetTopLevel(view)?.StorageProvider);

            singleViewFactoryApplicationLifetime.MainViewFactory = () => view = new MainView { DataContext = new MainViewModel(fileDialog) };
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleViewPlatform)
        {
            MainView? view = null;
            var fileDialog = new AvaloniaFileDialogService(() => TopLevel.GetTopLevel(view)?.StorageProvider);

            view = new MainView
            {
                DataContext = new MainViewModel(fileDialog)
            };
            singleViewPlatform.MainView = view;
        }

        base.OnFrameworkInitializationCompleted();
    }

    private static void OnDesktopWindowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is null) return;
        foreach (Avalonia.Controls.Window window in e.NewItems)
        {
            InputManager.Instance.Attach(window);
        }
    }
}