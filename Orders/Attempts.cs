using Dapper;
using Npgsql;
using Transport;

namespace Ordering;

public record PlaceAttempt(Guid AttemptId, string ProductId, int Quantity)
{
    public bool IsValid => AttemptId != Guid.Empty && !string.IsNullOrWhiteSpace(ProductId) && Quantity > 0;
}
public record AttemptView(Guid AttemptId,string ProductId,int Quantity,string Status,Guid? ReservationId);
public sealed class ReadAttempt(NpgsqlDataSource data)
{
    public async Task<AttemptView?> Handle(Guid id)
    {
        await using var db = await data.OpenConnectionAsync();
        return await db.QuerySingleOrDefaultAsync<AttemptView>(
            "SELECT id AS AttemptId, product AS ProductId,quantity,status,reservation AS ReservationId FROM attempt WHERE id=@id",new { id });
    }
}
public sealed class SubmitAttempt(NpgsqlDataSource data)
{
    public async Task<bool> Handle(PlaceAttempt request)
    {
        await using var db = await data.OpenConnectionAsync();
        await using var tx = await db.BeginTransactionAsync();
        var added = await db.ExecuteAsync("""
            INSERT INTO attempt(id,product,quantity,status) VALUES (@AttemptId,@ProductId,@Quantity,'pending')
            ON CONFLICT DO NOTHING
            """, request,tx);
        if (added == 1)
            await Mail.Queue(db,tx,new Intent(request.AttemptId,request.ProductId,request.Quantity));
        else if (!await db.ExecuteScalarAsync<bool>(
            "SELECT product=@ProductId AND quantity=@Quantity FROM attempt WHERE id=@AttemptId",request,tx))
            return false;
        await tx.CommitAsync();
        return true;
    }
}
public sealed class ApplyOutcome(NpgsqlDataSource data)
{
    public async Task Handle(Outcome outcome)
    {
        await using var db = await data.OpenConnectionAsync();
        await db.ExecuteAsync("""
            UPDATE attempt SET status=@Status,reservation=@ReservationId WHERE id=@AttemptId AND status='pending'
            """,outcome);
    }
}
