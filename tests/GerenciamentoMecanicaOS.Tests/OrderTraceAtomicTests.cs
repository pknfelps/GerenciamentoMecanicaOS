using System.Diagnostics;
using Dapper;
using GerenciamentoMecanicaOS.Domain;
using GerenciamentoMecanicaOS.Infrastructure;
using Npgsql;

namespace GerenciamentoMecanicaOS.Tests;

public sealed partial class OutboxPublisherTests
{
    [Test]
    public async Task OriginalContextCommitsWithTheOrderAndRollsBackWithItsOutbox()
    {
        clock.Set(DateTimeOffset.UtcNow);
        var order = WorkOrder.Open(Guid.NewGuid(), Guid.NewGuid(), [], []);
        var store = new PostgreSqlOrderStore(dataSource, clock);
        await using var database = new NpgsqlConnection(postgres.GetConnectionString());
        await database.OpenAsync();
        await database.ExecuteAsync($"ALTER TABLE order_outbox ADD CONSTRAINT trace_atomic_rollback CHECK (order_id <> '{order.State.Id:D}'::uuid)");
        try
        {
            using var failed = new Activity("failed-event").SetIdFormat(ActivityIdFormat.W3C).Start();
            Assert.ThrowsAsync<PostgresException>(() => store.CreateAsync(order, default));
            Assert.That(await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM orders WHERE id=@Id", new { order.State.Id }), Is.Zero);
            Assert.That(await database.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM order_outbox WHERE order_id=@Id", new { order.State.Id }), Is.Zero);
        }
        finally { await database.ExecuteAsync("ALTER TABLE order_outbox DROP CONSTRAINT trace_atomic_rollback"); }
        using var creation = new Activity("committed-event").SetIdFormat(ActivityIdFormat.W3C).Start();
        await store.CreateAsync(order, default);
        var parent = await database.QuerySingleAsync<string>("SELECT trace_parent FROM order_outbox WHERE order_id=@Id", new { order.State.Id });
        Assert.That(parent, Is.EqualTo(creation.Id));
        Assert.That(await store.FindAsync(order.State.Id, default), Is.Not.Null);
    }
}
