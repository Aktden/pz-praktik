using Dapper;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;

namespace Signal.Controllers;

public class HomeController(NpgsqlDataSource pool, IDataProtectionProvider provider) : Controller
{
    // Cookie хранит случайный идентификатор браузера. Прав на вход она не выдаёт.
    string Sender()
    {
        var protector = provider.CreateProtector("Signal.sender.v1");
        if (Request.Cookies.TryGetValue("signal", out var token))
        {
            try { return protector.Unprotect(token); }
            catch (System.Security.Cryptography.CryptographicException) { }
        }
        var id = Guid.NewGuid().ToString("N");
        Response.Cookies.Append("signal", protector.Protect(id), new CookieOptions
        { HttpOnly = true, SameSite = SameSiteMode.Strict, MaxAge = TimeSpan.FromDays(30) });
        return id;
    }

    [HttpGet("/")]
    public async Task<IActionResult> Index(string? q)
    {
        if (HttpContext.Items["admin"] is true) return Redirect("/queue");
        Sender();
        await using var db = await pool.OpenConnectionAsync();
        ViewBag.Q = q;
        ViewBag.Reasons = await db.QueryAsync("select * from reasons order by id");
        return View(await db.QueryAsync("""
            select * from posts where not hidden and author not in(select author from bans)
            and concat_ws(' ',body,author,id) ilike @term order by id
            """, new { term = "%" + q?.Trim() + "%" }));
    }

    [HttpPost("/report")]
    public async Task<IActionResult> Report(string post, int reason)
    {
        if (HttpContext.Items["admin"] is true) return StatusCode(403);
        await using var db = await pool.OpenConnectionAsync();
        var id = "Ж-" + Guid.NewGuid().ToString("N")[..12];
        int n = await db.ExecuteAsync("""
            insert into complaints
            select @id,p.id,r.id,@sender,(now() at time zone 'Europe/Moscow')::date,'Открыта'
            from posts p cross join reasons r where p.id=@post and r.id=@reason
            and not p.hidden and p.author not in(select author from bans)
            """, new { id, post, reason, sender = Sender() });
        if (n == 0) return BadRequest("Публикация или причина недоступна.");
        HttpContext.Items["detail"] = id + " " + post;
        TempData["message"] = "Жалоба отправлена. Здесь появится решение модератора.";
        return Redirect("/mine");
    }

    [HttpGet("/mine")]
    public async Task<IActionResult> Mine()
    {
        if (HttpContext.Items["admin"] is true) return StatusCode(403);
        await using var db = await pool.OpenConnectionAsync();
        return View(await db.QueryAsync("""
            select c.*,p.body,r.title,v.choice from complaints c join posts p on p.id=c.post
            join reasons r on r.id=c.reason left join verdicts v on v.complaint=c.id
            where c.sender=@sender order by c.created desc,c.id
            """, new { sender = Sender() }));
    }

    [HttpGet("/queue"), AdminOnly]
    public async Task<IActionResult> Queue()
    {
        await using var db = await pool.OpenConnectionAsync();
        ViewBag.Mods = await db.QueryAsync("select * from moderators where active order by id");
        ViewBag.History = await db.QueryAsync("""
            select v.*,m.nick from verdicts v join moderators m on v.moderator=m.id order by decided desc limit 10
            """);
        return View(await db.QueryAsync("select * from priority_queue order by score desc,created,id"));
    }

    [HttpPost("/decide"), AdminOnly]
    public async Task<IActionResult> Decide(string id, string moderator, string choice)
    {
        if (!ModelState.IsValid || choice is not ("Скрыть" or "Отклонить" or "Заблокировать"))
            return BadRequest("Проверьте параметры решения.");
        await using var db = await pool.OpenConnectionAsync();
        HttpContext.Items["detail"] = $"{id} {moderator} {choice}";
        if (!await Moderation.Decide(db, id, moderator, choice))
        {
            Response.StatusCode = 409;
            return View("Conflict");
        }
        TempData["message"] = $"{id} · Решение «{choice}» сохранено.";
        return Redirect("/queue");
    }

    [HttpGet("/review"), AdminOnly]
    public async Task<IActionResult> Review()
    {
        await using var db = await pool.OpenConnectionAsync();
        return View(await db.QueryAsync("""
            select p.*, b.author is not null as blocked from posts p left join bans b using(author)
            where hidden or b.author is not null order by p.id
            """));
    }

    [HttpPost("/review"), AdminOnly]
    public async Task<IActionResult> ReviewPost(string id, string mode)
    {
        await using var db = await pool.OpenConnectionAsync();
        if (mode == "show") await db.ExecuteAsync("update posts set hidden=false where id=@id", new { id });
        else if (mode == "unban") await db.ExecuteAsync(
            "delete from bans where author=(select author from posts where id=@id)", new { id });
        else if (mode != "keep") return BadRequest();
        HttpContext.Items["detail"] = id + " " + mode;
        TempData["message"] = "Повторная проверка завершена.";
        return Redirect("/review");
    }

    [HttpGet("/access"), AdminOnly]
    public async Task<IActionResult> Access()
    {
        await using var db = await pool.OpenConnectionAsync();
        return View(await db.QueryAsync("""
            select a.*, expires<=now() as expired, to_char(expires at time zone 'Europe/Moscow','DD.MM HH24:MI') as until,
            to_char((select max(at_time) from audit l where l.ip=a.ip) at time zone 'Europe/Moscow','DD.MM HH24:MI') as seen
            from access_list a order by ip
            """));
    }

    [HttpPost("/access"), AdminOnly]
    public async Task<IActionResult> Grant(string ip, string? label, int hours = 24, bool remove = false)
    {
        if (!Gate.Valid(ip) || ip.StartsWith("127.") || hours is < 1 or > 168 || !ModelState.IsValid)
            return BadRequest("Нужен IPv4 устройства и срок от 1 до 168 часов.");
        await using var db = await pool.OpenConnectionAsync();
        if (remove)
            await db.ExecuteAsync("delete from access_list where ip=@ip and role='Клиент'", new { ip });
        else
        {
            var n = await db.ExecuteAsync("""
                insert into access_list values (@ip,@label,'Клиент',now()+@hours*interval '1 hour')
                on conflict(ip) do update set expires=excluded.expires,label=excluded.label
                where access_list.role='Клиент'
                """, new { ip, label = label ?? "Телефон", hours });
            if (n == 0) return BadRequest("Адрес зарезервирован.");
        }
        HttpContext.Items["detail"] = (remove ? "remove " : "grant ") + ip;
        TempData["message"] = remove ? "Привязка удалена." : "Срок доступа обновлён.";
        return Redirect("/access");
    }

    [HttpGet("/audit"), AdminOnly]
    public async Task<IActionResult> Audit(string? ip, int? code, [FromQuery] string? action)
    {
        await using var db = await pool.OpenConnectionAsync();
        return View(await db.QueryAsync("""
            select *,to_char(at_time at time zone 'Europe/Moscow','DD.MM HH24:MI:SS') as stamp
            from audit where (@ip='' or ip=@ip) and (@code=0 or code=@code)
            and action ilike @search order by id desc limit 200
            """, new { ip = ip ?? "", code = code ?? 0, search = "%" + action + "%" }));
    }

    [HttpGet("/import"), AdminOnly]
    public async Task<IActionResult> Import()
    {
        await using var db = await pool.OpenConnectionAsync();
        return View(await db.QueryAsync("""
            select *,to_char(at_time at time zone 'Europe/Moscow','DD.MM HH24:MI:SS') as stamp
            from imports order by id desc limit 5
            """));
    }

    [HttpPost("/import"), AdminOnly]
    public async Task<IActionResult> Load()
    {
        await using var db = await pool.OpenConnectionAsync();
        await Importer.Save(db, "Data/variant05.xlsx");
        return Redirect("/import");
    }
}
