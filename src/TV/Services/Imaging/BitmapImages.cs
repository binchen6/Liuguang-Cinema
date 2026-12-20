using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace TV.Services.Imaging;

internal static class BitmapImages
{
    public static Task<BitmapImage> FromBytesAsync(byte[] bytes, CancellationToken token = default) =>
        FromBytesAsync(bytes,false,token);

    public static async Task<BitmapImage> FromBytesAsync(byte[] bytes, bool siteImage, CancellationToken token)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream))
        {
            writer.WriteBytes(bytes);
            await writer.StoreAsync().AsTask(token);
            writer.DetachStream();
        }
        stream.Seek(0);
        if (siteImage)
        {
            var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(stream).AsTask(token);
            if (decoder.PixelWidth is 0 or > 4096 || decoder.PixelHeight is 0 or > 4096 ||
                (long)decoder.PixelWidth * decoder.PixelHeight > 16_000_000 || decoder.FrameCount != 1 ||
                !decoder.DecoderInformation.MimeTypes.Any(type => type is "image/png" or "image/jpeg"))
                throw new InvalidDataException();
            stream.Seek(0);
        }
        var image = new BitmapImage();
        if (siteImage) image.DecodePixelWidth = 720;
        await image.SetSourceAsync(stream).AsTask(token);
        return image;
    }
}
