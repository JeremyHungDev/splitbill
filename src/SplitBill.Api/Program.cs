using Npgsql;
using Scalar.AspNetCore;
using SplitBill.Api.Balances;
using SplitBill.Api.Currencies;
using SplitBill.Api.Expenses;
using SplitBill.Api.Groups;
using SplitBill.Api.Identity;
using SplitBill.Api.Inbox;
using SplitBill.Api.Ops;
using SplitBill.Api.Receipts;
using SplitBill.Api.Repayments;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddOpenApi();

var connectionString = builder.Configuration.GetConnectionString("Default")
    ?? throw new InvalidOperationException("缺少連線字串 ConnectionStrings:Default");
builder.Services.AddSingleton(NpgsqlDataSource.Create(connectionString));

// 收據照片文字辨識：本機 Ollama（設定 Ollama__BaseUrl 才啟用；雲端模型會被拒絕）
builder.Services.Configure<OllamaOptions>(builder.Configuration.GetSection("Ollama"));
builder.Services.AddHttpClient<ReceiptTextReader>(client => client.Timeout = Timeout.InfiniteTimeSpan);   // 逾時由 ReceiptTextReader 自己控制

// 每天清掉沒有連到任何費用的收據照片
builder.Services.AddHostedService<ReceiptCleanup>();

// 市場匯率：新增外幣費用時自動帶入
builder.Services.AddMemoryCache();
builder.Services.AddHttpClient<MarketRates>();

var app = builder.Build();

// 指令：在架站的電腦上產生登入連結（見 README），印出來就結束，不啟動網站
if (args is ["login-link", ..])
    return await LoginLinks.RunCommand(args, app.Services.GetRequiredService<NpgsqlDataSource>(),
        app.Configuration["PublicUrl"] ?? "http://localhost:8090");

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi().AllowAnonymous();
    app.MapScalarApiReference().AllowAnonymous(); // API 測試頁：/scalar
}

// 使用者介面（wwwroot）：靜態檔案，由瀏覽器直接呼叫下面的 API
app.UseDefaultFiles();
// 頁面 / JS / CSS 一律 no-cache：瀏覽器每次用 ETag 問一下有沒有改（沒改回 304），
// 避免手機一直拿舊版 JS（沒有這行時瀏覽器會依 Last-Modified 自己猜快取多久）
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
});

// 靜態檔案不需要身分；下面所有 API 都要（預設拒絕，見 AccessMiddleware）
app.UseRouting();
app.UseMiddleware<AccessMiddleware>();

app.MapIdentityEndpoints();
app.MapInviteEndpoints();
app.MapGroupEndpoints();
app.MapMemberEndpoints();
app.MapExpenseEndpoints();
app.MapExpenseChangeEndpoints();
app.MapBalanceEndpoints();
app.MapRateEndpoints();
app.MapRepaymentEndpoints();
app.MapRepaymentChangeEndpoints();
app.MapReceiptEndpoints();
app.MapInboxEndpoints();
app.MapActivityEndpoints();

app.Run();
return 0;
