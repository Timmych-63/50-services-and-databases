using Catalog.Api.Logic;
using Xunit;

namespace Catalog.UnitTests;

public class QuantityValidatorTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-100)]
    public void QuantityBelowMinimumIsInvalid(int quantity)
    {
        Assert.False(QuantityValidator.IsValidQuantity(quantity));
        Assert.Equal("quantity_below_minimum", QuantityValidator.GetError(quantity));
    }

    [Theory]
    [InlineData(1001)]
    [InlineData(100000)]
    public void QuantityAboveMaximumIsInvalid(int quantity)
    {
        Assert.False(QuantityValidator.IsValidQuantity(quantity));
        Assert.Equal("quantity_above_maximum", QuantityValidator.GetError(quantity));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(17)]
    [InlineData(1000)]
    public void QuantityWithinBoundsIsValid(int quantity)
    {
        Assert.True(QuantityValidator.IsValidQuantity(quantity));
        Assert.Null(QuantityValidator.GetError(quantity));
    }
}

public class ReservationPolicyTests
{
    [Fact]
    public void CanReserveWhenRequestedWithinStock() =>
        Assert.True(ReservationPolicy.CanReserve(currentStock: 10, requestedQuantity: 5));

    [Fact]
    public void CanReserveExactlyWholeStock() =>
        Assert.True(ReservationPolicy.CanReserve(currentStock: 10, requestedQuantity: 10));

    [Fact]
    public void CannotReserveMoreThanStock() =>
        Assert.False(ReservationPolicy.CanReserve(currentStock: 10, requestedQuantity: 11));

    [Fact]
    public void CannotReserveFromEmptyStock() =>
        Assert.False(ReservationPolicy.CanReserve(currentStock: 0, requestedQuantity: 1));

    [Fact]
    public void CannotReserveNonPositiveQuantity() =>
        Assert.False(ReservationPolicy.CanReserve(currentStock: 10, requestedQuantity: 0));

    [Fact]
    public void CannotReserveNegativeQuantity() =>
        Assert.False(ReservationPolicy.CanReserve(currentStock: 10, requestedQuantity: -1));
}

public class ServiceKeyAuthorizerTests
{
    private readonly ServiceKeyAuthorizer _auth = new();

    [Fact]
    public void MatchingKeysAreAuthorized() =>
        Assert.True(_auth.IsAuthorized("order-svc-dev-key-001", "order-svc-dev-key-001"));

    [Fact]
    public void DifferentKeysAreRejected() =>
        Assert.False(_auth.IsAuthorized("wrong-key", "order-svc-dev-key-001"));

    [Fact]
    public void MissingProvidedKeyIsRejected() =>
        Assert.False(_auth.IsAuthorized(null, "order-svc-dev-key-001"));

    [Fact]
    public void EmptyProvidedKeyIsRejected() =>
        Assert.False(_auth.IsAuthorized("", "order-svc-dev-key-001"));

    [Fact]
    public void UnconfiguredExpectedKeyRejectsEverything() =>
        Assert.False(_auth.IsAuthorized("anything", ""));

    [Fact]
    public void NullExpectedKeyRejectsEverything() =>
        Assert.False(_auth.IsAuthorized("anything", null));
}
