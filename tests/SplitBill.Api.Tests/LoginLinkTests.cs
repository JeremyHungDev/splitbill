using System.Xml.Linq;
using SkiaSharp;
using SplitBill.Api.Identity;
using SplitBill.Api.Receipts;

namespace SplitBill.Api.Tests;

public class LoginLinkTests
{
    [Theory]
    [InlineData("https://example.test", "https://example.test/?openExternalBrowser=1#/login/abc")]
    [InlineData("http://192.168.1.10:8090/", "http://192.168.1.10:8090/?openExternalBrowser=1#/login/abc")]
    [InlineData("http://localhost:8090", null)]   // 其他裝置連不到
    [InlineData("http://127.0.0.1:8090", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void PublicLoginUrl_only_for_addresses_other_devices_can_open(string? publicUrl, string? expected) =>
        Assert.Equal(expected, LoginLinks.PublicLoginUrl(publicUrl, "abc"));

    /// <summary>把 SVG 照 viewBox 放大畫成圖片，再掃一次。</summary>
    [Fact]
    public void QrSvg_scans_back_to_the_link()
    {
        var url = LoginLinks.PublicLoginUrl("https://some-computer.example.test", new string('x', 43))!;
        var svg = XDocument.Parse(LoginLinks.QrSvg(url)).Root!;
        var size = int.Parse(((string)svg.Attribute("viewBox")!).Split(' ')[2]);
        var modules = svg.Descendants().Single(e => e.Name.LocalName == "path").Attribute("d")!.Value;

        const int scale = 8;
        using var bitmap = new SKBitmap(size * scale, size * scale);
        using (var canvas = new SKCanvas(bitmap))
        using (var path = SKPath.ParseSvgPathData(modules))
        using (var black = new SKPaint { Color = SKColors.Black })
        {
            canvas.Clear(SKColors.White);
            canvas.Scale(scale);
            canvas.DrawPath(path, black);
        }
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        Assert.Equal(url, Assert.Single(ReceiptQrDecoder.Decode(png.ToArray())!).Text);
    }
}
