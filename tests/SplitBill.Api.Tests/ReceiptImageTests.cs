using SkiaSharp;
using SplitBill.Api.Receipts;

namespace SplitBill.Api.Tests;

public class ReceiptImageTests
{
    [Fact]
    public void Thumbnail_is_small_and_keeps_the_proportions()
    {
        using var thumbnail = SKBitmap.Decode(ReceiptImage.Thumbnail(Photo(1200, 2400)));
        Assert.Equal((128, 256), (thumbnail.Width, thumbnail.Height));
    }

    [Fact]
    public void Thumbnail_turns_a_sideways_phone_photo_upright()
    {
        // 存檔是橫的、左紅右藍；EXIF 6 要順時針轉 90°，看到的是直的、上紅下藍
        using var thumbnail = SKBitmap.Decode(ReceiptImage.Thumbnail(WithOrientation(Photo(2400, 1200), 6)));
        Assert.Equal((128, 256), (thumbnail.Width, thumbnail.Height));
        Assert.True(thumbnail.GetPixel(64, 20).Red > 200);
        Assert.True(thumbnail.GetPixel(64, 236).Blue > 200);
    }

    [Fact]
    public void Small_photos_are_not_enlarged()
    {
        using var thumbnail = SKBitmap.Decode(ReceiptImage.Thumbnail(Photo(60, 90)));
        Assert.Equal((60, 90), (thumbnail.Width, thumbnail.Height));
    }

    [Fact]
    public void Not_an_image_gives_null() => Assert.Null(ReceiptImage.Thumbnail("not an image"u8.ToArray()));

    private static byte[] Photo(int width, int height)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        surface.Canvas.Clear(SKColors.Blue);
        using var red = new SKPaint { Color = SKColors.Red };
        surface.Canvas.DrawRect(0, 0, width / 2f, height, red);
        using var image = surface.Snapshot();
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, 90);
        return data.ToArray();
    }

    /// <summary>在 JPEG 開頭（FF D8 之後）插入只有方向的 EXIF。</summary>
    private static byte[] WithOrientation(byte[] jpeg, byte orientation) =>
    [
        .. jpeg[..2],
        0xFF, 0xE1, 0, 34, .. "Exif\0\0"u8,
        .. "MM"u8, 0, 42, 0, 0, 0, 8, 0, 1,
        0x01, 0x12, 0, 3, 0, 0, 0, 1, 0, orientation, 0, 0, 0, 0, 0, 0,
        .. jpeg[2..],
    ];
}
