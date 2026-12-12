using Npgsql;
using Scalar.AspNetCore;
using SplitBill.Api.Balances;
using SplitBill.Api.Expenses;
using SplitBill.Api.Groups;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();

var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException("缺少連線字串 ConnectionStrings:Default");
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));

var app = builder.Build();

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
    app.MapScalarApiReference(); // API 測試頁：/scalar
}

// 使用者介面（wwwroot）：目前是假資料的畫面原型，之後再接 API
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGroupEndpoints();
app.MapExpenseEndpoints();
app.MapBalanceEndpoints();

app.Run();
