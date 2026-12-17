using System.Globalization;

namespace VTag.Media;

/// <summary>Free-space checks for the drives that receive recordings, captures and analysis databases.</summary>
public static class DiskSpace
{
    private const long GiB = 1024L * 1024 * 1024;

    /// <summary>Below this a new recording or analysis asks for confirmation first.</summary>
    public static long StartMinimum { get; } = Read("VTAG_START_FREE_GB", 5);

    /// <summary>Below this running work stops: recording saves its file and ends, analysis pauses the job.</summary>
    public static long RunMinimum { get; } = Read("VTAG_RUN_FREE_GB", 1);

    /// <summary>Free bytes on the drive holding <paramref name="path"/>, or null when it cannot be read
    /// (network share without quota information, missing drive).</summary>
    public static long? Free(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root))
                return null;
            var drive = new DriveInfo(root);
            return drive.IsReady ? drive.AvailableFreeSpace : null;
        }
        catch (Exception error) when (error is IOException or ArgumentException or UnauthorizedAccessException
            or NotSupportedException or System.Security.SecurityException)
        {
            return null;
        }
    }

    public static bool IsLow(string path, long minimum) => Free(path) is long free && free < minimum;

    public static string Format(long bytes) => bytes >= GiB
        ? string.Create(CultureInfo.InvariantCulture, $"{bytes / (double)GiB:0.0}GB")
        : string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024d * 1024):0}MB");

    private static long Read(string name, double fallbackGiB) =>
        (long)((double.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Float, CultureInfo.InvariantCulture,
            out double value) && value >= 0 ? value : fallbackGiB) * GiB);
}
