using CrmCommunity.Web.Common.Abstractions;
using CrmCommunity.Web.Common.Health;
using CrmCommunity.Web.Common.Security;
using CrmCommunity.Web.Common.Storage;
using CrmCommunity.Web.Data;
using CrmCommunity.Web.Data.Entities;
using CrmCommunity.Web.Data.ResourceLab;
using CrmCommunity.Web.Options;
using CrmCommunity.Web.Services.Delivery;
using CrmCommunity.Web.Services.Lifecycle;
using CrmCommunity.Web.Services.Processing.AudioVideo.Audio;
using CrmCommunity.Web.Services.Processing.AudioVideo.Transcription;
using CrmCommunity.Web.Services.Processing.AudioVideo.Video;
using CrmCommunity.Web.Services.Processing.Document;
using CrmCommunity.Web.Services.Processing.Image;
using CrmCommunity.Web.Services.ResourceManagement.Registry;
using CrmCommunity.Web.Services.ResourceManagement.Storage;
using CrmCommunity.Web.Services.Security;
using FluentValidation;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
builder.Configuration.AddJsonFile("appsettings.Local.json", optional: true, reloadOnChange: true);

var storageOptions = builder.Configuration
    .GetSection(StorageOptions.SectionName)
    .Get<StorageOptions>() ?? new StorageOptions();
var workspaceOptions = builder.Configuration
    .GetSection(WorkspaceOptions.SectionName)
    .Get<WorkspaceOptions>() ?? new WorkspaceOptions();
var audioOptions = builder.Configuration
    .GetSection(AudioProcessingOptions.SectionName)
    .Get<AudioProcessingOptions>() ?? new AudioProcessingOptions();
var maxRequestBytes = new[]
{
    storageOptions.MaxFileSizeBytes,
    workspaceOptions.MaxUploadSizeBytes,
    workspaceOptions.MaxVideoSizeBytes,
    audioOptions.MaxVideoExtractionInputSizeBytes
}.Max() + (1024 * 1024);

builder.WebHost.ConfigureKestrel(options =>
{
    options.Limits.MaxRequestBodySize = maxRequestBytes;
});

builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = maxRequestBytes;
});

builder.Services.Configure<StorageOptions>(builder.Configuration.GetSection(StorageOptions.SectionName));
builder.Services.Configure<ObjectStorageOptions>(builder.Configuration.GetSection(ObjectStorageOptions.SectionName));
builder.Services.Configure<WorkspaceOptions>(builder.Configuration.GetSection(WorkspaceOptions.SectionName));
builder.Services.Configure<MalwareScannerOptions>(builder.Configuration.GetSection(MalwareScannerOptions.SectionName));
builder.Services.Configure<ImageProcessingOptions>(builder.Configuration.GetSection(ImageProcessingOptions.SectionName));
builder.Services.Configure<DocumentProcessingOptions>(builder.Configuration.GetSection(DocumentProcessingOptions.SectionName));
builder.Services.Configure<VideoProcessingOptions>(builder.Configuration.GetSection(VideoProcessingOptions.SectionName));
builder.Services.Configure<AudioProcessingOptions>(builder.Configuration.GetSection(AudioProcessingOptions.SectionName));
builder.Services.Configure<AudioTranscriptionOptions>(builder.Configuration.GetSection(AudioTranscriptionOptions.SectionName));
builder.Services.Configure<LifecycleOptions>(builder.Configuration.GetSection(LifecycleOptions.SectionName));
builder.Services.AddSingleton<ObjectStorageBoundaryGuard>();
builder.Services.AddSingleton<ObjectKeyBuilder>();
builder.Services.AddSingleton<IObjectStorageAdapter, S3ObjectStorageAdapter>();
builder.Services.AddSingleton<LocalWorkspaceManager>();
builder.Services.AddSingleton<FileSignatureInspector>();
builder.Services.AddSingleton<IMalwareScanner, ClamAvMalwareScanner>();
builder.Services.AddSingleton<UploadIngestService>();
builder.Services.AddSingleton<IImageProcessor, SkiaImageProcessor>();
builder.Services.AddSingleton<IDocumentProcessor, PdfDocumentProcessor>();
builder.Services.AddSingleton<IVideoInspector, FfprobeVideoInspector>();
builder.Services.AddSingleton<IVideoProcessor, FfmpegHlsVideoProcessor>();
builder.Services.AddSingleton<IAudioInspector, FfprobeAudioInspector>();
builder.Services.AddSingleton<IAudioProcessor, FfmpegAudioProcessor>();
builder.Services.AddSingleton<ActiveVideoJobTracker>();
builder.Services.AddSingleton<ActiveGcResourceTracker>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpContextAccessor();
builder.Services.AddProblemDetails();

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection")
    ?? throw new InvalidOperationException("Connection string 'DefaultConnection' is not configured.");

builder.Services.AddDbContext<AppDbContext>(options =>
    options.UseSqlServer(connectionString));

builder.Services.AddDbContext<ResourceLabDbContext>(options =>
    options.UseSqlServer(connectionString, sql =>
        sql.MigrationsHistoryTable("__EFMigrationsHistory", ResourceLabDbContext.Schema)));
builder.Services.AddScoped<ResourceRegistryService>();
builder.Services.AddScoped<ResourceObjectRegistryService>();
builder.Services.AddScoped<VideoJobRegistryService>();
builder.Services.AddScoped<ResourceLifecycleService>();
builder.Services.AddScoped<ResourceGarbageCollectionService>();
builder.Services.AddScoped<ResourceAvailabilityVerificationService>();
builder.Services.AddScoped<OrphanDiscoveryService>();
builder.Services.AddScoped<LifecycleQueryService>();
builder.Services.AddScoped<ImageUploadPipelineService>();
builder.Services.AddScoped<DocumentUploadPipelineService>();
builder.Services.AddScoped<VideoUploadPipelineService>();
builder.Services.AddScoped<AudioUploadPipelineService>();
builder.Services.AddScoped<AudioTranscriptionRequestService>();
builder.Services.AddScoped<VideoJobExecutionService>();
builder.Services.AddHostedService<VideoProcessingWorker>();
builder.Services.AddSingleton<IResourceAccessPolicy, PoCResourceAccessPolicy>();
builder.Services.AddScoped<ImageDeliveryService>();
builder.Services.AddScoped<DocumentDeliveryService>();
builder.Services.AddScoped<VideoDeliveryService>();
builder.Services.AddScoped<AudioDeliveryService>();
builder.Services.AddScoped<VideoJobStatusService>();

builder.Services.AddIdentity<CommunityUser, IdentityRole<Guid>>(options =>
    {
        options.User.RequireUniqueEmail = true;
        options.Password.RequiredLength = 8;
        options.Password.RequireNonAlphanumeric = false;
    })
    .AddEntityFrameworkStores<AppDbContext>()
    .AddDefaultTokenProviders();

builder.Services.Configure<SecurityStampValidatorOptions>(options =>
{
    options.ValidationInterval = TimeSpan.FromMinutes(1);
});

builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.LoginPath = "/Auth/Login";
    options.AccessDeniedPath = "/Auth/AccessDenied";
});

builder.Services.AddScoped<ICurrentUser, HttpContextCurrentUser>();
builder.Services.AddScoped<IGroupAuthorizationService, GroupAuthorizationService>();
builder.Services.AddSingleton<IFileStorage, LocalDiskFileStorage>();
builder.Services.AddValidatorsFromAssemblyContaining<Program>();

builder.Services.AddHealthChecks()
    .AddCheck<StorageWritableHealthCheck>("private_storage");

builder.Services.AddControllersWithViews();

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
}

app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["X-Correlation-Id"] = context.TraceIdentifier;
    await next();
});

app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();

app.MapStaticAssets();
app.MapHealthChecks("/health");

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}")
    .WithStaticAssets();

if (app.Configuration.GetValue("Database:AutoMigrateAndSeed", false))
{
    await DevDataSeeder.SeedAsync(app.Services);
}

app.Run();

public partial class Program;
