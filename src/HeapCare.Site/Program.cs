using System.Net;
using System.Threading.RateLimiting;
using HeapCare.Site.Data;
using HeapCare.Site.Services.Email;
using HeapCare.Site.Services.Enquiries;
using HeapCare.Site.Services.Security;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using MudBlazor.Services;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorPages();
builder.Services.AddServerSideBlazor();
builder.Services.AddMudServices();
builder.Services.AddSingleton<WeatherForecastService>();

// Server-side options (secrets come exclusively from environment variables / secret store)
builder.Services.Configure<GmailOptions>(builder.Configuration.GetSection(GmailOptions.SectionName));
builder.Services.Configure<ZohoMailOptions>(builder.Configuration.GetSection(ZohoMailOptions.SectionName));
builder.Services.Configure<EnquiryStorageOptions>(builder.Configuration.GetSection(EnquiryStorageOptions.SectionName));
builder.Services.Configure<TurnstileOptions>(builder.Configuration.GetSection(TurnstileOptions.SectionName));

// Trust only configured reverse-proxy hops (loopback by default). Never blindly clear KnownProxies/KnownNetworks.
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.ForwardLimit = 1;

    var trustedProxies = builder.Configuration.GetSection("ReverseProxy:KnownProxies").Get<string[]>();
    if (trustedProxies is { Length: > 0 })
    {
        foreach (var rawIp in trustedProxies)
        {
            if (IPAddress.TryParse(rawIp, out var ip))
                options.KnownProxies.Add(ip);
        }
    }

    var trustedNetworks = builder.Configuration.GetSection("ReverseProxy:KnownNetworks").Get<string[]>();
    if (trustedNetworks is { Length: > 0 })
    {
        foreach (var cidr in trustedNetworks)
        {
            var parts = cidr.Split('/', 2);
            if (parts.Length == 2 && IPAddress.TryParse(parts[0], out var prefix) && int.TryParse(parts[1], out var prefixLen))
                options.KnownNetworks.Add(new Microsoft.AspNetCore.HttpOverrides.IPNetwork(prefix, prefixLen));
        }
    }
});

// HTTPS email sender (Zoho Mail REST API when ZohoMail:Enabled=true, otherwise Gmail API; zero SMTP)
if (builder.Configuration.GetValue<bool>("ZohoMail:Enabled"))
{
    builder.Services.AddHttpClient<IEmailSender, ZohoMailApiEmailSender>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(15);
    });
}
else
{
    builder.Services.AddHttpClient<IEmailSender, GmailApiEmailSender>(client =>
    {
        client.Timeout = TimeSpan.FromSeconds(15);
    });
}

// Cloudflare Turnstile server-side verifier
builder.Services.AddHttpClient<ITurnstileVerifier, CloudflareTurnstileVerifier>(client =>
{
    client.Timeout = TimeSpan.FromSeconds(10);
});

// Persistent enquiry & outbox store (PostgreSQL) + bounded rate limiter
builder.Services.AddSingleton<IEnquiryRepository, PostgresEnquiryRepository>();
builder.Services.AddSingleton<IEnquirySubmissionThrottle>(_ => new SlidingWindowSubmissionThrottle(
    maxRequests: 5,
    windowMinutes: 10,
    maxGlobalRequests: 60,
    maxTrackedKeys: 5000));
builder.Services.AddScoped<EnquiryClientContext>();
builder.Services.AddScoped<EnquirySubmissionService>();
builder.Services.AddHostedService<EnquiryOutboxBackgroundService>();

// ASP.NET Core per-IP rate limiting applied to /demo and /contact HTTP requests
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        var path = context.Request.Path;
        if (!path.StartsWithSegments("/demo", StringComparison.OrdinalIgnoreCase) &&
            !path.StartsWithSegments("/contact", StringComparison.OrdinalIgnoreCase))
        {
            return RateLimitPartition.GetNoLimiter("unlimited");
        }

        var ip = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: ip,
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 20,
                Window = TimeSpan.FromMinutes(10),
                QueueLimit = 0,
                AutoReplenishment = true
            });
    });
});

var app = builder.Build();

app.UseForwardedHeaders();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
var staticContentTypes = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider();
staticContentTypes.Mappings[".apk"] = "application/vnd.android.package-archive";
app.UseStaticFiles(new StaticFileOptions
{
    ContentTypeProvider = staticContentTypes,
    OnPrepareResponse = ctx =>
    {
        if (ctx.File.Name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
        {
            ctx.Context.Response.Headers.ContentDisposition = $"attachment; filename=\"{ctx.File.Name}\"";
        }
    }
});
app.UseRouting();
app.UseRateLimiter();

app.MapBlazorHub();
app.MapGet("/health", () => Results.Ok(new { status = "healthy" }));
app.MapFallbackToPage("/_Host");

app.Run();
