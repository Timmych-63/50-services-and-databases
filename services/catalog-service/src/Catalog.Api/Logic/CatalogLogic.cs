using System.Security.Cryptography;
using System.Text;
using Npgsql;

namespace Catalog.Api.Logic;

/// <summary>
/// Validation rules for reserve/release quantities.
/// Pure logic; unit-tested in Catalog.UnitTests.
/// </summary>
public static class QuantityValidator
{
    public const int MinQuantity = 1;
    public const int MaxQuantity = 1000;

    public static bool IsValidQuantity(int quantity) =>
        quantity >= MinQuantity && quantity <= MaxQuantity;

    public static string? GetError(int quantity)
    {
        if (quantity < MinQuantity) return "quantity_below_minimum";
        if (quantity > MaxQuantity) return "quantity_above_maximum";
        return null;
    }
}

/// <summary>
/// Business policy: how much may be reserved given current stock.
/// The database-level UPDATE ... WHERE stock_quantity &gt;= @qty remains
/// the authoritative check; this policy is used to classify failures.
/// </summary>
public static class ReservationPolicy
{
    public static bool CanReserve(int currentStock, int requestedQuantity) =>
        requestedQuantity > 0 && requestedQuantity <= currentStock;
}

/// <summary>
/// Authorizer for inter-service calls (Order Service -&gt; Catalog Service).
/// Uses a constant-time comparison to avoid timing side channels.
/// </summary>
public sealed class ServiceKeyAuthorizer
{
    public bool IsAuthorized(string? providedKey, string? expectedKey)
    {
        if (string.IsNullOrEmpty(expectedKey)) return false;
        if (string.IsNullOrEmpty(providedKey)) return false;

        var providedBytes = Encoding.UTF8.GetBytes(providedKey);
        var expectedBytes = Encoding.UTF8.GetBytes(expectedKey);
        if (providedBytes.Length != expectedBytes.Length)
        {
            // Still perform one comparison to keep timing roughly uniform.
            CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
            return false;
        }
        return CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }
}
