using Microsoft.Data.Sqlite;
using VTag.Storage;

namespace VTag.Worker;

public interface ISegmentAnalyzer
{
    ValueTask<SegmentOutput> AnalyzeAsync(SegmentWork segment, CancellationToken cancellationToken);
}

public enum AnalysisFailureKind { Temporary, DamagedSegment, InputUnavailable, InputChanged, StorageFull }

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
        while (await ProcessNextAsync(cancellationToken).ConfigureAwait(false))
        {
        }
    }

    public async Task RunAsync(TimeSpan pollInterval, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(pollInterval, TimeSpan.Zero);
        cancellationToken.ThrowIfCancellationRequested();
        using var worker = store.AcquireWorker();
        while (true)
        {
            if (!await ProcessNextAsync(cancellationToken).ConfigureAwait(false))
                await Task.Delay(pollInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private async ValueTask<bool> ProcessNextAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var claim = store.ClaimNext();
        if (claim is null)
            return false;

        var committing = false;
        try
        {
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
                AnalysisFailureKind.StorageFull => SegmentFailure.Pause,
                _ => SegmentFailure.Skip
            };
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
        catch (Exception error) when (committing && (error is ArgumentException or SqliteException or IOException))
        {
            store.Release(claim, SegmentFailure.Pause, error.Message);
            throw;
        }
        return true;
    }
}
