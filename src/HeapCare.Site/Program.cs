using System.Threading.RateLimiting;
using HeapCare.Site.Data;
using HeapCare.Site.Services.Email;
using HeapCare.Site.Services.Enquiries;
using HeapCare.Site.Services.Security;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.RateLimiting;
using MudBlazor.Services;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorPages();
builder.Services.AddServerSideBlazor();
builder.Services.AddMudServices();
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<WeatherForecastService>();

// Server-side options (secrets come exclusively from environment variables / secret store)
builder.Services.Configure<GmailOptions>(builder.Configuration.GetSection(GmailOptions.SectionName));
builder.Services.Configure<EnquiryStorageOptions>(builder.Configuration.GetSection(EnquiryStorageOptions.SectionName));
builder.Services.Configure<TurnstileOptions>(builder.Configuration.GetSection(TurnstileOptions.SectionName));

// Gmail API HTTPS email sender (no SMTP, no MailKit)
builder.Services.AddHttpClient<IEmailSender, GmailApiEmailSender>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(15);
});

// Cloudflare Turnstile server-side verifier
builder.Services.AddHttpClient<ITurnstileVerifier, CloudflareTurnstileVerifier>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
});

// Persistent enquiry & outbox store (PostgreSQL)
builder.Services.AddSingleton<IEnquiryRepository, PostgresEnquiryRepository>();
builder.Services.AddSingleton<IEnquirySubmissionThrottle>(_ => new SlidingWindowSubmissionThrottle(maxRequests: 5, windowMinutes: 10));
builder.Services.AddScoped<EnquirySubmissionService>();
builder.Services.AddHostedService<EnquiryOutboxBackgroundService>();

// ASP.NET Core per-IP rate limiting for form submissions
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("enquiry-forms", context =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(10),
                QueueLimit = 0,
                AutoReplenishment = true
            }));
});

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();

app.MapBlazorHub();
app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
app.MapFallbackToPage("/_Host");

app.Run();
