namespace VTag.Inference;

internal readonly record struct Letterbox(int Left, int Top, float ScaleX, float ScaleY);

internal static class YoloPreprocessor
{
    public static Letterbox Write(VideoFrame frame, int width, int height, Span<float> tensor,
        CancellationToken cancellationToken)
    {
        double scale = Math.Min((double)width / frame.Width, (double)height / frame.Height);
        int resizedWidth = Math.Clamp((int)Math.Round(frame.Width * scale), 1, width);
        int resizedHeight = Math.Clamp((int)Math.Round(frame.Height * scale), 1, height);
        int left = (width - resizedWidth) / 2;
        int top = (height - resizedHeight) / 2;
        int plane = width * height;
        float scaleX = (float)resizedWidth / frame.Width;
        float scaleY = (float)resizedHeight / frame.Height;
        tensor.Fill(114f / 255f);

        int red = frame.Format == PixelFormat.Rgb24 ? 0 : 2;
        int blue = 2 - red;
        var pixels = frame.Pixels.Span;
        for (int y = 0; y < resizedHeight; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            float sourceY = Math.Clamp((y + 0.5f) / scaleY - 0.5f, 0, frame.Height - 1);
            int y0 = (int)sourceY;
            int row0 = y0 * frame.Stride;
            int row1 = Math.Min(y0 + 1, frame.Height - 1) * frame.Stride;
            float dy = sourceY - y0;

            for (int x = 0; x < resizedWidth; x++)
            {
                float sourceX = Math.Clamp((x + 0.5f) / scaleX - 0.5f, 0, frame.Width - 1);
                int x0 = (int)sourceX;
                int col0 = x0 * frame.BytesPerPixel;
                int col1 = Math.Min(x0 + 1, frame.Width - 1) * frame.BytesPerPixel;
                float dx = sourceX - x0;
                int target = (y + top) * width + left + x;

                tensor[target] = Interpolate(pixels, row0, row1, col0 + red, col1 + red, dx, dy);
                tensor[plane + target] = Interpolate(pixels, row0, row1, col0 + 1, col1 + 1, dx, dy);
                tensor[plane * 2 + target] = Interpolate(pixels, row0, row1, col0 + blue, col1 + blue, dx, dy);
            }
        }

        return new Letterbox(left, top, scaleX, scaleY);
    }

    private static float Interpolate(ReadOnlySpan<byte> pixels, int row0, int row1, int col0,
        int col1, float dx, float dy)
    {
        float upper = pixels[row0 + col0] + (pixels[row0 + col1] - pixels[row0 + col0]) * dx;
        float lower = pixels[row1 + col0] + (pixels[row1 + col1] - pixels[row1 + col0]) * dx;
        return (upper + (lower - upper) * dy) / 255f;
    }
}
