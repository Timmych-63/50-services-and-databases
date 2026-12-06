using Microsoft.Extensions.Logging.Abstractions;
using Order.Api;
using Order.Api.Logic;
using Order.Api.Services;
using Xunit;

namespace Order.UnitTests;

public class RecoveryTests
{
    private sealed class Catalog : ICatalogClient
    {
        public bool SecondMissing;
        public bool SecondUnavailable;
        public bool ReleaseOk = true;
        public List<long> Released = new();
        public Task<CatalogProduct?> GetProductAsync(long id, CancellationToken ct) =>
            Task.FromResult<CatalogProduct?>(id == 2 && SecondMissing
                ? null : new CatalogProduct(id, "sku", "name", null, 2m, 20, true));
        public Task<CatalogReserveResult> ReserveAsync(long id, int quantity, CancellationToken ct) =>
            Task.FromResult<CatalogReserveResult>(id == 2 && SecondUnavailable
                ? new CatalogReserveResult.Unavailable() : new CatalogReserveResult.Ok());
        public Task<bool> ReleaseAsync(long id, int quantity, CancellationToken ct)
        {
            Released.Add(id);
            return Task.FromResult(ReleaseOk);
        }
    }

    private sealed class Persistence : IOrderPersistence
    {
        public Exception? Failure;
        public bool Attempted;
        public Task<long> CreateOrderAsync(long userId, IReadOnlyList<OrderLine> lines, decimal total, CancellationToken ct)
        {
            Attempted = true;
            return Failure is null ? Task.FromResult(4L) : Task.FromException<long>(Failure);
        }
        public Task<OrderDto?> GetOrderByIdAsync(long id, CancellationToken ct) => Task.FromResult<OrderDto?>(null);
    }

    private static Task<CreateOrderOutcome> Run(Catalog c, Persistence p) =>
        new OrderService(c, p, new OrderValidator(), NullLogger<OrderService>.Instance)
            .CreateOrderAsync(1, new CreateOrderRequest(new() { new(1, 1), new(2, 1) }), CancellationToken.None);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PartialFailureDistinguishesConfirmedRelease(bool releaseOk)
    {
        var c = new Catalog { SecondMissing = true, ReleaseOk = releaseOk };
        var p = new Persistence();
        var result = await Run(c, p);
        if (releaseOk) Assert.IsType<CreateOrderOutcome.ProductNotFound>(result);
        else Assert.IsType<CreateOrderOutcome.RecoveryRequired>(result);
        Assert.Equal(new long[] { 1 }, c.Released);
        Assert.False(p.Attempted);
    }

    [Fact]
    public async Task AmbiguousReserveRequiresRecoveryEvenIfEarlierReleaseSucceeds()
    {
        var c = new Catalog { SecondUnavailable = true };
        var p = new Persistence();
        Assert.IsType<CreateOrderOutcome.RecoveryRequired>(await Run(c, p));
        Assert.Equal(new long[] { 1 }, c.Released);
        Assert.False(p.Attempted);
    }

    [Fact]
    public async Task UnknownCommitDoesNotReleasePossiblyCommittedOrderStock()
    {
        var c = new Catalog();
        var p = new Persistence { Failure = new InvalidOperationException("unknown commit") };
        Assert.IsType<CreateOrderOutcome.RecoveryRequired>(await Run(c, p));
        Assert.Empty(c.Released);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfirmedDatabaseRollbackRequiresConfirmedRelease(bool releaseOk)
    {
        var c = new Catalog { ReleaseOk = releaseOk };
        var p = new Persistence { Failure = new OrderPersistenceRejectedException(new InvalidOperationException()) };
        var result = await Run(c, p);
        if (releaseOk) Assert.IsType<CreateOrderOutcome.PersistFailed>(result);
        else Assert.IsType<CreateOrderOutcome.RecoveryRequired>(result);
        Assert.Equal(new long[] { 1, 2 }, c.Released);
    }

    [Fact]
    public async Task MissingReadbackDoesNotClaimRollback()
    {
        var c = new Catalog();
        Assert.IsType<CreateOrderOutcome.RecoveryRequired>(await Run(c, new Persistence()));
        Assert.Empty(c.Released);
    }
}
