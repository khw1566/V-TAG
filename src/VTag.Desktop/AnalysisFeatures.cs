using System.Windows;
using System.Windows.Media;
using VTag.Tracking;

namespace VTag.Desktop;

internal enum FeatureKind { Line, Area, Approach }
internal sealed record CameraFeatures(int CameraId, AnalysisFeature[] Items);

internal sealed record AnalysisFeature(string Name, FeatureKind Kind, ImagePoint[] Points, CrossingDirection? Direction)
{
    internal static TrackingOptions ToTracking(IEnumerable<AnalysisFeature> features, int width, int height)
    {
        var items = features.ToArray();
        return new TrackingOptions
        {
            Lines = items.Where(item => item.Kind == FeatureKind.Line).Select(item =>
                new CountingLine(item.Name, Pixel(item.Points[0]), Pixel(item.Points[1]), item.Direction)).ToArray(),
            Zones = items.Where(item => item.Kind != FeatureKind.Line).Select(item =>
                new InterestZone(item.Name, item.Kind == FeatureKind.Area ? ZoneKind.Occupancy : ZoneKind.Approach,
                    item.Points.Select(Pixel).ToArray())).ToArray()
        };

        ImagePoint Pixel(ImagePoint point) => new(point.X * (width - 1), point.Y * (height - 1));
    }

    internal void Draw(DrawingContext context, Rect bounds, double thickness)
    {
        if (Points.Length == 0)
            return;
        var points = Points.Select(point => At(point, bounds)).ToArray();
        var ink = new Pen(Drawing.Brush("Ink"), thickness);
        var halo = new Pen(Drawing.Brush("Paper"), thickness * 2);
        bool closed = Kind != FeatureKind.Line && points.Length >= 3;
        for (int i = 1; i < points.Length; i++)
            Stroke(points[i - 1], points[i]);
        if (closed)
            Stroke(points[^1], points[0]);
        if (Kind == FeatureKind.Line && points.Length == 2)
        {
            context.DrawEllipse(Drawing.Brush("Paper"), ink, points[0], thickness * 1.6, thickness * 1.6);
            context.DrawEllipse(Drawing.Brush("Ink"), halo, points[1], thickness * 1.6, thickness * 1.6);
            if (Direction is { } direction)
            {
                Vector along = points[1] - points[0];
                if (along.Length > 0)
                {
                    along.Normalize();
                    Vector normal = new(-along.Y, along.X);
                    if (direction == CrossingDirection.PositiveToNegative)
                        normal = -normal;
                    Point middle = points[0] + (points[1] - points[0]) / 2;
                    Point end = middle + normal * thickness * 7;
                    Stroke(middle - normal * thickness * 4, end);
                    Stroke(end, end - normal * thickness * 3 + along * thickness * 2);
                    Stroke(end, end - normal * thickness * 3 - along * thickness * 2);
                }
            }
        }

        void Stroke(Point from, Point to)
        {
            context.DrawLine(halo, from, to);
            context.DrawLine(ink, from, to);
        }
    }

    internal static Point At(ImagePoint point, Rect bounds) =>
        new(bounds.X + point.X * bounds.Width, bounds.Y + point.Y * bounds.Height);
}
