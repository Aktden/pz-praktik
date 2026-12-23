using Dapper;
using Npgsql;

namespace Signal;

public static class Moderation
{
    public static async Task<bool> Decide(NpgsqlConnection db, string id, string moderator, string choice)
    {
        await using var tx = await db.BeginTransactionAsync();
        // Только победитель вставки вправе менять жалобу и публикацию.
        var inserted = await db.ExecuteAsync("""
            insert into verdicts(complaint,moderator,choice)
            select c.id,m.id,@choice from complaints c cross join moderators m
            where c.id=@id and c.status<>'Решена' and m.id=@moderator and m.active
            on conflict(complaint) do nothing
            """, new { id, moderator, choice }, tx);
        if (inserted == 0) { await tx.RollbackAsync(); return false; }
        var post = await db.QuerySingleAsync<string>(
            "update complaints set status='Решена' where id=@id returning post", new { id }, tx);
        if (choice == "Скрыть")
            await db.ExecuteAsync("update posts set hidden=true where id=@post", new { post }, tx);
        if (choice == "Заблокировать")
            await db.ExecuteAsync("""
                insert into bans(author) select author from posts where id=@post on conflict do nothing
                """, new { post }, tx);
        await tx.CommitAsync();
        return true;
    }
}
