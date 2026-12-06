using System.Security.Cryptography;
using System.Text;

namespace Order.Api.Logic;

/// <summary>
/// Request validation for order creation.
/// Pure logic; unit-tested in Order.UnitTests.
/// </summary>
public sealed class OrderValidator
{
    public const int MaxItems = 20;
    public const int MinQuantity = 1;
    public const int MaxQuantity = 1000;

    public IReadOnlyList<string> Validate(List<OrderItemRequest>? items)
    {
        var errors = new List<string>();
        if (items is null || items.Count == 0)
        {
            errors.Add("items_must_not_be_empty");
            return errors;
        }
        if (items.Count > MaxItems) errors.Add("too_many_items");

        var seen = new HashSet<long>();
        foreach (var item in items)
        {
            if (item is null)
            {
                errors.Add("item_is_null");
                continue;
            }
            if (item.ProductId <= 0) errors.Add("invalid_product_id");
            if (item.Quantity < MinQuantity) errors.Add("quantity_below_minimum");
            if (item.Quantity > MaxQuantity) errors.Add("quantity_above_maximum");
            if (!seen.Add(item.ProductId)) errors.Add("duplicate_product");
        }
        return errors;
    }
}

/// <summary>
/// Server-side pricing. Order totals are ALWAYS computed here from
/// trusted catalog data; client-sent price fields are ignored.
/// </summary>
public static class OrderCalculator
{
    public static decimal LineTotal(decimal unitPrice, int quantity) =>
        decimal.Round(unitPrice * quantity, 2, MidpointRounding.ToEven);

    public static decimal Total(IEnumerable<(decimal UnitPrice, int Quantity)> lines) =>
        decimal.Round(lines.Sum(l => LineTotal(l.UnitPrice, l.Quantity)), 2, MidpointRounding.ToEven);
}

/// <summary>Bearer tokens are stored as SHA-256 hex digests, never as raw values.</summary>
public static class TokenHasher
{
    public static string Sha256Hex(string token)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}

/// <summary>Parses an Authorization header into a bearer token.</summary>
public static class BearerTokenParser
{
    public static string? Parse(string? authorizationHeader)
    {
        if (string.IsNullOrWhiteSpace(authorizationHeader)) return null;
        const string prefix = "Bearer ";
        if (!authorizationHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var token = authorizationHeader[prefix.Length..].Trim();
        return token.Length is > 0 and <= 256 ? token : null;
    }
}

/// <summary>
/// Access policy for reading a single order: a foreign order is
/// indistinguishable from a missing one (HTTP 404, no information leak).
/// </summary>
public static class ForeignOrderPolicy
{
    public static bool IsVisibleTo(long orderOwnerUserId, long requestingUserId) =>
        orderOwnerUserId == requestingUserId;
}

/// <summary>Raised when the Catalog Service cannot be reached or violates its contract.</summary>
public sealed class CatalogUnavailableException : Exception
{
    public CatalogUnavailableException(string message) : base(message) { }
    public CatalogUnavailableException(string message, Exception inner) : base(message, inner) { }
}
