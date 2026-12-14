# CRM Community (MVP Độc Lập Bằng .NET 10)

Mạng xã hội nội bộ chạy độc lập xây dựng bằng `.NET 10` (ASP.NET Core MVC), SQL Server + EF Core và cơ chế lưu trữ file riêng tư qua tầng ứng dụng. Thiết kế để triển khai riêng trước và sẵn sàng ghép vào hệ thống CRM nội bộ sau này.

## Khởi Chạy Nhanh (Môi Trường Local Development)

1. Bật SQL Server 2022 bằng Docker:
   ```powershell
   docker compose up -d
   ```
2. Tạo file cấu hình development local từ file mẫu (không bao giờ commit thông tin mật lên git):
   ```powershell
   Copy-Item src/CrmCommunity.Web/appsettings.Development.json.example src/CrmCommunity.Web/appsettings.Development.json
   ```
3. Chạy ứng dụng web (tự động chạy migration và seed tài khoản/nhóm demo khi ở chế độ `Development`):
   ```powershell
   dotnet run --project src/CrmCommunity.Web
   ```
4. Truy cập trình duyệt tại `http://localhost:5200` và kiểm tra endpoint health tại `GET /health`.

### Tài Khoản Demo Đã Seed Sẵn (Chỉ Dùng Ở `Development`)

Tất cả tài khoản demo dùng chung mật khẩu `DemoUser!2026` (hoặc bấm đổi nhanh 1-click trên cụm nút **DEV** ở thanh navbar):
- `owner@demo.local` (Owner của nhóm `Sales Playbook` và `Company Announcements`)
- `member@demo.local` (Member của cả 2 nhóm)
- `outsider@demo.local` (Chỉ là Member của `Company Announcements`, không có quyền vào `Sales Playbook`)

## Cấu Trúc Dự Án (Vùng Code Hằng Ngày vs. Config Của .NET)

Hiểu nhanh theo tư duy Flutter / Spring Boot: `src/CrmCommunity.Web/` tương đương thư mục `lib/` bên Flutter (hoặc `src/main/` bên Spring Boot). Khoảng **90% thời gian code hằng ngày** chỉ nằm trong `Features/`, `Views/`, `Data/` và `tests/`.

```text
crm-community/
├── CrmCommunity.sln                     # [Config] File solution quản lý danh sách project (như multi-module pom.xml)
├── docker-compose.yml                   # [Hạ tầng] Container SQL Server 2022 local (port 14333)
├── dotnet-tools.json                    # [Config] Danh sách CLI tool nội bộ (ví dụ: dotnet-ef)
├── progress.md                          # [PoC] Checkpoint tiến độ slice/step hiện tại
├── results/                             # [PoC] Ghi nhận evidence & benchmark thực nghiệm theo slice (01-foundation.md...)
├── .github/workflows/ci.yml             # [Hạ tầng] Pipeline CI trên GitHub Actions
│
├── src/CrmCommunity.Web/                # === PROJECT WEB CHÍNH (tương đương lib/ bên Flutter) ===
│   ├── Features/                        # [SỬA HẰNG NGÀY] Từng mảnh nghiệp vụ: Controller, ViewModel, Validator, Service
│   │   └── Auth/                        #   Ví dụ: AuthController, LoginViewModel, DevPersonas
│   ├── Services/                        # [SỬA HẰNG NGÀY] Các service domain/infrastructure theo slice
│   │   ├── Storage/                     #   ObjectStorageBoundaryGuard, ObjectKeyBuilder, IObjectStorageAdapter, S3ObjectStorageAdapter
│   │   ├── Security/                    #   LocalWorkspaceManager, FileSignatureInspector, ClamAvMalwareScanner, UploadIngestService
│   │   ├── Processing/                  #   IImageProcessor, SkiaImageProcessor, ImageUploadPipelineService
│   │   └── Registry/                    #   ResourceRegistryService (atomic reservation & scoped dedup)
│   ├── Options/                         # [CONFIG CLASS] Strongly-typed options bind từ appsettings/secrets (ObjectStorageOptions, ImageProcessingOptions...)
│   ├── Views/                           # [SỬA HẰNG NGÀY] Giao diện Razor (.cshtml) — giống templates/ Thymeleaf
│   │   ├── Auth/                        #   Trang Login, AccessDenied (403)
│   │   ├── Home/                        #   Trang chủ
│   │   └── Shared/                      #   _Layout.cshtml (navbar, Dev Switcher), Error.cshtml
│   ├── Data/                            # [SỬA HẰNG NGÀY] EF Core DbContext, Entities, Seeder
│   │   ├── Entities/                    #   Các bảng domain (CommunityUser, Group, Post, Attachment...)
│   │   ├── ResourceLab/                 #   ResourceLabDbContext, 4 bảng registry (schema resourcelab) & Migrations riêng
│   │   ├── Migrations/                  #   [TỰ SINH] Migration SQL của EF Core (giống Flyway) — tạo bằng CLI, hiếm khi sửa tay
│   │   ├── AppDbContext.cs              #   Cấu hình schema, index, DeleteBehavior.Restrict, soft-delete filter
│   │   └── DevDataSeeder.cs             #   Dữ liệu mẫu cho môi trường Development
│   ├── Common/                          # [LÕI / SEAMS] Interface và implementation dùng chung cho auth/storage
│   │   ├── Abstractions/Seams.cs        #   ICurrentUser, IFileStorage, IGroupAuthorizationService
│   │   ├── Security/                    #   Đọc user hiện tại & kiểm tra quyền nhóm sống trên SQL
│   │   ├── Storage/                     #   LocalDiskFileStorage (lưu ngoài wwwroot)
│   │   └── Health/                      #   Kiểm tra quyền ghi ổ đĩa cho /health
│   ├── Controllers/ & Models/           # [THI THOẢNG SỬA] Khung MVC chung (HomeController, ErrorViewModel)
│   ├── Program.cs                       # [CONFIG] Điểm khởi chạy app, đăng ký DI, Auth & Middleware (như Application.java + SecurityConfig)
│   ├── CrmCommunity.Web.csproj          # [CONFIG] Khai báo .NET 10 và gói NuGet (như pom.xml / pubspec.yaml)
│   ├── appsettings.json                 # [CONFIG] Cấu hình chung không chứa secret (như application.yml)
│   ├── appsettings.Development.json     # [SECRET LOCAL - GITIGNORED] Chuỗi kết nối DB local
│   ├── Properties/launchSettings.json   # [CONFIG] Port chạy local (http://localhost:5200) và biến môi trường
│   ├── wwwroot/                         # [STATIC] Tài nguyên công khai (Bootstrap CSS/JS, site.css) — CẤM lưu file upload riêng tư ở đây
│   ├── storage-data/                    # [RUNTIME - GITIGNORED] Nơi lưu file upload riêng tư trên đĩa local
│   └── bin/ & obj/                      # [BUILD OUTPUT - GITIGNORED] File biên dịch (như target/ hay build/)
│
├── tools/                               # === CLI PHỤ TRỢ (tách khỏi web app chính) ===
│   └── ResourceLab.StorageSmoke/        #   Runner cô lập test kết nối & quyền VNPT S3 (không gói vào khi deploy web)
│
└── tests/CrmCommunity.Tests/            # === PROJECT TEST (như src/test/java) ===
    ├── CrmCommunity.Tests.csproj        # [CONFIG] Khai báo gói test (xUnit, Mvc.Testing, NSubstitute)
    └── *Tests.cs                        # [SỬA HẰNG NGÀY] Unit test & integration test
```

### Bảng Tra Nhanh

| Nhóm | Folder / File | Khi nào cần đụng tới? |
|---|---|---|
| **Code chính (90% thời gian)** | `src/CrmCommunity.Web/Features/`, `Services/`, `Views/`, `Data/Entities/`, `tests/` | Thêm tính năng, sửa logic, sửa giao diện, viết test |
| **Cấu hình app** | `Program.cs`, `Options/`, `*.csproj`, `appsettings*.json` | Khi cài thêm NuGet package, đăng ký DI service mới hoặc đổi cấu hình |
| **PoC CLI & Evidence** | `tools/`, `progress.md`, `results/` | Chạy smoke test độc lập và ghi nhận kết quả thực nghiệm theo slice |
| **Chưa cần quan tâm / không sửa tay** | `bin/`, `obj/`, `Data/Migrations/*.Designer.cs`, `Properties/`, `wwwroot/lib/`, `CrmCommunity.sln` | Do `.NET` / EF CLI tự sinh và quản lý |

## Build & Chạy Test

```powershell
dotnet build
dotnet test
```
