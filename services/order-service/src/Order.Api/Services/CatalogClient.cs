using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Order.Api.Logic;

namespace Order.Api.Services;

public sealed record CatalogProduct(
    long Id,
    string Sku,
    string Name,
    string? Description,
    decimal Price,
    int StockQuantity,
    bool IsActive);

/// <summary>Outcome of a reserve call to the Catalog Service.</summary>
public abstract record CatalogReserveResult
{
    public sealed record Ok : CatalogReserveResult;
    public sealed record Insufficient(int Available) : CatalogReserveResult;
    public sealed record NotFound : CatalogReserveResult;
    public sealed record Unavailable : CatalogReserveResult;
}

/// <summary>
/// HTTP client for the Catalog Service. Failures are mapped into
/// a closed set of results per the documented contract
/// (BASE_LOGIC.md rule 6: predictable handling of dependency unavailability).
/// </summary>
public interface ICatalogClient
{
    Task<CatalogProduct?> GetProductAsync(long productId, CancellationToken ct);
    Task<CatalogReserveResult> ReserveAsync(long productId, int quantity, CancellationToken ct);
    Task<bool> ReleaseAsync(long productId, int quantity, CancellationToken ct);
}

public sealed class CatalogClient : ICatalogClient
{
    private readonly HttpClient _http;
    private readonly ILogger<CatalogClient> _logger;

    public CatalogClient(HttpClient http, ILogger<CatalogClient> logger)
    {
        _http = http;
        _logger = logger;
    }

    /// <summary>Returns null when the product does not exist (HTTP 404).</summary>
    public async Task<CatalogProduct?> GetProductAsync(long productId, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.GetAsync($"/api/products/{productId}", ct);
            if (resp.StatusCode == HttpStatusCode.NotFound) return null;
            if (!resp.IsSuccessStatusCode)
            {
                throw new CatalogUnavailableException(
                    $"catalog returned {(int)resp.StatusCode} for product {productId}");
            }
            var product = await resp.Content.ReadFromJsonAsync<CatalogProduct>(
                (JsonSerializerOptions?)null, ct);
            return product ?? throw new CatalogUnavailableException("catalog returned an empty product body");
        }
        catch (CatalogUnavailableException)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            throw new CatalogUnavailableException("catalog service is unreachable", ex);
        }
    }

    public async Task<CatalogReserveResult> ReserveAsync(long productId, int quantity, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.PostAsJsonAsync(
                $"/api/products/{productId}/reserve", new { quantity }, ct);

            if (resp.IsSuccessStatusCode) return new CatalogReserveResult.Ok();
            if (resp.StatusCode == HttpStatusCode.Conflict)
            {
                var available = TryReadAvailable(resp);
                return new CatalogReserveResult.Insufficient(available);
            }
            if (resp.StatusCode == HttpStatusCode.NotFound) return new CatalogReserveResult.NotFound();

            _logger.LogWarning("Catalog reserve for product {ProductId} returned {Status}",
                productId, (int)resp.StatusCode);
            return new CatalogReserveResult.Unavailable();
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning(ex, "Catalog reserve for product {ProductId} failed", productId);
            return new CatalogReserveResult.Unavailable();
        }
    }

    /// <summary>Compensating release: only a successful response counts as confirmed.</summary>
    public async Task<bool> ReleaseAsync(long productId, int quantity, CancellationToken ct)
    {
        try
        {
            using var resp = await _http.PostAsJsonAsync(
                $"/api/products/{productId}/release", new { quantity }, ct);
            if (!resp.IsSuccessStatusCode)
            {
                _logger.LogWarning("Catalog release for product {ProductId} returned {Status}",
                    productId, (int)resp.StatusCode);
            }
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
        {
            _logger.LogWarning(ex, "Catalog release for product {ProductId} failed", productId);
            return false;
        }
    }

    private static int TryReadAvailable(HttpResponseMessage resp)
    {
        try
        {
            var body = resp.Content.ReadFromJsonAsync<ConflictBody>().GetAwaiter().GetResult();
            return body?.Details?.Available ?? 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private sealed record ConflictBody(ConflictDetails? Details);
    private sealed record ConflictDetails(int Available);
}
