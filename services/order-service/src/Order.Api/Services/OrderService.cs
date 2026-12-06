using Order.Api.Logic;

namespace Order.Api.Services;

/// <summary>Outcome of the create-order use case.</summary>
public abstract record CreateOrderOutcome
{
    public sealed record Created(OrderDto Order) : CreateOrderOutcome;
    public sealed record ValidationFailed(IReadOnlyList<string> Errors) : CreateOrderOutcome;
    public sealed record ProductNotFound(long ProductId) : CreateOrderOutcome;
    public sealed record InsufficientStock(long ProductId, int Available) : CreateOrderOutcome;
    public sealed record CatalogUnavailable : CreateOrderOutcome;
    public sealed record PersistFailed : CreateOrderOutcome;
}

/// <summary>
/// Create-order use case: validate, load trusted product data from the
/// Catalog Service, reserve stock, persist the order with snapshots.
/// Compensation: if any later step fails, previously reserved stock is released.
/// </summary>
public sealed class OrderService
{
    private readonly CatalogClient _catalog;
    private readonly OrderRepository _repo;
    private readonly OrderValidator _validator;
    private readonly ILogger<OrderService> _logger;

    public OrderService(CatalogClient catalog, OrderRepository repo, OrderValidator validator,
        ILogger<OrderService> logger)
    {
        _catalog = catalog;
        _repo = repo;
        _validator = validator;
        _logger = logger;
    }

    public async Task<CreateOrderOutcome> CreateOrderAsync(long userId, CreateOrderRequest? request, CancellationToken ct)
    {
        var errors = _validator.Validate(request?.Items);
        if (errors.Count > 0) return new CreateOrderOutcome.ValidationFailed(errors);

        var reserved = new List<(long ProductId, int Quantity)>();
        async Task ReleaseReservedAsync()
        {
            foreach (var (productId, qty) in reserved)
            {
                await _catalog.ReleaseAsync(productId, qty, CancellationToken.None);
            }
        }

        var lines = new List<OrderLine>(request!.Items.Count);
        foreach (var item in request.Items)
        {
            CatalogProduct? product;
            try
            {
                product = await _catalog.GetProductAsync(item.ProductId, ct);
            }
            catch (CatalogUnavailableException)
            {
                await ReleaseReservedAsync();
                return new CreateOrderOutcome.CatalogUnavailable();
            }

            if (product is null || !product.IsActive)
            {
                await ReleaseReservedAsync();
                return new CreateOrderOutcome.ProductNotFound(item.ProductId);
            }

            var reserve = await _catalog.ReserveAsync(item.ProductId, item.Quantity, ct);
            if (reserve is CatalogReserveResult.Ok)
            {
                reserved.Add((item.ProductId, item.Quantity));
                lines.Add(new OrderLine(product.Id, product.Sku, product.Name, product.Price, item.Quantity));
                continue;
            }

            await ReleaseReservedAsync();
            return reserve switch
            {
                CatalogReserveResult.Insufficient ins => new CreateOrderOutcome.InsufficientStock(item.ProductId, ins.Available),
                CatalogReserveResult.NotFound => new CreateOrderOutcome.ProductNotFound(item.ProductId),
                _ => new CreateOrderOutcome.CatalogUnavailable()
            };
        }

        var total = OrderCalculator.Total(lines.Select(l => (l.UnitPrice, l.Quantity)));
        long orderId;
        try
        {
            orderId = await _repo.CreateOrderAsync(userId, lines, total, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Order persistence failed for user {UserId}; releasing reserved stock", userId);
            await ReleaseReservedAsync();
            return new CreateOrderOutcome.PersistFailed();
        }

        var saved = await _repo.GetOrderByIdAsync(orderId, ct);
        if (saved is null)
        {
            _logger.LogError("Order {OrderId} could not be read back after creation", orderId);
            return new CreateOrderOutcome.PersistFailed();
        }
        return new CreateOrderOutcome.Created(saved);
    }
}
