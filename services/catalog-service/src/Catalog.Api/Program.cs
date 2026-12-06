using Catalog.Api.Logic;
using Catalog.Api.Services;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(
    builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException("ConnectionStrings:Default is not configured")));

builder.Services.AddSingleton<ProductRepository>();
builder.Services.AddSingleton<ServiceKeyAuthorizer>();

var app = builder.Build();

// Static frontend (vanilla JS) is served by the Catalog Service:
// index.html at "/", assets from wwwroot.
app.UseDefaultFiles();
app.UseStaticFiles();

static object Error(string code, object? details = null) =>
    details is null ? new { error = code } : new { error = code, details = details };

app.MapGet("/health", async (ProductRepository repo, CancellationToken ct) =>
{
    try
    {
        if (!await repo.PingAsync(ct))
        {
            return Results.Json(Error("database_unhealthy"), statusCode: 503);
        }
    }
    catch (Exception)
    {
        return Results.Json(Error("database_unhealthy"), statusCode: 503);
    }
    return Results.Ok(new { status = "ok", service = "catalog" });
});

var api = app.MapGroup("/api");

api.MapGet("/products", async (ProductRepository repo, CancellationToken ct) =>
{
    try
    {
        return Results.Ok(await repo.ListActiveAsync(ct));
    }
    catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
    {
        return Results.Json(Error("storage_unavailable"), statusCode: 503);
    }
});

api.MapGet("/products/{id:long}", async (long id, ProductRepository repo, CancellationToken ct) =>
{
    try
    {
        var product = await repo.GetByIdAsync(id, ct);
        return product is null
            ? Results.Json(Error("product_not_found", new { productId = id }), statusCode: 404)
            : Results.Ok(product);
    }
    catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
    {
        return Results.Json(Error("storage_unavailable"), statusCode: 503);
    }
});

// ------------------------------------------------------------
// Inter-service endpoints (Order Service -> Catalog Service).
// Protected by X-Service-Key; contract per BASE_LOGIC.md R7 and
// ARCHITECTURE.md "Контракты ошибок": 200/401/404/409/422/500.
// ------------------------------------------------------------

api.MapPost("/products/{id:long}/reserve", async (long id, ReserveRequest? request, HttpContext http,
    ServiceKeyAuthorizer authz, ProductRepository repo, IConfiguration config, CancellationToken ct) =>
{
    if (!authz.IsAuthorized(http.Request.Headers["X-Service-Key"].FirstOrDefault(), config["ServiceKey"]))
    {
        return Results.Json(Error("unauthorized"), statusCode: 401);
    }

    var quantity = request?.Quantity ?? 0;
    if (!QuantityValidator.IsValidQuantity(quantity))
    {
        return Results.Json(
            Error("validation_error",
                new { reasons = new[] { QuantityValidator.GetError(quantity) ?? "invalid_quantity" } }),
            statusCode: 422);
    }

    try
    {
        var outcome = await repo.TryReserveAsync(id, quantity, ct);
        return outcome switch
        {
            ReserveOutcome.Ok ok => Results.Ok(new { productId = id, remainingStock = ok.RemainingStock }),
            ReserveOutcome.Insufficient ins => Results.Json(
                Error("insufficient_stock", new { productId = id, available = ins.Available }),
                statusCode: 409),
            // A missing product and an inactive product are both "not found"
            // (BASE_LOGIC.md R2; DATABASE_SCHEMA.md is_active comment).
            ReserveOutcome.NotFound or ReserveOutcome.Inactive => Results.Json(
                Error("product_not_found", new { productId = id }), statusCode: 404),
            _ => Results.Json(Error("reserve_failed"), statusCode: 500)
        };
    }
    catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
    {
        return Results.Json(Error("storage_unavailable"), statusCode: 503);
    }
});

api.MapPost("/products/{id:long}/release", async (long id, ReleaseRequest? request, HttpContext http,
    ServiceKeyAuthorizer authz, ProductRepository repo, IConfiguration config, CancellationToken ct) =>
{
    if (!authz.IsAuthorized(http.Request.Headers["X-Service-Key"].FirstOrDefault(), config["ServiceKey"]))
    {
        return Results.Json(Error("unauthorized"), statusCode: 401);
    }

    var quantity = request?.Quantity ?? 0;
    if (!QuantityValidator.IsValidQuantity(quantity))
    {
        return Results.Json(
            Error("validation_error",
                new { reasons = new[] { QuantityValidator.GetError(quantity) ?? "invalid_quantity" } }),
            statusCode: 422);
    }

    try
    {
        var outcome = await repo.TryReleaseAsync(id, quantity, ct);
        return outcome switch
        {
            ReserveOutcome.Ok ok => Results.Ok(new { productId = id, remainingStock = ok.RemainingStock }),
            ReserveOutcome.NotFound or ReserveOutcome.Inactive => Results.Json(
                Error("product_not_found", new { productId = id }), statusCode: 404),
            _ => Results.Json(Error("release_failed"), statusCode: 500)
        };
    }
    catch (Exception ex) when (ex is NpgsqlException or InvalidOperationException)
    {
        return Results.Json(Error("storage_unavailable"), statusCode: 503);
    }
});

app.Run();

/// <summary>Body of POST /api/products/{id}/reserve.</summary>
public sealed record ReserveRequest(int Quantity);

/// <summary>Body of POST /api/products/{id}/release.</summary>
public sealed record ReleaseRequest(int Quantity);

// Exposes the implicit Program class to test projects
// (standard entry point for WebApplicationFactory-based tests).
public partial class Program { }
