namespace VTag.Tracking;

internal static class TrackingGeometry
{
    public static double AssociationDistance(ObjectBox previous, ObjectBox current)
    {
        double dx = previous.Foot.X - current.Foot.X;
        double dy = previous.Foot.Y - current.Foot.Y;
        double size = Math.Max(Math.Sqrt(previous.Area), Math.Sqrt(current.Area));
        return Math.Sqrt(dx * dx + dy * dy) / size;
    }

    public static double IntersectionOverUnion(ObjectBox first, ObjectBox second)
    {
        double width = Math.Max(0, Math.Min(first.X + first.Width, second.X + second.Width) - Math.Max(first.X, second.X));
        double height = Math.Max(0, Math.Min(first.Y + first.Height, second.Y + second.Height) - Math.Max(first.Y, second.Y));
        double overlap = width * height;
        return overlap / (first.Area + second.Area - overlap);
    }

    public static bool? Contains(InterestZone zone, ImagePoint point)
    {
        bool inside = false;
        ImagePoint previous = zone.Vertices[^1];
        foreach (ImagePoint current in zone.Vertices)
        {
            double cross = Cross(previous, current, point);
            if (cross == 0 && point.X >= Math.Min(previous.X, current.X)
                && point.X <= Math.Max(previous.X, current.X)
                && point.Y >= Math.Min(previous.Y, current.Y)
                && point.Y <= Math.Max(previous.Y, current.Y))
                return null;

            if ((previous.Y > point.Y) != (current.Y > point.Y)
                && (cross > 0) == (current.Y > previous.Y))
                inside = !inside;

            previous = current;
        }

        return inside;
    }

    public static double SignedDistance(CountingLine line, ImagePoint point)
    {
        double dx = line.End.X - line.Start.X;
        double dy = line.End.Y - line.Start.Y;
        return Cross(line.Start, line.End, point) / Math.Sqrt(dx * dx + dy * dy);
    }

    public static bool IntersectsSegment(CountingLine line, ImagePoint before, ImagePoint after, double fraction)
    {
        double dx = line.End.X - line.Start.X;
        double dy = line.End.Y - line.Start.Y;
        double x = before.X + (after.X - before.X) * fraction - line.Start.X;
        double y = before.Y + (after.Y - before.Y) * fraction - line.Start.Y;
        double projection = x * dx + y * dy;
        return projection >= 0 && projection <= dx * dx + dy * dy;
    }

    private static double Cross(ImagePoint start, ImagePoint end, ImagePoint point) =>
        (end.X - start.X) * (point.Y - start.Y) - (end.Y - start.Y) * (point.X - start.X);
}
