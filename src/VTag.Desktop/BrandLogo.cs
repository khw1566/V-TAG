using System.Windows;
using System.Windows.Media;
using System.Xml.Linq;

namespace VTag.Desktop;

internal static class BrandLogo
{
    internal static ImageSource Image { get; } = LoadImage();

    private static DrawingImage LoadImage()
    {
        var uri = new Uri("/VTag.Desktop;component/Assets/vtag-logo.svg", UriKind.Relative);
        using var stream = Application.GetResourceStream(uri)!.Stream;
        XNamespace svg = "http://www.w3.org/2000/svg";
        var path = XDocument.Load(stream).Root!.Element(svg + "path")!;
        string fillRule = (string?)path.Attribute("fill-rule") == "evenodd" ? "F0" : "F1";
        var geometry = Geometry.Parse($"{fillRule} {path.Attribute("d")!.Value}");
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(path.Attribute("fill")!.Value));
        var image = new DrawingImage(new GeometryDrawing(brush, null, geometry));
        image.Freeze();
        return image;
    }
}
