using Dapper;
using Npgsql;
using Transport;

namespace Stockroom;

public record Reserve(string ProductId, int Quantity)
{
    public bool IsValid => !string.IsNullOrWhiteSpace(ProductId) && Quantity > 0;
}
public record Product(string ProductId, int Available);
public sealed class ReadProduct(NpgsqlDataSource data)
{
    public async Task<Product?> Handle(string id)
    {
        await using var db = await data.OpenConnectionAsync();
        return await db.QuerySingleOrDefaultAsync<Product>(
            "SELECT id AS ProductId, available FROM product WHERE id=@id", new { id });
    }
}

public sealed class ClaimStock(NpgsqlDataSource data)
{
    public async Task<Outcome> Handle(Guid id, Reserve request, bool notify)
    {
        if (!request.IsValid) throw new ArgumentException("A product and positive quantity are required.");
        await using var db = await data.OpenConnectionAsync();
        await using var tx = await db.BeginTransactionAsync();
        var args = new { id, request.ProductId, request.Quantity };
        // The unique insert serializes repeated deliveries of this attempt.
        var fresh = await db.ExecuteAsync("""
            INSERT INTO result(attempt, status) VALUES (@id,'pending') ON CONFLICT DO NOTHING
            """, args, tx);
        if (fresh == 0)
            return await db.QuerySingleAsync<Outcome>(
                "SELECT attempt AS AttemptId,status,reservation AS ReservationId FROM result WHERE attempt=@id", args, tx);

        var claimed = await db.ExecuteAsync("""
            UPDATE product SET available=available-@Quantity
            WHERE id=@ProductId AND available>=@Quantity
            """, args, tx);
        Guid? reservation = null;
        if (claimed == 1)
        {
            reservation = Guid.NewGuid();
            await db.ExecuteAsync("""
                INSERT INTO reservation(id,product,quantity) VALUES (@reservation,@ProductId,@Quantity)
                """, new { reservation, request.ProductId, request.Quantity }, tx);
        }
        var outcome = new Outcome(id, claimed == 1 ? "reserved" : "insufficient_stock", reservation);
        await db.ExecuteAsync("UPDATE result SET status=@Status,reservation=@ReservationId WHERE attempt=@AttemptId", outcome, tx);
        if (notify) await Mail.Queue(db, tx, outcome);
        await tx.CommitAsync();
        return outcome;
    }
}
