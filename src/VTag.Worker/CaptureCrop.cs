using VTag.Storage;

namespace VTag.Worker;

internal readonly record struct CaptureCrop(int Left, int Top, int Right, int Bottom)
{
    internal static CaptureCrop Around(SourceBox box, double padding, int width, int height) => new(
        Math.Max(0, (int)Math.Floor(box.X - box.Width * padding)),
        Math.Max(0, (int)Math.Floor(box.Y - box.Height * padding)),
        Math.Min(width, (int)Math.Ceiling(box.X + box.Width * (1 + padding))),
        Math.Min(height, (int)Math.Ceiling(box.Y + box.Height * (1 + padding))));
}
