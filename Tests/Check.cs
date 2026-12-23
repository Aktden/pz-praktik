using ClosedXML.Excel;
using Dapper;
using Npgsql;
using Signal;
using Xunit;

namespace Tests;

public class Check
{
    static string FilePath => Path.Combine(AppContext.BaseDirectory, "Data", "variant05.xlsx");
    static readonly DateOnly Today = new(2026, 12, 21);

    [Fact]
    public void OriginalWorkbookHasThreeErrors()
    {
        using var book = new XLWorkbook(FilePath);
        var batch = Importer.Read(book, Today);
        Assert.Equal(55, batch.Rows.Count);
        Assert.Equal(3, batch.Errors.Count);
        Assert.Contains("П-009", batch.Errors[0]);
        Assert.Contains("Ж-118", batch.Errors[1]);
        Assert.Contains("Ж-119", batch.Errors[2]);
    }

    [Theory]
    [InlineData("Жалобы", "F5", "2099-01-01", "будущая")]
    [InlineData("Жалобы", "G5", "В корзине", "статус")]
    [InlineData("Модераторы", "D5", "Полдень", "смена")]
    [InlineData("IP-доступ", "B6", "127.0.0.1", "Повтор")]
    [InlineData("IP-доступ", "B6", "300.0.1.1", "IPv4")]
    public void RejectsBadCell(string sheet, string cell, string value, string expected)
    {
        using var book = new XLWorkbook(FilePath);
        book.Worksheet(sheet).Cell(cell).Value = value;
        var batch = Importer.Read(book, Today);
        Assert.Equal(4, batch.Errors.Count);
        Assert.Contains(batch.Errors, e => e.Contains(expected));
    }

    [Theory]
    [InlineData("client", "Клиент", true, false)]
    [InlineData("client", "Клиент", false, true)]
    [InlineData("admin", "Администратор", true, true)]
    [InlineData("client", "Администратор", true, false)]
    [InlineData("denied", "Клиент", false, false)]
    [InlineData("client", null, false, false)]
    public void ChecksRole(string zone, string? role, bool adminOnly, bool result)
        => Assert.Equal(result, Gate.CanEnter(zone, role, adminOnly));

    [Fact]
    public void RejectsUntrustedOrMultipleAddresses()
    {
        Assert.Empty(Gate.Address("10.0.0.5", "10.0.0.2", "127.0.0.1"));
        Assert.Empty(Gate.Address("10.0.0.2", "10.0.0.2", "10.0.0.5, 127.0.0.1"));
        Assert.Equal("10.0.0.5", Gate.Address("10.0.0.2", "10.0.0.2", "10.0.0.5"));
    }

    [Fact, Trait("Category", "Integration")]
    public async Task ConcurrentVerdictsAndRecalculation()
    {
        var cs = Environment.GetEnvironmentVariable("TEST_DB")
            ?? throw new Exception("TEST_DB must point to a PostgreSQL test database. See README.");
        var schema = "test_" + Guid.NewGuid().ToString("N");
        await using var master = new NpgsqlConnection(cs);
        await master.OpenAsync();
        await master.ExecuteAsync($"create schema {schema}");
        try
        {
            var isolated = new NpgsqlConnectionStringBuilder(cs) { SearchPath = schema, Pooling = false }.ConnectionString;
            await using var a = new NpgsqlConnection(isolated);
            await using var b = new NpgsqlConnection(isolated);
            await a.OpenAsync();
            await b.OpenAsync();
            await a.ExecuteAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Data", "schema.sql")));
            await Importer.Save(a, FilePath);
            const string top = "select max(score) from priority_queue where post='П-004'";
            Assert.Equal(30L, await a.ExecuteScalarAsync<long>(top));
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<bool> Send(NpgsqlConnection db, string mod, string choice)
            {
                await start.Task;
                return await Moderation.Decide(db, "Ж-105", mod, choice);
            }
            var one = Send(a, "М-1", "Скрыть");
            var two = Send(b, "М-2", "Отклонить");
            start.SetResult();
            var results = await Task.WhenAll(one, two);
            Assert.Single(results, won => won);
            Assert.Equal(1, await a.ExecuteScalarAsync<int>("select count(*) from verdicts where complaint='Ж-105'"));
            Assert.Equal(results[0], await a.ExecuteScalarAsync<bool>("select hidden from posts where id='П-004'"));
            await Importer.Save(a, FilePath);
            Assert.Equal(20L, await a.ExecuteScalarAsync<long>(top));
            Assert.Equal("Решена", await a.ExecuteScalarAsync<string>("select status from complaints where id='Ж-105'"));
        }
        finally { await master.ExecuteAsync($"drop schema {schema} cascade"); }
    }
}
