using VTag.Inference;
using VTag.Storage;
using Frame = VTag.Media.VideoFrame;

namespace VTag.Worker;

internal sealed class VehicleDetailClassifier(IFrameDetector detector)
{
    internal (DetailAttribute<DetailVehicle>?, DetailAttribute<DetailColor>?) Classify(
        Frame frame, SourceBox target, string key, CancellationToken cancellationToken)
    {
        if (target.Width < 18 || target.Height < 18)
            return (null, null);
        var reference = frame.Reference;
        var source = new FrameReference(Guid.Parse(reference.MediaId), reference.StreamIndex, reference.Pts,
            reference.TimeBase.Numerator, reference.TimeBase.Denominator);
        var input = new VideoFrame(source, TimeSpan.Zero, frame.Width, frame.Height, frame.Stride,
            PixelFormat.Bgr24, frame.Pixels);
        var detections = detector.Detect(input, cancellationToken);
        var candidates = detections.Select(item => (Detection: item, Overlap: Overlap(target, item.Box)))
            .Where(item => item.Detection.Class != ObjectClass.Person && item.Overlap >= 0.35 && item.Detection.Score >= 0.40)
            .OrderByDescending(item => item.Overlap * item.Detection.Score).ToArray();
        if (candidates.Length == 0)
            return (null, null);
        var selected = candidates[0];
        if (candidates.Skip(1).Any(item => item.Detection.Class != selected.Detection.Class &&
                item.Overlap * item.Detection.Score >= 0.85 * selected.Overlap * selected.Detection.Score))
            return (null, null);

        var vehicle = Enum.Parse<DetailVehicle>(selected.Detection.Class.ToString());
        var box = selected.Detection.Box;
        var objectBox = new PixelBox((float)Math.Max(box.Left, target.X), (float)Math.Max(box.Top, target.Y),
            (float)Math.Min(box.Right, target.X + target.Width), (float)Math.Min(box.Bottom, target.Y + target.Height));
        var riders = detections.Where(item => item.Class == ObjectClass.Person).Select(item => item.Box).ToArray();
        var color = BodyColor(frame, objectBox, vehicle, riders, key, cancellationToken);
        return (new DetailAttribute<DetailVehicle>(vehicle, selected.Detection.Score, key), color);
    }

    private static double Overlap(SourceBox target, PixelBox box)
    {
        double width = Math.Max(0, Math.Min(box.Right, target.X + target.Width) - Math.Max(box.Left, target.X));
        double height = Math.Max(0, Math.Min(box.Bottom, target.Y + target.Height) - Math.Max(box.Top, target.Y));
        double area = width * height;
        return area / (target.Width * target.Height + (box.Right - box.Left) * (box.Bottom - box.Top) - area);
    }

    private static DetailAttribute<DetailColor>? BodyColor(Frame frame, PixelBox box, DetailVehicle vehicle,
        PixelBox[] riders, string key, CancellationToken cancellationToken)
    {
        bool twoWheels = vehicle is DetailVehicle.Motorcycle or DetailVehicle.Bicycle;
        double width = box.Right - box.Left, height = box.Bottom - box.Top;
        int left = Math.Clamp((int)Math.Ceiling(box.Left + width * 0.18), 0, frame.Width);
        int right = Math.Clamp((int)Math.Floor(box.Right - width * 0.18), 0, frame.Width);
        int top = Math.Clamp((int)Math.Ceiling(box.Top + height * (twoWheels ? 0.55 : 0.46)), 0, frame.Height);
        int bottom = Math.Clamp((int)Math.Floor(box.Top + height * 0.79), 0, frame.Height);
        var votes = new int[Enum.GetValues<DetailColor>().Length];
        int available = 0;
        int illuminated = 0;
        var pixels = frame.Pixels.Span;
        for (int y = top; y < bottom; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int x = left; x < right; x++)
            {
                if (twoWheels && riders.Any(rider => x >= rider.Left && x < rider.Right &&
                        y >= rider.Top && y < rider.Bottom))
                    continue;
                int offset = y * frame.Stride + x * 3;
                var (color, light) = PixelColor(pixels[offset + 2], pixels[offset + 1], pixels[offset]);
                available++;
                if (light)
                    illuminated++;
                votes[(int)color]++;
            }
        }
        if (available < 24 || illuminated < available * 0.45)
            return null;
        var ranked = votes.Select((count, id) => (Count: count, Color: (DetailColor)id))
            .OrderByDescending(item => item.Count).Take(2).ToArray();
        double confidence = ranked[0].Count / (double)available;
        return confidence >= 0.52 && ranked[0].Count - ranked[1].Count >= available * 0.16
            ? new DetailAttribute<DetailColor>(ranked[0].Color, confidence, key) : null;
    }

    private static (DetailColor Color, bool Illuminated) PixelColor(int red, int green, int blue)
    {
        int max = Math.Max(red, Math.Max(green, blue)), min = Math.Min(red, Math.Min(green, blue));
        int chroma = max - min;
        if (max < 65)
            return (DetailColor.Black, max >= 42);
        if (chroma < max * 0.22)
            return (max >= 180 ? DetailColor.White : DetailColor.Gray, true);
        double hue = max == red ? 60d * (green - blue) / chroma
            : max == green ? 120d + 60d * (blue - red) / chroma : 240d + 60d * (red - green) / chroma;
        if (hue < 0)
            hue += 360;
        return (hue switch
        {
            < 16 or >= 340 => DetailColor.Red,
            < 42 => DetailColor.Orange,
            < 66 => DetailColor.Yellow,
            < 165 => DetailColor.Green,
            < 255 => DetailColor.Blue,
            _ => DetailColor.Purple
        }, true);
    }
}
