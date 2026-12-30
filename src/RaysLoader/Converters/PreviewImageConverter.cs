using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media.Imaging;
using RaysLoader.Models;
using Windows.Storage.Streams;

namespace RaysLoader.Converters;

/// <summary>
/// Shows a preview that the app has already loaded and checked. Unlike a link, it can never make the
/// page request anything.
/// </summary>
public sealed class PreviewImageConverter : IValueConverter
{
    // Wider than any tile. Nothing larger is kept in memory once it is decoded.
    private const int DecodedWidth = 240;

    public object? Convert(object value, Type targetType, object parameter, string language)
    {
        if (value is not byte[] { Length: > 0 } bytes) return null;
        var image = new BitmapImage { DecodePixelType = DecodePixelType.Logical, DecodePixelWidth = DecodedWidth };
        _ = DecodeAsync(image, bytes);
        return image;
    }

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();

    private static async Task DecodeAsync(BitmapImage image, byte[] bytes)
    {
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            await image.SetSourceAsync(stream);
        }
        catch (Exception exception)
        {
            // Windows reports a broken image in many ways. It stays empty, and the icon behind it shows.
            System.Diagnostics.Debug.WriteLine($"A preview could not be decoded: {exception.GetType().Name}");
        }
    }
}

/// <summary>The icon behind a preview, which stands for the type of file when there is no preview.</summary>
public sealed class BunkrMediaKindToGlyphConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, string language) => value switch
    {
        BunkrMediaKind.Video => "\uE714",
        BunkrMediaKind.Image => "\uE8B9",
        _ => "\uE7C3",
    };

    public object ConvertBack(object value, Type targetType, object parameter, string language) => throw new NotSupportedException();
}
