using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace SplitBill.Api.Receipts;

public static class ReceiptEndpoints
{
    public const int MaxPhotoBytes = 10 * 1024 * 1024;

    // 資料庫裡的 JSONB 欄位固定用這組設定（和 HTTP 回應的設定分開，避免日後改 API 格式時讀不回舊資料）
    private static readonly JsonSerializerOptions StorageJson = JsonSerializerOptions.Web;

    public static IEndpointRouteBuilder MapReceiptEndpoints(this IEndpointRouteBuilder app)
    {
        var receipts = app.MapGroup("/groups/{groupId:guid}/receipts").WithTags("Receipts");

        receipts.MapPost("/", UploadReceipt)
            .WithName("UploadReceipt")
            // 身分 cookie 是 SameSite=Lax，別的網站發出的 POST 不會帶上，所以不需要 antiforgery token
            .DisableAntiforgery()
            .WithMetadata(new RequestSizeLimitAttribute(MaxPhotoBytes + 64 * 1024));
        receipts.MapGet("/{receiptId:guid}", GetReceipt).WithName("GetReceipt");
        receipts.MapGet("/{receiptId:guid}/photo", GetReceiptPhoto).WithName("GetReceiptPhoto");
        receipts.MapGet("/{receiptId:guid}/thumbnail", GetReceiptThumbnail).WithName("GetReceiptThumbnail");
        receipts.MapPost("/{receiptId:guid}/read-text", ReadReceiptText).WithName("ReadReceiptText");

        app.MapPost("/einvoice/parse", ParseEInvoice).WithTags("Receipts").WithName("ParseEInvoice");
        return app;
    }

    /// <summary>上傳收據照片（multipart/form-data，欄位名稱 photo）。同一張照片重傳回 200 和既有的那筆。</summary>
    public static async Task<IResult> UploadReceipt(Guid groupId, IFormFile? photo, NpgsqlDataSource db)
    {
        if (photo is null || photo.Length == 0)
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["photo"] = ["請上傳照片（欄位名稱 photo）"] });
        if (photo.Length > MaxPhotoBytes)
            return Results.Problem(statusCode: 413, title: $"照片不能超過 {MaxPhotoBytes / 1024 / 1024} MB");

        byte[] bytes;
        await using (var stream = photo.OpenReadStream())
        using (var buffer = new MemoryStream((int)photo.Length))
        {
            await stream.CopyToAsync(buffer);
            bytes = buffer.ToArray();
        }

        // 用檔案內容判斷格式，不相信客戶端給的 Content-Type 和副檔名
        var contentType = SniffImageType(bytes);
        if (contentType is null)
            return Results.Problem(statusCode: 415, title: "只接受 JPEG、PNG、WebP 照片");

        await using var conn = await db.OpenConnectionAsync();
        if (!await conn.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM groups WHERE id = @groupId)", new { groupId }))
            return Results.Problem(statusCode: 404, title: "找不到群組");

        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var existing = await LoadStored(conn, groupId, sha256: sha256);
        if (existing is not null)
        {
            // 又要用了：重新算 7 天，記到一半才不會被 ReceiptCleanup 清掉
            await conn.ExecuteAsync("UPDATE receipts SET uploaded_at = now() WHERE id = @Id", new { existing.Id });

            // 同一張照片再傳一次：讀碼器或解析器改進後，重傳就能拿到新結果。
            // 一律重讀照片（一秒左右；重傳不常發生）：存下來的 QR 都配好對，也可能漏了照片裡的另一張發票。
            // 新讀的比較少時（讀碼偶爾有差）保留存下來的。
            var codes = existing.QrCodes;
            var fresh = ReceiptQrDecoder.Decode(bytes) ?? [];
            if (codes is null || fresh.Count > codes.Count) codes = fresh;
            var invoices = EInvoiceQr.ParseAll(codes);
            var (w, h) = ReceiptQrDecoder.OrientedSize(bytes) ?? (existing.Width, existing.Height);
            if (Json(invoices) != Json(existing.EInvoices) || Json(codes) != Json(existing.QrCodes) || (w, h) != (existing.Width, existing.Height))
            {
                await conn.ExecuteAsync(
                    """
                    UPDATE receipts SET qr_texts = @texts, qr_codes = CAST(@codes AS jsonb), einvoices = CAST(@invoices AS jsonb),
                                        width = @w, height = @h
                    WHERE id = @id
                    """,
                    new
                    {
                        texts = codes.Select(c => c.Text).ToArray(), codes = Json(codes), invoices = Json(invoices), w, h, id = existing.Id,
                    });
                existing = existing with { QrCodes = codes, QrTexts = codes.Select(c => c.Text).ToList(), EInvoices = invoices, Width = w, Height = h };
            }
            return Results.Ok(ToResponse(existing));
        }

        // 讀尺寸和 QR Code（CPU 運算，不碰資料庫）；寬高是套用 EXIF 方向後的實際方向
        if (ReceiptQrDecoder.OrientedSize(bytes) is not var (width, height))
            return Results.Problem(statusCode: 415, title: "照片無法解碼（檔案可能損壞）");
        var qrCodes = ReceiptQrDecoder.Decode(bytes) ?? [];
        var einvoices = EInvoiceQr.ParseAll(qrCodes);

        var id = Guid.CreateVersion7();
        var inserted = await conn.ExecuteScalarAsync<Guid?>(
            """
            INSERT INTO receipts (id, group_id, content_type, size_bytes, sha256, photo, width, height, qr_texts, qr_codes, einvoices)
            VALUES (@id, @groupId, @contentType, @size, @sha256, @bytes, @width, @height, @qrTexts,
                    CAST(@qrCodes AS jsonb), CAST(@einvoices AS jsonb))
            ON CONFLICT (group_id, sha256) DO NOTHING
            RETURNING id
            """,
            new
            {
                id, groupId, contentType, size = bytes.Length, sha256, bytes, width, height,
                qrTexts = qrCodes.Select(c => c.Text).ToArray(),
                qrCodes = Json(qrCodes),
                einvoices = Json(einvoices),
            });

        // 同一張照片同時傳了兩次，另一個請求先寫進去了：回那一筆
        if (inserted is null)
            return Results.Ok(ToResponse((await LoadStored(conn, groupId, sha256: sha256))!));

        var created = await LoadStored(conn, groupId, receiptId: id);
        return Results.Created($"/groups/{groupId}/receipts/{id}", ToResponse(created!));
    }

    private static string? Json<T>(T? value) => value is null ? null : JsonSerializer.Serialize(value, StorageJson);

    private static async Task<IResult> GetReceipt(Guid groupId, Guid receiptId, NpgsqlDataSource db)
    {
        await using var conn = await db.OpenConnectionAsync();
        var receipt = await LoadStored(conn, groupId, receiptId: receiptId);
        return receipt is null ? Results.Problem(statusCode: 404, title: "找不到收據") : Results.Ok(ToResponse(receipt));
    }

    private static Task<IResult> GetReceiptPhoto(Guid groupId, Guid receiptId, NpgsqlDataSource db, HttpContext http) =>
        SendPhoto(groupId, receiptId, db, http, thumbnail: false);

    /// <summary>列表用的小圖。每次從原圖現縮，不另外存：瀏覽器會快取，舊照片也直接能用。</summary>
    private static Task<IResult> GetReceiptThumbnail(Guid groupId, Guid receiptId, NpgsqlDataSource db, HttpContext http) =>
        SendPhoto(groupId, receiptId, db, http, thumbnail: true);

    private static async Task<IResult> SendPhoto(Guid groupId, Guid receiptId, NpgsqlDataSource db, HttpContext http, bool thumbnail)
    {
        await using var conn = await db.OpenConnectionAsync();
        var row = await conn.QuerySingleOrDefaultAsync<PhotoRow>(
            "SELECT content_type AS ContentType, photo AS Photo, sha256 AS Sha256 FROM receipts WHERE id = @receiptId AND group_id = @groupId",
            new { receiptId, groupId });
        if (row is null) return Results.Problem(statusCode: 404, title: "找不到收據");

        var (bytes, contentType, tag) = (row.Photo, row.ContentType, row.Sha256);
        if (thumbnail)
        {
            if (ReceiptImage.Thumbnail(row.Photo) is not { } small) return Results.Problem(statusCode: 422, title: "照片無法解碼");
            (bytes, contentType, tag) = (small, "image/jpeg", row.Sha256 + "-thumb");
        }

        // 照片內容不會變（換照片就是新的一筆），可以長時間快取
        http.Response.Headers.CacheControl = "private, max-age=31536000, immutable";
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Results.Bytes(bytes, contentType, entityTag: new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{tag}\""));
    }

    /// <summary>
    /// 用本機 Ollama 讀照片上印的文字（每張發票的店名、開立時間…），存起來並回傳更新後的收據。
    /// 讀過就直接回存下來的結果；什麼都沒讀到（同一張照片再傳一次，可能已經改進了）或 force=true 時重讀。模型第一次載入要 30 秒左右，之後一張約 5–10 秒。
    /// </summary>
    private static async Task<IResult> ReadReceiptText(Guid groupId, Guid receiptId, bool? force, NpgsqlDataSource db,
        ReceiptTextReader reader, CancellationToken cancellationToken)
    {
        await using var conn = await db.OpenConnectionAsync(cancellationToken);
        var receipt = await LoadStored(conn, groupId, receiptId: receiptId);
        if (receipt is null) return Results.Problem(statusCode: 404, title: "找不到收據");
        if (receipt.TextRead is { Invoices.Count: > 0 } && force != true) return Results.Ok(ToResponse(receipt));

        var photo = await conn.ExecuteScalarAsync<byte[]>("SELECT photo FROM receipts WHERE id = @receiptId", new { receiptId });
        ReceiptTextRead text;
        try
        {
            text = await reader.ReadAsync(photo!, cancellationToken);
        }
        catch (ReceiptTextReaderException ex)
        {
            return Results.Problem(statusCode: ex.StatusCode, title: ex.Message);
        }

        await conn.ExecuteAsync("UPDATE receipts SET text_read = CAST(@json AS jsonb) WHERE id = @receiptId",
            new { json = Json(text), receiptId });
        return Results.Ok(ToResponse(receipt with { TextRead = text }));
    }

    private static IResult ParseEInvoice(ParseEInvoiceRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.Left))
            return Results.ValidationProblem(new Dictionary<string, string[]> { ["left"] = ["請提供左邊 QR Code 的文字"] });
        var invoice = EInvoiceQr.TryParse(request.Left.Trim(), request.Right?.Trim(), out var error);
        return invoice is null
            ? Results.ValidationProblem(new Dictionary<string, string[]> { ["left"] = [error!] })
            : Results.Ok(invoice);
    }

    private static async Task<StoredReceipt?> LoadStored(NpgsqlConnection conn, Guid groupId, Guid? receiptId = null, string? sha256 = null)
    {
        var row = await conn.QuerySingleOrDefaultAsync<ReceiptRow>(
            """
            SELECT id, group_id AS GroupId, content_type AS ContentType, size_bytes AS SizeBytes, width, height,
                   uploaded_at AS UploadedAt, array_to_json(qr_texts)::text AS QrTextsJson, qr_codes::text AS QrCodesJson,
                   einvoices::text AS EInvoicesJson, text_read::text AS TextJson
            FROM receipts
            WHERE group_id = @groupId AND (id = @receiptId OR sha256 = @sha256)
            """,
            new { groupId, receiptId, sha256 });
        if (row is null) return null;

        return new StoredReceipt(
            row.Id, row.GroupId, row.ContentType, row.SizeBytes, row.Width, row.Height,
            new DateTimeOffset(DateTime.SpecifyKind(row.UploadedAt, DateTimeKind.Utc)),
            JsonSerializer.Deserialize<string[]>(row.QrTextsJson, StorageJson) ?? [],
            row.QrCodesJson is null ? null : JsonSerializer.Deserialize<List<DecodedQr>>(row.QrCodesJson, StorageJson),
            JsonSerializer.Deserialize<List<EInvoice>>(row.EInvoicesJson, StorageJson) ?? [],
            ParseTextRead(row.TextJson));
    }

    /// <summary>text_read 欄位。舊格式（一張照片一筆，欄位直接放在最外層）轉成新格式（invoices 陣列）。</summary>
    public static ReceiptTextRead? ParseTextRead(string? json)
    {
        if (json is null) return null;
        var node = JsonNode.Parse(json)!.AsObject();
        if (node.ContainsKey("invoices")) return node.Deserialize<ReceiptTextRead>(StorageJson);
        var single = node.Deserialize<ReceiptText>(StorageJson)!;
        return new ReceiptTextRead(
            node["model"]?.GetValue<string>() ?? "", node["elapsedMs"]?.GetValue<long>() ?? 0,
            single.HasContent ? [single with { Warnings = single.Warnings ?? [] }] : []);
    }

    private static ReceiptResponse ToResponse(StoredReceipt r) => new(
        r.Id, r.GroupId, r.ContentType, r.SizeBytes, r.Width, r.Height, r.UploadedAt,
        r.QrTexts,
        ReceiptInvoice.Match(r.EInvoices, r.TextRead?.Invoices ?? []),
        r.TextRead is null ? null : new ReceiptTextReadInfo(r.TextRead.Model, r.TextRead.ElapsedMs),
        $"/groups/{r.GroupId}/receipts/{r.Id}/photo");

    /// <summary>看檔頭的魔術數字判斷圖片格式。</summary>
    public static string? SniffImageType(ReadOnlySpan<byte> b)
    {
        if (b.Length >= 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return "image/jpeg";
        if (b.Length >= 8 && b[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })) return "image/png";
        if (b.Length >= 12 && b[..4].SequenceEqual("RIFF"u8) && b[8..12].SequenceEqual("WEBP"u8)) return "image/webp";
        return null;
    }

    private sealed record ReceiptRow(
        Guid Id, Guid GroupId, string ContentType, int SizeBytes, int Width, int Height,
        DateTime UploadedAt, string QrTextsJson, string? QrCodesJson, string EInvoicesJson, string? TextJson);   // text[] 經 Dapper 會變成 System.Array，改讀 JSON

    private sealed record StoredReceipt(
        Guid Id, Guid GroupId, string ContentType, int SizeBytes, int Width, int Height, DateTimeOffset UploadedAt,
        IReadOnlyList<string> QrTexts, IReadOnlyList<DecodedQr>? QrCodes, IReadOnlyList<EInvoice> EInvoices, ReceiptTextRead? TextRead);

    private sealed record PhotoRow(string ContentType, byte[] Photo, string Sha256);
}
