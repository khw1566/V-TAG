using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using VTag.Media;
using VTag.Storage;
using VTag.Timeline;

namespace VTag.Worker;

/// <summary>The registered input needed by clients that open a saved CPU analysis run.</summary>
public sealed record CpuAnalysisInput(VideoSource Source, Recording Recording)
{
    public IReadOnlyList<string> CountingLines { get; init; } = [];
    public int? GpuAdapterIndex { get; init; }
    public TimeSpan SampleInterval { get; init; }

    public static CpuAnalysisInput? FromRun(RunOptions options)
    {
        if (options.AnalyzerConfiguration is not { } json)
            return null;
        var config = JsonSerializer.Deserialize<CpuAnalysisConfiguration>(json)
            ?? throw new InvalidDataException("The CPU configuration is empty.");
        return new(config.Source, config.Recording)
        {
            CountingLines = config.Tracking.Lines.Select(line => line.Id).ToArray(),
            GpuAdapterIndex = config.GpuAdapterIndex,
            SampleInterval = config.Motion.DynamicInterval
        };
    }

    public static string GetMediaId(VideoSource source)
    {
        string path = OperatingSystem.IsWindows() ? source.Path.ToUpperInvariant() : source.Path;
        string identity = FormattableString.Invariant($"{path}\n{source.FileLength}\n{source.LastWriteTimeUtc.Ticks}");
        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        return new Guid(digest.AsSpan(0, 16)).ToString("D");
    }
}
