using System.Text;
using SkiaSharp;
using ZXingCpp;

namespace SplitBill.Api.Receipts;

/// <summary>照片裡讀到的一個 QR Code。座標都是「轉正後」的照片座標（套用 EXIF 方向），單位 px。</summary>
/// <param name="X">中心點 X</param>
/// <param name="Y">中心點 Y</param>
/// <param name="Size">邊長</param>
/// <param name="Angle">QR 本身朝向：左上角到右上角的方向（度，0 = 正向往右）。用來判斷「右邊」那個 QR 在哪</param>
public sealed record DecodedQr(string Text, double X, double Y, double Size, double Angle);

/// <summary>
/// 從收據照片讀出所有 QR Code 的文字。
///
/// 用 zxing-cpp（ZXingCpp 套件）。真實熱感紙發票用 ZXing.Net 幾乎讀不到：黑點會暈開、
/// 把模組間的白縫吃掉，定位方塊的 1:1:3:1:1 比例跑掉。zxing-cpp 的偵測容錯高很多，
/// 再搭配幾種前處理（縮放、黑色變細、輕微模糊）依序嘗試。
/// 一張照片可能有好幾張發票，讀碼分三段：
///   1. 整張照片：幾種縮放 × 前處理依序試，每個左 QR 都配到右 QR、而且連續兩次沒有新發現就停。
///   2. 切塊：把照片切成互相重疊的幾塊分別讀（平行跑）。實測整張讀的時候，小的 QR 常被旁邊比較大、
///      比較清楚的 QR 蓋過去，每一次只讀到其中幾個；切小塊後每塊裡只有一兩個 QR，就讀得到。
///   3. 補讀：還有配不到對的左 QR（或右 QR），就把它旁邊應該有另一半的位置裁下來、放大再讀。
/// 同一個 QR 在不同嘗試裡會重複讀到：內容相同、位置也相同才算同一個
/// （兩張洗車發票的右 QR 內容可能一模一樣，但位置不同）。
///
/// 褪色很嚴重的發票（黑點斷斷續續）還是可能讀不到，這時靠照片文字辨識（ReceiptTextReader）補。
/// </summary>
public static class ReceiptQrDecoder
{
    private enum Pre { None, Thin, Blur }

    // 依實測效果排序（真實照片：4000×3000、QR 約佔 1/10 寬、熱感紙暈開或輕微褪色）
    private static readonly (int MaxSide, Pre Pre)[] Attempts =
    [
        (2000, Pre.None),
        (int.MaxValue, Pre.Thin),
        (3000, Pre.Thin),
        (int.MaxValue, Pre.Blur),
        (2400, Pre.Thin),
        (1600, Pre.None),
        (int.MaxValue, Pre.None),
        (3000, Pre.Blur),
        (1600, Pre.Thin),
    ];

    private static readonly Encoding Big5;

    static ReceiptQrDecoder()
    {
        // .NET 預設沒有 Big5，要註冊 CodePages 才能用
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        Big5 = Encoding.GetEncoding("big5");
    }

    /// <summary>照片的實際寬高（已套用 EXIF 方向：手機直拍的照片常存成橫的再標「轉 90°」）。解不出圖片時回 null。</summary>
    public static (int Width, int Height)? OrientedSize(byte[] image)
    {
        using var codec = SKCodec.Create(new SKMemoryStream(image));
        if (codec is null) return null;
        var (w, h) = (codec.Info.Width, codec.Info.Height);
        return SwapsAxes(codec.EncodedOrigin) ? (h, w) : (w, h);
    }

    /// <summary>解不出圖片時回 null（不是 JPEG / PNG / WebP 或檔案損壞）。讀碼本身不受方向影響，座標會換算成轉正後的。</summary>
    public static IReadOnlyList<DecodedQr>? Decode(byte[] image)
    {
        // SKBitmap.Decode 遇到不是圖片的資料會丟例外，先用 SKCodec 判斷
        using var codec = SKCodec.Create(new SKMemoryStream(image));
        if (codec is null) return null;
        using var original = SKBitmap.Decode(codec);
        if (original is null) return null;
        using var gray = ToGray(original);
        var toDisplay = OrientationMatrix(codec.EncodedOrigin, original.Width, original.Height);

        // 先用 Latin-1 文字（只拿來判斷左右 QR 和配對），中文等配好對再用正確的編碼解
        var found = new List<(byte[] Bytes, DecodedQr Qr)>();
        bool Add(byte[] bytes, DecodedQr qr)
        {
            if (found.Any(f => f.Bytes.AsSpan().SequenceEqual(bytes) && Distance(f.Qr, qr) < Math.Max(f.Qr.Size, qr.Size) / 2)) return false;
            found.Add((bytes, qr));
            return true;
        }

        // 1. 整張照片
        var quiet = 0;
        foreach (var (maxSide, pre) in Attempts)
        {
            using var scaled = Resize(gray, maxSide);
            using var processed = Preprocess(scaled ?? gray, pre);
            var source = processed ?? scaled ?? gray;
            var scale = (double)gray.Width / source.Width;
            var added = false;
            foreach (var (bytes, position) in Read(source))
                added |= Add(bytes, Locate(Latin(bytes), position, scale, 0, 0, toDisplay));

            quiet = added ? 0 : quiet + 1;
            if (quiet >= 2 && EInvoiceQr.AllPaired(found.Select(f => f.Qr).ToList())) break;
        }

        // 2. 切塊（小照片不用）
        if (Math.Max(gray.Width, gray.Height) > TileSide)
            foreach (var (bytes, qr) in ReadRegions(gray, Tiles(gray.Width, gray.Height), TileVariants, toDisplay))
                Add(bytes, qr);

        // 3. 補讀配不到對的
        var codes = found.Select(f => f.Qr).ToList();
        var pairs = EInvoiceQr.Pair(codes);
        var pairedRights = pairs.Where(p => p.Right is not null).Select(p => p.Right!).ToHashSet(ReferenceEqualityComparer.Instance);
        var lonely = pairs.Where(p => p.Right is null).Select(p => (Qr: p.Left, Direction: 1.0))
            .Concat(codes.Where(c => EInvoiceQr.IsRight(c.Text) && !pairedRights.Contains(c)).Select(c => (Qr: c, Direction: -1.0)))
            .ToList();
        if (lonely.Count > 0)
        {
            toDisplay.TryInvert(out var toStored);
            var regions = lonely.Select(l => PartnerRegion(l.Qr, l.Direction, toStored, gray.Width, gray.Height)).ToList();
            foreach (var (bytes, qr) in ReadRegions(gray, regions, RescueVariants, toDisplay))
                Add(bytes, qr);
        }

        // 文字編碼：每張發票看自己左 QR 的中文編碼參數（0 = Big5，其他當 UTF-8），右 QR 跟著它的左 QR。
        // 發票機通常不加 ECI 標記，讀碼器只能猜編碼，所以這裡拿原始位元組自己解。
        var encodingOf = new Dictionary<DecodedQr, Encoding>(ReferenceEqualityComparer.Instance);
        foreach (var (left, right) in EInvoiceQr.Pair(found.Select(f => f.Qr).ToList()))
        {
            var encoding = EInvoiceQr.EncodingFlag(left.Text) == 0 ? Big5 : Encoding.UTF8;
            encodingOf[left] = encoding;
            if (right is not null) encodingOf[right] = encoding;
        }
        // 沒配到的（右 QR 找不到左 QR、或不是發票的 QR）：照第一張發票的編碼，沒有發票就 UTF-8
        var fallback = encodingOf.Count > 0 ? encodingOf.First().Value : Encoding.UTF8;
        return found.Select(f => f.Qr with { Text = encodingOf.GetValueOrDefault(f.Qr, fallback).GetString(f.Bytes) }).ToList();
    }

    // 切塊：邊長 1500 px、相鄰兩塊重疊 600 px（大於一個 QR，每個 QR 至少完整落在一塊裡）
    private const int TileSide = 1500, TileOverlap = 600;
    private static readonly (double Scale, Pre Pre)[] TileVariants = [(1, Pre.None), (1, Pre.Thin)];
    // 補讀：裁下的區域放大到 QR 約 450 px 寬（Scale = 0 表示自動算倍率）
    private static readonly (double Scale, Pre Pre)[] RescueVariants = [(0, Pre.None), (0, Pre.Thin), (0, Pre.Blur)];

    private static List<SKRectI> Tiles(int w, int h)
    {
        static List<int> Starts(int length)
        {
            var starts = new List<int>();
            for (var p = 0; ; p += TileSide - TileOverlap)
            {
                if (p + TileSide >= length) { starts.Add(Math.Max(0, length - TileSide)); break; }
                starts.Add(p);
            }
            return starts;
        }
        return Starts(w).SelectMany(x => Starts(h).Select(y => SKRectI.Create(x, y, Math.Min(TileSide, w), Math.Min(TileSide, h)))).ToList();
    }

    /// <summary>配不到對的 QR：另一半應該在它自己方向的右邊（右 QR 則是左邊）約 1.9 個 QR 寬。裁一塊 3.6 個 QR 寬的正方形（存檔座標）。</summary>
    private static (SKRectI Rect, double QrSize) PartnerRegion(DecodedQr qr, double direction, SKMatrix toStored, int w, int h)
    {
        var rad = qr.Angle * Math.PI / 180;
        var cx = qr.X + direction * 1.9 * qr.Size * Math.Cos(rad);
        var cy = qr.Y + direction * 1.9 * qr.Size * Math.Sin(rad);
        var half = 1.8 * qr.Size;
        var a = toStored.MapPoint((float)(cx - half), (float)(cy - half));
        var b = toStored.MapPoint((float)(cx + half), (float)(cy + half));
        var rect = SKRectI.Round(new SKRect(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), Math.Max(a.X, b.X), Math.Max(a.Y, b.Y)));
        rect.Intersect(SKRectI.Create(0, 0, w, h));
        return (rect, qr.Size);
    }

    private static IEnumerable<(byte[] Bytes, DecodedQr Qr)> ReadRegions(SKBitmap gray, List<SKRectI> rects, (double Scale, Pre Pre)[] variants, SKMatrix toDisplay) =>
        ReadRegions(gray, rects.Select(r => (r, 0.0)).ToList(), variants, toDisplay);

    /// <summary>每一塊 × 每一種前處理平行讀；結果照原本順序回傳（每次結果一樣，不受執行緒先後影響）。</summary>
    private static IEnumerable<(byte[] Bytes, DecodedQr Qr)> ReadRegions(SKBitmap gray, List<(SKRectI Rect, double QrSize)> regions,
        (double Scale, Pre Pre)[] variants, SKMatrix toDisplay)
    {
        var jobs = regions.Where(r => r.Rect.Width >= 32 && r.Rect.Height >= 32)
            .SelectMany(r => variants.Select(v => (r.Rect, Scale: v.Scale > 0 ? v.Scale : Math.Clamp(450 / Math.Max(1, r.QrSize), 1, 3), v.Pre)))
            .ToList();
        var results = new List<(byte[], DecodedQr)>[jobs.Count];
        Parallel.For(0, jobs.Count, i =>
        {
            var (rect, scale, pre) = jobs[i];
            using var region = CropScaled(gray, rect, scale);
            using var processed = Preprocess(region, pre);
            results[i] = Read(processed ?? region)
                .Select(r => (r.Bytes, Locate(Latin(r.Bytes), r.Position, 1 / scale, rect.Left, rect.Top, toDisplay)))
                .ToList();
        });
        return results.SelectMany(r => r);
    }

    private static SKBitmap CropScaled(SKBitmap gray, SKRectI rect, double scale)
    {
        var info = new SKImageInfo((int)Math.Round(rect.Width * scale), (int)Math.Round(rect.Height * scale), SKColorType.Gray8, SKAlphaType.Opaque);
        var result = new SKBitmap(info);
        using var canvas = new SKCanvas(result);
        using var image = SKImage.FromBitmap(gray);
        canvas.DrawImage(image, SKRect.Create(rect.Left, rect.Top, rect.Width, rect.Height), SKRect.Create(info.Width, info.Height),
            new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None));
        return result;
    }

    /// <summary>讀碼結果的四個角（scale 倍、再加上 offset 是存檔座標）換成轉正後的中心點、邊長、方向。</summary>
    private static DecodedQr Locate(string text, Position p, double scale, int offsetX, int offsetY, SKMatrix toDisplay)
    {
        SKPoint Map(PointI q) => toDisplay.MapPoint((float)(offsetX + q.X * scale), (float)(offsetY + q.Y * scale));
        var (tl, tr, br, bl) = (Map(p.TopLeft), Map(p.TopRight), Map(p.BottomRight), Map(p.BottomLeft));
        var size = (SKPoint.Distance(tl, tr) + SKPoint.Distance(tl, bl)) / 2.0;
        var angle = Math.Atan2(tr.Y - tl.Y, tr.X - tl.X) * 180 / Math.PI;
        return new DecodedQr(text, (tl.X + tr.X + br.X + bl.X) / 4.0, (tl.Y + tr.Y + br.Y + bl.Y) / 4.0, size, angle);
    }

    private static double Distance(DecodedQr a, DecodedQr b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    /// <summary>把「存檔方向」的像素座標換成「顯示方向」（EXIF 1–8）。</summary>
    internal static SKMatrix OrientationMatrix(SKEncodedOrigin origin, int w, int h) => origin switch
    {
        SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
        SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
        SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
        SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
        SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
        _ => SKMatrix.Identity,
    };

    private static List<(byte[] Bytes, Position Position)> Read(SKBitmap gray)
    {
        using var options = new ReaderOptions
        {
            Formats = BarcodeFormat.QRCode,
            TryHarder = true,
            TryRotate = true,
            TryDownscale = true,
            TryInvert = false,
        };
        var results = BarcodeReader.Read(gray.Bytes, gray.Width, gray.Height, ImageFormat.Lum, gray.RowBytes, 1, options);
        try
        {
            return results.Where(r => r.IsValid && r.Bytes is { Length: > 0 }).Select(r => (r.Bytes, r.Position)).ToList();
        }
        finally
        {
            foreach (var r in results) r.Dispose();
        }
    }

    // 只用來判斷是不是左 / 右 QR（前面都是 ASCII），中文部分之後再用正確的編碼解
    private static string Latin(byte[] bytes) => Encoding.Latin1.GetString(bytes);

    /// <summary>EXIF 方向是轉 90° / 270° 的那幾種（寬高對調）。</summary>
    internal static bool SwapsAxes(SKEncodedOrigin origin) =>
        origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;

    private static SKBitmap ToGray(SKBitmap source)
    {
        var gray = new SKBitmap(new SKImageInfo(source.Width, source.Height, SKColorType.Gray8, SKAlphaType.Opaque));
        using var canvas = new SKCanvas(gray);
        using var image = SKImage.FromBitmap(source);
        canvas.DrawImage(image, 0, 0, SKSamplingOptions.Default);
        return gray;
    }

    /// <summary>縮到最長邊 maxSide；已經夠小時回 null（直接用原圖）。</summary>
    private static SKBitmap? Resize(SKBitmap source, int maxSide)
    {
        var longest = Math.Max(source.Width, source.Height);
        if (longest <= maxSide) return null;
        var scale = (double)maxSide / longest;
        var info = new SKImageInfo((int)Math.Round(source.Width * scale), (int)Math.Round(source.Height * scale), SKColorType.Gray8, SKAlphaType.Opaque);
        return source.Resize(info, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
    }

    /// <summary>
    /// Thin：亮部擴張 1 px（等於黑色變細），把暈開黏在一起的模組分開。
    /// Blur：輕微模糊，把熱感紙的顆粒和 JPEG 雜訊抹平。
    /// </summary>
    private static SKBitmap? Preprocess(SKBitmap source, Pre pre)
    {
        if (pre == Pre.None) return null;
        if (pre == Pre.Thin) return Dilate3x3(source);

        using var filter = SKImageFilter.CreateBlur(1.2f, 1.2f);
        var result = new SKBitmap(source.Info);
        using var canvas = new SKCanvas(result);
        using var paint = new SKPaint { ImageFilter = filter };
        using var image = SKImage.FromBitmap(source);
        canvas.Clear(SKColors.White);
        canvas.DrawImage(image, 0, 0, SKSamplingOptions.Default, paint);
        return result;
    }

    /// <summary>
    /// 3×3 最大值濾波（灰階）。拆成橫向、直向各做一次 3 點最大值，結果相同但快很多；
    /// Skia 的 CreateDilate 在 1200 萬像素的照片上要 1 秒以上，這裡約幾十毫秒。
    /// </summary>
    private static SKBitmap Dilate3x3(SKBitmap source)
    {
        int w = source.Width, h = source.Height, stride = source.RowBytes;
        var src = source.GetPixelSpan();
        var horizontal = new byte[stride * h];
        for (var y = 0; y < h; y++)
        {
            var row = src.Slice(y * stride, w);
            var outRow = horizontal.AsSpan(y * stride, w);
            for (var x = 0; x < w; x++)
            {
                var m = row[x];
                if (x > 0 && row[x - 1] > m) m = row[x - 1];
                if (x < w - 1 && row[x + 1] > m) m = row[x + 1];
                outRow[x] = m;
            }
        }

        var result = new SKBitmap(source.Info);
        var dst = result.GetPixelSpan();
        for (var y = 0; y < h; y++)
        {
            var up = horizontal.AsSpan(Math.Max(0, y - 1) * stride, w);
            var mid = horizontal.AsSpan(y * stride, w);
            var down = horizontal.AsSpan(Math.Min(h - 1, y + 1) * stride, w);
            var outRow = dst.Slice(y * result.RowBytes, w);
            for (var x = 0; x < w; x++) outRow[x] = Math.Max(mid[x], Math.Max(up[x], down[x]));
        }
        return result;
    }
}
