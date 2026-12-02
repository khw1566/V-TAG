using System.Globalization;
using System.Text.Json;

namespace VTag.Media;

public sealed partial class FfmpegVideoMedia
{
    private static VideoSource ParseProbe(byte[] json, string mediaId, string path, int? streamIndex,
        (long Length, DateTime LastWriteTimeUtc) stamp)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            JsonElement stream = root.GetProperty("streams").EnumerateArray().FirstOrDefault(candidate =>
                String(candidate, "codec_type") == "video" &&
                (!candidate.TryGetProperty("disposition", out var disposition) ||
                    Integer(disposition, "attached_pic") != 1) &&
                (streamIndex is null || Integer(candidate, "index") == streamIndex));

            if (stream.ValueKind == JsonValueKind.Undefined)
                throw new MediaException(MediaError.UnsupportedStream, "No matching video stream.");

            int width = checked((int)(Integer(stream, "width") ?? 0));
            int height = checked((int)(Integer(stream, "height") ?? 0));
            _ = GetFrameSize(width, height);

            string[]? parts = String(stream, "time_base")?.Split('/');
            string? codec = String(stream, "codec_name");
            if (parts is not { Length: 2 } ||
                !int.TryParse(parts[0], out int numerator) || numerator <= 0 ||
                !int.TryParse(parts[1], out int denominator) || denominator <= 0 ||
                codec is null)
                throw new MediaException(MediaError.UnsupportedStream, "The stream has no usable codec or time base.");

            JsonElement format = root.GetProperty("format");
            var timeBase = new VideoTimeBase(numerator, denominator);
            long? durationPts = Integer(stream, "duration_ts");
            decimal? duration = durationPts is { } pts ? timeBase.ToSeconds(pts)
                : Decimal(stream, "duration") ?? Decimal(format, "duration");
            return new VideoSource(mediaId, path, stream.GetProperty("index").GetInt32(), codec,
                String(format, "format_name") ?? "", width, height, timeBase, Integer(stream, "start_pts"),
                Decimal(format, "start_time"), duration, CreationTime(stream) ?? CreationTime(format),
                stamp.Length, stamp.LastWriteTimeUtc);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or
            FormatException or OverflowException)
        {
            throw new MediaException(MediaError.InvalidMedia, "Cannot read the ffprobe metadata.", ex);
        }
    }

    private static string? CreationTime(JsonElement element)
    {
        if (element.TryGetProperty("tags", out var tags))
        {
            foreach (JsonProperty tag in tags.EnumerateObject())
                if (tag.Name.Equals("creation_time", StringComparison.OrdinalIgnoreCase))
                    return tag.Value.GetString();
        }
        return null;
    }

    private static long? Integer(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.TryGetInt64(out long number) ? number : null;

    private static decimal? Decimal(JsonElement element, string name) =>
        decimal.TryParse(String(element, name), NumberStyles.Float, CultureInfo.InvariantCulture, out decimal number)
            ? number : null;

    private static string? String(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.GetString() : null;
}
