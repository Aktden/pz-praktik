using ClosedXML.Excel;
using Dapper;
using Npgsql;

namespace Signal;

public record Entry(string Sql, object Values);
public record Batch(List<Entry> Rows, List<string> Errors);

public static class Importer
{
    // В исходном файле заголовки находятся в B4, данные начинаются с B5.
    public static Batch Read(XLWorkbook book, DateOnly today)
    {
        var batch = new Batch([], []);
        var posts = new HashSet<string>();
        var reasons = new HashSet<int>();
        foreach (var sheet in new[] { "Причины", "Модераторы", "Публикации", "Жалобы", "IP-доступ" })
        {
            var ids = new HashSet<string>();
            foreach (var row in book.Worksheet(sheet).RowsUsed().Where(r => r.RowNumber() >= 5))
            {
                string Cell(int i) => row.Cell(i).GetString().Trim();
                var id = Cell(2);
                // После пустых строк в книге есть одноклеточные пояснения.
                if (id.StartsWith("В файле есть ") && row.CellsUsed().Count() == 1) continue;
                void Error(string why) => batch.Errors.Add($"{sheet} / {row.RowNumber()} / {id} — {why}");
                if (id.Length == 0 || Cell(3).Length == 0) { Error("Нет ID или названия"); continue; }
                if (ids.Contains(id)) { Error("Повтор ID или адреса"); continue; }
                if (sheet == "Причины")
                {
                    if (!int.TryParse(id, out int key) || !int.TryParse(Cell(4), out int weight)
                        || weight < 1 || !reasons.Add(key)) { Error("Неверный ID или вес"); continue; }
                    batch.Rows.Add(new("insert into reasons values (@key,@title,@weight,@note)",
                        new { key, title = Cell(3), weight, note = Cell(5) }));
                }
                else if (sheet == "Модераторы")
                {
                    if (Cell(4) is not ("Утро" or "Вечер" or "Ночь")) { Error("Неизвестная смена"); continue; }
                    batch.Rows.Add(new("insert into moderators values (@id,@nick,@shift,@spec,@active)",
                        new { id, nick = Cell(3), shift = Cell(4), spec = Cell(5), active = Cell(6) == "Да" }));
                }
                else if (sheet == "Публикации")
                {
                    if (!Date(row.Cell(6), out var date)) { Error("Дата публикации"); continue; }
                    posts.Add(id);
                    batch.Rows.Add(new("insert into posts values (@id,@author,@kind,@body,@date,@hidden)",
                        new { id, author = Cell(3), kind = Cell(4), body = Cell(5), date, hidden = Cell(7) == "Скрыта" }));
                }
                else if (sheet == "Жалобы")
                {
                    if (!posts.Contains(Cell(3))) { Error("Нет публикации " + Cell(3)); continue; }
                    if (!int.TryParse(Cell(4), out int reason) || !reasons.Contains(reason))
                    { Error("Неизвестная причина «" + Cell(4) + "»"); continue; }
                    if (!Date(row.Cell(6), out var date) || DateOnly.FromDateTime(date) > today)
                    { Error("Неверная или будущая дата"); continue; }
                    if (Cell(7) is not ("Открыта" or "В работе" or "Решена"))
                    { Error("Неизвестный статус"); continue; }
                    batch.Rows.Add(new("insert into complaints values (@id,@post,@reason,@sender,@date,@status)",
                        new { id, post = Cell(3), reason, sender = Cell(5), date, status = Cell(7) }));
                }
                else
                {
                    if (!Gate.Valid(id)) { Error("Неверный IPv4"); continue; }
                    var role = Cell(3);
                    int hours = 0;
                    if (role is not ("Администратор" or "Клиент" or "Запрещён")
                        || (role == "Администратор" && id != "127.0.0.1")
                        || (role == "Клиент" && (!int.TryParse(Cell(6), out hours) || hours is < 1 or > 168)))
                    { Error("Недопустимая роль или срок"); continue; }
                    batch.Rows.Add(new("""
                        insert into access_list values (@id,@label,@role,
                            case when @hours>0 then now()+@hours*interval '1 hour' end)
                        """, new { id, label = Cell(4), role, hours }));
                }
                ids.Add(id);
            }
        }
        return batch;
    }

    private static bool Date(IXLCell cell, out DateTime date)
    {
        if (cell.DataType == XLDataType.DateTime) { date = cell.GetDateTime().Date; return true; }
        return DateTime.TryParseExact(cell.GetString().Trim(), "yyyy-MM-dd",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None, out date);
    }

    public static async Task Save(NpgsqlConnection db, string path)
    {
        using var book = new XLWorkbook(path);
        var batch = Read(book, DateOnly.FromDateTime(DateTime.UtcNow.AddHours(3)));
        await using var tx = await db.BeginTransactionAsync();
        int added = 0;
        foreach (var row in batch.Rows)
        {
            // Повторный запуск не затирает решения и не возвращает отозванные IP.
            if (row.Sql.Contains("into access_list") &&
                await db.ExecuteScalarAsync<bool>("select exists(select from imports)", transaction: tx)) continue;
            added += await db.ExecuteAsync(row.Sql + " on conflict do nothing", row.Values, tx);
        }
        await db.ExecuteAsync("insert into imports(added,skipped,errors) values (@added,@skipped,@errors)",
            new { added, skipped = batch.Rows.Count - added, errors = batch.Errors.ToArray() }, tx);
        await tx.CommitAsync();
    }
}
