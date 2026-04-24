using System.Text;
using InventoryPro.API.Middleware;
using InventoryPro.Core.Interfaces;
using InventoryPro.Infrastructure.Data;
using InventoryPro.Infrastructure.Repositories;
using InventoryPro.Infrastructure.Services;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.EntityFrameworkCore;
using Microsoft.IdentityModel.Tokens;
using Microsoft.OpenApi.Models;
using Serilog;
using Serilog.Events;

// ─── Bootstrap Serilog early so startup errors are captured ──────────────────
Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .MinimumLevel.Override("Microsoft.EntityFrameworkCore.Database.Command", LogEventLevel.Information)
    .Enrich.FromLogContext()
    .Enrich.WithMachineName()
    .WriteTo.Console(outputTemplate:
        "[{Timestamp:HH:mm:ss} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
    .WriteTo.File(
        path: "logs/inventorypro-.log",
        rollingInterval: RollingInterval.Day,
        outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
    .CreateLogger();

try
{
    Log.Information("Starting InventoryPro API");

    var builder = WebApplication.CreateBuilder(args);

    // ─── Use Serilog as the sole logging provider ─────────────────────────
    builder.Host.UseSerilog();

    // ─── Database ─────────────────────────────────────────────────────────
    builder.Services.AddDbContext<AppDbContext>(options =>
        options.UseSqlServer(
            builder.Configuration.GetConnectionString("DefaultConnection"),
            sqlOptions => sqlOptions.EnableRetryOnFailure(
                maxRetryCount: 5,
                maxRetryDelay: TimeSpan.FromSeconds(10),
                errorNumbersToAdd: null)));

    // ─── Repositories ─────────────────────────────────────────────────────
    // Scoped = one instance per HTTP request (correct for EF Core DbContext pattern)
    builder.Services.AddScoped<IAssetRepository, AssetRepository>();
    builder.Services.AddScoped<IUserRepository, UserRepository>();
    builder.Services.AddScoped<ICategoryRepository, CategoryRepository>();
    builder.Services.AddScoped<ITransactionRepository, TransactionRepository>();

    // ─── Services ─────────────────────────────────────────────────────────
    builder.Services.AddScoped<IAssetService, AssetService>();
    builder.Services.AddScoped<IAuthService, AuthService>();
    builder.Services.AddScoped<IReportService, ReportService>();

    // ─── In-Memory Cache (for reports) ────────────────────────────────────
    builder.Services.AddMemoryCache();

    // ─── JWT Authentication ───────────────────────────────────────────────
    var jwtSettings = builder.Configuration.GetSection("Jwt");
    var key = Encoding.UTF8.GetBytes(jwtSettings["Key"]!);

    builder.Services.AddAuthentication(options =>
    {
        options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
        options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
    })
    .AddJwtBearer(options =>
    {
        options.RequireHttpsMetadata = true; // always enforce HTTPS in production
        options.SaveToken = true;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtSettings["Issuer"],
            ValidAudience = jwtSettings["Audience"],
            IssuerSigningKey = new SymmetricSecurityKey(key),
            ClockSkew = TimeSpan.FromSeconds(30) // small tolerance for clock drift
        };

        options.Events = new JwtBearerEvents
        {
            OnAuthenticationFailed = ctx =>
            {
                Log.Warning("JWT authentication failed: {Error}", ctx.Exception.Message);
                return Task.CompletedTask;
            }
        };
    });

    builder.Services.AddAuthorization();

    // ─── Controllers + Validation ─────────────────────────────────────────
    builder.Services.AddControllers()
        .ConfigureApiBehaviorOptions(options =>
        {
            // Return 400 with field-level validation errors automatically
            options.SuppressModelStateInvalidFilter = false;
        });

    // ─── Swagger ──────────────────────────────────────────────────────────
    builder.Services.AddEndpointsApiExplorer();
    builder.Services.AddSwaggerGen(c =>
    {
        c.SwaggerDoc("v1", new OpenApiInfo
        {
            Title = "InventoryPro API",
            Version = "v1",
            Description = "Asset & Inventory Management System"
        });

        // Add the "Bearer" button to Swagger UI so testers can paste tokens
        c.AddSecurityDefinition("Bearer", new OpenApiSecurityScheme
        {
            Name = "Authorization",
            Type = SecuritySchemeType.Http,
            Scheme = "Bearer",
            BearerFormat = "JWT",
            In = ParameterLocation.Header,
            Description = "Enter your JWT token (without 'Bearer ' prefix)"
        });

        c.AddSecurityRequirement(new OpenApiSecurityRequirement
        {
            {
                new OpenApiSecurityScheme
                {
                    Reference = new OpenApiReference
                    {
                        Type = ReferenceType.SecurityScheme,
                        Id = "Bearer"
                    }
                },
                Array.Empty<string>()
            }
        });

        // Include XML comments from controllers for richer Swagger docs
        var xmlFile = $"{System.Reflection.Assembly.GetExecutingAssembly().GetName().Name}.xml";
        var xmlPath = Path.Combine(AppContext.BaseDirectory, xmlFile);
        if (File.Exists(xmlPath))
            c.IncludeXmlComments(xmlPath);
    });

    // ─── CORS (configure per environment) ────────────────────────────────
    builder.Services.AddCors(options =>
    {
        options.AddPolicy("Default", policy =>
        {
            if (builder.Environment.IsDevelopment())
                policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader();
            else
                // Lock this down to your actual frontend domain in production
                policy.WithOrigins(builder.Configuration["AllowedOrigins"] ?? "https://your-frontend.com")
                      .AllowAnyMethod()
                      .AllowAnyHeader();
        });
    });

    // ─── Build & Configure Pipeline ───────────────────────────────────────
    var app = builder.Build();

    // Global exception handler MUST be first — wraps everything else
    app.UseMiddleware<GlobalExceptionMiddleware>();

    // Structured request logging (method, path, status, elapsed)
    app.UseSerilogRequestLogging(options =>
    {
        options.MessageTemplate =
            "HTTP {RequestMethod} {RequestPath} responded {StatusCode} in {Elapsed:0.0000} ms";
    });

    if (app.Environment.IsDevelopment())
    {
        app.UseSwagger();
        app.UseSwaggerUI(c =>
        {
            c.SwaggerEndpoint("/swagger/v1/swagger.json", "InventoryPro API v1");
            c.RoutePrefix = string.Empty; // Swagger at root for convenience
        });
    }

    app.UseHttpsRedirection();
    app.UseCors("Default");
    app.UseAuthentication(); // who are you?
    app.UseAuthorization();  // what can you do?
    app.MapControllers();

    // ─── Auto-migrate on startup (dev convenience; use CI/CD migrations in prod)
    if (app.Environment.IsDevelopment())
    {
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.MigrateAsync();
        Log.Information("Database migration applied");
    }

    await app.RunAsync();
}
catch (Exception ex)
{
    Log.Fatal(ex, "InventoryPro API failed to start");
}
finally
{
    await Log.CloseAndFlushAsync();
}
