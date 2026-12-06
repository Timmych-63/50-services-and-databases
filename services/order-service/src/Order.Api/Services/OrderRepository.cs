using Npgsql;
using Order.Api.Logic;

namespace Order.Api.Services;

public sealed record OrderItemDto(
    long ProductId,
    string Sku,
    string Name,
    decimal UnitPrice,
    int Quantity,
    decimal LineTotal);

public sealed record OrderDto(
    long Id,
    long UserId,
    string Status,
    decimal Total,
    DateTimeOffset CreatedAt,
    IReadOnlyList<OrderItemDto> Items);

public sealed record OrderLine(
    long ProductId,
    string Sku,
    string Name,
    decimal UnitPrice,
    int Quantity);

/// <summary>
/// PostgreSQL data access for the orders schema.
/// The order_svc role has SELECT/INSERT rights only (no UPDATE/DELETE in v1).
/// </summary>
public interface IOrderPersistence
{
    Task<long> CreateOrderAsync(long userId, IReadOnlyList<OrderLine> lines, decimal total, CancellationToken ct);
    Task<OrderDto?> GetOrderByIdAsync(long id, CancellationToken ct);
}

// A pre-commit failure for which the database transaction was explicitly rolled back.
public sealed class OrderPersistenceRejectedException(Exception inner) : Exception("Order transaction rolled back", inner) { }

public sealed class OrderRepository : IOrderPersistence
{
    private readonly NpgsqlDataSource _dataSource;

    public OrderRepository(NpgsqlDataSource dataSource) => _dataSource = dataSource;

    public async Task<bool> PingAsync(CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand("SELECT 1", conn);
        return await cmd.ExecuteScalarAsync(ct) is 1;
    }

    public async Task<(long Id, string Username)?> FindUserByTokenHashAsync(string tokenHash, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(
            "SELECT id, username FROM orders.users WHERE token_hash = @hash", conn);
        cmd.Parameters.AddWithValue("hash", tokenHash);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct)) return null;
        return (reader.GetInt64(0), reader.GetString(1));
    }

    public async Task<long> CreateOrderAsync(long userId, IReadOnlyList<OrderLine> lines, decimal total, CancellationToken ct)
    {
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);

        long orderId;
        try
        {
            await using (var cmd = new NpgsqlCommand(
                """
                INSERT INTO orders.orders (user_id, status, total)
                VALUES (@userId, 'created', @total)
                RETURNING id
                """, conn, tx))
            {
                cmd.Parameters.AddWithValue("userId", userId);
                cmd.Parameters.AddWithValue("total", total);
                orderId = (long)(await cmd.ExecuteScalarAsync(ct))!;
            }

            foreach (var line in lines)
            {
                await using var cmd = new NpgsqlCommand(
                    """
                    INSERT INTO orders.order_items
                        (order_id, product_id, product_sku, product_name, unit_price, quantity, line_total)
                    VALUES (@orderId, @productId, @sku, @name, @unitPrice, @qty, @lineTotal)
                    """, conn, tx);
                cmd.Parameters.AddWithValue("orderId", orderId);
                cmd.Parameters.AddWithValue("productId", line.ProductId);
                cmd.Parameters.AddWithValue("sku", line.Sku);
                cmd.Parameters.AddWithValue("name", line.Name);
                cmd.Parameters.AddWithValue("unitPrice", line.UnitPrice);
                cmd.Parameters.AddWithValue("qty", line.Quantity);
                cmd.Parameters.AddWithValue("lineTotal", OrderCalculator.LineTotal(line.UnitPrice, line.Quantity));
                await cmd.ExecuteNonQueryAsync(ct);
            }

        }
        catch (Exception ex)
        {
            // Only a successful explicit rollback permits compensation.
            await tx.RollbackAsync(CancellationToken.None);
            throw new OrderPersistenceRejectedException(ex);
        }
        // If commit itself fails, its outcome is unknown. Do not release stock blindly.
        await tx.CommitAsync(ct);
        return orderId;
    }

    public async Task<IReadOnlyList<OrderDto>> ListOrdersAsync(long userId, CancellationToken ct)
    {
        var orders = new List<OrderDto>();
        var orderIds = new List<long>();

        await using (var conn = await _dataSource.OpenConnectionAsync(ct))
        await using (var cmd = new NpgsqlCommand(
            """
            SELECT id, user_id, status, total, created_at
            FROM orders.orders
            WHERE user_id = @userId
            ORDER BY id
            """, conn))
        {
            cmd.Parameters.AddWithValue("userId", userId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                orders.Add(new OrderDto(
                    reader.GetInt64(0),
                    reader.GetInt64(1),
                    reader.GetString(2),
                    reader.GetDecimal(3),
                    new DateTimeOffset(reader.GetDateTime(4)),
                    new List<OrderItemDto>()));
                orderIds.Add(orders[^1].Id);
            }
        }

        await FillItemsAsync(orders, orderIds, ct);
        return orders;
    }

    /// <summary>Loads an order regardless of owner; visibility is decided by ForeignOrderPolicy.</summary>
    public async Task<OrderDto?> GetOrderByIdAsync(long orderId, CancellationToken ct)
    {
        OrderDto? order = null;
        await using (var conn = await _dataSource.OpenConnectionAsync(ct))
        await using (var cmd = new NpgsqlCommand(
            """
            SELECT id, user_id, status, total, created_at
            FROM orders.orders
            WHERE id = @id
            """, conn))
        {
            cmd.Parameters.AddWithValue("id", orderId);
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            if (await reader.ReadAsync(ct))
            {
                order = new OrderDto(
                    reader.GetInt64(0),
                    reader.GetInt64(1),
                    reader.GetString(2),
                    reader.GetDecimal(3),
                    new DateTimeOffset(reader.GetDateTime(4)),
                    new List<OrderItemDto>());
            }
        }

        if (order is null) return null;
        // FillItemsAsync replaces list entries with enriched copies;
        // read the result back from the list it mutated.
        var bucket = new List<OrderDto> { order };
        await FillItemsAsync(bucket, new List<long> { order.Id }, ct);
        return bucket[0];
    }

    private async Task FillItemsAsync(List<OrderDto> orders, List<long> orderIds, CancellationToken ct)
    {
        if (orders.Count == 0) return;
        await using var conn = await _dataSource.OpenConnectionAsync(ct);
        await using var cmd = new NpgsqlCommand(
            """
            SELECT order_id, product_id, product_sku, product_name, unit_price, quantity, line_total
            FROM orders.order_items
            WHERE order_id = ANY(@ids)
            ORDER BY id
            """, conn);
        cmd.Parameters.AddWithValue("ids", orderIds);

        var itemsByOrder = orders.ToDictionary(o => o.Id, _ => new List<OrderItemDto>());
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var orderId = reader.GetInt64(0);
            if (itemsByOrder.TryGetValue(orderId, out var list))
            {
                list.Add(new OrderItemDto(
                    reader.GetInt64(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetDecimal(4),
                    reader.GetInt32(5),
                    reader.GetDecimal(6)));
            }
        }
        await reader.CloseAsync();

        for (var i = 0; i < orders.Count; i++)
        {
            orders[i] = orders[i] with { Items = itemsByOrder[orders[i].Id] };
        }
    }
}
