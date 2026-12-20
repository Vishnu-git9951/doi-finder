using System.Net;
using System.Text.Json;
using DOIFinder.Services;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddControllersWithViews();

// Storage options (includes TTL settings)
builder.Services.Configure<StorageOptions>(builder.Configuration.GetSection("Storage"));

// Crossref options
builder.Services.Configure<CrossrefOptions>(builder.Configuration.GetSection("Crossref"));

// Worker settings
builder.Services.Configure<WorkerSettings>(builder.Configuration.GetSection("WorkerSettings"));

// Core services
builder.Services.AddSingleton<JobStore>();
builder.Services.AddSingleton<FileStorage>();
builder.Services.AddScoped<DocumentProcessor>();
builder.Services.AddScoped<JobProcessor>();

// Crossref HTTP client
builder.Services.AddHttpClient<CrossrefService>((sp, client) =>
{
    var opts = sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<CrossrefOptions>>().Value;
    client.BaseAddress = new Uri(opts.BaseUrl);
    client.Timeout     = TimeSpan.FromSeconds(opts.TimeoutSeconds + 5); // outer timeout > inner per-request timeout
    client.DefaultRequestHeaders.UserAgent.ParseAdd(opts.UserAgent);
});

// Background services
builder.Services.AddHostedService<BackgroundWorker>();
builder.Services.AddHostedService<JobExpiryService>();

var app = builder.Build();

// Global exception handler
app.Use(async (context, next) =>
{
    try { await next(); }
    catch (Exception ex)
    {
        var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
        logger.LogError(ex, "Unhandled exception");
        context.Response.StatusCode = (int)HttpStatusCode.InternalServerError;
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(JsonSerializer.Serialize(new { error = "An unexpected error occurred." }));
    }
});

if (!app.Environment.IsDevelopment())
    app.UseHsts();

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.UseAuthorization();

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Upload}/{action=Index}/{id?}");
app.MapControllers();

app.Run();
