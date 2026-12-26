# CRM Community (MVP Độc Lập Bằng .NET 10)

Mạng xã hội nội bộ chạy độc lập xây dựng bằng `.NET 10` (ASP.NET Core MVC), SQL Server + EF Core và cơ chế lưu trữ file riêng tư qua tầng ứng dụng. Thiết kế để triển khai riêng trước và sẵn sàng ghép vào hệ thống CRM nội bộ sau này.

## Khởi Chạy Nhanh (Môi Trường Local Development)

Chạy các lệnh dưới đây tại thư mục `crm-community/`.

> **Lưu ý cho người mới (cơ chế Code-First):** Repo **không** có sẵn file `.sql` trong `Data/` để chạy tay trên SSMS. Toàn bộ schema được quản lý bằng EF Core Migrations (`AppDbContext` → schema `community`, `ResourceLabDbContext` → schema `resourcelab`). Khi `Database:AutoMigrateAndSeed = true`, lệnh `dotnet run` sẽ **tự tạo database, chạy migration và seed dữ liệu mẫu**.

### Bước 1: Tạo file cấu hình local

Copy từ file mẫu (file local đã được `.gitignore`, không commit thông tin mật lên git):

```powershell
Copy-Item src/CrmCommunity.Web/appsettings.Local.json.example src/CrmCommunity.Web/appsettings.Local.json
```

### Bước 2: Chọn cách chuẩn bị SQL Server

- **Cách A — Dùng SQL Server cài sẵn trên máy (SSMS, không cần Docker):**
  1. Mở `src/CrmCommunity.Web/appsettings.Local.json`, giữ `"Database": { "AutoMigrateAndSeed": true }`.
  2. Sửa `ConnectionStrings:DefaultConnection` cho khớp tên instance hiển thị trên SSMS:
     - **Windows Authentication** (phổ biến trên máy cá nhân):
       ```json
       "DefaultConnection": "Server=.\\SQLEXPRESS;Database=ResourceLabDb;Trusted_Connection=True;TrustServerCertificate=True;"
       ```
       *(Đổi `.\\SQLEXPRESS` thành `localhost` nếu cài default instance.)*
     - **SQL Server Authentication:**
       ```json
       "DefaultConnection": "Server=localhost;Database=ResourceLabDb;User Id=sa;Password=<MAT_KHAU_CUA_BAN>;TrustServerCertificate=True;"
       ```
  3. Không cần tạo DB hay chạy script `.sql` tay trước trên SSMS. *(Chỉ tạo sẵn database rỗng tên `ResourceLabDb` trên SSMS nếu tài khoản SQL của bạn không có quyền `CREATE DATABASE`.)*

- **Cách B — Dùng SQL Server 2022 qua Docker:**
  1. Khởi động container SQL Server:
     ```powershell
     docker compose up -d
     ```
  2. Giữ nguyên `ConnectionStrings:DefaultConnection` mẫu trong `appsettings.Local.json` (`localhost,14333`).
  3. Nếu muốn kiểm tra dữ liệu bằng SSMS, kết nối tới Server name `localhost,14333` bằng SQL Server Authentication (`sa` / `DevOnly_StrongPass123!`).

### Bước 3: Chạy ứng dụng & kiểm tra

```powershell
dotnet run --project src/CrmCommunity.Web
```

- Lần chạy đầu sẽ tự migrate cả 2 `DbContext` và seed 3 tài khoản demo. Mở SSMS và bấm **Refresh** để thấy database `ResourceLabDb` cùng 2 schema `community` và `resourcelab`.
- Truy cập trình duyệt tại `http://localhost:5200` và kiểm tra endpoint health tại `GET /health`.
- **Phạm vi phụ thuộc:** Chỉ cần SQL Server là chạy được web, `/health` và đăng nhập thử các nhóm/bài viết demo. Các thành phần bên dưới (ClamAV, VNPT S3, `qpdf`, Ghostscript, `ffmpeg`/`ffprobe`) chỉ bắt buộc khi test luồng upload và xử lý file tại `/ResourceLab`.

> **Tùy chọn — Xuất script `.sql` chạy tay trên SSMS** (dành cho môi trường hạn chế quyền hoặc DBA cần duyệt script trước thay vì auto-migrate):
> ```powershell
> dotnet tool restore
> dotnet ef migrations script --project src/CrmCommunity.Web --context AppDbContext -o app.sql
> dotnet ef migrations script --project src/CrmCommunity.Web --context ResourceLabDbContext -o resourcelab.sql
> ```

### Hướng Dẫn Setup Demo ResourceLab (Local)

1. **SQL Server 2022 (Docker)**
   - Chạy `docker compose up -d` tại thư mục `crm-community/`.
   - Container lắng nghe ở `localhost,14333`, database demo mặc định là `ResourceLabDb` (cấu hình trong `appsettings.Local.json` với `Database:AutoMigrateAndSeed = true` để tự migrate và seed dữ liệu mẫu khi chạy local).
   - Xác nhận container khỏe mạnh bằng `docker ps`.

2. **ClamAV (Docker)**
   - Khởi động daemon ClamAV local ở port `3310`:
     ```powershell
     docker run -d --name resourcelab-clamav -p 3310:3310 clamav/clamav:stable
     ```
   - Chờ container chuyển sang trạng thái `healthy` (`docker ps`).
   - Mặc định `MalwareScanner:FailClosed = true`, nên các thao tác upload ảnh/PDF/video sẽ bị từ chối nếu ClamAV chưa sẵn sàng.

3. **VNPT S3 & User Secrets / `appsettings.Local.json`**
   - Copy `src/CrmCommunity.Web/appsettings.Local.json.example` sang `src/CrmCommunity.Web/appsettings.Local.json` (đã được `.gitignore`).
   - Khuyến nghị lưu credentials S3 bằng .NET User Secrets (`UserSecretsId = resourcelab-web-poc` đã khai báo sẵn trong `CrmCommunity.Web.csproj`):
     ```powershell
     dotnet user-secrets --project src/CrmCommunity.Web set "ObjectStorage:AccessKey" "<YOUR_ACCESS_KEY>"
     dotnet user-secrets --project src/CrmCommunity.Web set "ObjectStorage:SecretKey" "<YOUR_SECRET_KEY>"
     ```
     (Hoặc điền vào `appsettings.Local.json` cục bộ — tuyệt đối không commit credentials thật lên git.)
   - Các flag an toàn mặc định:
     - `ObjectStorage:BasePrefix = "poc_lab/"` (prefix cô lập cho PoC).
     - `ObjectStorage:WriteEnabled = true` trong `appsettings.Local.json` để bật upload khi demo.
     - `ObjectStorage:DeleteEnabled = false` và `Lifecycle:PhysicalDeleteEnabled = false` (xóa vật lý mặc định luôn tắt).

4. **CLI Tools (`qpdf`, Ghostscript, FFmpeg / FFprobe)**
   - Cài đặt và đảm bảo các lệnh có trong `PATH` (hoặc cấu hình đường dẫn tường minh qua `DocumentProcessing:QpdfExecutablePath`, `DocumentProcessing:GhostscriptExecutablePath`, `VideoProcessing:FfmpegExecutablePath`, `VideoProcessing:FfprobeExecutablePath`):
     - `qpdf` (dùng cho PDF Lossless/structural validation)
     - Ghostscript: `gswin64c` trên Windows hoặc `gs` trên Linux (dùng cho profile Balanced)
     - `ffmpeg` và `ffprobe` (dùng cho kiểm tra và transcode HLS video)
   - Kiểm tra nhanh:
     ```powershell
     qpdf --version
     gswin64c --version
     ffmpeg -version
     ffprobe -version
     ```

5. **Video Worker (Opt-in)**
   - Mặc định `VideoProcessing:WorkerEnabled = false`.
   - Để chạy background worker xử lý hàng đợi video HLS khi demo `/ResourceLab`, bật trong `appsettings.Local.json`:
     ```json
     "VideoProcessing": {
       "WorkerEnabled": true
     }
     ```
     hoặc đặt biến môi trường trước khi chạy:
     ```powershell
     $env:VideoProcessing__WorkerEnabled="true"
     ```

6. **Khởi Động & Kiểm Tra**
   - Chạy ứng dụng:
     ```powershell
     dotnet run --project src/CrmCommunity.Web
     ```
   - Kiểm tra health: `http://localhost:5200/health`
   - Mở giao diện demo: `http://localhost:5200/ResourceLab`
   - Đăng nhập bằng cụm nút **DEV** hoặc các tài khoản demo được seed ở môi trường `Development`.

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
│   ├── appsettings.Local.json.example   # [CONFIG MẪU] Mẫu connection string & flag local
│   ├── appsettings.Local.json           # [SECRET LOCAL - GITIGNORED] Chuỗi kết nối DB & cấu hình máy cá nhân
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
