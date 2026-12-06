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
    public sealed record RecoveryRequired : CreateOrderOutcome;
}

/// <summary>
/// Create-order use case: validate, load trusted product data from the
/// Catalog Service, reserve stock, persist the order with snapshots.
/// Compensation: if any later step fails, previously reserved stock is released.
/// </summary>
public sealed class OrderService
{
    private readonly ICatalogClient _catalog;
    private readonly IOrderPersistence _repo;
    private readonly OrderValidator _validator;
    private readonly ILogger<OrderService> _logger;

    public OrderService(ICatalogClient catalog, IOrderPersistence repo, OrderValidator validator,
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
        async Task<bool> ReleaseReservedAsync()
        {
            bool confirmed = true;
            foreach (var (productId, qty) in reserved)
            {
                if (!await _catalog.ReleaseAsync(productId, qty, CancellationToken.None)) confirmed = false;
            }
            return confirmed;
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
                return await ReleaseReservedAsync()
                    ? new CreateOrderOutcome.CatalogUnavailable() : new CreateOrderOutcome.RecoveryRequired();
            }

            if (product is null || !product.IsActive)
            {
                return await ReleaseReservedAsync()
                    ? new CreateOrderOutcome.ProductNotFound(item.ProductId) : new CreateOrderOutcome.RecoveryRequired();
            }

            var reserve = await _catalog.ReserveAsync(item.ProductId, item.Quantity, ct);
            if (reserve is CatalogReserveResult.Ok)
            {
                reserved.Add((item.ProductId, item.Quantity));
                lines.Add(new OrderLine(product.Id, product.Sku, product.Name, product.Price, item.Quantity));
                continue;
            }

            bool released = await ReleaseReservedAsync();
            // A failed/ambiguous reserve may have committed remotely before its reply was lost.
            if (!released || reserve is CatalogReserveResult.Unavailable)
                return new CreateOrderOutcome.RecoveryRequired();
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
        catch (OrderPersistenceRejectedException ex)
        {
            _logger.LogError(ex, "Order transaction rolled back for user {UserId}", userId);
            return await ReleaseReservedAsync()
                ? new CreateOrderOutcome.PersistFailed() : new CreateOrderOutcome.RecoveryRequired();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Order persistence outcome unknown for user {UserId}; controlled recovery required", userId);
            return new CreateOrderOutcome.RecoveryRequired();
        }

        OrderDto? saved;
        try { saved = await _repo.GetOrderByIdAsync(orderId, ct); }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Order {OrderId} was committed but cannot be read back", orderId);
            return new CreateOrderOutcome.RecoveryRequired();
        }
        if (saved is null)
        {
            _logger.LogError("Order {OrderId} could not be read back after creation", orderId);
            return new CreateOrderOutcome.RecoveryRequired();
        }
        return new CreateOrderOutcome.Created(saved);
    }
}
