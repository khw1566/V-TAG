namespace VTag.Tracking;

public sealed partial class CameraTracker
{
    private static void ValidateScope(TrackingScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.RunId);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope.CameraId);
    }

    private static void ValidateOptions(TrackingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Zones);
        ArgumentNullException.ThrowIfNull(options.Lines);
        if (options.ConfirmationFrames < 1 || options.ZoneConfirmationFrames < 1
            || options.MaximumObservationGap <= TimeSpan.Zero || !IsUnit(options.MinimumScore)
            || !double.IsFinite(options.MaximumAssociationDistance) || options.MaximumAssociationDistance <= 0
            || !IsImageCoordinate(options.LineDeadband) || !IsImageCoordinate(options.LineRearmDistance)
            || options.LineRearmDistance <= options.LineDeadband || !IsUnit(options.CropPaddingFraction))
            throw new ArgumentException("Invalid tracking thresholds.", nameof(options));

        var zoneIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (InterestZone zone in options.Zones)
        {
            ArgumentNullException.ThrowIfNull(zone);
            ArgumentNullException.ThrowIfNull(zone.Vertices);
            if (string.IsNullOrWhiteSpace(zone.Id) || !zoneIds.Add(zone.Id) || !Enum.IsDefined(zone.Kind)
                || zone.Vertices.Count < 3 || zone.Vertices.Any(point => !IsImagePoint(point))
                || zone.Vertices.Distinct().Count() != zone.Vertices.Count)
                throw new ArgumentException("Each zone needs a unique ID and at least three distinct polygon vertices.", nameof(options));

            ImagePoint previous = zone.Vertices[^1];
            double twiceArea = 0;
            foreach (ImagePoint point in zone.Vertices)
            {
                twiceArea += previous.X * point.Y - previous.Y * point.X;
                previous = point;
            }

            if (twiceArea == 0)
                throw new ArgumentException("Zone polygon has zero area.", nameof(options));
        }

        var lineIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (CountingLine line in options.Lines)
        {
            ArgumentNullException.ThrowIfNull(line);
            if (string.IsNullOrWhiteSpace(line.Id) || !lineIds.Add(line.Id) || !IsImagePoint(line.Start)
                || !IsImagePoint(line.End) || line.Start == line.End
                || line.Direction is CrossingDirection direction && !Enum.IsDefined(direction))
                throw new ArgumentException("Each counting line needs a unique ID, direction and distinct endpoints.", nameof(options));
        }
    }

    private static bool IsImagePoint(ImagePoint point) => IsImageCoordinate(point.X) && IsImageCoordinate(point.Y);
    private static bool IsImageCoordinate(double value) => value is >= 0 and <= int.MaxValue;
    private static bool IsUnit(double value) => value is >= 0 and <= 1;
}
