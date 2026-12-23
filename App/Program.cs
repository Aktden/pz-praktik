using Dapper;
using Npgsql;
using Signal;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddControllersWithViews(o =>
    o.Filters.Add(new Microsoft.AspNetCore.Mvc.AutoValidateAntiforgeryTokenAttribute()));
builder.Services.AddSingleton(_ => NpgsqlDataSource.Create(
    builder.Configuration.GetConnectionString("Db") ?? throw new Exception("ConnectionStrings__Db")));
var app = builder.Build();
var pool = app.Services.GetRequiredService<NpgsqlDataSource>();
await using (var db = await pool.OpenConnectionAsync())
{
    await db.ExecuteAsync(await File.ReadAllTextAsync("Data/schema.sql"));
    if (!await db.ExecuteScalarAsync<bool>("select exists(select from imports)"))
        await Importer.Save(db, "Data/variant05.xlsx");
}
app.UseRouting();
app.UseMiddleware<Gate>();
app.UseStaticFiles();
app.MapControllers();
app.Run();
