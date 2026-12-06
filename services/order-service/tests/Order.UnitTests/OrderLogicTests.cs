using System.Net;
using Order.Api;
using Order.Api.Logic;
using Order.Api.Services;
using Xunit;

namespace Order.UnitTests;

public class OrderValidatorTests
{
    private readonly OrderValidator _validator = new();

    private static OrderItemRequest Item(long productId = 1, int quantity = 1) =>
        new(productId, quantity);

    [Fact]
    public void NullItemsIsInvalid() =>
        Assert.Contains("items_must_not_be_empty", _validator.Validate(null));

    [Fact]
    public void EmptyItemsIsInvalid() =>
        Assert.Contains("items_must_not_be_empty", _validator.Validate(new List<OrderItemRequest>()));

    [Fact]
    public void MoreThanMaxItemsIsInvalid()
    {
        var items = Enumerable.Range(1, OrderValidator.MaxItems + 1)
            .Select(i => Item(productId: i)).ToList();
        Assert.Contains("too_many_items", _validator.Validate(items));
    }

    [Fact]
    public void DuplicateProductIsInvalid() =>
        Assert.Contains("duplicate_product", _validator.Validate(new List<OrderItemRequest> { Item(5, 1), Item(5, 2) }));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void NonPositiveProductIdIsInvalid(long productId) =>
        Assert.Contains("invalid_product_id", _validator.Validate(new List<OrderItemRequest> { Item(productId, 1) }));

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void QuantityBelowMinimumIsInvalid(int quantity) =>
        Assert.Contains("quantity_below_minimum", _validator.Validate(new List<OrderItemRequest> { Item(1, quantity) }));

    [Fact]
    public void QuantityAboveMaximumIsInvalid() =>
        Assert.Contains("quantity_above_maximum", _validator.Validate(new List<OrderItemRequest> { Item(1, OrderValidator.MaxQuantity + 1) }));

    [Fact]
    public void ValidRequestHasNoErrors()
    {
        var items = new List<OrderItemRequest> { Item(1, 2), Item(7, 1) };
        Assert.Empty(_validator.Validate(items));
    }
}

public class OrderCalculatorTests
{
    [Fact]
    public void LineTotalMultipliesPriceAndQuantity() =>
        Assert.Equal(13.80m, OrderCalculator.LineTotal(6.90m, 2));

    [Fact]
    public void LineTotalKeepsSingleUnitPrice() =>
        Assert.Equal(12.50m, OrderCalculator.LineTotal(12.50m, 1));

    [Fact]
    public void TotalOfSeededCombinationIsExact()
    {
        var lines = new List<(decimal, int)> { (12.50m, 1), (6.90m, 2) };
        Assert.Equal(26.30m, OrderCalculator.Total(lines));
    }

    [Fact]
    public void TotalOfLargeOrderIsExact() =>
        Assert.Equal(449.97m, OrderCalculator.LineTotal(149.99m, 3));

    [Fact]
    public void RoundingUsesMidpointToEven() =>
        Assert.Equal(2.68m, OrderCalculator.LineTotal(2.675m, 1));
}

public class TokenHasherTests
{
    [Fact]
    public void KnownSha256DigestIsProduced()
    {
        // Well-known SHA-256 of "abc".
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            TokenHasher.Sha256Hex("abc"));
    }

    [Fact]
    public void DigestIsLowercaseHex()
    {
        var hash = TokenHasher.Sha256Hex("alice-dev-token-2024");
        Assert.Equal(64, hash.Length);
        Assert.Matches("^[0-9a-f]{64}$", hash);
    }

    [Fact]
    public void DigestIsDeterministic()
    {
        Assert.Equal(TokenHasher.Sha256Hex("same-token"), TokenHasher.Sha256Hex("same-token"));
    }

    [Fact]
    public void DifferentTokensProduceDifferentDigests()
    {
        Assert.NotEqual(TokenHasher.Sha256Hex("alice-dev-token-2024"), TokenHasher.Sha256Hex("bob-dev-token-2024"));
    }
}

public class BearerTokenParserTests
{
    [Fact]
    public void ParsesStandardHeader() => Assert.Equal("tok123", BearerTokenParser.Parse("Bearer tok123"));

    [Fact]
    public void ParsesLowercaseScheme() => Assert.Equal("tok123", BearerTokenParser.Parse("bearer tok123"));

    [Fact]
    public void ReturnsNullForNullHeader() => Assert.Null(BearerTokenParser.Parse(null));

    [Fact]
    public void ReturnsNullForEmptyHeader() => Assert.Null(BearerTokenParser.Parse(""));

    [Fact]
    public void ReturnsNullForOtherScheme() => Assert.Null(BearerTokenParser.Parse("Basic dXNlcjpwYXNz"));

    [Fact]
    public void ReturnsNullForEmptyToken() => Assert.Null(BearerTokenParser.Parse("Bearer    "));

    [Fact]
    public void ReturnsNullForTooLongToken()
    {
        var longToken = new string('a', 257);
        Assert.Null(BearerTokenParser.Parse("Bearer " + longToken));
    }
}

public class ForeignOrderPolicyTests
{
    [Fact]
    public void OwnOrderIsVisible() =>
        Assert.True(ForeignOrderPolicy.IsVisibleTo(orderOwnerUserId: 7, requestingUserId: 7));

    [Theory]
    [InlineData(7, 8)]
    [InlineData(8, 7)]
    public void ForeignOrderIsNotVisible(long owner, long requester) =>
        Assert.False(ForeignOrderPolicy.IsVisibleTo(owner, requester));
}

public class CatalogClientMappingTests
{
    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        public HttpRequestMessage? LastRequest;

        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            LastRequest = request;
            return Task.FromResult(_responder(request));
        }
    }

    private static CatalogClient CreateClient(FakeHandler handler)
    {
        var logger = Microsoft.Extensions.Logging.Abstractions.NullLogger<CatalogClient>.Instance;
        return new CatalogClient(new HttpClient(handler) { BaseAddress = new Uri("http://catalog.test/") }, logger);
    }

    [Fact]
    public async Task GetProductMapsSuccessfulResponse()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                "{\"id\":3,\"sku\":\"SYN-NBK-003\",\"name\":\"Notebook N3\",\"description\":null,\"price\":3.20,\"stockQuantity\":300,\"isActive\":true}",
                System.Text.Encoding.UTF8, "application/json")
        });
        var client = CreateClient(handler);

        var product = await client.GetProductAsync(3, CancellationToken.None);

        Assert.NotNull(product);
        Assert.Equal(3, product.Id);
        Assert.Equal("SYN-NBK-003", product.Sku);
        Assert.Equal(3.20m, product.Price);
        Assert.Equal(300, product.StockQuantity);
        Assert.True(product.IsActive);
        Assert.EndsWith("/api/products/3", handler.LastRequest!.RequestUri!.ToString());
    }

    [Fact]
    public async Task GetProductReturnsNullOn404()
    {
        var client = CreateClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        Assert.Null(await client.GetProductAsync(999, CancellationToken.None));
    }

    [Fact]
    public async Task GetProductThrowsUnavailableOn500()
    {
        var client = CreateClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.InternalServerError)));
        await Assert.ThrowsAsync<CatalogUnavailableException>(
            () => client.GetProductAsync(1, CancellationToken.None));
    }

    [Fact]
    public async Task GetProductThrowsUnavailableOnConnectionFailure()
    {
        var handler = new FakeHandler(_ => throw new HttpRequestException("connection refused"));
        var client = CreateClient(handler);
        await Assert.ThrowsAsync<CatalogUnavailableException>(
            () => client.GetProductAsync(1, CancellationToken.None));
    }

    [Fact]
    public async Task ReserveMapsSuccess()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"productId\":1,\"remainingStock\":38}")
        });
        var client = CreateClient(handler);

        var result = await client.ReserveAsync(1, 2, CancellationToken.None);

        Assert.IsType<CatalogReserveResult.Ok>(result);
    }

    [Fact]
    public async Task ReserveMapsConflictWithAvailableStock()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.Conflict)
        {
            Content = new StringContent(
                "{\"error\":\"insufficient_stock\",\"details\":{\"productId\":5,\"available\":10}}",
                System.Text.Encoding.UTF8, "application/json")
        });
        var client = CreateClient(handler);

        var result = await client.ReserveAsync(5, 11, CancellationToken.None);

        var insufficient = Assert.IsType<CatalogReserveResult.Insufficient>(result);
        Assert.Equal(10, insufficient.Available);
    }

    [Fact]
    public async Task ReserveMapsNotFound()
    {
        var client = CreateClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.NotFound)));
        Assert.IsType<CatalogReserveResult.NotFound>(await client.ReserveAsync(999, 1, CancellationToken.None));
    }

    [Fact]
    public async Task ReserveMapsUnauthorizedToUnavailable()
    {
        var client = CreateClient(new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.Unauthorized)));
        Assert.IsType<CatalogReserveResult.Unavailable>(await client.ReserveAsync(1, 1, CancellationToken.None));
    }

    [Fact]
    public async Task ReserveMapsConnectionFailureToUnavailable()
    {
        var handler = new FakeHandler(_ => throw new TaskCanceledException("timeout"));
        var client = CreateClient(handler);
        Assert.IsType<CatalogReserveResult.Unavailable>(await client.ReserveAsync(1, 1, CancellationToken.None));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, true)]
    [InlineData(HttpStatusCode.InternalServerError, false)]
    public async Task ReleaseReportsHttpOutcome(HttpStatusCode status, bool expected)
    {
        var client = CreateClient(new FakeHandler(_ => new HttpResponseMessage(status)));
        Assert.Equal(expected, await client.ReleaseAsync(1, 2, CancellationToken.None));
    }

    [Fact]
    public async Task ReleaseReportsFailure()
    {
        var handler = new FakeHandler(_ => throw new HttpRequestException("connection refused"));
        var client = CreateClient(handler);
        Assert.False(await client.ReleaseAsync(1, 2, CancellationToken.None));
    }
}
