using Microsoft.EntityFrameworkCore;
using RoomFlow.Core;
using RoomFlow.Worker;
using StackExchange.Redis;

var builder = Host.CreateApplicationBuilder(args);
builder.Services.AddDbContext<AppDbContext>(x => x.UseNpgsql(
    builder.Configuration.GetConnectionString("Database") ?? "Host=localhost;Database=roomflow;Username=roomflow;Password=roomflow_dev"));
builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(
    builder.Configuration["Redis:Connection"] ?? "localhost:6379"));
builder.Services.AddHostedService<RoomFlowWorker>();
await builder.Build().RunAsync();
