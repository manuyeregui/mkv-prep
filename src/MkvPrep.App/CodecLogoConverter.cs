using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MkvPrep.App;

/// <summary>Codec family marks for audio track rows, with a neutral speaker for other formats.</summary>
public sealed class CodecLogoConverter : IValueConverter
{
    private static readonly Brush LogoInk = CreateInk();

    // Vector paths from Simple Icons (see THIRD-PARTY-NOTICES.txt).
    private const string DolbyPath = "M0 3.564v16.872h2.488c4.648 0 8.438-3.788 8.438-8.436s-3.79-8.436-8.438-8.436H0zm21.512 0c-4.648 0-8.438 3.788-8.438 8.436s3.79 8.436 8.438 8.436H24V3.564h-2.488z";
    private const string DtsPath = "m23.556 14.346-1.194-1.173a.841.841 0 0 1 .604-1.445h.59a.346.346 0 0 0 .349-.343v-.636H18.97a1.492 1.492 0 0 0-1.507 1.477v.003c0 .396.16.775.444 1.05l1.201 1.18a.841.841 0 0 1-.604 1.446h-1.849a1.306 1.306 0 0 1-1.317-1.294v-2.876h1.135a.346.346 0 0 0 .35-.343v-.636h-1.485V7.587l-3.866 1.66v1.494h-1.87V7.123h-2.87a.986.986 0 0 0-.997.98v2.638H3.67C1.514 10.741 0 11.893 0 13.81c0 1.71 1.776 3.068 3.676 3.068h4.615a1.306 1.306 0 0 0 1.318-1.294v-3.855h1.863v2.503c0 1.423.874 2.646 2.65 2.646h8.371A1.492 1.492 0 0 0 24 15.4v-.003a1.444 1.444 0 0 0-.444-1.051zM5.729 15.683a.217.217 0 0 1-.219.214h-.13c-1.34 0-1.835-.908-1.85-2.088.015-1.216.525-2.088 1.85-2.088h.349v3.962z";

    private static readonly Lazy<ImageSource> GenericAudio = new(CreateSpeaker);

    private static readonly IReadOnlyDictionary<string, Lazy<ImageSource>> Logos = new Dictionary<string, Lazy<ImageSource>>(StringComparer.OrdinalIgnoreCase)
    {
        ["dolby"] = new(() => FromVector(DolbyPath)),
        ["dts"] = new(() => FromVector(DtsPath)),
        ["aac"] = new(() => FromRaster("aac", tint: true)),
        ["flac"] = new(() => FromRaster("flac", tint: true, crop: new Int32Rect(16, 103, 288, 113))),
        ["opus"] = new(() => FromRaster("opus", tint: true)),
        ["mp3"] = new(() => FromRaster("mp3", tint: true)),
        ["vorbis"] = new(() => FromRaster("vorbis", tint: false))
    };

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string family || string.IsNullOrWhiteSpace(family))
            return null!;

        return Logos.TryGetValue(family, out var logo) ? logo.Value : GenericAudio.Value;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => Binding.DoNothing;

    private static ImageSource FromVector(string path)
    {
        // F1 corresponds to SVG's default nonzero fill rule.
        var drawing = new GeometryDrawing(LogoInk, null, Geometry.Parse("F1 " + path));
        return FreezeImage(drawing);
    }

    private static ImageSource FromRaster(string name, bool tint, Int32Rect? crop = null)
    {
        BitmapSource bitmap = new BitmapImage(new Uri($"pack://application:,,,/MkvPrep;component/Assets/CodecLogos/{name}.png", UriKind.Absolute));
        if (crop is { } bounds)
            bitmap = new CroppedBitmap(bitmap, bounds);
        bitmap.Freeze();

        if (!tint)
            return bitmap;

        // The original logo PNG remains unmodified. Its alpha channel supplies a
        // monochrome silhouette with sufficient contrast on dark table rows.
        var mask = new ImageBrush(bitmap) { Stretch = Stretch.Fill };
        var drawing = new DrawingGroup { OpacityMask = mask };
        drawing.Children.Add(new GeometryDrawing(LogoInk, null,
            new RectangleGeometry(new Rect(0, 0, bitmap.PixelWidth, bitmap.PixelHeight))));

        return FreezeImage(drawing);
    }

    private static ImageSource CreateSpeaker()
    {
        var drawing = new DrawingGroup();
        drawing.Children.Add(new GeometryDrawing(LogoInk, null,
            Geometry.Parse("M 2,9 H 6 L 11,5 V 19 L 6,15 H 2 Z")));
        var pen = new Pen(LogoInk, 1.8) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        drawing.Children.Add(new GeometryDrawing(null, pen,
            Geometry.Parse("M 14,9 Q 18,12 14,15 M 17,6 Q 24,12 17,18")));
        return FreezeImage(drawing);
    }

    private static Brush CreateInk()
    {
        var ink = new SolidColorBrush(Color.FromRgb(232, 237, 243));
        ink.Freeze();
        return ink;
    }

    private static ImageSource FreezeImage(Drawing drawing)
    {
        var image = new DrawingImage(drawing);
        image.Freeze();
        return image;
    }
}
