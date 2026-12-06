namespace Order.Api;

/// <summary>One line of an order creation request. Client price fields are ignored by design.</summary>
public sealed record OrderItemRequest(long ProductId, int Quantity);

/// <summary>Order creation request: {"items": [{"productId": 1, "quantity": 2}]}.</summary>
public sealed record CreateOrderRequest(List<OrderItemRequest> Items);
