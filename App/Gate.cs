using System.Net;
using Dapper;
using Npgsql;

namespace Signal;

[AttributeUsage(AttributeTargets.Method)]
public class AdminOnlyAttribute : Attribute { }

public class Gate(RequestDelegate next, IConfiguration config)
{
    public static bool Valid(string? ip) =>
        IPAddress.TryParse(ip, out var a) && a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
        && a.ToString() == ip;

    public static string Address(string peer, string proxy, string header)
        => peer == proxy && Valid(header) ? header : "";

    public static bool CanEnter(string zone, string? role, bool adminOnly) =>
        (zone == "admin" && role == "Администратор") ||
        (zone == "client" && role == "Клиент" && !adminOnly);

    public async Task InvokeAsync(HttpContext ctx, NpgsqlDataSource pool)
    {
        var request = ctx.Request;
        var peer = ctx.Connection.RemoteIpAddress?.MapToIPv4().ToString() ?? "";
        var proxy = config["TrustedProxy"] ?? "172.29.55.10";
        var zone = request.Headers["X-Signal-Zone"].ToString();
        var ip = Address(peer, proxy, request.Headers["X-Forwarded-For"].ToString());
        var adminOnly = ctx.GetEndpoint()?.Metadata.GetMetadata<AdminOnlyAttribute>() != null;
        await using var db = await pool.OpenConnectionAsync();
        var role = await db.QuerySingleOrDefaultAsync<string>("""
            select role from access_list where ip=@ip and (expires is null or expires>now())
            """, new { ip });
        await db.CloseAsync();
        ctx.Items["admin"] = zone == "admin" && role == "Администратор";
        ctx.Items["ip"] = ip;
        ctx.Response.Headers.CacheControl = "no-store";
        ctx.Response.Headers["Content-Security-Policy"] = "default-src 'self'; frame-ancestors 'none'; form-action 'self'";
        var result = 500;
        try
        {
            if (ip == "" || !CanEnter(zone, role, adminOnly))
            {
                ctx.Response.StatusCode = 403;
                ctx.Response.ContentType = "text/plain; charset=utf-8";
                await ctx.Response.WriteAsync($"Доступ закрыт. Адрес устройства: {(ip == "" ? peer : ip)}. Обратитесь к администратору.");
            }
            else await next(ctx);
            result = ctx.Response.StatusCode;
        }
        finally
        {
            await db.OpenAsync();
            var action = request.Method + " " + request.Path + " " + ctx.Items["detail"];
            await db.ExecuteAsync("insert into audit(ip,role,action,code) values (@address,@who,@action,@result)",
                new { address = ip == "" ? peer : ip, who = zone == "denied" ? "Запрещён" : role ?? "Гость", action = action.Trim(), result });
        }
    }
}
