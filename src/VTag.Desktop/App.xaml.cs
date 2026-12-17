using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using VTag.Media;

namespace VTag.Desktop;

/// <summary>
/// Catches failures no handler expected. UI-thread failures are logged and shown in the status detail dialog
/// while the app keeps running, so recording and queued analysis are not cut off. Failures on other threads
/// cannot be recovered by WPF; they are logged before the process ends.
/// </summary>
public partial class App : Application
{
    // A failure that repeats faster than this (for example during layout) would only stack dialogs.
    private static readonly TimeSpan BurstWindow = TimeSpan.FromSeconds(10);
    private const int BurstLimit = 5;
    private static bool processHandlersInstalled;
    private readonly Queue<long> recentFailures = new();
    private bool showingFailure;

    protected override void OnStartup(StartupEventArgs e)
    {
        AppLog.Initialize("desktop");
        AppLog.Info($"V-TAG desktop start {typeof(App).Assembly.GetName().Version}");
        InstallFailureHandlers();
        base.OnStartup(e);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppLog.Info($"V-TAG desktop exit code={e.ApplicationExitCode}");
        base.OnExit(e);
    }

    internal void InstallFailureHandlers()
    {
        DispatcherUnhandledException += HandleDispatcherException;
        if (processHandlersInstalled)
            return;
        processHandlersInstalled = true;
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
            AppLog.Error(args.IsTerminating ? "Unhandled exception, the app is closing" : "Unhandled exception",
                (Exception)args.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            AppLog.Error("Unobserved task exception", args.Exception);
            args.SetObserved();
        };
    }

    internal void RemoveFailureHandlers() => DispatcherUnhandledException -= HandleDispatcherException;

    private void HandleDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Error("Unhandled UI exception", e.Exception);
        long now = Stopwatch.GetTimestamp();
        recentFailures.Enqueue(now);
        while (recentFailures.Count > 0 && Stopwatch.GetElapsedTime(recentFailures.Peek(), now) > BurstWindow)
            recentFailures.Dequeue();
        if (recentFailures.Count > BurstLimit)
        {
            // The same failure keeps returning; ending is safer than an endless dialog loop.
            AppLog.Error("Repeated UI exceptions, closing the app", $"{recentFailures.Count} failures in {BurstWindow.TotalSeconds:0}s");
            return;
        }
        e.Handled = true;
        if (showingFailure)
            return;
        showingFailure = true;
        // Show the details after the failing dispatcher operation has unwound, not inside the exception handler.
        var failure = e.Exception;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () => ShowFailure(failure));
    }

    private void ShowFailure(Exception failure)
    {
        try
        {
            var owner = MainWindow is { IsLoaded: true, IsVisible: true } window ? window : null;
            string detail = "예상하지 못한 오류가 발생했습니다. 진행 중인 녹화와 분석은 계속됩니다. " +
                $"같은 문제가 반복되면 로그 폴더의 파일을 전달해 주세요.\n\n{ErrorText.Describe(failure)}";
            var dialog = new StatusDetailDialog("오류 발생", detail);
            if (owner is not null)
                dialog.Owner = owner;
            dialog.ShowDialog();
        }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            AppLog.Error("Could not show the failure dialog", error);
        }
        finally
        {
            showingFailure = false;
        }
    }
}
