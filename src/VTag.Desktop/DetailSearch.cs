using System.Globalization;
using System.IO;
using System.Windows.Data;
using System.Windows.Media.Imaging;
using VTag.Storage;

namespace VTag.Desktop;

internal enum DetailMatch { Match, Uncertain, Pending, NoCapture, Mismatch, Person }
internal sealed record DetailCandidate(string Database, Guid JobId, string TrackId, TimelineEvent Event)
{
    internal bool IsPerson => ObjectFilterMatch.Includes("Person", Event);
}

internal sealed record DetailQuery(DetailColor? Color, DetailVehicle? Vehicle)
{
    internal static bool TryParse(string text, out DetailQuery query)
    {
        DetailColor? color = null;
        DetailVehicle? vehicle = null;
        foreach (string word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            if (DetailLabels.Colors.TryGetValue(word, out var nextColor) && (color is null || color == nextColor))
                color = nextColor;
            else if (DetailLabels.Vehicles.TryGetValue(word, out var nextVehicle) && (vehicle is null || vehicle == nextVehicle))
                vehicle = nextVehicle;
            else
            {
                query = new(null, null);
                return false;
            }
        }
        query = new(color, vehicle);
        return true;
    }

    internal DetailMatch Match(DetailEntry entry)
    {
        var vehicle = entry.Review?.Vehicle ?? entry.Result?.Vehicle?.Value;
        var color = entry.Review?.Color ?? entry.Result?.Color?.Value;
        if ((Vehicle is not null && vehicle is not null && Vehicle != vehicle) ||
            (Color is not null && color is not null && Color != color))
            return DetailMatch.Mismatch;
        if ((Vehicle is null || Vehicle == vehicle) && (Color is null || Color == color) &&
            (entry.Result is { HasCapture: true } || vehicle is not null || color is not null) &&
            (Vehicle is not null || Color is not null || (vehicle is not null && color is not null)))
            return DetailMatch.Match;
        return entry.Result switch
        {
            null => DetailMatch.Pending, { HasCapture: false } => DetailMatch.NoCapture, _ => DetailMatch.Uncertain
        };
    }
}

internal static class DetailLabels
{
    internal static readonly Dictionary<string, DetailColor> Colors = new()
    {
        ["빨간색"] = DetailColor.Red, ["빨간"] = DetailColor.Red, ["빨강"] = DetailColor.Red, ["주황색"] = DetailColor.Orange,
        ["노란색"] = DetailColor.Yellow, ["초록색"] = DetailColor.Green, ["파란색"] = DetailColor.Blue,
        ["보라색"] = DetailColor.Purple, ["흰색"] = DetailColor.White, ["회색"] = DetailColor.Gray,
        ["검은색"] = DetailColor.Black
    };
    internal static readonly Dictionary<string, DetailVehicle> Vehicles = new()
    {
        ["자전거"] = DetailVehicle.Bicycle, ["자동차"] = DetailVehicle.Car, ["오토바이"] = DetailVehicle.Motorcycle,
        ["버스"] = DetailVehicle.Bus, ["트럭"] = DetailVehicle.Truck
    };
    internal static string Color(DetailColor? value) => value is null ? "색상 미정" : Colors.First(item => item.Value == value).Key;
    internal static string Vehicle(DetailVehicle? value) => value is null ? "차종 미정" : Vehicles.First(item => item.Value == value).Key;
}

internal sealed record DetailCard(DetailCandidate Candidate, DetailEntry Detail, DetailMatch Match)
{
    public string? CapturePath => Detail.Capture?.Path;
    public string Group => Candidate.IsPerson ? "사람 캡처" : "차량 상세";
    public string SourceText => $"{Candidate.Event.Camera.Name}  {Candidate.Event.Time:HH:mm:ss}";
    public string Attributes => Candidate.IsPerson ? "사람" : $"{DetailLabels.Color(Detail.Review?.Color ?? Detail.Result?.Color?.Value)} " +
                                DetailLabels.Vehicle(Detail.Review?.Vehicle ?? Detail.Result?.Vehicle?.Value);
    public string StateText => Detail.Paused && Match == DetailMatch.Pending ? "일시정지"
        : Detail.Error is not null && Match == DetailMatch.Pending ? "상세 오류" : Match switch
    {
        DetailMatch.Match => "일치", DetailMatch.Mismatch => "불일치", DetailMatch.Uncertain => "확인 필요",
        DetailMatch.NoCapture => "캡처 없음", DetailMatch.Person => CapturePath is null ? "캡처 없음" : "캡처 있음", _ => "미분석"
    };
    public string StatusText => Candidate.IsPerson ? StateText :
        (Detail.Review is null ? StateText : $"{StateText} / {(Detail.Review.Confirmed ? "확정" : "수정")}") +
        Confidence("차종", Detail.Review?.Vehicle is not null, Detail.Result?.Vehicle?.Confidence) +
        Confidence("색상", Detail.Review?.Color is not null, Detail.Result?.Color?.Confidence);
    public string Label => $"{SourceText}  {Attributes}  {StatusText} {Detail.Error}";
    private static string Confidence(string label, bool manual, double? value) =>
        !manual && value is double confidence ? $"  {label} {confidence:P0}" : "";
}

public sealed class DetailThumbnailConverter : IValueConverter
{
    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string path)
            return null;
        try
        {
            using var stream = File.OpenRead(path);
            var image = new BitmapImage();
            image.BeginInit();
            image.StreamSource = stream;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = 96;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException or FormatException)
        {
            return null;
        }
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
