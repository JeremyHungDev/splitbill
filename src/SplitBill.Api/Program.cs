using Npgsql;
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
}

app.MapGroupEndpoints();
app.MapExpenseEndpoints();
app.MapBalanceEndpoints();

app.Run();
