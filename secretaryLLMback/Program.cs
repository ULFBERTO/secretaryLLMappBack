using Microsoft.EntityFrameworkCore;
using secretaryLLMback.Data;
using secretaryLLMback.Services;
using secretaryLLMback.Options;
using secretaryLLMback.Services.Llm;
using System;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.IdentityModel.Tokens;
using System.Text;
using secretaryLLMback.Models;
using secretaryLLMback.Services.Security;

var builder = WebApplication.CreateBuilder(args);

// Bind to a stable HTTP port so Android emulator can reach 10.0.2.2:5000
builder.WebHost.UseUrls("http://0.0.0.0:5000");

// Add services to the container.

builder.Services.AddControllers();
// Learn more about configuring Swagger/OpenAPI at https://aka.ms/aspnetcore/swashbuckle
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(c =>
{
    // Use full type name to avoid schema name collisions for nested record/classes with same name
    c.CustomSchemaIds(type => type.FullName);
});

// Database
builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlServer(
        builder.Configuration.GetConnectionString("DefaultConnection"),
        sql =>
        {
            sql.EnableRetryOnFailure(maxRetryCount: 5, maxRetryDelay: TimeSpan.FromSeconds(2), errorNumbersToAdd: null);
            sql.CommandTimeout(15);
        }));

// Services
builder.Services.AddScoped<IScheduleService, ScheduleService>();
builder.Services.AddScoped<IPasswordHasher<User>, PasswordHasher<User>>();
builder.Services.AddScoped<ITokenService, TokenService>();
builder.Services.AddScoped<secretaryLLMback.Services.Tts.IVoiceService, secretaryLLMback.Services.Tts.EdgeTtsService>();

// LLM options and HttpClient
builder.Services.Configure<LlmOptions>(builder.Configuration.GetSection("Llm"));
builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection("Jwt"));
builder.Services.Configure<AppOptions>(builder.Configuration.GetSection("App"));
builder.Services.Configure<GoogleOptions>(builder.Configuration.GetSection("Google"));
var providerName = builder.Configuration.GetValue<string>("Llm:Provider") ?? string.Empty;
if (string.Equals(providerName, "ApiFree", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddHttpClient<ILlmClient, ApiFreeLlmClient>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(12);
    });
}
else if (string.Equals(providerName, "OpenRouter", StringComparison.OrdinalIgnoreCase))
{
    builder.Services.AddHttpClient<ILlmClient, OpenRouterLlmClient>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(12);
    });
}
else
{
    builder.Services.AddHttpClient<ILlmClient, DeepSeekLlmClient>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(12);
    });
}

// CORS (allow app to call from emulator/device during dev)
builder.Services.AddCors(options =>
{
    options.AddPolicy("AllowAll", policy =>
        policy.AllowAnyOrigin()
              .AllowAnyHeader()
              .AllowAnyMethod());
});

// Authentication/Authorization (JWT)
var jwtSection = builder.Configuration.GetSection("Jwt");
var secret = jwtSection.GetValue<string>("Secret") ?? string.Empty;
var issuer = jwtSection.GetValue<string>("Issuer") ?? string.Empty;
var audience = jwtSection.GetValue<string>("Audience") ?? string.Empty;

// Log JWT configuration at startup for debugging
Console.WriteLine($"[JWT Config] Secret length: {secret.Length}, Issuer: '{issuer}', Audience: '{audience}'");
if (string.IsNullOrWhiteSpace(secret))
{
    Console.WriteLine("[JWT Config] WARNING: JWT Secret is empty!");
}

var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));

builder.Services
    .AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
    })
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = key,
            ValidateIssuer = !string.IsNullOrWhiteSpace(issuer),
            ValidIssuer = issuer,
            ValidateAudience = !string.IsNullOrWhiteSpace(audience),
            ValidAudience = audience,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(5)
        };

        // Add event handlers for JWT validation debugging
        options.Events = new Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerEvents
        {
            OnAuthenticationFailed = context =>
            {
                Console.WriteLine($"[JWT] Authentication failed: {context.Exception.GetType().Name} - {context.Exception.Message}");
                if (context.Exception.InnerException != null)
                {
                    Console.WriteLine($"[JWT] Inner exception: {context.Exception.InnerException.Message}");
                }
                return Task.CompletedTask;
            },
            OnTokenValidated = context =>
            {
                var userId = context.Principal?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
                Console.WriteLine($"[JWT] Token validated successfully for user ID: {userId}");
                return Task.CompletedTask;
            },
            OnChallenge = context =>
            {
                Console.WriteLine($"[JWT] Challenge issued - Error: {context.Error}, Description: {context.ErrorDescription}");
                return Task.CompletedTask;
            },
            OnMessageReceived = context =>
            {
                // First check standard Authorization header
                var authHeader = context.Request.Headers["Authorization"].FirstOrDefault();
                Console.WriteLine($"[JWT] Message received - Auth header present: {!string.IsNullOrEmpty(authHeader)}");
                
                // If no Authorization header, check custom X-Auth-Token header (some hosts strip Authorization)
                if (string.IsNullOrEmpty(authHeader))
                {
                    var customToken = context.Request.Headers["X-Auth-Token"].FirstOrDefault();
                    if (!string.IsNullOrEmpty(customToken))
                    {
                        Console.WriteLine($"[JWT] Found token in X-Auth-Token header, length: {customToken.Length}");
                        context.Token = customToken;
                    }
                    else
                    {
                        Console.WriteLine("[JWT] No token found in Authorization or X-Auth-Token headers");
                    }
                }
                else
                {
                    Console.WriteLine($"[JWT] Auth header length: {authHeader.Length}");
                }
                return Task.CompletedTask;
            }
        };
    });
builder.Services.AddAuthorization();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

if (!app.Environment.IsDevelopment())
{
    app.UseHttpsRedirection();
}

app.UseCors("AllowAll");

// Optional restriction by app header
var appOptions = app.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<AppOptions>>().Value;
if (appOptions.RequireAppClientHeader)
{
    app.Use(async (context, next) =>
    {
        var path = context.Request.Path.Value?.ToLowerInvariant() ?? string.Empty;
        if (path.StartsWith("/api/auth") || path.StartsWith("/swagger"))
        {
            await next();
            return;
        }
        if (!context.Request.Headers.TryGetValue(appOptions.ClientHeaderName, out var value) || value != appOptions.ClientHeaderValue)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { message = "Forbidden" });
            return;
        }
        await next();
    });
}

app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();

// Initialize database via EF Core Migrations
using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
    db.Database.Migrate();
}

app.Run();
