using Catalog.Api.Logic;
using Npgsql;

namespace Catalog.Api.Services;

public sealed record ProductDto(
    long Id,
    string Sku,
    string Name,
    string? Description,
    decimal Price,
    int StockQuantity,
    bool IsActive);

/// <summary>Outcome of a stock reservation attempt.</summary>
public abstract record ReserveOutcome
{
    public sealed record Ok(int RemainingStock) : ReserveOutcome;
    public sealed record NotFound : ReserveOutcome;
    public sealed record Inactive : ReserveOutcome;
    public sealed record Insufficient(int Available) : ReserveOutcome;
    public sealed record Failed : ReserveOutcome;
}

/// <summary>
/// PostgreSQL data access for the catalog schema.
/// The catalog_svc role has SELECT/UPDATE rights only.
/// </summary>
public sealed class ProductRepository
{
    private readonly NpgsqlDataSource _dataSource;

    public ProductRepository(NpgsqlDataSource dataSource) => _dataSource = dataSource;

    public async Task<bool> PingAsync(CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT 1", conn);
        var result = await cmd.ExecuteScalarAsync(ct);
        return result is 1;
    }

    public async Task<IReadOnlyList<ProductDto>> ListActiveAsync(CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT id, sku, name, description, price, stock_quantity, is_active
            FROM catalog.products
            WHERE is_active
            ORDER BY id
            """,
            conn);

        var products = new List<ProductDto>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            products.Add(Map(reader));
        }
        return products;
    }

    public async Task<ProductDto?> GetByIdAsync(long id, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT id, sku, name, description, price, stock_quantity, is_active
            FROM catalog.products
            WHERE id = @id
            """,
            conn);
        cmd.Parameters.AddWithValue("id", id);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return Map(reader);
    }

    /// <summary>
    /// Atomically decrements stock if enough is available.
    /// The conditional UPDATE makes the check-and-decrement race-free.
    /// </summary>
    public async Task<ReserveOutcome> TryReserveAsync(long id, int quantity, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(
            """
            UPDATE catalog.products
            SET stock_quantity = stock_quantity - @qty, updated_at = now()
            WHERE id = @id AND is_active AND stock_quantity >= @qty
            RETURNING stock_quantity
            """,
            conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("qty", quantity);

        var remaining = await cmd.ExecuteScalarAsync(ct);
        if (remaining is not null && remaining is int intRemaining)
        {
            return new ReserveOutcome.Ok(intRemaining);
        }

        // No row updated: classify the reason.
        var state = await GetStateAsync(id, conn, CancellationToken.None);
        return state switch
        {
            null => new ReserveOutcome.NotFound(),
            { IsActive: false } => new ReserveOutcome.Inactive(),
            { StockQuantity: var stock } when ReservationPolicy.CanReserve(stock, quantity)
                => new ReserveOutcome.Failed(),      // concurrent update; treat as failure
            { StockQuantity: var available } => new ReserveOutcome.Insufficient(available)
        };
    }

    /// <summary>Compensating action: returns stock after a failed downstream step.</summary>
    public async Task<ReserveOutcome> TryReleaseAsync(long id, int quantity, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(
            """
            UPDATE catalog.products
            SET stock_quantity = stock_quantity + @qty, updated_at = now()
            WHERE id = @id AND is_active
            RETURNING stock_quantity
            """,
            conn);
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("qty", quantity);

        var remaining = await cmd.ExecuteScalarAsync(ct);
        if (remaining is not null && remaining is int intRemaining)
        {
            return new ReserveOutcome.Ok(intRemaining);
        }

        var state = await GetStateAsync(id, conn, CancellationToken.None);
        return state switch
        {
            null => new ReserveOutcome.NotFound(),
            { IsActive: false } => new ReserveOutcome.Inactive(),
            _ => new ReserveOutcome.Failed()
        };
    }

    private static async Task<(bool IsActive, int StockQuantity)?> GetStateAsync(
        long id, NpgsqlConnection conn, CancellationToken ct)
    {
        await using var cmd = new NpgsqlCommand(
            "SELECT is_active, stock_quantity FROM catalog.products WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", id);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return (reader.GetBoolean(0), reader.GetInt32(1));
    }

    private static ProductDto Map(NpgsqlDataReader reader) => new(
        reader.GetInt64(0),
        reader.GetString(1),
        reader.GetString(2),
        reader.IsDBNull(3) ? null : reader.GetString(3),
        reader.GetDecimal(4),
        reader.GetInt32(5),
        reader.GetBoolean(6));
}
