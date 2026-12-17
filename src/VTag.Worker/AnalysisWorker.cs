using Microsoft.Data.Sqlite;
using VTag.Media;
using VTag.Storage;

namespace VTag.Worker;

public interface ISegmentAnalyzer
{
    ValueTask<SegmentOutput> AnalyzeAsync(SegmentWork segment, CancellationToken cancellationToken);
}

public enum AnalysisFailureKind { Temporary, DamagedSegment, InputUnavailable, InputChanged, StorageFull, Configuration, Gpu }

public sealed class AnalysisFailureException(AnalysisFailureKind kind, string message, Exception? inner = null)
    : Exception(message, inner)
{
    public AnalysisFailureKind Kind { get; } = kind;
}

public sealed class AnalysisWorker
{
    private readonly ProjectStore store;
    private readonly ISegmentAnalyzer analyzer;
    private readonly int maximumAttempts;

    public AnalysisWorker(ProjectStore store, ISegmentAnalyzer analyzer, int maximumAttempts = 3)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(analyzer);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumAttempts);
        this.store = store;
        this.analyzer = analyzer;
        this.maximumAttempts = maximumAttempts;
    }

    public async Task RunUntilIdleAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var worker = store.AcquireWorker();
        using var details = new DetailWorker(store, new FfmpegVideoMedia());
        while (await ProcessNextAsync(details, cancellationToken).ConfigureAwait(false))
        {
        }
    }

    public async Task RunAsync(TimeSpan pollInterval, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pollInterval, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();
        using var worker = store.AcquireWorker();
        using var details = new DetailWorker(store, new FfmpegVideoMedia());
        while (true)
        {
            if (!await ProcessNextAsync(details, cancellationToken).ConfigureAwait(false))
                await Task.Delay(pollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<bool> ProcessNextAsync(DetailWorker details, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var detail = store.NextDetail();
            if (store.ClaimNext(minimumPriority: detail?.Priority) is { } claim)
            {
                await ProcessClaimAsync(claim, cancellationToken).ConfigureAwait(false);
                return true;
            }
            if (detail is null)
                return false;
            if (await details.ProcessNextAsync(cancellationToken).ConfigureAwait(false))
                return true;
        }
    }

    internal async Task ProcessClaimAsync(SegmentClaim claim, CancellationToken cancellationToken)
    {
        var committing = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            ThrowIfDiskLow();
            var output = await analyzer.AnalyzeAsync(claim.Work, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            committing = true;
            if (!store.Commit(claim, output))
                throw new InvalidOperationException("The analysis segment claim was lost before committing.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            store.Release(claim, SegmentFailure.Retry, null);
            throw;
        }
        catch (AnalysisFailureException error)
        {
            var disposition = error.Kind switch
            {
                AnalysisFailureKind.Temporary when claim.Work.PreviousFailures < maximumAttempts - 1 => SegmentFailure.Retry,
                AnalysisFailureKind.InputUnavailable => SegmentFailure.WaitForInput,
                AnalysisFailureKind.InputChanged => SegmentFailure.FailJob,
                AnalysisFailureKind.StorageFull or AnalysisFailureKind.Configuration => SegmentFailure.Pause,
                AnalysisFailureKind.Gpu when claim.Work.Options.CpuFallback is null => SegmentFailure.SwitchToCpu,
                AnalysisFailureKind.Gpu => SegmentFailure.Pause,
                _ => SegmentFailure.Skip
            };
            if (disposition != SegmentFailure.Retry)
                AppLog.Warning($"job={claim.Work.JobId} camera={claim.Work.Options.CameraId} segment={claim.Work.Ordinal} " +
                    $"{error.Kind} -> {disposition}: {error.Message}");
            store.Release(claim, disposition, error.Message);
        }
        catch (SqliteException error) when (error.SqliteErrorCode == 13)
        {
            store.Release(claim, SegmentFailure.Pause, error.Message);
        }
        catch (IOException error) when (error.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027))
        {
            store.Release(claim, SegmentFailure.Pause, error.Message);
        }
        catch (Exception error) when (committing &&
            (error is ArgumentException || error is SqliteException { SqliteErrorCode: 19 }))
        {
            store.Release(claim, SegmentFailure.Pause, error.Message);
        }
        catch (Exception error) when (committing && (error is SqliteException or IOException))
        {
            store.Release(claim, SegmentFailure.Pause, error.Message);
            throw;
        }
    }

    // Captures and results go next to the database; stop before the drive fills instead of failing mid-commit.
    private void ThrowIfDiskLow()
    {
        if (DiskSpace.Free(store.DatabasePath) is long free && free < DiskSpace.RunMinimum)
            throw new AnalysisFailureException(AnalysisFailureKind.StorageFull,
                $"디스크 여유 공간이 {DiskSpace.Format(free)}로 {DiskSpace.Format(DiskSpace.RunMinimum)}보다 적어 분석을 일시정지했습니다. " +
                "공간을 확보한 뒤 작업을 재개하세요.");
    }
}
