using VTag.Media;
using VTag.Storage;

namespace VTag.Worker;

/// <summary>Schedules independent device sessions while holding the project's recovery lease.</summary>
public sealed class MultiDeviceWorker
{
    private readonly ProjectStore store;
    private readonly int[] adapters;
    private readonly Func<int?, ISegmentAnalyzer> createAnalyzer;

    public MultiDeviceWorker(ProjectStore store, IEnumerable<int> adapters, IVideoMedia media)
        : this(store, adapters, _ => new CpuSegmentAnalyzer(media)) { }

    internal MultiDeviceWorker(ProjectStore store, IEnumerable<int> adapters, Func<int?, ISegmentAnalyzer> createAnalyzer)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(adapters);
        ArgumentNullException.ThrowIfNull(createAnalyzer);
        this.store = store;
        this.adapters = adapters.ToArray();
        if (this.adapters.Any(index => index < 0) || this.adapters.Distinct().Count() != this.adapters.Length)
            throw new ArgumentException("GPU adapter indices must be distinct and nonnegative.", nameof(adapters));
        this.createAnalyzer = createAnalyzer;
    }

    public async Task RunUntilIdleAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var lease = store.AcquireWorker();
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using var details = new DetailWorker(store, new FfmpegVideoMedia());
        var lanes = new List<WorkerLane>();
        var running = new Dictionary<WorkerLane, Task>();
        try
        {
            foreach (int adapter in adapters)
                AddLane(new AnalysisLane(adapter));
            AddLane(new AnalysisLane(null, AllowUnassignedOnCpu: adapters.Length == 0));

            while (true)
            {
                lifetime.Token.ThrowIfCancellationRequested();
                var detail = store.NextDetail();
                foreach (var lane in lanes)
                {
                    if (!running.ContainsKey(lane) && store.ClaimNext(lane.Assignment, detail?.Priority) is { } claim)
                        running.Add(lane, Task.Run(() => lane.Worker.ProcessClaimAsync(claim, lifetime.Token)));
                }
                if (running.Count == 0)
                {
                    if (detail is null)
                        return;
                    await details.ProcessNextAsync(lifetime.Token).ConfigureAwait(false);
                    continue;
                }

                await Task.WhenAny(running.Values).ConfigureAwait(false);
                foreach (var (lane, task) in running.Where(item => item.Value.IsCompleted).ToArray())
                {
                    running.Remove(lane);
                    await task.ConfigureAwait(false);
                }
            }
        }
        catch
        {
            lifetime.Cancel();
            try { await Task.WhenAll(running.Values).ConfigureAwait(false); }
            catch { /* Preserve the original failure after every lane releases its claim. */ }
            throw;
        }
        finally
        {
            foreach (var lane in lanes)
                (lane.Analyzer as IDisposable)?.Dispose();
        }

        void AddLane(AnalysisLane assignment)
        {
            var analyzer = createAnalyzer(assignment.AdapterIndex);
            lanes.Add(new WorkerLane(assignment, analyzer, new AnalysisWorker(store, analyzer)));
        }
    }

    private sealed record WorkerLane(AnalysisLane Assignment, ISegmentAnalyzer Analyzer, AnalysisWorker Worker);
}
