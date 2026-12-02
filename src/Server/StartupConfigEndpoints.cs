using System.Text.Json.Serialization;

namespace FileSharing;

internal sealed record StartupPolicy(bool RequestPermissionsOnFirstLaunch);
internal sealed record StartupConfig(bool RequestPermissionsOnFirstLaunch, long Revision);
internal sealed record ChangeStartupConfig(
    [property: JsonRequired] bool RequestPermissionsOnFirstLaunch,
    [property: JsonRequired] long Revision);

internal static class StartupConfigEndpoints
{
    internal const string Migration = """
        CREATE TABLE StartupConfig(
            Id INTEGER PRIMARY KEY CHECK(Id=1),
            RequestPermissionsOnFirstLaunch INTEGER NOT NULL CHECK(RequestPermissionsOnFirstLaunch IN (0,1)),
            Revision INTEGER NOT NULL);
        INSERT INTO StartupConfig VALUES(1,1,1);
        """;
    private const string ReadSql = "SELECT RequestPermissionsOnFirstLaunch,Revision FROM StartupConfig WHERE Id=1";
    private sealed record Row(long RequestPermissionsOnFirstLaunch, long Revision);

    public static void Map(RouteGroupBuilder api)
    {
        var group = api.MapGroup("/config").WithTags("Startup configuration");
        group.MapGet("", async (HttpContext context, ReviewService reviews, Database db, CancellationToken ct) =>
        {
            await reviews.Require(context, ct);
            return TypedResults.Ok(await Read(db, ct));
        }).WithSummary("Read the first-launch permission policy");
        group.MapPut("", Change).WithSummary("Change the first-launch permission policy").ProducesProblem(409);
    }

    public static void MapAgent(RouteGroupBuilder agent)
    {
        agent.MapGet("/config", async (Database db, CancellationToken ct) =>
        {
            var config = await Read(db, ct);
            return TypedResults.Ok(new StartupPolicy(config.RequestPermissionsOnFirstLaunch));
        }).RequireRateLimiting("agent-connect");
    }

    private static async Task<StartupConfig> Read(Database db, CancellationToken ct)
    {
        var row = await db.One<Row>(ReadSql, null, ct) ?? throw new InvalidOperationException("Startup configuration is missing.");
        return new(row.RequestPermissionsOnFirstLaunch != 0, row.Revision);
    }

    private static async Task<Ok<StartupConfig>> Change(ChangeStartupConfig body, HttpContext context,
        ReviewService reviews, Database db, CancellationToken ct)
    {
        var review = await reviews.Require(context, ct);
        if (body.Revision < 1)
            throw Fault.Bad("invalid_request");

        var current = await Read(db, ct);
        if (current.Revision != body.Revision)
            throw Fault.Conflict("config_revision_conflict");
        if (current.RequestPermissionsOnFirstLaunch == body.RequestPermissionsOnFirstLaunch)
            return TypedResults.Ok(current);

        if (!await db.Mutate("""
            UPDATE StartupConfig SET RequestPermissionsOnFirstLaunch=@Enabled,Revision=Revision+1
            WHERE Id=1 AND Revision=@Revision
            """, new { Enabled = body.RequestPermissionsOnFirstLaunch, body.Revision },
            review.Initiator, null, "config.startupPermissions", new { body.RequestPermissionsOnFirstLaunch }, ct))
            throw Fault.Conflict("config_revision_conflict");

        return TypedResults.Ok(new StartupConfig(body.RequestPermissionsOnFirstLaunch, body.Revision + 1));
    }
}
