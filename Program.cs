using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;
using Siphon.Data;
using Siphon.Services;

namespace Siphon
{
    public class Program
    {
        public static void Main(string[] args)
        {
            var builder = WebApplication.CreateBuilder(args);

            builder.Services.AddDbContextFactory<Siphon.Data.ArchiverDbContext>(options =>
                options.UseSqlite("Data Source=Databases/archiver.db"));

            // 2. Register the ArchiverService as a Singleton
            builder.Services.AddSingleton<ArchiverService>();

            // Add services to the container.
            builder.Services.AddSingleton<UserService>();
            builder.Services.AddSingleton<ProviderService>();
            builder.Services.AddCors(o => o.AddPolicy("SiphonExtension", p =>
                p.AllowAnyOrigin().AllowAnyMethod().WithHeaders("X-Siphon-Key", "Content-Type")));
            builder.Services.AddSingleton<DownloadManager>();
            builder.Services.AddTransient<VideoDownloader>();
            builder.Services.AddSingleton<PreviewGenerator>();
            builder.Services.AddSingleton<ApprovalQueue>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<ApprovalQueue>());
            builder.Services.AddSingleton<RetentionService>();
            builder.Services.AddSingleton<IVideoConverterService, VideoConverterService>();
            builder.Services.AddSingleton<ConversionManager>();
            builder.Services.AddHostedService(sp => sp.GetRequiredService<ConversionManager>());
            // Bootstrapper MUST run before TorProxyManager
            // 1. Register SystemBootstrapper as Singleton (so we can call RestartTorAsync)
            builder.Services.AddSingleton<SystemBootstrapper>();
            builder.Services.AddHostedService(p => p.GetRequiredService<SystemBootstrapper>());

            // 2. Register TorProxyManager as Singleton (so the UI can check status)
            builder.Services.AddSingleton<TorProxyManager>();
            builder.Services.AddHostedService(p => p.GetRequiredService<TorProxyManager>());
            builder.Services.AddHostedService<RetentionService>();
            builder.Services.AddHostedService<PreviewRecoveryService>();

            // 1. Increase global Form limits
            builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(options =>
            {
                options.MultipartBodyLengthLimit = 16_106_127_360; // 15 GB
            });

            // 2. Increase Kestrel limits
            builder.WebHost.ConfigureKestrel(serverOptions =>
            {
                serverOptions.Limits.MaxRequestBodySize = 16_106_127_360; // 15 GB
            });

            builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
                .AddCookie(options =>
                {
                    options.LoginPath = "/Login";
                    options.ExpireTimeSpan = TimeSpan.FromHours(24); // Req 2: 24 Hour Expiry
                    options.SlidingExpiration = true; // Refresh cookie if active
                    options.AccessDeniedPath = "/Login";
                });

            builder.Services.AddRazorPages(options =>
            {
                // Req 3: Protect everything by default
                options.Conventions.AuthorizeFolder("/");
                // Allow anonymous access to Login and Setup so you don't get a redirect loop
                options.Conventions.AllowAnonymousToPage("/Login");
                options.Conventions.AllowAnonymousToPage("/Setup");
            });

            var app = builder.Build();

            using (var scope = app.Services.CreateScope())
            {
                var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<ArchiverDbContext>>();
                using var context = dbFactory.CreateDbContext();
                context.Database.EnsureCreated();
            }

            // Configure the HTTP request pipeline.
            if (!app.Environment.IsDevelopment())
            {
                app.UseExceptionHandler("/Error");
                // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
                app.UseHsts();
            }

            app.UseHttpsRedirection();
            app.UseStaticFiles();
            app.UseRouting();
            app.UseCors();

            app.UseAuthentication();
            app.UseAuthorization();

            app.Use(async (context, next) =>
            {
                var userService = context.RequestServices.GetRequiredService<UserService>();

                // If config missing, and we aren't already on the Setup page, go to Setup
                if (userService.IsSetupRequired() && !context.Request.Path.StartsWithSegments("/Setup"))
                {
                    context.Response.Redirect("/Setup");
                    return;
                }

                // If config exists, but user tries to access Setup, block them (redirect to Login/Home)
                if (!userService.IsSetupRequired() && context.Request.Path.StartsWithSegments("/Setup"))
                {
                    context.Response.Redirect("/Login");
                    return;
                }

                await next();
            });

            app.MapStaticAssets();
            app.MapRazorPages()
               .WithStaticAssets();

            var extApi = app.MapGroup("/api/extension")
            .AddEndpointFilter(async (ctx, next) =>
            {
                var users = ctx.HttpContext.RequestServices.GetRequiredService<UserService>();
                var key = ctx.HttpContext.Request.Headers["X-Siphon-Key"].ToString();
                if (!users.ValidateExtensionApiKey(key))
                    return Results.Json(new { success = false, error = "Invalid or missing API key." }, statusCode: 401);
                return await next(ctx);
            })
            .RequireCors("SiphonExtension")
            .AllowAnonymous();

            // Endpoint 1: provider domains (also used by the extension as its "test connection" call)
            extApi.MapGet("/providers", (ProviderService providers) =>
                Results.Json(new { success = true, providers = providers.GetProviders() }));

            // Endpoint 3: is this URL already in the archive? (same data the Downloader page shows)
            extApi.MapGet("/check", (string? url, ArchiverService archiver) =>
                Results.Json(ArchiveInfo(archiver, url?.Trim())));

            // Endpoint 2: queue a download, same path as the download UI
            extApi.MapPost("/download", (ExtensionDownloadRequest req, DownloadManager downloadManager, ArchiverService archiver, ILogger<Program> log) =>
            {
                var url = req?.Url?.Trim();
                if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                    (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
                    return Results.BadRequest(new { success = false, error = "A valid http(s) URL is required." });

                if (archiver.DownloadExists(url) && !req!.Force)
                    return Results.Json(ArchiveInfo(archiver, url), statusCode: 409);

                if (req!.Force) archiver.RemoveDownloadArchive(url);

                var jobId = downloadManager.QueueUrl(url);
                log.LogInformation($"Extension queued {url} [Job {jobId}]");
                return Results.Ok(new { success = true, jobId });
            });

            app.Run();
        }

        private static object ArchiveInfo(ArchiverService archiver, string? url)
        {
            var record = string.IsNullOrEmpty(url) ? null : archiver.GetDownload(url);
            if (record == null || !record.IsArchived)
                return new { success = true, alreadyArchived = false };

            return new
            {
                success = false,
                alreadyArchived = true,
                message = "Already archived.",
                filename = string.IsNullOrWhiteSpace(record.FileName) ? $"Archived_File_{record.Id}" : record.FileName,
                date = record.ArchiveDate.ToString("g"),
                size = FormatBytes(record.FileSize)
            };
        }

        private static string FormatBytes(long? bytes)
        {
            if (!bytes.HasValue) return "Unknown Size";
            if (bytes.Value == 0) return "0 B";
            string[] suffixes = { "B", "KB", "MB", "GB", "TB", "PB", "EB" };
            long v = Math.Abs(bytes.Value);
            int place = Convert.ToInt32(Math.Floor(Math.Log(v, 1024)));
            double num = Math.Round(v / Math.Pow(1024, place), 1);
            return (Math.Sign(bytes.Value) * num) + " " + suffixes[place];
        }
    }

    public record ExtensionDownloadRequest(string? Url, bool Force = false);

    public static class JsonHandler
    {
        public static void SerializeJsonFile<T>(string filePath, T obj, bool append = false)
        {
            using var writer = new StreamWriter(filePath, append);
            writer.Write(JsonConvert.SerializeObject(obj));
        }

        public static T DeserializeJsonFile<T>(string filePath) where T : new()
        {
            if (!System.IO.File.Exists(filePath))
                return new T();

            using var reader = new StreamReader(filePath);
            return JsonConvert.DeserializeObject<T>(reader.ReadToEnd());
        }
    }
}
