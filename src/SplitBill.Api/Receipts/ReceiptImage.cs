using SkiaSharp;

namespace SplitBill.Api.Receipts;

/// <summary>把收據照片縮小、套用 EXIF 方向（轉成正的），輸出 JPEG。</summary>
public static class ReceiptImage
{
    /// <summary>縮圖的短邊（像素）。畫面上是 40 px 寬，手機螢幕的 3 倍密度也夠清楚。</summary>
    private const int ThumbnailSide = 128;

    /// <summary>長邊不超過 maxSide；不是圖片時回 null。</summary>
    public static byte[]? Shrink(byte[] photo, int maxSide)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(photo));
        if (codec is null) return null;
        using var bitmap = SKBitmap.Decode(codec);
        return bitmap is null ? null : ToJpeg(bitmap, codec.EncodedOrigin, (double)maxSide / Math.Max(bitmap.Width, bitmap.Height), 85);
    }

    /// <summary>列表用的縮圖（幾 KB）；不是圖片時回 null。</summary>
    public static byte[]? Thumbnail(byte[] photo)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(photo));
        if (codec is null) return null;
        // JPEG 可以直接解成 1/8–7/8 的大小，比整張 1200 萬像素解開再縮快很多；先解成兩倍大，再縮才不會糊
        var scale = Math.Min(1f, 2f * ThumbnailSide / Math.Min(codec.Info.Width, codec.Info.Height));
        var size = codec.GetScaledDimensions(scale);
        using var bitmap = new SKBitmap(new SKImageInfo(size.Width, size.Height));
        if (codec.GetPixels(bitmap.Info, bitmap.GetPixels()) is not (SKCodecResult.Success or SKCodecResult.IncompleteInput)) return null;
        return ToJpeg(bitmap, codec.EncodedOrigin, (double)ThumbnailSide / Math.Min(size.Width, size.Height), 75);
    }

    private static byte[] ToJpeg(SKBitmap bitmap, SKEncodedOrigin origin, double scale, int quality)
    {
        scale = Math.Min(1.0, scale);
        var (w, h) = ReceiptQrDecoder.SwapsAxes(origin) ? (bitmap.Height, bitmap.Width) : (bitmap.Width, bitmap.Height);
        using var surface = SKSurface.Create(new SKImageInfo((int)Math.Round(w * scale), (int)Math.Round(h * scale)));
        var canvas = surface.Canvas;
        canvas.Clear(SKColors.White);
        canvas.Scale((float)scale);
        canvas.Concat(ReceiptQrDecoder.OrientationMatrix(origin, bitmap.Width, bitmap.Height));
        using var image = SKImage.FromBitmap(bitmap);
        canvas.DrawImage(image, 0, 0, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        using var snapshot = surface.Snapshot();
        using var data = snapshot.Encode(SKEncodedImageFormat.Jpeg, quality);
        return data.ToArray();
    }
}
