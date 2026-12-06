using System.Text.Json.Serialization;
using Npgsql;
using Order.Api;
using Order.Api.Logic;
using Order.Api.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
});

builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(
    builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException("ConnectionStrings:Default is not configured")));

builder.Services.AddSingleton<OrderValidator>();
builder.Services.AddSingleton<OrderRepository>();
builder.Services.AddSingleton<IOrderPersistence>(sp => sp.GetRequiredService<OrderRepository>());
builder.Services.AddSingleton<OrderService>();

builder.Services.AddHttpClient<ICatalogClient, CatalogClient>((sp, http) =>
{
    var cfg = sp.GetRequiredService<IConfiguration>();
    var baseUrl = cfg["Catalog:BaseUrl"] ?? "http://catalog:8080";
    http.BaseAddress = new Uri(baseUrl);
    http.Timeout = TimeSpan.FromSeconds(10);
    var serviceKey = cfg["Catalog:ServiceKey"] ?? "";
    if (!string.IsNullOrEmpty(serviceKey))
    {
        http.DefaultRequestHeaders.Add("X-Service-Key", serviceKey);
    }
});

var corsOrigins = builder.Configuration.GetSection("Cors:Origins").Get<string[]>() ?? Array.Empty<string>();
builder.Services.AddCors(options =>
{
    options.AddDefaultPolicy(policy =>
        policy.WithOrigins(corsOrigins).AllowAnyHeader().AllowAnyMethod());
});

var app = builder.Build();
app.UseCors();

static object Error(string code, object? details = null) =>
    details is null ? new { error = code } : new { error = code, details = details };

app.MapGet("/health", async (OrderRepository repo, IConfiguration config, CancellationToken ct) =>
{
    try
    {
        if (!await repo.PingAsync(ct))
        {
            return Results.Json(Error("database_unhealthy"), statusCode: 503);
        }
        var baseUrl = config["Catalog:BaseUrl"];
        if (string.IsNullOrEmpty(baseUrl))
        {
            return Results.Json(Error("catalog_base_url_not_configured"), statusCode: 503);
        }
    }
    catch (Exception)
    {
        return Results.Json(Error("database_unhealthy"), statusCode: 503);
    }
    return Results.Ok(new { status = "ok", service = "order" });
});

var api = app.MapGroup("/api");

api.MapGet("/me", async (HttpContext http, OrderRepository repo, CancellationToken ct) =>
{
    var user = await ResolveUserAsync(http, repo, ct);
    return user is null
        ? Results.Json(Error("unauthorized"), statusCode: 401)
        : Results.Ok(new { userId = user.Value.Id, username = user.Value.Username });
});

api.MapPost("/orders", async (CreateOrderRequest? request, HttpContext http,
    OrderService service, OrderRepository repo, CancellationToken ct) =>
{
    var user = await ResolveUserAsync(http, repo, ct);
    if (user is null) return Results.Json(Error("unauthorized"), statusCode: 401);

    var outcome = await service.CreateOrderAsync(user.Value.Id, request!, ct);
    return outcome switch
    {
        CreateOrderOutcome.Created c => Results.Created($"/api/orders/{c.Order.Id}", c.Order),
        CreateOrderOutcome.ValidationFailed v => Results.Json(
            Error("validation_error", new { reasons = v.Errors }), statusCode: 422),
        CreateOrderOutcome.ProductNotFound p => Results.Json(
            Error("product_not_found", new { productId = p.ProductId }), statusCode: 404),
        CreateOrderOutcome.InsufficientStock s => Results.Json(
            Error("insufficient_stock", new { productId = s.ProductId, available = s.Available }), statusCode: 409),
        CreateOrderOutcome.CatalogUnavailable => Results.Json(
            Error("catalog_unavailable", new { hint = "catalog service did not respond according to its contract" }), statusCode: 503),
        CreateOrderOutcome.PersistFailed => Results.Json(
            Error("order_persist_failed", new { hint = "order transaction rolled back; reserved stock release confirmed" }), statusCode: 500),
        CreateOrderOutcome.RecoveryRequired => Results.Json(
            Error("recovery_required", new { hint = "state uncertain; stop the test and restore the isolated fixture before retrying" }), statusCode: 503),
        _ => Results.Json(Error("internal_error"), statusCode: 500)
    };
});

api.MapGet("/orders", async (HttpContext http, OrderRepository repo, CancellationToken ct) =>
{
    var user = await ResolveUserAsync(http, repo, ct);
    if (user is null) return Results.Json(Error("unauthorized"), statusCode: 401);

    var orders = await repo.ListOrdersAsync(user.Value.Id, ct);
    return Results.Ok(orders);
});

api.MapGet("/orders/{id:long}", async (long id, HttpContext http, OrderRepository repo, CancellationToken ct) =>
{
    var user = await ResolveUserAsync(http, repo, ct);
    if (user is null) return Results.Json(Error("unauthorized"), statusCode: 401);

    var order = await repo.GetOrderByIdAsync(id, ct);
    if (order is null || !ForeignOrderPolicy.IsVisibleTo(order.UserId, user.Value.Id))
    {
        // Foreign orders are indistinguishable from missing ones (rule 1).
        return Results.Json(Error("order_not_found", new { orderId = id }), statusCode: 404);
    }
    return Results.Ok(order);
});

static async Task<(long Id, string Username)?> ResolveUserAsync(
    HttpContext http, OrderRepository repo, CancellationToken ct)
{
    var token = BearerTokenParser.Parse(http.Request.Headers["Authorization"].FirstOrDefault());
    if (token is null) return null;
    return await repo.FindUserByTokenHashAsync(TokenHasher.Sha256Hex(token), ct);
}

app.Run();
