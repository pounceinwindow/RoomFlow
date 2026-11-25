using System.Text;
using MediatR;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using RoomFlow.Api;
using RoomFlow.Api.Features;
using RoomFlow.Core;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);
var dbConnection = builder.Configuration.GetConnectionString("Database") ??
    "Host=localhost;Database=roomflow;Username=roomflow;Password=roomflow_dev";
var jwtKey = builder.Configuration["Jwt:Key"] ?? "RoomFlow-development-key-change-in-production-2026";
builder.Services.AddDbContext<AppDbContext>(x => x.UseNpgsql(dbConnection));
builder.Services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(
    builder.Configuration["Redis:Connection"] ?? "localhost:6379"));
builder.Services.AddScoped<CacheService>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddMediatR(x => { x.RegisterServicesFromAssembly(typeof(Program).Assembly); x.AddOpenBehavior(typeof(TimingBehavior<,>)); });
builder.Services.AddSignalR();
builder.Services.AddHostedService<RedisSignalBridge>();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();
builder.Services.AddCors(x => x.AddDefaultPolicy(p => p.WithOrigins(
    builder.Configuration["Cors:Origin"] ?? "http://localhost:5173").AllowAnyHeader().AllowAnyMethod().AllowCredentials()));
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(x =>
{
    x.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = false, ValidateAudience = false, ValidateIssuerSigningKey = true,
        IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
        ClockSkew = TimeSpan.FromSeconds(20)
    };
    x.Events = new JwtBearerEvents
    {
        OnMessageReceived = context =>
        {
            if (context.Request.Path.StartsWithSegments("/hubs/booking"))
                context.Token = context.Request.Query["access_token"];
            return Task.CompletedTask;
        }
    };
});
builder.Services.AddAuthorization();
builder.Services.AddAuthorizationBuilder().AddPolicy("admin", p => p.RequireRole("admin"));

var app = builder.Build();
app.UseCors();
app.UseAuthentication();
app.UseAuthorization();
app.UseSwagger();
app.UseSwaggerUI();
app.MapGet("/health", () => Results.Ok(new { status = "ok" }));
app.MapHub<BookingHub>("/hubs/booking").RequireAuthorization();
app.MapAuth();
app.MapRooms();
app.MapBookings();
app.MapScheduling();
app.MapWaitlist();
app.MapRoomCheckIn();
app.MapFields();
app.MapExtras();
await Bootstrap.Initialize(app);
await app.RunAsync();
