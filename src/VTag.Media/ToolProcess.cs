using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace VTag.Media;

internal sealed class ToolProcess : IAsyncDisposable
{
    private readonly Process process;
    private readonly CancellationTokenRegistration cancellation;
    private readonly Task stderr;
    private readonly StringBuilder diagnostics = new();
    private readonly CancellationToken cancellationToken;

    private ToolProcess(Process process, Func<string, bool>? handleLog, CancellationToken cancellationToken)
    {
        this.process = process;
        this.cancellationToken = cancellationToken;
        cancellation = cancellationToken.Register(Stop);
        stderr = ReadErrorsAsync(handleLog);
    }

    public Stream Output => process.StandardOutput.BaseStream;
    public Stream Input => process.StandardInput.BaseStream;
    public Task LogCompletion => stderr;

    public static ToolProcess Start(string executable, IEnumerable<string> args, CancellationToken cancellationToken,
        Func<string, bool>? handleLog = null, bool redirectInput = false,
        string? workingDirectory = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = redirectInput,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workingDirectory ?? string.Empty
        };
        start.Environment["AV_LOG_FORCE_NOCOLOR"] = "1";
        foreach (string arg in args)
            start.ArgumentList.Add(arg);

        try
        {
            return new ToolProcess(Process.Start(start)!, handleLog, cancellationToken);
        }
        catch (Win32Exception ex)
        {
            throw new MediaException(MediaError.ToolUnavailable, $"Cannot launch {executable}.", ex);
        }
    }

    public async Task WaitForExitAsync()
    {
        await process.WaitForExitAsync().ConfigureAwait(false);
        await stderr.ConfigureAwait(false);
    }

    public async Task RequestQuitAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            if (process.HasExited)
                return;
            await process.StandardInput.WriteAsync("q\n".AsMemory(), timeout.Token).ConfigureAwait(false);
            await process.StandardInput.FlushAsync(timeout.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { Stop(); }
        catch (IOException) { Stop(); }
        catch (InvalidOperationException) when (process.HasExited) { }
    }

    public async Task EnsureSuccessAsync(MediaError error)
    {
        await WaitForExitAsync().ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (process.ExitCode != 0)
        {
            AppLog.Error($"{Path.GetFileName(process.StartInfo.FileName)} exited with code {process.ExitCode} ({error})",
                diagnostics.ToString());
            throw new MediaException(error, $"FFmpeg tool exited with code {process.ExitCode}. {diagnostics}".TrimEnd());
        }
    }

    public async ValueTask DisposeAsync()
    {
        await cancellation.DisposeAsync().ConfigureAwait(false);
        Stop();
        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            await stderr.ConfigureAwait(false);
        }
        finally
        {
            process.Dispose();
        }
    }

    private void Stop()
    {
        try
        {
            if (!process.HasExited)
                process.Kill();
        }
        catch (InvalidOperationException) { }
        catch (Win32Exception) when (process.HasExited) { }
    }

    private async Task ReadErrorsAsync(Func<string, bool>? handleLog)
    {
        while (await process.StandardError.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (handleLog?.Invoke(line) == true)
                continue;

            diagnostics.AppendLine(line);
            if (diagnostics.Length > 4096)
                diagnostics.Remove(0, diagnostics.Length - 4096);
        }
    }
}
