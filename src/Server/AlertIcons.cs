using SkiaSharp;

namespace FileSharing;

internal sealed record AlertIconView(string Id, string Name, DateTimeOffset CreatedAt);

internal static class AlertIcons
{
    private const int UploadBytes = 1024 * 1024;
    private const int UploadDimension = 1024;
    private const int IconDimension = 128;
    private const int IconCount = 64;
    private const string ContentType = "image/png";
    private sealed record Row(string Id, string Name, long Created);

    internal const string Migration = """
        CREATE TABLE AlertIcons(
            Id TEXT PRIMARY KEY, Owner TEXT NOT NULL REFERENCES Operators(Id),
            Name TEXT NOT NULL, Created INTEGER NOT NULL, Png BLOB NOT NULL);
        CREATE INDEX AlertIconsByOwner ON AlertIcons(Owner,Created DESC,Id);
        """;

    public static void Map(RouteGroupBuilder api)
    {
        var icons = api.MapGroup("/alert-icons").WithTags("Alert icons");
        icons.MapGet("", List).WithSummary("List the current operator's reusable alert icons");
        icons.MapPost("", Upload).Accepts<byte[]>(ContentType)
            .WithSummary("Upload a PNG for native alerts")
            .ProducesProblem(400).ProducesProblem(409).ProducesProblem(413).ProducesProblem(415);
        icons.MapGet("/{iconId}", Image).Produces(200, contentType: ContentType).WithSummary("Read an alert icon as PNG");
        icons.MapDelete("/{iconId}", Delete).WithSummary("Delete an alert icon");
    }

    public static async Task<byte[]> Load(Database db, string owner, string id, CancellationToken ct) =>
        await db.One<byte[]>("SELECT Png FROM AlertIcons WHERE Owner=@owner AND Id=@id",
            new { owner, id = Secrets.Identifier(id) }, ct) ?? throw Fault.Missing("alert_icon_not_found");

    private static async Task<Ok<IReadOnlyList<AlertIconView>>> List(HttpContext context, ReviewService reviews,
        Database db, CancellationToken ct)
    {
        var review = await reviews.Require(context, ct);
        var rows = await db.List<Row>("SELECT Id,Name,Created FROM AlertIcons WHERE Owner=@owner ORDER BY Created DESC,Id",
            new { owner = review.Initiator }, ct);
        return TypedResults.Ok<IReadOnlyList<AlertIconView>>(rows.Select(row =>
            new AlertIconView(row.Id, row.Name, Clock.At(row.Created))).ToArray());
    }

    private static async Task<Created<AlertIconView>> Upload(string name, HttpContext context, ReviewService reviews,
        Database db, CancellationToken ct)
    {
        var review = await reviews.Require(context, ct);
        var label = Secrets.Text(name, 80);
        var request = context.Request;
        if (!string.Equals(request.ContentType, ContentType, StringComparison.OrdinalIgnoreCase))
            throw new Fault(415, "invalid_alert_icon");
        var contentLength = request.ContentLength;
        if (contentLength > UploadBytes)
            throw new Fault(413, "alert_icon_too_large");
        var body = new byte[(int)(contentLength ?? UploadBytes) + 1];
        int length = await request.Body.ReadAtLeastAsync(body, body.Length, false, ct);
        if (length > UploadBytes)
            throw new Fault(413, "alert_icon_too_large");
        var png = Normalize(body.AsSpan(0, length));
        var icon = new Row(Secrets.Id(), label, Clock.Now);
        if (!await db.Mutate("""
            INSERT INTO AlertIcons(Id,Owner,Name,Created,Png)
            SELECT @Id,@owner,@Name,@Created,@png WHERE
            (SELECT COUNT(*) FROM AlertIcons WHERE Owner=@owner) < @maximum
            """, new { icon.Id, owner = review.Initiator, icon.Name, icon.Created, png, maximum = IconCount },
            review.Initiator, null, "alertIcon.created", new { icon.Id }, ct))
            throw Fault.Conflict("alert_icon_limit");
        return TypedResults.Created($"/api/v1/alert-icons/{icon.Id}", new AlertIconView(icon.Id, icon.Name, Clock.At(icon.Created)));
    }

    private static async Task<FileContentHttpResult> Image(string iconId, HttpContext context, ReviewService reviews,
        Database db, CancellationToken ct)
    {
        var review = await reviews.Require(context, ct);
        return TypedResults.File(await Load(db, review.Initiator, iconId, ct), ContentType);
    }

    private static async Task<NoContent> Delete(string iconId, HttpContext context, ReviewService reviews,
        Database db, CancellationToken ct)
    {
        var review = await reviews.Require(context, ct);
        var id = Secrets.Identifier(iconId);
        if (!await db.Mutate("DELETE FROM AlertIcons WHERE Owner=@owner AND Id=@id", new { owner = review.Initiator, id },
            review.Initiator, null, "alertIcon.deleted", new { id }, ct))
            throw Fault.Missing("alert_icon_not_found");
        return TypedResults.NoContent();
    }

    private static byte[] Normalize(ReadOnlySpan<byte> upload)
    {
        ReadOnlySpan<byte> signature = [137, 80, 78, 71, 13, 10, 26, 10];
        if (!upload.StartsWith(signature))
            throw Fault.Bad("invalid_alert_icon");
        using var input = SKData.CreateCopy(upload);
        using var codec = SKCodec.Create(input);
        if (codec is null || codec.EncodedFormat != SKEncodedImageFormat.Png)
            throw Fault.Bad("invalid_alert_icon");
        var (width, height) = (codec.Info.Width, codec.Info.Height);
        if (width is < 1 or > UploadDimension || height is < 1 or > UploadDimension)
            throw Fault.Bad("invalid_alert_icon_dimensions");
        if (codec.FrameCount > 1)
            throw Fault.Bad("invalid_alert_icon");
        using var colorSpace = SKColorSpace.CreateSrgb();
        using var decoded = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul, colorSpace));
        if (codec.GetPixels(decoded.Info, decoded.GetPixels()) != SKCodecResult.Success)
            throw Fault.Bad("invalid_alert_icon");

        var scale = Math.Min(1d, (double)IconDimension / Math.Max(width, height));
        var size = new SKImageInfo(Math.Max(1, (int)Math.Round(width * scale)), Math.Max(1, (int)Math.Round(height * scale)),
            SKColorType.Rgba8888, SKAlphaType.Premul, colorSpace);
        using var icon = new SKBitmap(size);
        using var pixels = decoded.PeekPixels();
        using var destination = icon.PeekPixels();
        if (!pixels.ScalePixels(destination, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.None)))
            throw Fault.Bad("invalid_alert_icon");
        using var encoded = icon.Encode(SKEncodedImageFormat.Png, 100);
        if (encoded is null || encoded.Size > 80 * 1024)
            throw Fault.Bad("invalid_alert_icon");
        return encoded.ToArray();
    }
}
